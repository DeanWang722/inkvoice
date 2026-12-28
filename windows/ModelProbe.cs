// ============================================================================
//  ModelProbe.cs —— 渠道模型列表拉取（GET /models，C# 5 / .NET Framework 4.8）
//
//  目标环境：C# 5 / .NET Framework 4.8 / Windows，x64。
//  类型为全局类型（无命名空间）：public static class ModelProbe。
//  与本目录 build.cmd 一同编译（引用 System.Net.Http.dll、
//  System.Web.Extensions.dll 等，见 build.cmd）。
//
//  功能：
//    * GET {当前地址补全 /models} 拉取渠道可用模型列表，返回 string[]。
//      地址补全对齐 Recognition.ChannelEndpoint（Recognition.cs:441）：
//      仅剥末尾 /audio/transcriptions、/tools/asr、/chat/completions 后
//      接 /models；已以 /models 结尾原样保留；/v1 根接 /models；其余非
//      /v1 根补 /v1/models。补全后校验同源（scheme+authority 与 BaseUrl
//      一致，任何分支不得改源站）：
//          https://api.siliconflow.cn/v1/audio/transcriptions
//            → https://api.siliconflow.cn/v1/models
//          https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions
//            → https://dashscope.aliyuncs.com/compatible-mode/v1/models
//          https://host/v1/tenant-a/chat/completions
//            → https://host/v1/tenant-a/models（保留 /v1/ 租户段）
//          https://host/v1 或 https://host → …/v1/models
//    * 安全面（与 Correction/Recognition 同基线）：
//      - 调用前先 ValidateBaseUrl/ValidateKey（HTTPS 或精确回环 HTTP，
//        禁 userInfo/query/fragment；Key 为可打印 ASCII）。
//      - 代理统一经 NetProxy（direct=明确直连，custom 地址无效 fail-safe
//        降级直连）、禁自动重定向（3xx 即失败）、无 Cookie。
//      - 取消/超时：token.Register 注册回调投线程池强关读体流，防底层读
//        挂起，且不阻塞取消方（实测回环半包挂起时内联关流阻塞 531ms）。
//      - 限时：单次请求硬上限 8000ms；限量：响应体 ≤ 2MB、结果 ≤ 256 条
//        （优先分层完成后统一截断，尾部转写族不丢失）、单名 ≤ 128 字符。
//      - 脱敏：仅提取 data[].id（回退 name；兼容 models[]/裸数组/字符串项）
//        的字符串字段；绝不返回或记录原始响应体与密钥；异常消息仅含
//        渠道 Id、HTTP 状态码与异常类型名。
//      - 去重：忽略大小写，保留首次出现。
//    * 过滤与排序（按用途优先，保留未知）：
//      - 去明显不适用（任何用途均剔除）：向量（embed/bge）、重排
//        （rerank）、TTS（tts/cosyvoice/fish-speech）、绘图（image/flux/
//        diffusion/sdxl/sd3/kolors/cogview/dall-e/dalle/imagen/seedream/
//        hidream/wanx）、视频（video/veo/kling/vidu/t2v/i2v/cogvideo/sora）、
//        审核（moderation/guard）、realtime 专用通道。
//      - chat=true（聊天/修正用途）：排除纯转写（asr/whisper/transcri/
//        sensevoice/paraformer/funasr/speech-to-text/speech2text/stt）；
//        已知聊天家族（gpt/claude/gemini/qwen/deepseek/llama/glm/kimi/
//        moonshot/mistral/mixtral/ernie/baichuan/hunyuan/gemma/phi-/internlm/
//        yi-/command-r/minimax/abab）优先，其余未知模型保留在后。
//      - chat=false（听写/转写用途）：转写家族（asr/whisper/transcri/
//        sensevoice/paraformer/funasr/speech-to-text/speech2text/stt）
//        优先。预置渠道听写只列转写族（非转写不收；DeepSeek 等 /models
//        仅列聊天模型时可能为空）；自建（custom/未知 Id）保留未知在后。
//
//  用法：
//      string[] models = await ModelProbe.Fetch(ch, true, ct);
//      // ch：目标渠道（BaseUrl/Key 必填）。
//      // chat：true=聊天/修正模型；false=听写/转写模型。
//      // ct：取消令牌；调用方取消抛 OperationCanceledException。
//      // 成功返回非 null 数组（可为空）；失败抛 ModelProbeException
//      // （消息已脱敏，不含密钥与响应体）；配置非法抛 ArgumentException。
// ============================================================================

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

