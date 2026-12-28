// ============================================================================
//  Recognition.cs —— 语音识别客户端（Channel 统一描述符 + 双路竞速）
//
//  目标环境：C# 5 / .NET Framework 4.8 / Windows，x64。
//  类型为全局类型（无命名空间）：public static class Recognition。
//  与本目录 build.cmd 一同编译（引用 System.Net.Http.dll、
//  System.Web.Extensions.dll 等，见 build.cmd）。
//
//  平台注册表（Recognition.Providers，顺序即默认优先序）：
//    * siliconflow —— 硅基流动 FunAudioLLM/SenseVoiceSmall
//      （https://api.siliconflow.cn/v1/audio/transcriptions，
//      multipart 含 model 与 file 字段）；
//    * bailian —— 阿里云百炼 qwen3-asr-flash（OpenAI 兼容模式，
//      https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions，
//      input_audio 内嵌 WAV）；
//    * deepseek —— DeepSeek /v1/tools/asr（multipart 仅含 file 字段）。
//    * openai/groq/custom —— 兼容转写（见 Channels.cs）。
//
//  用法（新接口）：
//      string text = await Recognition.Run(wav, sf, ds, bl, order, ct);
//      // wav：完整 WAV 文件字节（16kHz/单声道/16-bit，如 Microphone.Stop() 的返回值）
//      // sf/ds/bl：三家 API 密钥，未配置传 null（新接口先 Trim，空串视为未配置）
//      // order：主备顺序，元素取 "siliconflow"/"bailian"/"deepseek"（兼容
//      //        短码 "sf"/"bl"/"ds"，首尾空白容忍）；order[0]=主路；长度 1
//      //        （无第二项）= 备用禁用；第三项为第二备用；null/
//      //        空/非法时按默认优先序（siliconflow > bailian > deepseek）就
//      //        可用密钥自动解析。
//      // ct  ：取消令牌：取消时中止在途请求并抛 OperationCanceledException。
//      // 返回识别文本（纯静音可能是空串）；是否 Trim 由调用方决定。
//
//  兼容旧接口：Run(wav, sf, ds, ct) —— 主路固定硅基流动，ds 非空时备用
//  DeepSeek；保留旧版的平台选择和密钥规则（密钥不 Trim）。
//
//  新增 Channel 接口（RunPair）：
//      string text = await Recognition.RunPair(wav, mainChannel, backupChannel, ct);
//      // 主备均为 Channel 对象，支持原三家 + openai/groq/custom 兼容转写。
//
//  行为（最多三路竞速，每路 Hedge 窗口 2 秒）：
//    * 备用禁用（order 仅主路，或备用平台无密钥）：仅上传主路；
//      HTTP 429 以 AsrApiException(Status=429) 原样抛出，绝不转投
//      （与 routing.transcribe「备用为空时绝不转投」一致）。
//    * 配置备用后为「双路竞速」：
//        - 每一级先行 2 秒，未决时启动下一级。429、5xx、非超时连接失败
//          或空白文本可立即推进到下一级。
//        - 首个非空结果立即返回，并取消在途请求。各路均无非空结果时，
//          有成功的空白响应则返回空串，否则抛出路由错误。
//        - 硅基流动的非超时连接失败可重试一次；各次派发共用 22 秒总预算。
//    * HTTP 层为进程内共享 HttpClient（经 NetProxy.Acquire 按配置纪元
//      惰性缓存）：连接池安全复用、可并发调用；代理统一经 NetProxy 接管
//      （direct 关代理，与旧版「始终直连」一致 / system 跟随系统 /
//      custom 自填地址，见 NetProxy.cs），不跟随重定向、不携带 Cookie；
//      认证一律逐请求经请求头携带，绝不写入客户端默认请求头，避免主/
//      备不同密钥的请求互相串号。
//    * 用量入账（Usage.cs）：每次请求在实际派发前一刻记入 Usage ——
//      按平台（siliconflow / bailian / deepseek / openai / groq / custom）
//      与密钥的不可逆 SHA-256 标识分开统计今日实际发送请求数与音频秒数；
//      双路竞速两条腿各自入账，双发都算；本地仅存不可逆标识与计数，不含密钥明文。
//    * 请求耗时日志：每次实际派发的请求（含竞速两腿）向
//      %LOCALAPPDATA%\inkvoice\asr-timing.log 追加一行
//      "UTC时间;平台;音频秒数;耗时毫秒;状态码"（未收到响应记状态 0；
//      平台列取 siliconflow/bailian/deepseek/openai/groq/custom，不含 URL、密钥与请求/
//      响应内容）。锁内串行写入，超 256 KiB 整文件重置；日志异常全部吞掉。
//    * 异常一律带 Status（HTTP 阶段的状态码）或 null（连接/超时/本地
//      校验），消息脱敏不含 API 密钥（密钥替换为 ***，截断 200 字符）。
//
//  静音检测由上层会话在上传前执行。请求超时为每路 20 秒，整次识别
//  另受 22 秒总预算约束；调用方取消与识别超时分别上报。
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

/// <summary>
/// 语音识别入口：Run(wav, sf, ds, bl, order, ct) 按主备顺序上传整段 WAV 并
/// 返回识别文本（三平台任意主备，备用可禁用）；旧签名 Run(wav, sf, ds, ct)
/// 保持兼容（硅基流动主路 + DeepSeek 备用）。失败以 AsrException 家族抛出，
/// HTTP 状态码记录在 Status 属性（未到达 HTTP 阶段为 null）。
/// </summary>
public static class Recognition
{
    // ---------- 参数（与 asr.py / routing.py 对齐；Hedge 按新约定 2 秒） ----------
    private const int RequestTimeoutMs = 20000;   // routing.DEFAULT_TIMEOUT = 20.0 s
    private const int TotalTimeoutMs = 22000;
    private const int HedgeDelayMs = 2000;        // 「2 秒备用」：主路先行窗口
    private const int SnippetMax = 200;           // 错误消息片段截断长度
    private const string BoundaryPrefix = "----asr-";

