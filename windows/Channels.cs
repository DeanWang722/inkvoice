// ============================================================================
//  Channels.cs —— 统一渠道描述符（C# 5 / .NET Framework 4.8 / Windows）
//
//  目标环境：C# 5 / .NET Framework 4.8 / Windows，x64。
//  类型为全局类型（无命名空间）：public sealed class Channel。
//
//  全局字段：string Id, Key, BaseUrl, Model（支持原三家 + openai/groq/custom）。
//  仅支持 HTTPS 或精确回环 HTTP（127.0.0.1 / localhost / [::1]）；禁止
//  userInfo/query/fragment；禁 127.xxx 缩写域名（127.1 等）。回环按原始
//  文本精确比对，不信任 Uri 归一化结果。
//  每个 Channel 实例独立凭据，禁用共享。
//
//  用法：
//      Channel ch = Channel.Find("siliconflow");  // 返回独立副本
//      ch.Key = "sk-xxx";                          // 运行时动态赋值
//      string result = await Correction.Apply(text, ch, ct);
// ============================================================================

using System;

public sealed class Channel
{
    // ---------- 全局字段 ----------
    public string Id;
    public string Key;
    public string BaseUrl;
    public string Model;

    // 公开无参构造：每个实例独立凭据。
    public Channel() { }

    // 四参构造：按指定 id/key/baseUrl/model 一次建全。
    public Channel(string id, string key, string baseUrl, string model)
    {
        Id = id;
        Key = key;
        BaseUrl = baseUrl;
        Model = model;
    }

    // 预置渠道（原三家 + openai/groq/custom）。
    // 仅初始化 Id/BaseUrl/Model；Key 由调用方运行时赋值。
    // 注意：预置实例的 Key 为共享占位，实际使用时必须 Clone() 获取独立副本。

    /// <summary>硅基流动：FunAudioLLM/SenseVoiceSmall（音频转写）。</summary>
    public static readonly Channel SiliconFlow = new Channel
    {
        Id = "siliconflow",
        BaseUrl = "https://api.siliconflow.cn/v1/audio/transcriptions",
        Model = "FunAudioLLM/SenseVoiceSmall"
    };

    /// <summary>阿里云百炼：qwen3-asr-flash（OpenAI 兼容模式）。</summary>
    public static readonly Channel Bailian = new Channel
    {
        Id = "bailian",
        BaseUrl = "https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions",
        Model = "qwen3-asr-flash"
    };

    /// <summary>DeepSeek：/v1/tools/asr。</summary>
    public static readonly Channel DeepSeek = new Channel
    {
        Id = "deepseek",
        BaseUrl = "https://api.deepseek.com/v1/tools/asr",
        Model = null   // multipart 仅含 file 字段
    };

    /// <summary>OpenAI：Whisper 兼容端点（默认 api.openai.com）。</summary>
    public static readonly Channel OpenAI = new Channel
    {
        Id = "openai",
        BaseUrl = "https://api.openai.com/v1/audio/transcriptions",
        Model = "whisper-1"
    };

    /// <summary>Groq：Whisper 端点（免费额度）。</summary>
    public static readonly Channel Groq = new Channel
    {
        Id = "groq",
        BaseUrl = "https://api.groq.com/openai/v1/audio/transcriptions",
        Model = "whisper-large-v3"
    };

    /// <summary>Custom：自定义端点（用户自行配置 BaseUrl 和 Model）。</summary>
    public static readonly Channel Custom = new Channel
    {
        Id = "custom",
        BaseUrl = null,
        Model = null
    };

    /// <summary>
    /// 所有预置渠道（顺序即默认优先序）。
    /// 元素只读，数组本身请勿改写。
    /// </summary>
    public static readonly Channel[] All = new Channel[]
        { SiliconFlow, Bailian, DeepSeek, OpenAI, Groq, Custom };

    /// <summary>
    /// 按渠道 id 查找并返回独立副本（防止凭据共享）。
    /// 空或未知返回 null。
    /// </summary>
    public static Channel Find(string id)
    {
        if (string.IsNullOrEmpty(id)) { return null; }
        string token = id.Trim();
        if (token.Length == 0) { return null; }
        for (int i = 0; i < All.Length; i++)
        {
            if (All[i].Id == token)
            {
                // 返回独立副本，凭据不共享。
                Channel copy = new Channel();
                copy.Id = All[i].Id;
                copy.BaseUrl = All[i].BaseUrl;
                copy.Model = All[i].Model;
                copy.Key = null;   // 独立凭据
                return copy;
            }
        }
        return null;
    }

    /// <summary>
    /// 创建当前实例的独立副本（凭据不共享）。
    /// </summary>
    public Channel Clone()
    {
        Channel copy = new Channel();
        copy.Id = this.Id;
        copy.BaseUrl = this.BaseUrl;
        copy.Model = this.Model;
        copy.Key = this.Key;   // 复制当前凭据
        return copy;
    }

