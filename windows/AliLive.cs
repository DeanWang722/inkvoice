// ============================================================================
//  AliLive.cs —— 百炼实时语音识别客户端（qwen-audio-3.1-asr-flash-message）
//
//  目标环境：C# 5 / .NET Framework 4.8 / Windows，x64。
//  类型为全局类型（无命名空间）：public sealed class AliLive : IDisposable。
//  与本目录 build.cmd 一同编译（引用 System.Web.Extensions.dll 等，见 build.cmd）。
//
//  协议（百炼 DashScope WebSocket 网关，官方推理端点，run-task 双工流式）：
//    * 端点：workspace 为空沿用 wss://dashscope.aliyuncs.com/api-ws/v1/inference；
//      workspace 非空时先严格校验其为单个 DNS 标签（1-63 位 ASCII 字母/
//      数字/连字符，不以连字符开头或结尾），校验通过改连官方工作空间端点
//      wss://{id}.cn-beijing.maas.aliyuncs.com/api-ws/v1/inference，不合法
//      视为非法配置、直接失败态不建连。两种端点均带 Authorization:
//      Bearer <key>；workspace 非空另带 X-DashScope-WorkSpace: <workspace>。
//    * 建连代理统一经 NetProxy.Apply（ClientWebSocketOptions）：direct 置空
//      WebProxy（明确直连）、system 跟随系统、custom 自填 HTTP(S) 代理
//      （wss 经 CONNECT 隧道承托，地址无效 fail-safe 直连）；每会话按建连
//      时刻配置取值，设置保存后下一次听写即生效。
//    * 客户端去帧用 header.action（run-task/finish-task，streaming=duplex，
//      model=qwen-audio-3.1-asr-flash-message，parameters：format=pcm、
//      sample_rate=16000、intermediate_result_enabled=true、
//      disfluency_removal_enabled=polish）；服务端来帧用 header.event
//      （task-started/result-generated/task-finished/task-failed）。
//      heartbeat 事件直接忽略；sentence 节点 heartbeat=true 的句级心跳
//      同样忽略（不落草稿）。
//    * 音频以二进制帧续传（16 kHz / 单声道 / 16-bit PCM）。
//    * 服务端逐句回报：按 sentence_id 归并；sentence_end=true 为该句定稿。
//      文本帧先整帧收齐（EndOfMessage）再按 UTF-8 一次解码，避免多字节
//      字符跨分片被截断。
//
//  生命周期（构造即后台建连，Push 先行缓冲）：
//    * 构造函数立即返回：后台工作线程负责建连、发 run-task、等
//      task-started，随后进入发送泵。建连完成前 Push 的 PCM 进入有界
//      发送队列（上限 MaxBufferedBytes，超限丢弃最旧分片保实时性）。
//    * Push 线程安全（入参即拷贝）；失败/已收尾/已释放时静默丢弃。
//    * Finish(ms)：先等工作线程把发送队列排空，再发 finish-task，然后在
//      ms 限期内等待 task-finished（超时队列）。到期未定局即取消会话
//      （中止连接）并返回 null；task-finished 在 finish-task 发出之后到达
//      才算成功，按 sentence_id 升序拼接全部「定稿句」返回（纯静音可为空串）；
//      若 task-finished 早于 finish-task（服务端自行终止）或仍有未定稿草稿，
//      一律回退按失败收尾，绝不把残缺结果当成功交付。
//    * preview 回调提供「已定稿句合并 + 当前草稿句」供输入框原位更新。
//      草稿不写入 finals；收尾时仍有未完草稿则由调用方整段回退。
//      finalsOnly=true（听写推送键按住期）只回调定稿句合并：仅确认句
//      （sentence_end=true）提交进 finals 且合并非空、较上次确有变化时
//      回调，约 200ms 一变的易变草稿（sentence_end=false）绝不回调——
//      上屏严格单调追加、Ctrl 按住期零回删，注入频次降约一个数量级。
//
//  用法：
//      AliLive live = new AliLive(key, workspace, polish, text => Show(text));
//      live.Push(chunk);                 // 可在建连完成前开始推流
//      string final = live.Finish(3000); // null = 失败/超时；空串 = 纯静音
//      live.Dispose();
//      bool ok = AliLive.Probe(key, workspace, polish); // 预检：等到 task-started
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