public static class ModelProbe
{
    // ---------- 异常 ----------
    /// <summary>
    /// 模型列表拉取异常：消息已脱敏，仅含渠道 Id、HTTP 状态码与异常类型名，
    /// 绝不含密钥或原始响应体。
    /// </summary>
    public class ModelProbeException : Exception
    {
        public int? Status { get; private set; }
        public ModelProbeException() { }
        public ModelProbeException(string message) : base(message) { }
        public ModelProbeException(string message, int status) : base(message) { Status = status; }
    }

    // ---------- 参数 ----------
    private const int RequestTimeoutMs = 8000;             // 限时：单次拉取硬上限
    private const int MaxResponseBytes = 2 * 1024 * 1024;  // 限量：响应体字节上限
    private const int MaxModels = 256;                     // 限量：返回条数上限
    private const int MaxNameLength = 128;                 // 限量：单模型名长度上限
    private const int ReadBufferSize = 8192;

    // ---------- 共享 HttpClient（NetProxy 统一代理、禁重定向、无 Cookie） ----------
    // 客户端经 NetProxy.Acquire 按配置纪元号惰性缓存：代理配置变更后下一
    // 次拉取即按新配置重建（旧实例不 Dispose，在途请求持引用继续完成）；
    // 配置未变时同一实例复用、连接池照常共享；direct 模式明确直连（不读
    // 系统/命令行代理），custom 地址无效 fail-safe 降级直连。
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
        handler.AllowAutoRedirect = false;  // 禁重定向：3xx 直接判失败
        handler.UseCookies = false;         // 无 Cookie
        return new HttpClient(handler, true);
    }

    static ModelProbe()
    {
        // 与 Correction/Recognition 静态构造保持一致：禁用 Expect: 100-continue，
        // 启用 TLS 1.2/1.3。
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
    }

    // ---------- 命名特征（一律小写子串匹配） ----------
    // 明显不适用（任何用途均剔除）：向量/重排/TTS/绘图/视频/审核/realtime。
    private static readonly string[] ExcludeMarkers = new string[]
    {
        // 向量与重排
        "embed", "bge", "rerank",
        // TTS / 语音合成（不可匹配 SenseVoice / speech-to-text 等转写命名）
        "tts", "cosyvoice", "fish-speech",
        // 绘图
        "image", "flux", "diffusion", "sdxl", "sd3", "kolors", "cogview",
        "dall-e", "dalle", "imagen", "seedream", "hidream", "wanx",
        // 视频
        "video", "veo", "kling", "vidu", "t2v", "i2v", "cogvideo", "sora",
        // 审核与 realtime 专用通道
        "moderation", "guard", "realtime"
    };

    // 转写/听写家族：chat=false 时优先（预置听写只列转写族）；
    // chat=true 时剔除（聊天排除纯转写）。
    private static readonly string[] AsrMarkers = new string[]
    {
        "asr", "whisper", "transcri", "sensevoice", "paraformer",
        "funasr", "speech-to-text", "speech2text", "stt"
    };

    // 聊天/修正家族：chat=true 时优先（仅影响排序，不影响保留）。
    private static readonly string[] ChatMarkers = new string[]
    {
        "gpt", "claude", "gemini", "qwen", "deepseek", "llama", "glm",
        "kimi", "moonshot", "mistral", "mixtral", "ernie", "baichuan",
        "hunyuan", "gemma", "phi-", "internlm", "yi-", "command-r",
        "minimax", "abab"
    };

    // ------------------------------------------------------------------
    //  公开接口：Fetch(Channel c, bool chat, CancellationToken ct)
    // ------------------------------------------------------------------

    /// <summary>
    /// 拉取渠道可用模型列表：GET {BaseUrl 补全}/models，直连禁代理禁重定向，
    /// 去重后按用途优先分层，分层完成再限量 256（尾部转写族不丢失）。
    /// 聊天保留未知在后；听写对预置渠道只列转写族、对自建渠道保留未知。
    /// </summary>
    /// <param name="c">目标渠道；BaseUrl/Key 必填，调用前先校验地址与密钥。</param>
    /// <param name="chat">true=聊天/修正模型（排除纯转写）；false=听写/转写模型（预置只列转写族，自建保留未知）。</param>
    /// <param name="ct">取消令牌；调用方取消抛 OperationCanceledException。</param>
    /// <returns>非 null 的模型名数组；无可用条目时为空数组。</returns>
    /// <exception cref="ArgumentNullException">c 为 null。</exception>
    /// <exception cref="ArgumentException">c.BaseUrl 或 c.Key 非法（含补全后端点同源失配）。</exception>
    /// <exception cref="ModelProbeException">HTTP 失败/超时/响应非法（消息已脱敏）。</exception>
    public static Task<string[]> Fetch(Channel c, bool chat, CancellationToken ct)
    {
        if (c == null) { throw new ArgumentNullException("c"); }

        // 验证地址与 Key：HTTPS 或精确回环 HTTP；Key 为可打印 ASCII。
        c.ValidateBaseUrl();
        c.ValidateKey();

        ct.ThrowIfCancellationRequested();
        return FetchCore(c, chat, ct);
    }

    // ------------------------------------------------------------------
    //  核心流程：限时令牌 → GET → 限量读取 → 滤敏去重排序。
    // ------------------------------------------------------------------
    private static async Task<string[]> FetchCore(Channel c, bool chat, CancellationToken ct)
    {
        string endpoint = ModelsUrlOf(c);
        using (CancellationTokenSource deadline =
            CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            deadline.CancelAfter(RequestTimeoutMs);
            CancellationToken token = deadline.Token;
            try
            {
                using (HttpRequestMessage request =
                    new HttpRequestMessage(HttpMethod.Get, endpoint))
                {
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + c.Key);
                    request.Headers.TryAddWithoutValidation("Accept", "application/json");

                    using (HttpResponseMessage response = await SharedClient
                        .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                        .ConfigureAwait(false))
                    {
                        int status = (int)response.StatusCode;
                        if (status < 200 || status > 299)
                        {
                            // 非 2xx（含 3xx：禁重定向即失败）：不读取、不回显
                            // 响应体，仅报状态码，避免泄漏密钥或异常响应体。
                            throw new ModelProbeException(c.Id + " HTTP " + status, status);
                        }
                        if (response.Content == null)
                        {
                            throw new ModelProbeException(c.Id + " invalid models response", status);
                        }
                        using (Stream stream = await response.Content.ReadAsStreamAsync()
                            .ConfigureAwait(false))
                        {
                            // 取消/超时（token 含限时 deadline）即强制关闭底层
                            // 流，防读体挂起不响应取消。强关本身可能同步阻塞
                            // （实测回环半包挂起时取消方阻塞 531ms），故回调不
                            // 内联关流，只把强关投递到线程池执行：取消方（UI/
                            // CancelAfter 计时线程）立即返回，挂起读由池内强关
                            // 打断；异常在池内吞掉，防击穿池线程。
                            using (CancellationTokenRegistration closeOnCancel = token.Register(
                                delegate
                                {
                                    ThreadPool.QueueUserWorkItem(delegate
                                    {
                                        try { stream.Close(); } catch (Exception) { }
                                    });
                                }))
                            {
                                byte[] raw;
                                try
                                {
                                    raw = await ReadCappedAsync(stream, token)
                                        .ConfigureAwait(false);
                                }
                                catch (Exception ex)
                                {
                                    // 强关流使底层抛 ObjectDisposedException 等：
                                    // 取消已请求则统一映射回取消语义。
                                    if (token.IsCancellationRequested)
                                    {
                                        throw new OperationCanceledException(
                                            "models body read canceled", ex);
                                    }
                                    throw;
                                }
                                if (raw == null)
                                {
                                    throw new ModelProbeException(
                                        c.Id + " models response too large", status);
                                }
                                return CollectModels(raw, c, chat);
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 取消优先：调用方取消原样上抛；否则为限时到点。
                if (ct.IsCancellationRequested) { throw; }
                throw new ModelProbeException(
                    c.Id + " models request timeout (" + RequestTimeoutMs + "ms)");
            }
            catch (ModelProbeException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 兜底脱敏：仅异常类型名，不含 URL、响应体或密钥。
                throw new ModelProbeException(
                    c.Id + " models request failed: " + ex.GetType().Name);
            }
        }
    }

    // ------------------------------------------------------------------
    //  地址补全：当前地址 + /models = 完整端点，对齐
    //  Recognition.ChannelEndpoint（Recognition.cs:441）的兼容结构：
    //  * 已以 /models 结尾 → 原样保留；
    //  * 末尾为 /audio/transcriptions、/tools/asr、/chat/completions →
    //    仅剥该端点后接 /models（五家预置渠道全覆盖；保留 /v1/ 与租户
    //    段，不截断任何中间 v1）；
    //  * /v1 根 → root + /models；
    //  * 其余非 /v1 根 → root + /v1/models。
    //  补全只做路径增删，任何分支都不得改变源站；补全后校验同源。
    // ------------------------------------------------------------------
    private static string ModelsUrlOf(Channel c)
    {
        string root = c.BaseUrl.TrimEnd('/');
        string path = new Uri(c.BaseUrl).AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
        {
            return VerifySameOrigin(c, root);
        }
        string suffix = null;
        if (path.EndsWith("/audio/transcriptions", StringComparison.OrdinalIgnoreCase))
        {
            suffix = "/audio/transcriptions";
        }
        else if (path.EndsWith("/tools/asr", StringComparison.OrdinalIgnoreCase))
        {
            suffix = "/tools/asr";
        }
        else if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            suffix = "/chat/completions";
        }
        // raw 同样以该端点结尾才做剥除（防转义形态下按长度误切）。
        if (suffix != null
            && root.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return VerifySameOrigin(c,
                root.Substring(0, root.Length - suffix.Length) + "/models");
        }
        if (root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            return VerifySameOrigin(c, root + "/models");
        }
        return VerifySameOrigin(c, root + "/v1/models");
    }

    // 校验同源：补全后的端点必须与 BaseUrl 同源（scheme+authority 一致）。
    // 失配/畸形按配置非法处理；异常消息仅含渠道 Id 与异常类型名。
    private static string VerifySameOrigin(Channel c, string endpoint)
    {
        Uri origin;
        Uri built;
        try
        {
            origin = new Uri(c.BaseUrl);
            built = new Uri(endpoint);
        }
        catch (Exception ex)
        {
            throw new ArgumentException(
                c.Id + " invalid models endpoint: " + ex.GetType().Name);
        }
        if (!string.Equals(origin.Scheme, built.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(origin.Authority, built.Authority, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(c.Id + " models endpoint origin mismatch");
        }
        return endpoint;
    }

    // ------------------------------------------------------------------
    //  限量读取响应体：最多 MaxResponseBytes 字节，超限返回 null（由调用方
    //  报脱敏错误）。限时/取消由外部 linked CTS（token）统一强制：每个
    //  await 均携带 token，读返回即查取消（EOF 判定前），不在读前抢占；
    //  FetchCore 另经 token.Register 注册强关回调，取消/超时即投线程池
    //  关闭底层流防挂起（回调不阻塞取消方，池内吞异常）。
    // ------------------------------------------------------------------
    private static async Task<byte[]> ReadCappedAsync(Stream stream, CancellationToken token)
    {
        byte[] buffer = new byte[ReadBufferSize];
        using (MemoryStream sink = new MemoryStream(ReadBufferSize))
        {
            while (true)
            {
                int read = await stream.ReadAsync(buffer, 0, buffer.Length, token)
                    .ConfigureAwait(false);
                // 读返回即查取消：防取消恰逢 EOF 被当成功放行。
                token.ThrowIfCancellationRequested();
                if (read <= 0) { break; }
                if (sink.Length + read > MaxResponseBytes) { return null; }
                await sink.WriteAsync(buffer, 0, read, token).ConfigureAwait(false);
            }
            return sink.ToArray();
        }
    }

    // ------------------------------------------------------------------
    //  解析 + 滤敏 + 去重 + 限量 + 按用途优先排序（保留未知）。
    // ------------------------------------------------------------------
    private static string[] CollectModels(byte[] raw, Channel c, bool chat)
    {
        string json = Encoding.UTF8.GetString(raw);
        if (json.Length > 0 && json[0] == '\uFEFF') { json = json.Substring(1); }

        object rootObj;
        try
        {
            rootObj = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 }
                .DeserializeObject(json);
        }
        catch (Exception)
        {
            // 响应非法（如代理/门户回页）：不回显原文，仅报脱敏错误。
            throw new ModelProbeException(c.Id + " invalid models response");
        }

        IEnumerable entries = FindEntryList(rootObj);
        if (entries == null)
        {
            throw new ModelProbeException(c.Id + " invalid models response");
        }

        List<string> primary = new List<string>();     // 用途优先层
        List<string> secondary = new List<string>();  // 未知/其他保留层
        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 预置渠道（Channel.All 除 custom 外）按官方口径严格过滤；
        // custom 及未知 Id 一律视为自建，宽松保留未知。
        bool preset = IsPresetChannel(c);

        foreach (object entry in entries)
        {
            string name = ModelNameOf(entry);
            if (name == null) { continue; }
            name = name.Trim();
            if (name.Length == 0 || name.Length > MaxNameLength) { continue; }
            // 滤敏：拒绝控制字符与含密钥的条目（防回显泄漏）。
            if (!IsCleanName(name)) { continue; }
            if (!string.IsNullOrEmpty(c.Key)
                && name.IndexOf(c.Key, StringComparison.Ordinal) >= 0)
            {
                continue;
            }

            string lower = name.ToLowerInvariant();
            // 去明显不适用：向量/重排/TTS/绘图/视频/审核/realtime 等。
            if (MatchesAny(lower, ExcludeMarkers)) { continue; }
            bool asr = MatchesAny(lower, AsrMarkers);
            // 聊天用途：排除纯转写模型。
            if (chat && asr) { continue; }
            // 预置听写：只列转写族（非转写不收；DeepSeek 等 /models 仅列
            // 聊天模型时结果可能为空，由调用方兜底）。
            if (!chat && preset && !asr) { continue; }
            // 去重：忽略大小写，保留首次出现。
            if (!seen.Add(name)) { continue; }

            bool purposeHit = chat ? MatchesAny(lower, ChatMarkers) : asr;
            if (purposeHit) { primary.Add(name); } else { secondary.Add(name); }
        }

        // 限量：优先分层完成后统一截断到 MaxModels——先取满用途优先层，
        // 余量留给保留层；末尾迟到的转写族不再被中途中断丢弃。
        int limit = primary.Count + secondary.Count;
        if (limit > MaxModels) { limit = MaxModels; }
        string[] result = new string[limit];
        int takePrimary = primary.Count < limit ? primary.Count : limit;
        primary.CopyTo(0, result, 0, takePrimary);
        if (takePrimary < limit)
        {
            secondary.CopyTo(0, result, takePrimary, limit - takePrimary);
        }
        return result;
    }

    // 定位模型条目列表：标准 { "data": [ ... ] }，兼容 { "models": [ ... ] }
    // 与顶层裸数组 [ ... ]；其余形态一律判非法（绝不让异常体混入结果）。
    private static IEnumerable FindEntryList(object root)
    {
        Dictionary<string, object> map = root as Dictionary<string, object>;
        if (map != null)
        {
            object list;
            if (map.TryGetValue("data", out list)) { return list as IEnumerable; }
            if (map.TryGetValue("models", out list)) { return list as IEnumerable; }
            return null;
        }
        return root as IEnumerable;
    }

    // 提取单条模型名：仅接受字符串条目或对象的字符串字段（标准 id，回退
    // name）；其余一律丢弃，不返回任何原始响应内容。
    private static string ModelNameOf(object entry)
    {
        string direct = entry as string;
        if (direct != null) { return direct; }
        Dictionary<string, object> map = entry as Dictionary<string, object>;
        if (map == null) { return null; }
        object value;
        if (map.TryGetValue("id", out value))
        {
            string id = value as string;
            if (id != null) { return id; }
        }
        if (map.TryGetValue("name", out value))
        {
            string name = value as string;
            if (name != null) { return name; }
        }
        return null;
    }

    // 预置渠道判定：Id 与 Channel.All 中除 custom 外的预置 Id 精确一致
    // （与 Channel.Find 的精确比对同口径）；custom 及未知/空 Id 视为自建。
    private static bool IsPresetChannel(Channel c)
    {
        if (c == null || string.IsNullOrEmpty(c.Id)) { return false; }
        for (int i = 0; i < Channel.All.Length; i++)
        {
            string presetId = Channel.All[i].Id;
            if (presetId != "custom" && c.Id == presetId) { return true; }
        }
        return false;
    }

    // 名称仅允许可见字符：拒绝一切控制符（0x00-0x1F、0x7F）。
    private static bool IsCleanName(string name)
    {
        for (int i = 0; i < name.Length; i++)
        {
            char ch = name[i];
            if (ch < ' ' || ch == '\u007f') { return false; }
        }
        return true;
    }

    private static bool MatchesAny(string lowerName, string[] markers)
    {
        for (int i = 0; i < markers.Length; i++)
        {
            if (lowerName.IndexOf(markers[i], StringComparison.Ordinal) >= 0)
            {
                return true;
            }
        }
        return false;
    }
}