    // ---------- 安全校验：HTTPS 或精确回环 HTTP ----------
    /// <summary>
    /// 校验 BaseUrl：仅 HTTPS 或精确回环 HTTP；禁 userInfo/query/fragment。
    /// </summary>
    public void ValidateBaseUrl()
    {
        if (string.IsNullOrEmpty(BaseUrl))
        {
            throw new ArgumentException(Id + " BaseUrl is null or empty");
        }
        Uri uri;
        try
        {
            uri = new Uri(BaseUrl);
        }
        catch (Exception ex)
        {
            throw new ArgumentException(Id + " invalid BaseUrl: " + ex.Message, ex);
        }
        // 拒绝 userInfo、query、fragment。
        if (!string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new ArgumentException(Id + " BaseUrl must not contain userInfo, query, or fragment");
        }
        // 仅支持 HTTPS 或精确回环 HTTP。
        if (uri.Scheme == "https")
        {
            return;   // HTTPS 允许。
        }
        if (uri.Scheme == "http")
        {
            if (IsExactLoopback(BaseUrl))
            {
                return;   // 精确回环 HTTP 允许。
            }
        }
        throw new ArgumentException(Id + " BaseUrl must be HTTPS or exact loopback HTTP");
    }

    // 仅精确回环：127.0.0.1（精确匹配）、localhost（精确匹配）、[::1]（IPv6
    // 精确匹配，方括号内允许等价展开形式如 [0:0:0:0:0:0:0:1]）。全部按原始
    // 字符串比对，不信任 Uri 归一化：Uri 会把 127.1、2130706433 等缩写归一
    // 成 127.0.0.1，且 IPv6 的括号/压缩形式经 Host 归一后不可靠，均会绕过
    // 白名单。其余任何形式（127.0.0.2、127.1、带 zone ID 的 IPv6 等）拒绝。
    private static bool IsExactLoopback(string baseUrl)
    {
        string host = ExtractRawHost(baseUrl);
        if (host == null) { return false; }
        // 127.0.0.1 / localhost：精确文本匹配。
        if (host == "127.0.0.1") { return true; }
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) { return true; }
        // IPv6：必须带方括号（如 [::1]），去括号后按地址精确判 ::1。
        if (host.Length >= 2 && host[0] == '[' && host[host.Length - 1] == ']')
        {
            string inner = host.Substring(1, host.Length - 2);
            // 拒绝 zone ID（% / %25 形式）等扩展。
            if (inner.Length == 0 || inner.IndexOf('%') >= 0) { return false; }
            System.Net.IPAddress address;
            if (System.Net.IPAddress.TryParse(inner, out address)
                && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                return address.Equals(System.Net.IPAddress.IPv6Loopback);
            }
        }
        return false;
    }

    // 从原始字符串提取主机段（不经 Uri 归一化）：scheme://host[:port]/...，
    // 主机后到首个 '/'、'?' 或 '#' 为止；IPv6 主机必须带方括号，端口在方
    // 括号之后。结构异常返回 null（按拒绝处理）。
    private static string ExtractRawHost(string baseUrl)
    {
        if (string.IsNullOrEmpty(baseUrl)) { return null; }
        int schemeEnd = baseUrl.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0) { return null; }
        int start = schemeEnd + 3;
        if (start >= baseUrl.Length) { return null; }
        int end = baseUrl.Length;
        for (int i = start; i < baseUrl.Length; i++)
        {
            char c = baseUrl[i];
            if (c == '/' || c == '?' || c == '#') { end = i; break; }
        }
        string authority = baseUrl.Substring(start, end - start);
        // UserInfo 已在 ValidateBaseUrl 前置拒绝；此处防御性再挡一次 '@'。
        if (authority.Length == 0 || authority.IndexOf('@') >= 0) { return null; }
        if (authority[0] == '[')
        {
            int close = authority.IndexOf(']');
            if (close < 0) { return null; }   // 缺 ']'：畸形，拒绝
            return authority.Substring(0, close + 1);
        }
        int colon = authority.IndexOf(':');
        return colon < 0 ? authority : authority.Substring(0, colon);
    }

    // ---------- 密钥校验 ----------
    /// <summary>
    /// 校验 Key 是否为非空、非纯空白且全部可打印 ASCII（0x20-0x7E），不含 *。
    /// 含空格但非纯空白的 Key（如 "sk with space"）仍允许。
    /// </summary>
    public void ValidateKey()
    {
        if (string.IsNullOrWhiteSpace(Key))
        {
            throw new ArgumentException(Id + " Key is null, empty, or whitespace");
        }
        for (int i = 0; i < Key.Length; i++)
        {
            char c = Key[i];
            if (c < ' ' || c > '~' || c == '*')
            {
                throw new ArgumentException(Id + " Key must be ASCII printable without *");
            }
        }
    }

    /// <summary>
    /// 规范化密钥：Trim 后空串返回 null。
    /// </summary>
    public static string NormalizeKey(string key)
    {
        if (key == null) { return null; }
        string trimmed = key.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }
}