/// <summary>
/// 百炼实时语音识别（DashScope 网关 qwen-audio-3.1-asr-flash-message，run-task
/// 双工流）。构造立即返回，后台建连；Push 先行进入有界发送队列；Finish 排空
/// 队列后发 finish-task 并按限期等待定稿，失败/超时返回 null（超时即取消会话）。
/// </summary>
public sealed class AliLive : IDisposable
{
    private const string DefaultEndpoint = "wss://dashscope.aliyuncs.com/api-ws/v1/inference";           // 无 workspace：沿用官方默认端点
    private const string WorkspaceEndpointSuffix = ".cn-beijing.maas.aliyuncs.com/api-ws/v1/inference";  // 有 workspace：wss://{id} + 本后缀
    private const string Model = "qwen-audio-3.1-asr-flash-message";
    private const int ConnectTimeoutMs = 6000;    // WebSocket 建连限期
    private const int StartTimeoutMs = 6000;      // 等待 task-started 限期
    private const int ProbeTimeoutMs = 15000;     // Probe 等 task-started 的总限期
    private const int WorkerJoinMs = 2000;        // Dispose 等工作线程退出的限期
    private const long MaxBufferedBytes = 1024 * 1024;   // 有界队列上限（约 32 秒 16k/16bit）

    private readonly Action<string> preview;
    private readonly bool polish;
    private readonly bool finalsOnly;   // true：仅确认句定稿合并非空且确有变化才回调 preview（易变草稿绝不回调）
    private readonly string taskId;
    private readonly string keyText;
    private readonly string workspaceText;
    private readonly string endpoint;   // 建连端点：构造期定死（无 workspace 默认，有则工作空间子域端点）

    private readonly object syncRoot = new object();                  // 状态位与句表哨兵
    private readonly object queueLock = new object();                 // audioQueue 哨兵
    private readonly Queue<byte[]> audioQueue = new Queue<byte[]>();  // 有界 PCM 发送队列
    private long bufferedBytes;
    private readonly SortedDictionary<int, string> finals = new SortedDictionary<int, string>();
    private readonly Dictionary<int, string> drafts = new Dictionary<int, string>();
    private readonly ManualResetEvent startedSignal = new ManualResetEvent(false);
    private readonly ManualResetEvent wake = new ManualResetEvent(false);
    private readonly AutoResetEvent workSignal = new AutoResetEvent(false);

    private CancellationTokenSource cts;
    private ClientWebSocket ws;
    private Thread worker;
    private bool started;
    private bool finished;
    private bool failed;
    private bool finishing;    // Finish 已请求：排空队列后发 finish-task
    private bool finishSent;
    private bool disposed;
    private int fallbackId;    // 服务端缺 sentence_id 时的负数替补句号
    private string finalsJoin; // finalsOnly 模式最近一次已回调的定稿合并（仅 syncRoot 内读写）

    /// <summary>
    /// 启动会话（后台建连，立即返回）。key 非法、建连失败、等不到
    /// task-started 均不抛异常，转入失败态（Finish 返回 null、Probe 返回 false）。
    /// </summary>
    /// <param name="key">百炼 API 密钥（Bearer；先 Trim，空视为非法）。</param>
    /// <param name="workspace">百炼工作空间 id；null/空沿用默认端点，非空须为
    /// 单个 DNS 标签（用于拼接官方工作空间端点，不合法即失败态）。</param>
    /// <param name="polish">true 时开启 disfluency_removal_enabled（去口语废话）。</param>
    /// <param name="preview">定稿句合并文本回调（接收线程调用，可为 null）。</param>
    public AliLive(string key, string workspace, bool polish, Action<string> preview)
        : this(key, workspace, polish, preview, false) { }

    /// <summary>
    /// 同上（五参重载）：finalsOnly=true 时 preview 只在确认句（sentence_end
    /// =true）提交进 finals 且定稿合并非空、较上次确有变化时回调
    /// JoinFinalsLocked()；sentence_end=false 的易变草稿绝不回调（听写按住
    /// 期的上屏严格单调追加，InlineDraft 按住 Ctrl 零回删）。false 与四参
    /// 重载行为完全一致（定稿+当前草稿均回调）。
    /// </summary>
    /// <param name="finalsOnly">true：仅确认句定稿合并回调 preview。</param>
    public AliLive(string key, string workspace, bool polish, Action<string> preview, bool finalsOnly)
    {
        this.polish = polish;
        this.preview = preview;
        this.finalsOnly = finalsOnly;
        this.taskId = Guid.NewGuid().ToString("N");
        this.keyText = key == null ? null : key.Trim();
        this.workspaceText = workspace == null ? null : workspace.Trim();
        if (string.IsNullOrEmpty(this.keyText)) { failed = true; return; }
        if (!string.IsNullOrEmpty(this.workspaceText) && !IsDnsLabel(this.workspaceText))
        {
            // workspace 会拼入主机名子域：非单个 DNS 标签即非法配置，
            // 直接失败态、不建连，防止拼出错误/被注入的主机名。
            failed = true;
            return;
        }
        this.endpoint = string.IsNullOrEmpty(this.workspaceText)
            ? DefaultEndpoint
            : "wss://" + this.workspaceText + WorkspaceEndpointSuffix;
        cts = new CancellationTokenSource();
        worker = new Thread(WorkerLoop);
        worker.IsBackground = true;
        worker.Name = "AliLive worker";
        worker.Start();
    }