    // ---------- 平台注册表 ----------
    /// <summary>
    /// 平台描述符（不可变）。Id 用于日志/用量/异常消息；Short 为设置与
    /// 路由短码；Label 为中文显示名；Model 为 multipart 的 model 字段，
    /// null 表示仅含 file 字段（DeepSeek 转投要求）。
    /// </summary>
    public sealed class Provider
    {
        public readonly string Id;
        public readonly string Short;
        public readonly string Label;
        public readonly string Url;
        public readonly string Model;

        public Provider(string id, string shortCode, string label, string url, string model)
        {
            Id = id;
            Short = shortCode;
            Label = label;
            Url = url;
            Model = model;
        }
    }

    /// <summary>硅基流动：FunAudioLLM/SenseVoiceSmall（multipart 含 model 与 file）。</summary>
    public static readonly Provider SiliconFlow = new Provider(
        "siliconflow", "sf", "硅基流动",
        "https://api.siliconflow.cn/v1/audio/transcriptions",
        "FunAudioLLM/SenseVoiceSmall");

    /// <summary>阿里云百炼：qwen3-asr-flash（OpenAI 兼容音频消息）。</summary>
    public static readonly Provider Bailian = new Provider(
        "bailian", "bl", "阿里云百炼",
        "https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions",
        "qwen3-asr-flash");

    /// <summary>DeepSeek：/v1/tools/asr（multipart 仅含 file 字段）。</summary>
    public static readonly Provider DeepSeek = new Provider(
        "deepseek", "ds", "DeepSeek",
        "https://api.deepseek.com/v1/tools/asr",
        null);

    /// <summary>
    /// 注册表（顺序即无显式配置时的默认优先序：硅基流动 → 百炼 → DeepSeek）。
    /// 元素为不可变描述符；数组本身请勿改写。
    /// </summary>
    public static readonly Provider[] Providers = new Provider[]
        { SiliconFlow, Bailian, DeepSeek };

    /// <summary>
    /// 按平台 id（"siliconflow"/"bailian"/"deepseek"）或短码（"sf"/"bl"/"ds"）
    /// 查注册表（首尾空白容忍）；空或未知返回 null。
    /// </summary>
    public static Provider Find(string idOrShort)
    {
        if (string.IsNullOrEmpty(idOrShort)) { return null; }
        string token = idOrShort.Trim();
        if (token.Length == 0) { return null; }
        for (int i = 0; i < Providers.Length; i++)
        {
            if (Providers[i].Id == token || Providers[i].Short == token)
            {
                return Providers[i];
            }
        }
        return null;
    }

    // ---------- 异常家族（对应 asr.py 的 ASRError 家族） ----------

    /// <summary>
    /// ASR 异常基类。消息已脱敏，不含 API 密钥。Status 为服务端已返回
    /// HTTP 响应时的状态码；其余失败（连接/超时/本地参数校验）为 null。
    /// </summary>
    public class AsrException : Exception
    {
        public int? Status { get; private set; }

        public AsrException() { }
        public AsrException(string message) : base(message) { }
        public AsrException(string message, int status) : base(message) { Status = status; }
    }

    /// <summary>连接/发送/读取失败（排除重复计费风险后仍未成功）。</summary>
    public class AsrConnectionException : AsrException
    {
        public AsrConnectionException() { }
        public AsrConnectionException(string message) : base(message) { }
    }

    /// <summary>超时。请求可能已被服务端处理，本模块不自动重试。</summary>
    public class AsrTimeoutException : AsrConnectionException
    {
        public AsrTimeoutException() { }
        public AsrTimeoutException(string message) : base(message) { }
    }

    /// <summary>服务端返回非 2xx，或 2xx 响应不是含 text 字段的 JSON。</summary>
    public class AsrApiException : AsrException
    {
        public AsrApiException() { }
        public AsrApiException(string message) : base(message) { }
        public AsrApiException(string message, int status) : base(message, status) { }
    }