    /// <summary>建连与 task-started 均成功且未失败/释放（供 Probe 使用）。</summary>
    private bool Ready
    {
        get { lock (syncRoot) { return started && !failed && !disposed; } }
    }

    private bool IsDisposing
    {
        get { lock (syncRoot) { return disposed; } }
    }

    /// <summary>
    /// 连通性/鉴权预检：后台建连并等待 task-started（最长 ProbeTimeoutMs），
    /// 成功返回 true，随后立即释放。任何异常、鉴权失败或超时都返回 false，
    /// 绝不抛出。
    /// </summary>
    public static bool Probe(string key, string workspace, bool polish)
    {
        AliLive live = null;
        try
        {
            live = new AliLive(key, workspace, polish, null);
            lock (live.syncRoot)
            {
                if (live.failed) { return false; }   // key 非法：不空等限期
            }
            if (!live.startedSignal.WaitOne(ProbeTimeoutMs)) { return false; }
            return live.Ready;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            if (live != null) { live.Dispose(); }
        }
    }

    /// <summary>
    /// 流式推入一段 16 kHz / 单声道 / 16-bit PCM。线程安全：入参立即拷贝、
    /// 进有界发送队列（建连完成前先缓冲；超限丢弃最旧分片）。失败/已收尾/
    /// 已释放时静默丢弃。「已收尾」检查与入队同持 syncRoot 原子完成：先于
    /// Finish 开始的末包必先入队，不会被 finish-task 抛在身后而遗弃。
    /// </summary>
    public void Push(byte[] pcm)
    {
        if (pcm == null || pcm.Length == 0) { return; }
        byte[] copy = new byte[pcm.Length];
        Buffer.BlockCopy(pcm, 0, copy, 0, pcm.Length);
        bool overflow = false;
        lock (syncRoot)
        {
            // 检查与入队同持 syncRoot 原子完成：与 Finish 置 finishing、
            // 工作线程「队列空且收尾」判定串行化，末包不会在 finish-task
            // 发出后才入队而被遗弃。
            if (disposed || failed || finished || finishing) { return; }
            lock (queueLock)
            {
                audioQueue.Enqueue(copy);
                bufferedBytes += copy.Length;
                overflow = bufferedBytes > MaxBufferedBytes;   // 保实时性：超限不再静默丢帧
            }
        }
        if (overflow) { MarkFailed(); }   // 队列溢出：整段判败，避免送残缺音频
        workSignal.Set();
    }

    /// <summary>
    /// 结束识别并等待定稿：发送队列排空后发 finish-task，再按 ms 限期等待
    /// task-finished（超时队列）。成功时按 sentence_id 升序拼接全部定稿句返回
    /// （未完草稿已回退，不交付；纯静音可为空串）；失败或超时返回 null，
    /// 且超时即取消会话（中止连接）。task-finished 早于 finish-task 发出
    /// （服务端自行终止）同样回退按失败返回 null。可重复调用（幂等等待）。
    /// </summary>
    public string Finish(int ms)
    {
        lock (syncRoot)
        {
            if (disposed || failed) { return null; }
            if (finished) { return JoinFinalsLocked(); }
            finishing = true;   // 工作线程排空队列后发 finish-task
        }
        workSignal.Set();
        Stopwatch clock = Stopwatch.StartNew();
        while (true)
        {
            lock (syncRoot)
            {
                if (finished || failed || disposed) { break; }
            }
            long remaining = (long)ms - clock.ElapsedMilliseconds;
            if (remaining <= 0) { break; }
            wake.WaitOne((int)Math.Min(remaining, 100L));
        }
        lock (syncRoot)
        {
            if (finished) { return JoinFinalsLocked(); }
        }
        CancelSession();   // 超时/失败：取消会话
        return null;
    }