    // http.client 从不发送「Expect: 100-continue」；.NET HttpWebRequest 默认
    // 开启，上传音频前会先等服务器应答，徒增一次往返。首次使用前全局关闭。
    // 优先启用 TLS 1.2/1.3，旧运行时仅启用 TLS 1.2。
    static Recognition()
    {
        ServicePointManager.Expect100Continue = false;
        ServicePointManager.DefaultConnectionLimit = 16;
        ServicePointManager.MaxServicePointIdleTime = 30000;
        try
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288;
        }
        catch (NotSupportedException)
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        }

        foreach (Provider provider in Providers)
        {
            ServicePointManager.FindServicePoint(new Uri(provider.Url), null).ConnectionLeaseTimeout = 60000;
        }
    }

    // ---------- 共享 HttpClient（安全复用 + NetProxy 统一代理） ----------
    // 底层连接池复用、SendAsync 并发安全；不随请求 Dispose。认证绝不写入
    // DefaultRequestHeaders（主/备两个 Key 并存会互相串号），一律逐请求经
    // HttpRequestMessage.Headers 携带。不重定向、无 Cookie 的行为在创建时
    // 一次固定；20 秒为客户端级整请求超时（各路一致）。
    // 代理统一经 NetProxy 接管：客户端经 NetProxy.Acquire 按配置纪元号
    // 惰性缓存——设置保存后（NetProxy.ConfigureFrom）纪元号推进，下一次
    // 请求即按新配置重建；旧实例不 Dispose，在途请求持引用继续完成，
    // 空闲连接由 ServicePointManager 空闲超时回收；配置未变时同一实例
    // 复用、连接池照常共享。ServicePointManager 的配置在建链时才被读取，
    // 复用不改变 TLS 语义。
    private static HttpClient sharedClient;
    private static int sharedClientStamp;

    private static HttpClient SharedClient
    {
        get { return NetProxy.Acquire(ref sharedClient, ref sharedClientStamp, CreateSharedClient); }
    }

    private static HttpClient CreateSharedClient()
    {
        HttpClientHandler handler = new HttpClientHandler();
        NetProxy.Apply(handler);             // 代理按 NetProxy 当前配置（direct=明确直连）
        handler.AllowAutoRedirect = false;  // http.client 不跟随重定向；非 2xx 一律按状态码报错
        handler.UseCookies = false;         // 无跨请求共享状态
        HttpClient client = new HttpClient(handler, true);
        client.Timeout = TimeSpan.FromMilliseconds(RequestTimeoutMs);   // routing.DEFAULT_TIMEOUT
        return client;
    }

    private static readonly RNGCryptoServiceProvider RandomSource = new RNGCryptoServiceProvider();

    /// <summary>
    /// 上传整段 WAV 并返回识别文本（三平台任意主备，逐级竞速）。
    /// </summary>
    /// <param name="wav">
    /// 完整 WAV 文件字节（16 kHz / 单声道 / 16-bit PCM，如 Microphone.Stop() 的返回值）。
    /// </param>
    /// <param name="sf">SiliconFlow API 密钥；null/空表示未配置（先 Trim）。</param>
    /// <param name="ds">DeepSeek API 密钥；null/空表示未配置（先 Trim）。</param>
    /// <param name="bl">阿里云百炼 API 密钥；null/空表示未配置（先 Trim）。</param>
    /// <param name="order">
    /// 主备顺序：order[0]=主路；order[1]、order[2] 为可选备用；
    /// 元素取平台 id（兼容短码）。null/空/非法时按默认优先序
    /// siliconflow &gt; bailian &gt; deepseek 就可用密钥自动解析；主路所选
    /// 平台无密钥时整体退回默认解析；备用所选平台无密钥时仅禁用备用
    /// （绝不悄悄换成第三家）。
    /// </param>
    /// <param name="ct">取消令牌：取消时中止在途请求并抛 OperationCanceledException。</param>
    /// <returns>识别文本（纯静音可能是空串；调用方按需 Trim）。</returns>
    /// <exception cref="ArgumentException">wav 为空，或解析出的主路密钥非法/缺失。</exception>
    /// <exception cref="Recognition.AsrException">
    /// 网络/HTTP/JSON 层失败；HTTP 429 时为 AsrApiException 且 Status=429
    /// （备用禁用时原样抛出，配置备用时整条转投）。
    /// </exception>
    public static Task<string> Run(byte[] wav, string sf, string ds, string bl,
        string[] order, CancellationToken ct)
    {
        if (wav == null) { throw new ArgumentNullException("wav"); }
        if (wav.Length == 0) { throw new ArgumentException("wav is empty", "wav"); }
        Provider primary;
        string primaryKey;
        Provider backup;
        string backupKey;
        Resolve(order, sf, ds, bl, out primary, out primaryKey, out backup, out backupKey);
        ValidateKey(primaryKey, primary.Short);      // 与 asr.Client 构造期预检一致
        ct.ThrowIfCancellationRequested();          // 与 Interaction.transcribe 的 cancelled 预检对齐
        Provider third = order != null && order.Length == 3 && backup != null ? Find(order[2]) : null;
        if (third == primary || third == backup || KeyOf(third, sf, ds, bl) == null) third = null;
        return RunAsync(wav, primary, primaryKey, backup, backupKey, ct, third, KeyOf(third, sf, ds, bl));
    }

    /// <summary>
    /// 旧接口（兼容）：主路固定硅基流动；ds 为 null/空串时备用禁用、绝不
    /// 转投，否则备用 DeepSeek。密钥不 Trim。
    /// </summary>
    /// <param name="sf">SiliconFlow API 密钥（非空、可打印 ASCII）。</param>
    /// <param name="ds">DeepSeek 备用密钥；null 或空串表示未配置备用。</param>
    /// <exception cref="ArgumentException">wav 为空，或 sf 密钥非法。</exception>
    /// <exception cref="Recognition.AsrException">
    /// 网络/HTTP/JSON 层失败；HTTP 429 时为 AsrApiException 且 Status=429。
    /// </exception>
    public static Task<string> Run(byte[] wav, string sf, string ds, CancellationToken ct)
    {
        if (wav == null) { throw new ArgumentNullException("wav"); }
        if (wav.Length == 0) { throw new ArgumentException("wav is empty", "wav"); }
        ValidateKey(sf, "sf");                    // 与 asr.Client 构造期预检一致
        ct.ThrowIfCancellationRequested();        // 与 Interaction.transcribe 的 cancelled 预检对齐
        if (ds == null) { ds = ""; }
        Provider backup = ds.Length == 0 ? null : DeepSeek;
        return RunAsync(wav, SiliconFlow, sf, backup, ds, ct);
    }

    // ------------------------------------------------------------------
    //  新增：Channel 接口（RunPair）- 支持原三家 + openai/groq/custom 兼容转写。
    // ------------------------------------------------------------------

    /// <summary>
    /// 使用 Channel 对象进行主备转写（兼容原三家 + openai/groq/custom）。
    /// 渠道模型空白：预置平台回退转写默认模型，custom 省略 model 字段。
    /// </summary>
    /// <param name="wav">完整 WAV 文件字节（16 kHz / 单声道 / 16-bit PCM）。</param>
    /// <param name="main">主路 Channel（含 Id/BaseUrl/Key/Model）。</param>
    /// <param name="backup">备用 Channel；null 表示备用禁用。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>识别文本（纯静音可能是空串）。</returns>
    /// <exception cref="ArgumentNullException">wav 或 main 为 null。</exception>
    /// <exception cref="ArgumentException">main.BaseUrl 非法（非 HTTPS 且非回环），或 main.Key 非法。</exception>
    /// <exception cref="Recognition.AsrException">
    /// 网络/HTTP/JSON 层失败；HTTP 429 时为 AsrApiException 且 Status=429。
    /// </exception>
    public static Task<string> RunPair(byte[] wav, Channel main, Channel backup, CancellationToken ct)
    {
        return RunChain(wav, main, backup, null, ct);
    }

    // 空槽不占用等待窗口；发出第一份录音前先验证整条链。
    public static Task<string> RunChain(byte[] wav, Channel main, Channel backup,
        Channel backup2, CancellationToken ct)
    {
        if (wav == null) { throw new ArgumentNullException("wav"); }
        if (wav.Length == 0) { throw new ArgumentException("wav is empty", "wav"); }
        if (main == null) { throw new ArgumentNullException("main"); }
        var route = new List<Channel>(3);
        foreach (Channel channel in new[] { main, backup, backup2 })
        {
            if (channel == null) continue;
            Channel snapshot = channel.Clone();
            snapshot.ValidateBaseUrl();
            snapshot.ValidateKey();
            route.Add(snapshot);
        }
        ct.ThrowIfCancellationRequested();
        return RunAsyncChannel(wav, route, ct);
    }

    // Channel 版本内部调度（复用已有竞速逻辑）。
    private static async Task<string> RunAsyncChannel(byte[] wav,
        List<Channel> route, CancellationToken ct)
    {
        using (CancellationTokenSource budget = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            budget.CancelAfter(TotalTimeoutMs);
            CancellationToken token = budget.Token;
            Task<string> run = Task.Run(() => DispatchAsync(route.Count,
                i => TranscribeChannelAsync(route[i], route[i].Key, wav, token), HedgeDelayMs, token), token);
            Task deadline = Task.Delay(Timeout.Infinite, token);
            try
            {
                await Task.WhenAny(run, deadline).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (token.IsCancellationRequested)
                {
                    throw new AsrTimeoutException("识别总耗时超过 22 秒。");
                }
                return await run.ConfigureAwait(false);
            }
            finally
            {
                ObserveFailure(run);
                budget.Cancel();
            }
        }
    }

    // Channel 版本的单路转写（兼容所有支持的渠道）。
    private static async Task<string> TranscribeChannelAsync(Channel channel, string key,
        byte[] wav, CancellationToken ct)
    {
        // 模型空白按用途回退（旧请求兜底，仅动模型；地址/密钥一律原样）：
        //   预置渠道 → Prefs.DefaultModel（转写用途）；
        //   custom/未知 → 省略 model 字段（旧听写省略）；
        //   deepseek 的 /tools/asr 不接受 model 字段：恒传 null（原行为）。
        string model = channel.Model;
        if (string.IsNullOrWhiteSpace(model) && channel.Id != "custom")
        {
            model = Prefs.DefaultModel(channel.Id);
        }
        if (string.IsNullOrWhiteSpace(model)) { model = null; }
        if (channel.Id == "deepseek") { model = null; }
        byte[] body;
        string contentType;
        // 阿里云百炼使用 JSON + input_audio；模型取解析后的 model（渠道
        // 隔离），未配置时由重载回退注册表默认。
        if (channel.Id == "bailian")
        {
            // Live WebSocket 专用模型（qwen-audio-3.1-asr-flash-message / realtime）
            // 不可直接上送 REST /chat/completions（备用听写、能力检测或 live_fallback）：
            // 自动兜底映射为百炼标准听写模型，防止 HTTP 400。
            if (!string.IsNullOrEmpty(model)
                && (string.Equals(model, "qwen-audio-3.1-asr-flash-message", StringComparison.OrdinalIgnoreCase)
                    || model.IndexOf("realtime", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                model = Prefs.DefaultModel("bailian");
            }
            body = BailianBody(wav, model);
            contentType = "application/json";
        }
        else
        {
            // 其余渠道使用 multipart（含或不含 model 字段）。
            BuildMultipart(wav, model, out body, out contentType);
        }
        long seconds = WavSeconds(wav);
        // C#5 禁止在 catch 内 await（CS1985）：用标志位把重试 await 移出
        // catch；取消检查仍在重试前、仍只重试一次，语义与原来一致。
        Tuple<int, byte[]> exchange = null;
        bool retryOnce = false;
        try
        {
            exchange = await PostChannelAsync(channel, key, body, contentType, seconds, ct).ConfigureAwait(false);
        }
        catch (AsrConnectionException ex)
        {
            // 仅 siliconflow 允许对非超时连接失败重试一次。
            if (channel.Id != "siliconflow" || ex is AsrTimeoutException) { throw; }
            ct.ThrowIfCancellationRequested();
            retryOnce = true;
        }
        if (retryOnce)
        {
            exchange = await PostChannelAsync(channel, key, body, contentType, seconds, ct).ConfigureAwait(false);
        }
        int status = exchange.Item1;
        byte[] raw = exchange.Item2;
        // RunPair 约定：异常消息不带服务端响应原文，仅报渠道与状态码。
        if (status < 200 || status > 299)
        {
            throw new AsrApiException(channel.Id + " HTTP " + status, status);
        }
        if (channel.Id == "bailian") return BailianText(raw, status);
        return ParseText(raw, status,
            channel.Id + " invalid JSON response",
            channel.Id + " response missing 'text'", key, false);
    }

    // RunPair 地址兼容：BaseUrl 可为完整端点（.../audio/transcriptions）、
    // /v1 根（https://host/v1）或 API 根（https://host）；后两者自动补齐
    // （bailian 渠道补 /chat/completions，与其 OpenAI 兼容模式一致）。
    private static string ChannelEndpoint(Channel channel)
    {
        string root = channel.BaseUrl.TrimEnd('/');
        string path = new Uri(channel.BaseUrl).AbsolutePath.TrimEnd('/');
        string suffix;
        if (channel.Id == "bailian") { suffix = "/chat/completions"; }
        else if (channel.Id == "deepseek") { suffix = "/tools/asr"; }
        else { suffix = "/audio/transcriptions"; }
        if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) { return channel.BaseUrl; }
        if (root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) { return root + suffix; }
        return root + "/v1" + suffix;
    }

    // Channel 版本的 HTTP 请求。
    private static async Task<Tuple<int, byte[]>> PostChannelAsync(
        Channel channel, string key, byte[] body, string contentType,
        long audioSeconds, CancellationToken ct)
    {
        string platform = channel.Id;
        Stopwatch clock = new Stopwatch();
        int status = 0;
        using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, ChannelEndpoint(channel)))
        using (ByteArrayContent content = new ByteArrayContent(body))
        {
            content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Content = content;

            ct.ThrowIfCancellationRequested();
            Usage.Record(key, platform, audioSeconds);
            ct.ThrowIfCancellationRequested();
            clock.Start();

            try
            {
                using (HttpResponseMessage response = await SharedClient
                    .SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                    .ConfigureAwait(false))
                {
                    status = (int)response.StatusCode;
                    byte[] raw = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    return Tuple.Create(status, raw);
                }
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested) { throw; }
                throw new AsrTimeoutException(platform + " response timeout");
            }
            catch (Exception ex)
            {
                throw new AsrConnectionException(platform + " request failed: " + Safe(ex, key));
            }
            finally
            {
                if (clock.IsRunning) { LogTiming(platform, audioSeconds, clock.ElapsedMilliseconds, status); }
            }
        }
    }

    // ------------------------------------------------------------------
    //  主备解析：显式 order 优先（order[0]=主路，order[1]=备用，长度 1=
    //  备用禁用；非法/缺密钥降级），否则按默认优先序取可用密钥解析。
    //  永不返回 null 主路：无任何密钥时主路=硅基流动占位（密钥 null，由
    //  调用方的 ValidateKey 统一报错），与旧版「sf 必填」的报错口径一致。
    // ------------------------------------------------------------------
    private static void Resolve(string[] order, string sf, string ds, string bl,
        out Provider primary, out string primaryKey,
        out Provider backup, out string backupKey)
    {
        primary = null;
        primaryKey = null;
        backup = null;
        backupKey = null;

        if (order != null && order.Length > 0)
        {
            Provider first = Find(order[0]);
            if (first != null && KeyOf(first, sf, ds, bl) != null)
            {
                primary = first;
                if (order.Length > 1)
                {
                    Provider second = Find(order[1]);
                    if (second != null && second != first && KeyOf(second, sf, ds, bl) != null)
                    {
                        backup = second;   // 备用平台无密钥：仅禁用，不换第三家
                    }
                }
            }
        }

        if (primary == null)
        {
            // 无显式顺序 / 顺序非法 / 主路无密钥：默认优先序过滤可用密钥。
            for (int i = 0; i < Providers.Length; i++)
            {
                Provider candidate = Providers[i];
                if (KeyOf(candidate, sf, ds, bl) == null) { continue; }
                if (primary == null) { primary = candidate; continue; }
                if (backup == null) { backup = candidate; break; }
            }
        }

        if (primary == null) { primary = SiliconFlow; }   // 无任何密钥：占位主路
        primaryKey = KeyOf(primary, sf, ds, bl);
        if (backup != null) { backupKey = KeyOf(backup, sf, ds, bl); }
    }

    private static string KeyOf(Provider provider, string sf, string ds, string bl)
    {
        if (provider == null) { return null; }
        if (provider.Id == SiliconFlow.Id) { return NormalizeKey(sf); }
        if (provider.Id == Bailian.Id) { return NormalizeKey(bl); }
        if (provider.Id == DeepSeek.Id) { return NormalizeKey(ds); }
        return null;
    }

    private static string NormalizeKey(string key)
    {
        if (key == null) { return null; }
        string trimmed = key.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    // ------------------------------------------------------------------
    // 调度与各路请求共用总预算，覆盖请求体构造及转投等待。
    private static async Task<string> RunAsync(byte[] wav,
        Provider primary, string primaryKey, Provider backup, string backupKey,
        CancellationToken ct, Provider third = null, string thirdKey = null)
    {
        Provider[] route = { primary, backup, third };
        string[] keys = { primaryKey, backupKey, thirdKey };
        int count = third != null ? 3 : backup != null ? 2 : 1;
        using (CancellationTokenSource budget = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            budget.CancelAfter(TotalTimeoutMs);
            CancellationToken token = budget.Token;
            Task<string> run = Task.Run(() => DispatchAsync(count,
                i => TranscribeAsync(route[i], keys[i], wav, token), HedgeDelayMs, token), token);
            Task deadline = Task.Delay(Timeout.Infinite, token);
            try
            {
                await Task.WhenAny(run, deadline).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (token.IsCancellationRequested)
                {
                    throw new AsrTimeoutException("识别总耗时超过 22 秒。");
                }
                return await run.ConfigureAwait(false);
            }
            finally
            {
                ObserveFailure(run);
                budget.Cancel();   // 胜出后同时取消落后请求与 Hedge 计时
            }
        }
    }

    internal static async Task<string> DispatchAsync(int count, Func<int, Task<string>> send,
        int delayMs, CancellationToken ct)
    {
        var pending = new List<Task>();
        Task<string> latest = null;
        Task timer = null;
        int next = 0;
        Exception failure = null;
        bool empty = false;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (timer == null && next < count)
                {
                    latest = send(next++);
                    pending.Add(latest);
                    if (next < count) timer = Task.Delay(delayMs, ct);
                }
                var waits = new List<Task>(pending);
                if (timer != null) waits.Add(timer);
                await Task.WhenAny(waits).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                // Drain completed requests before dispatching another billable leg.
                for (int i = pending.Count - 1; i >= 0; --i)
                {
                    var leg = (Task<string>)pending[i];
                    if (!leg.IsCompleted) continue;
                    pending.RemoveAt(i);
                    Exception error = LegError(leg, ct);
                    if (error == null)
                    {
                        if (!string.IsNullOrWhiteSpace(leg.Result)) return leg.Result;
                        empty = true;
                        if (leg == latest) timer = null;
                    }
                    else
                    {
                        if (error is OperationCanceledException) throw error;
                        if (leg == latest || failure == null) failure = error;
                        if (leg == latest && CanAdvance(error)) timer = null;
                    }
                }
                // 收束仅限「全部派发完毕」：最新一路不可推进的失败（401/
                // 403/超时等）不提前终止 —— 等 hedge 窗口到点再派下一级
                // （对齐 routing._run：active==0 且 rest 为空才允许收束）。
                if (pending.Count == 0 && next == count)
                {
                    if (empty) return "";
                    throw failure;
                }
                if (timer != null && timer.IsCompleted) timer = null;
            }
        }
        finally
        {
            foreach (Task task in pending) ObserveFailure(task);
        }
    }

    private static bool CanAdvance(Exception error)
    {
        if (error is AsrConnectionException) { return !(error is AsrTimeoutException); }
        AsrApiException api = error as AsrApiException;
        return api != null && (api.Status == 429 || (api.Status >= 500 && api.Status <= 599));
    }

    private static void ObserveFailure(Task task)
    {
        task.ContinueWith(t => { t.Exception.Handle(e => true); }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    // ------------------------------------------------------------------
    //  单路转写（对应 routing.transcribe 的各平台分支）。
    // ------------------------------------------------------------------
    private static async Task<string> TranscribeAsync(Provider provider, string key,
        byte[] wav, CancellationToken ct)
    {
        // Key 预检：备用密钥仅在真正转投时校验（主路先行成功时备用密钥
        // 从未被触碰）；主路密钥已在 Run 入口预检，重复校验幂等无害。
        ValidateKey(key, provider.Short);
        byte[] body;
        string contentType;
        if (provider == Bailian)
        {
            body = BailianBody(wav);
            contentType = "application/json";
        }
        else BuildMultipart(wav, provider.Model, out body, out contentType);
        long seconds = WavSeconds(wav);
        // C#5 禁止在 catch 内 await（CS1985）：用标志位把重试 await 移出
        // catch；取消检查仍在重试前、仍只重试一次，语义与原来一致。
        Tuple<int, byte[]> exchange = null;
        bool retryOnce = false;
        try
        {
            exchange = await PostAsync(provider, key, body, contentType, seconds, ct).ConfigureAwait(false);
        }
        catch (AsrConnectionException ex)
        {
            // 仅硅基流动允许对连接瞬断重试一次，超时转交调度器处理。
            if (provider != SiliconFlow || ex is AsrTimeoutException) { throw; }
            ct.ThrowIfCancellationRequested();
            retryOnce = true;
        }
        if (retryOnce)
        {
            exchange = await PostAsync(provider, key, body, contentType, seconds, ct).ConfigureAwait(false);
        }
        int status = exchange.Item1;
        byte[] raw = exchange.Item2;
        if (status < 200 || status > 299)
        {
            throw new AsrApiException(provider.Id + " HTTP " + status +
                (provider == Bailian ? "" : Detail(raw, key)), status);
        }
        if (provider == Bailian) return BailianText(raw, status);
        return ParseText(raw, status,
            provider.Id + " invalid JSON response",
            provider.Id + " response missing 'text'", key);
    }

    // ------------------------------------------------------------------
    //  HTTP：共享 HttpClient 安全复用（NetProxy.Acquire 按纪元惰性缓存，
    //  连接池复用、可并发）；代理统一经 NetProxy（direct 明确直连，不读
    //  系统代理）、不跟随重定向、无 Cookie；认证逐请求经请求头携带
    //  （绝不写入客户端默认头，避免不同 Key 串号）；20 秒整请求超时；
    //  在实际派发前一刻把本次请求按平台计入 Usage（双路竞速两腿各自
    //  入账，双发都算）；失败转为脱敏的 AsrException 家族；每次实际派发
    //  另在 finally 记一行耗时日志（日志自身吞掉全部异常，不改路由）。
    // ------------------------------------------------------------------
    internal static byte[] BailianBody(byte[] wav)
    {
        return BailianBody(wav, Bailian.Model);
    }

    // 模型随调用方隔离传入：RunPair 用 channel.Model（渠道自定义模型），
    // 空/未配置时回退注册表默认，避免主备渠道共用硬编码模型串号。
    internal static byte[] BailianBody(byte[] wav, string model)
    {
        var audio = new { type = "input_audio", input_audio = new {
            data = "data:audio/wav;base64," + Convert.ToBase64String(wav) } };
        var payload = new { model = string.IsNullOrEmpty(model) ? Bailian.Model : model,
            messages = new[] { new { role = "user", content = new[] { audio } } },
            stream = false };
        // A two-minute WAV exceeds JavaScriptSerializer's default 2 MiB limit.
        return Encoding.UTF8.GetBytes(new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 }
            .Serialize(payload));
    }

    internal static string BailianText(byte[] raw, int status)
    {
        try
        {
            var response = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(
                Encoding.UTF8.GetString(raw));
            var choices = (System.Collections.IList)response["choices"];
            var choice = (Dictionary<string, object>)choices[0];
            var message = (Dictionary<string, object>)choice["message"];
            string text = message["content"] as string;
            if (text != null) return text;
        }
        catch (Exception) { /* Never echo the response or audio. */ }
        throw new AsrApiException("bailian invalid transcription response", status);
    }

    private static async Task<Tuple<int, byte[]>> PostAsync(
        Provider provider, string key, byte[] body, string contentType,
        long audioSeconds, CancellationToken ct)
    {
        string platform = provider.Id;
        Stopwatch clock = new Stopwatch();   // 实际派发时才启动；未启动即未派发，finally 不记
        int status = 0;                      // 未收到 HTTP 响应（取消/超时/连接失败）时保持 0
        using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, provider.Url))
        using (ByteArrayContent content = new ByteArrayContent(body))
        {
            content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);   // 认证逐请求
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Content = content;

            // 派发前一刻入账：此后无论 429、超时还是连接失败，都算「实际
            // 发送」（服务端可能已收到并计费）；已取消的令牌在入账前就地
            // 上抛，不发也不计。双路竞速的两条腿各自经过这里，双发都算。
            ct.ThrowIfCancellationRequested();
            Usage.Record(key, platform, audioSeconds);
            ct.ThrowIfCancellationRequested();
            clock.Start();   // 计时自实际派发起算（不含入账落盘）

            try
            {
                using (HttpResponseMessage response = await SharedClient
                    .SendAsync(request, HttpCompletionOption.ResponseContentRead, ct)
                    .ConfigureAwait(false))
                {
                    status = (int)response.StatusCode;
                    byte[] raw = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    return Tuple.Create(status, raw);
                }
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested) { throw; }   // 调用方主动取消：原样上抛
                throw new AsrTimeoutException(platform + " response timeout");   // 整请求超时
            }
            catch (Exception ex)
            {
                // 连接/发送/读取失败合并为一类；消息脱敏不含密钥。
                throw new AsrConnectionException(platform + " request failed: " + Safe(ex, key));
            }
            finally
            {
                if (clock.IsRunning) { LogTiming(platform, audioSeconds, clock.ElapsedMilliseconds, status); }
            }
        }
    }

    // ------------------------------------------------------------------
    //  请求耗时日志（asr-timing.log，每次实际派发一行；异常全部吞掉）。
    // ------------------------------------------------------------------
    private const string TimingLogDirName = "inkvoice";
    private const string TimingLogFileName = "asr-timing.log";
    private const int TimingLogMaxBytes = 256 * 1024;   // 锁内将超此限时整文件重置，不留临时文件
    private static readonly object TimingLogSync = new object();
    private static readonly UTF8Encoding TimingLogUtf8 = new UTF8Encoding(false);   // 无 BOM

    // 每行 "UTC时间;平台;音频秒数;耗时毫秒;状态码"（状态 0=未收到 HTTP
    // 响应；平台取 siliconflow/bailian/deepseek，不含 URL、密钥与请求/响应内容）。
    private static void LogTiming(string platform, long audioSeconds, long elapsedMs, int status)
    {
        try
        {
            lock (TimingLogSync)
            {
                string line = string.Format(CultureInfo.InvariantCulture,
                    "{0:yyyy-MM-dd'T'HH:mm:ss'Z'};{1};{2};{3};{4}\n",
                    DateTime.UtcNow, platform, audioSeconds, elapsedMs, status);
                string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrEmpty(baseDir)) { return; }
                string path = Path.Combine(Path.Combine(baseDir, TimingLogDirName), TimingLogFileName);
                Directory.CreateDirectory(Path.GetDirectoryName(path));   // 已存在时为无害空操作
                bool reset = File.Exists(path) && new FileInfo(path).Length
                    + TimingLogUtf8.GetByteCount(line) > TimingLogMaxBytes;
                if (reset) { File.WriteAllText(path, line, TimingLogUtf8); }   // 超限整文件重置，不留 tmp
                else { File.AppendAllText(path, line, TimingLogUtf8); }
            }
        }
        catch (Exception)
        {
            // 静默：日志的任何异常（目录/权限/占用/IO 等）都不得影响识别。
        }
    }

    // ------------------------------------------------------------------
    //  multipart 构造：与 asr.py / routing._multipart_file_only 逐字节一致。
    //  model 为 null 时仅含 file 字段（DeepSeek 转投要求）；硅基流动与
    //  百炼共用含 model 与 file 的双字段布局。
    // ------------------------------------------------------------------
    private static void BuildMultipart(byte[] wav, string model, out byte[] body, out string contentType)
    {
        string boundary;
        byte[] boundaryAscii;
        do
        {
            byte[] token = new byte[16];
            RandomSource.GetBytes(token);
            boundary = BoundaryPrefix + HexEncode(token);   // ----asr- + 32 位小写十六进制
            boundaryAscii = Encoding.ASCII.GetBytes(boundary);
        }
        while (IndexOfBytes(wav, boundaryAscii) >= 0);   // 防御：边界串不得出现在音频字节内

        StringBuilder head = new StringBuilder();
        head.Append("--").Append(boundary).Append("\r\n");
        if (model != null)
        {
            head.Append("Content-Disposition: form-data; name=\"model\"\r\n\r\n");
            head.Append(model).Append("\r\n");
            head.Append("--").Append(boundary).Append("\r\n");
        }
        head.Append("Content-Disposition: form-data; name=\"file\"; filename=\"audio.wav\"\r\n");
        head.Append("Content-Type: audio/wav\r\n\r\n");

        byte[] headBytes = Encoding.ASCII.GetBytes(head.ToString());
        byte[] tailBytes = Encoding.ASCII.GetBytes("\r\n--" + boundary + "--\r\n");

        body = new byte[headBytes.Length + wav.Length + tailBytes.Length];
        Buffer.BlockCopy(headBytes, 0, body, 0, headBytes.Length);
        Buffer.BlockCopy(wav, 0, body, headBytes.Length, wav.Length);
        Buffer.BlockCopy(tailBytes, 0, body, headBytes.Length + wav.Length, tailBytes.Length);
        contentType = "multipart/form-data; boundary=" + boundary;
    }

    // ------------------------------------------------------------------
    //  WAV 时长折算（秒，向上取整 —— 服务端按秒计费的口径）。
    //  正常输入是 Microphone.Stop() 的标准 44 字节头 WAV；仍按 RIFF 块
    //  遍历防御解析（容忍附加块与截断），彻底无法解析时按规范头长度
    //  （16 kHz/单声道/16-bit）回退估算。恒返回非负值。
    // ------------------------------------------------------------------
    private static long WavSeconds(byte[] wav)
    {
        if (wav == null || wav.Length < 44) { return 0L; }
        if (wav[0] != (byte)'R' || wav[1] != (byte)'I' || wav[2] != (byte)'F' || wav[3] != (byte)'F'
            || wav[8] != (byte)'W' || wav[9] != (byte)'A' || wav[10] != (byte)'V' || wav[11] != (byte)'E')
        {
            return EstimateSeconds(wav.Length);
        }

        long byteRate = 0L;    // fmt 块声明的字节率（字节/秒）
        long dataBytes = -1L;  // data 块净字节数
        int position = 12;     // 跳过 "RIFF" + 尺寸 + "WAVE"
        while (position + 8 <= wav.Length)
        {
            bool isFmt = wav[position] == (byte)'f' && wav[position + 1] == (byte)'m'
                && wav[position + 2] == (byte)'t' && wav[position + 3] == (byte)' ';
            bool isData = wav[position] == (byte)'d' && wav[position + 1] == (byte)'a'
                && wav[position + 2] == (byte)'t' && wav[position + 3] == (byte)'a';
            long chunkSize = ReadUInt32LE(wav, position + 4);
            int bodyStart = position + 8;
            if (isFmt && bodyStart + 16 <= wav.Length)
            {
                byteRate = ReadUInt32LE(wav, bodyStart + 8);   // fmt 数据偏移 8 处的 byteRate
            }
            else if (isData)
            {
                long available = wav.Length - bodyStart;   // 声明长度越界时夹到实际剩余字节
                dataBytes = chunkSize < available ? chunkSize : available;
                if (dataBytes < 0L) { dataBytes = 0L; }
                if (byteRate > 0L) { break; }   // fmt 在前（规范要求），取到即可收工
            }
            long next = position + 8L + chunkSize;
            if (next <= position + 8L || next >= (long)wav.Length) { break; }   // 尺寸异常或无后续完整块
            position = (int)next;
        }
        if (byteRate > 0L && dataBytes >= 0L)
        {
            return (dataBytes + byteRate - 1L) / byteRate;   // 向上取整
        }
        return EstimateSeconds(wav.Length);
    }

    // 无法按块解析时的兜底估算：扣除 44 字节规范头后按 32000 字节/秒折算。
    private static long EstimateSeconds(int wavLength)
    {
        long dataBytes = wavLength >= 44 ? wavLength - 44 : 0;
        return (dataBytes + 31999L) / 32000L;
    }

    private static long ReadUInt32LE(byte[] bytes, int offset)
    {
        return (long)bytes[offset]
            | ((long)bytes[offset + 1] << 8)
            | ((long)bytes[offset + 2] << 16)
            | ((long)bytes[offset + 3] << 24);
    }

    // ------------------------------------------------------------------
    //  响应解析：2xx 且 JSON 对象含字符串 "text" 才算成功（与 Python 端一致）。
    //  "text" 允许为空串（纯静音），由调用方按需处理。
    // ------------------------------------------------------------------
    // includeDetail=false 时异常消息不拼服务端响应原文（RunPair 约定）。
    private static string ParseText(byte[] raw, int status, string jsonError, string missingError,
        string key, bool includeDetail = true)
    {
        object decoded = null;
        try
        {
            decoded = new JavaScriptSerializer().DeserializeObject(Encoding.UTF8.GetString(raw));
        }
        catch (Exception)
        {
            throw new AsrApiException(jsonError + (includeDetail ? Detail(raw, key) : ""), status);
        }
        Dictionary<string, object> map = decoded as Dictionary<string, object>;
        object value;
        if (map == null || !map.TryGetValue("text", out value) || !(value is string))
        {
            throw new AsrApiException(missingError + (includeDetail ? Detail(raw, key) : ""), status);
        }
        return (string)value;
    }

    // ------------------------------------------------------------------
    //  参数校验与脱敏工具
    // ------------------------------------------------------------------
    // 与 asr.Client 的 Key 预检一致：非空 + 全部为可打印 ASCII（0x20–0x7E）。
    // 拦截非法字符，避免其经 HTTP 头校验以回显形式出现在异常消息里（泄密通道）。
    private static void ValidateKey(string key, string name)
    {
        if (key == null || key.Length == 0)
        {
            throw new ArgumentException(name + " must be a non-empty string", name);
        }
        for (int i = 0; i < key.Length; i++)
        {
            char c = key[i];
            if (c < ' ' || c > '~')
            {
                throw new ArgumentException(name + " must consist of ASCII printable characters", name);
            }
        }
    }

    // 任务结果取异常：成功为 null；取消统一为 OperationCanceledException；
    // 失败原样返回（race() 对非 429 失败 raise 原异常）。
    private static Exception LegError(Task<string> leg, CancellationToken ct)
    {
        if (leg.Status == TaskStatus.RanToCompletion) { return null; }
        if (leg.Status == TaskStatus.Canceled || leg.Exception == null)
        {
            return new OperationCanceledException("cancelled", ct);
        }
        return leg.Exception.GetBaseException();
    }

    // 异常消息脱敏：截断并抹去 API 密钥（对应 _safe）。
    private static string Safe(Exception ex, string key)
    {
        string message = ex.GetType().Name + ": " + ex.Message;
        if (!string.IsNullOrEmpty(key)) { message = message.Replace(key, "***"); }
        return Truncate(message, SnippetMax);
    }

    // 响应片段详情（对应 _detail）：空响应体记 " (empty body)"。
    private static string Detail(byte[] raw, string key)
    {
        string text = Encoding.UTF8.GetString(raw).Trim();
        if (!string.IsNullOrEmpty(key)) { text = text.Replace(key, "***"); }
        if (text.Length == 0) { return " (empty body)"; }
        return ": " + Truncate(text, SnippetMax);
    }

    private static string Truncate(string value, int max)
    {
        if (value == null || value.Length <= max) { return value; }
        return value.Substring(0, max);
    }

    private static string HexEncode(byte[] bytes)
    {
        return BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant();
    }

    private static int IndexOfBytes(byte[] haystack, byte[] needle)
    {
        if (needle == null || needle.Length == 0) { return 0; }
        int limit = haystack.Length - needle.Length;
        for (int i = 0; i <= limit; i++)
        {
            int j = 0;
            while (j < needle.Length && haystack[i + j] == needle[j]) { j++; }
            if (j == needle.Length) { return i; }
        }
        return -1;
    }
}