    /// <summary>释放：取消会话、中止收发、关闭连接。幂等，任意线程可调用。</summary>
    public void Dispose()
    {
        ClientWebSocket socket;
        lock (syncRoot)
        {
            if (disposed) { return; }
            disposed = true;
            socket = ws;
        }
        try { if (cts != null) { cts.Cancel(); } } catch (Exception) { }
        try { if (socket != null) { socket.Abort(); } } catch (Exception) { }
        workSignal.Set();
        wake.Set();
        startedSignal.Set();
        Thread thread = worker;
        if (thread != null)
        {
            try { thread.Join(WorkerJoinMs); } catch (Exception) { }
        }
        try { if (socket != null) { socket.Dispose(); } } catch (Exception) { }
    }

    // ------------------------------------------------------------------
    //  工作线程：后台建连 → run-task → 等 task-started → 发送泵。
    //  全部出站帧在此单线程串行发出（无需发送锁）。
    // ------------------------------------------------------------------
    private void WorkerLoop()
    {
        try
        {
            if (!Connect()) { MarkFailed(); return; }
            Task.Run(new Func<Task>(RecvLoop));
            SendText(BuildRunTask());
            if (!startedSignal.WaitOne(StartTimeoutMs)) { MarkFailed(); return; }
            bool ready;
            lock (syncRoot)
            {
                ready = started && !failed;
                if (!ready) { failed = true; }
            }
            if (!ready) { return; }
            while (true)
            {
                if (IsDisposing) { return; }
                lock (syncRoot)
                {
                    if (finished || failed) { return; }
                }
                byte[] chunk = DequeueChunk();
                if (chunk != null) { SendBinary(chunk); continue; }
                bool sendFinish = false;
                lock (syncRoot)
                {
                    lock (queueLock)
                    {
                        // 「队列空」与 finishing 同持两锁同步判定（Push 的
                        // 检查+入队也同持两锁，方向一致 syncRoot→queueLock）：
                        // finish-task 只在确已排空且不可能再有末包入队时发出。
                        if (audioQueue.Count == 0)
                        {
                            sendFinish = finishing && !finishSent && !failed;
                            if (sendFinish) { finishSent = true; }
                        }
                    }
                }
                if (sendFinish)
                {
                    SendText(BuildFinishTask());   // 队列已排空，收尾帧最后发
                    return;
                }
                workSignal.WaitOne(500);
            }
        }
        catch (Exception)
        {
            MarkFailed();
        }
    }

    private bool Connect()
    {
        try
        {
            ClientWebSocket socket = new ClientWebSocket();
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
            // 建连前应用 NetProxy 当前代理配置：direct 置空 WebProxy（明确
            // 直连）、system 跟随系统、custom 自填地址（wss 经 HTTP(S)
            // CONNECT 隧道承托，地址无效 fail-safe 直连）。每会话按建连
            // 时刻配置取值，设置保存后下一次听写即生效。
            NetProxy.Apply(socket.Options);
            socket.Options.SetRequestHeader("Authorization", "Bearer " + keyText);
            if (!string.IsNullOrEmpty(workspaceText))
            {
                socket.Options.SetRequestHeader("X-DashScope-WorkSpace", workspaceText);
            }
            using (CancellationTokenSource connectBudget =
                CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
            {
                connectBudget.CancelAfter(ConnectTimeoutMs);
                socket.ConnectAsync(new Uri(endpoint), connectBudget.Token).Wait();
            }
            lock (syncRoot)
            {
                if (disposed)   // 建连期间被释放：就地掐掉，不挂到实例上
                {
                    try { socket.Abort(); socket.Dispose(); } catch (Exception) { }
                    return false;
                }
                ws = socket;
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void SendText(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        ws.SendAsync(new ArraySegment<byte>(bytes),
            WebSocketMessageType.Text, true, cts.Token).Wait();
    }

    private void SendBinary(byte[] chunk)
    {
        ws.SendAsync(new ArraySegment<byte>(chunk),
            WebSocketMessageType.Binary, true, cts.Token).Wait();
    }

    private byte[] DequeueChunk()
    {
        lock (queueLock)
        {
            if (audioQueue.Count == 0) { return null; }
            byte[] chunk = audioQueue.Dequeue();
            bufferedBytes -= chunk.Length;
            return chunk;
        }
    }

    // ------------------------------------------------------------------
    //  接收侧：整帧收齐后一次 UTF-8 解码，按 header.event 分派；
    //  按 sentence_id 归并、只交付定稿，草稿收尾时回退。
    // ------------------------------------------------------------------
    private async Task RecvLoop()
    {
        byte[] buffer = new byte[8192];
        MemoryStream frame = new MemoryStream();
        try
        {
            while (!IsDisposing)
            {
                frame.SetLength(0);
                WebSocketReceiveResult result;
                bool closed = false;
                do
                {
                    result = await ws.ReceiveAsync(
                        new ArraySegment<byte>(buffer), CancellationToken.None).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close) { closed = true; break; }
                    frame.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);
                if (closed) { break; }
                if (result.MessageType == WebSocketMessageType.Text && frame.Length > 0)
                {
                    HandleMessage(Encoding.UTF8.GetString(
                        frame.GetBuffer(), 0, (int)frame.Length));
                }
            }
        }
        catch (Exception)
        {
            // 连接中断/被 Abort/被服务端重置：统一按失败唤醒等待方。
        }
        MarkFailed();
    }

    private void HandleMessage(string json)
    {
        Dictionary<string, object> root;
        try
        {
            root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
        }
        catch (Exception)
        {
            return;   // 无法解析的事件不影响会话，等下一条
        }
        if (root == null) { return; }
        Dictionary<string, object> header = AsMap(Get(root, "header"));
        string ev = header == null ? null : AsString(Get(header, "event"));
        if (ev == "heartbeat") { return; }   // 心跳：忽略
        if (header != null && (Get(header, "error_code") != null || ev == "task-failed"))
        {
            MarkFailed();
            return;
        }
        if (ev == "task-started")
        {
            lock (syncRoot) { started = true; }
            startedSignal.Set();
            return;
        }
        if (ev == "task-finished")
        {
            lock (syncRoot)
            {
                if (!failed && !finished)
                {
                    bool openDraft = false;
                    foreach (string draftText in drafts.Values)
                    {
                        if (!string.IsNullOrEmpty(draftText)) { openDraft = true; break; }
                    }
                    // 过早完成回退：finish-task 尚未发出（服务端自行终止）或
                    // 仍有未完非空草稿，一律回退按失败收尾，不交付残缺结果。
                    if (!finishSent || openDraft) { failed = true; }
                    else { finished = true; }
                }
            }
            wake.Set();
            startedSignal.Set();
            return;
        }
        Dictionary<string, object> sentence = FindSentence(root);
        if (sentence == null) { return; }
        if (ev == "sentence.heartbeat") { return; }   // 句级心跳（事件名形态）：忽略，不落草稿
        if (AsBool(Get(sentence, "heartbeat"))) { return; }   // 句级心跳（sentence 字典 heartbeat=true）：忽略，不落草稿
        string text = AsString(Get(sentence, "text"));
        if (text == null) { text = AsString(Get(sentence, "transcript")); }
        if (text == null) { text = string.Empty; }
        int id;
        bool hasId = TryInt(Get(sentence, "sentence_id"), out id);
        bool end = AsBool(Get(sentence, "sentence_end"));
        string snapshot = null;
        lock (syncRoot)
        {
            if (!hasId) { id = -++fallbackId; }   // 缺句号时负数替补，避免撞真实句号
            if (end)
            {
                finals[id] = text;        // 定稿：进交付队列
                drafts.Remove(id);
                string joined = JoinFinalsLocked();
                if (!finalsOnly)
                {
                    snapshot = joined;
                }
                else if (joined.Length != 0 && joined != finalsJoin)
                {
                    // finalsOnly：仅定稿合并非空且较上次确有变化才回调，
                    // 重复定稿（同句重发）不再触发上屏。
                    finalsJoin = joined;
                    snapshot = joined;
                }
            }
            else
            {
                drafts[id] = text;        // 草稿：只记录不交付，收尾未完即回退
                if (!finalsOnly)
                {
                    snapshot = JoinFinalsLocked() + text;   // 预览=定稿+当前草稿；不写 finals，禁覆盖定稿
                }
                // finalsOnly：易变草稿（sentence_end=false，约 200ms 一改
                // 标点/同音字）绝不回调——上屏只走确认句，严格单调追加。
            }
        }
        if (snapshot != null)
        {
            wake.Set();
            if (preview != null)
            {
                try { preview(snapshot); } catch (Exception) { /* 回调异常不影响会话 */ }
            }
        }
    }

    // 递归查找携带 sentence_end 的句节点（容忍 payload.output 等外层包裹差异）。
    private static Dictionary<string, object> FindSentence(object node)
    {
        if (node is string) { return null; }
        Dictionary<string, object> map = node as Dictionary<string, object>;
        if (map != null)
        {
            if (map.ContainsKey("sentence_end")) { return map; }
            foreach (KeyValuePair<string, object> pair in map)
            {
                Dictionary<string, object> hit = FindSentence(pair.Value);
                if (hit != null) { return hit; }
            }
            return null;
        }
        System.Collections.IEnumerable list = node as System.Collections.IEnumerable;
        if (list != null)
        {
            foreach (object item in list)
            {
                Dictionary<string, object> hit = FindSentence(item);
                if (hit != null) { return hit; }
            }
        }
        return null;
    }

    // 只拼定稿句：按 sentence_id 升序（草稿从不进入此处）。
    private string JoinFinalsLocked()
    {
        StringBuilder builder = new StringBuilder();
        foreach (KeyValuePair<int, string> pair in finals) { builder.Append(pair.Value); }
        return builder.ToString();
    }

    // 超时/失败收尾：取消会话（中止连接、唤醒全部等待方）。
    private void CancelSession()
    {
        try { if (cts != null) { cts.Cancel(); } } catch (Exception) { }
        ClientWebSocket socket;
        lock (syncRoot) { socket = ws; }
        try { if (socket != null) { socket.Abort(); } } catch (Exception) { }
        wake.Set();
        startedSignal.Set();
        workSignal.Set();
    }

    private void MarkFailed()
    {
        lock (syncRoot)
        {
            if (finished || disposed) { return; }   // 定局/释放后的收尾不改结果
            failed = true;
        }
        wake.Set();
        startedSignal.Set();
        workSignal.Set();
    }

    // ------------------------------------------------------------------
    //  workspace 严格校验：单个 DNS 标签（1-63 位 ASCII 字母/数字/连字符，
    //  不以连字符开头或结尾）。workspace 会拼入主机名子域，非标签即拒绝。
    // ------------------------------------------------------------------
    private static bool IsDnsLabel(string value)
    {
        if (value == null || value.Length == 0 || value.Length > 63) { return false; }
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '-')
            {
                if (i == 0 || i == value.Length - 1) { return false; }
            }
            else if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')))
            {
                return false;
            }
        }
        return true;
    }

    // ------------------------------------------------------------------
    //  run-task / finish-task 报文（task_id 为 32 位十六进制，无需转义）。
    // ------------------------------------------------------------------
    private string BuildRunTask()
    {
        return "{\"header\":{\"action\":\"run-task\",\"task_id\":\"" + taskId
            + "\",\"streaming\":\"duplex\"},\"payload\":{\"task_group\":\"audio\","
            + "\"task\":\"asr\",\"function\":\"recognition\",\"model\":\"" + Model
            + "\",\"parameters\":{\"format\":\"pcm\",\"sample_rate\":16000,"
            + "\"intermediate_result_enabled\":true,\"disfluency_removal_enabled\":"
            + (polish ? "true" : "false") + "},\"input\":{}}}";
    }

    private string BuildFinishTask()
    {
        return "{\"header\":{\"action\":\"finish-task\",\"task_id\":\"" + taskId
            + "\",\"streaming\":\"duplex\"},\"payload\":{\"input\":{}}}";
    }

    // ------------------------------------------------------------------
    //  JSON 读取小工具（JavaScriptSerializer 反序列化为通用对象树）。
    // ------------------------------------------------------------------
    private static object Get(Dictionary<string, object> map, string key)
    {
        if (map == null) { return null; }
        object value;
        return map.TryGetValue(key, out value) ? value : null;
    }

    private static Dictionary<string, object> AsMap(object value)
    {
        return value as Dictionary<string, object>;
    }

    private static string AsString(object value)
    {
        return value as string;
    }

    private static bool AsBool(object value)
    {
        if (value is bool) { return (bool)value; }
        string s = value as string;
        return s != null && (s == "true" || s == "True");
    }

    private static bool TryInt(object value, out int result)
    {
        result = 0;
        if (value == null) { return false; }
        if (value is int) { result = (int)value; return true; }
        if (value is long) { result = (int)(long)value; return true; }
        if (value is double) { result = (int)(double)value; return true; }
        string s = value as string;
        if (s != null) { return int.TryParse(s, out result); }
        return false;
    }
}
