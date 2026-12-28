// ============================================================================
//  Capability.cs —— 能力验证入口（普通识别 + 百炼 Live 探测）
//
//  目标环境：C# 5 / .NET Framework 4.8 / Windows，x64。
//  类型为全局类型（无命名空间）：public static class Capability。
//
//  Check(main, workspace, polish)：
//    1. 合成 1 秒静音 WAV（16 kHz / 单声道 / 16-bit PCM），经
//       Recognition.RunPair 走普通识别验证，返回识别结果摘要。
//    2. 无论普通验证成败，若 SupportsLive(main) 判定合规（百炼且
//       BaseUrl 严格指向官方 https 默认域名端口、无 userInfo），均
//       await Task.Run 等待 AliLive.Probe 返回布尔值：
//         - true  → "服务接受任务、识别/润色效果未验证"
//         - false → "未验证"
//       其余（非百炼或配置不合规）标记"Live 未接入"，绝不探测。
//    3. 失败描述仅使用白名单 HTTP 状态码与固定说明，不回显异常原文，
//       不含 API 密钥。
// ============================================================================

using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// 能力验证：普通识别通路 + 百炼 Live 探测。
/// </summary>
public static class Capability
{
    // 静音 WAV 参数：16 kHz / 单声道 / 16-bit，1 秒 = 32 000 字节 PCM。
    private const int SampleRate = 16000;
    private const int Channels = 1;
    private const int BitsPerSample = 16;
    private const int DurationSeconds = 1;
    private const int PcmBytes = SampleRate * Channels * (BitsPerSample / 8) * DurationSeconds;
    private const int WavHeaderSize = 44;

    /// <summary>
    /// 执行能力验证：先走普通识别通路（1 秒静音），百炼主路另启 Live 探测。
    /// </summary>
    /// <param name="main">主路通道（须含 Id 与 Key）。</param>
    /// <param name="workspace">工作目录（Live 探测用）。</param>
    /// <param name="polish">是否启用润色（Live 探测用）。</param>
    /// <returns>验证结果摘要文本。</returns>
    public static async Task<string> Check(Channel main, string workspace, bool polish)
    {
        if (main == null)
        {
            return "主路为空，跳过验证。";
        }

        StringBuilder sb = new StringBuilder();
        sb.Append("主路=");
        sb.Append(SafeId(main.Id));
        sb.Append("；");

        // ---- 1. 合成 1 秒静音 WAV 并走普通识别 ----
        byte[] silenceWav = BuildSilenceWav();
        try
        {
            // RunPair 由 Recognition 提供，签名：
            //   Task<string> RunPair(byte[] wav, Channel primary, Channel backup, CancellationToken ct)
            string text = await Recognition.RunPair(silenceWav, main, null, CancellationToken.None);
            string asrResult = (text == null) ? "" : text.Trim();
            sb.Append("普通验证=完成");
            if (asrResult.Length > 0)
            {
                sb.Append("（识别文本长度=");
                sb.Append(asrResult.Length);
                sb.Append("）");
            }
            else
            {
                sb.Append("（静音，识别为空，符合预期）");
            }
        }
        catch (OperationCanceledException)
        {
            sb.Append("普通验证=已取消");
        }
        catch (Exception ex)
        {
            sb.Append("普通验证=失败（");
            sb.Append(ClassifyFailure(ex));
            sb.Append("）");
        }

        // ---- 2. 百炼 Live 探测（await Task.Run，等待布尔结果） ----
        //       仅当 SupportsLive 判定合规（百炼且严格官方 https 默认
        //       域名端口、无 userInfo）才发起探测，其余按未接入处理。
        bool liveSupported = SupportsLive(main);
        if (liveSupported)
        {
            string capturedKey = main.Key;
            string capturedWs = workspace;
            bool capturedPolish = polish;
            try
            {
                // AliLive.Probe 由外部提供，签名：
                //   bool Probe(string key, string workspace, bool polish)
                bool probeAccepted = await Task.Run<bool>(delegate()
                {
                    return AliLive.Probe(capturedKey, capturedWs, capturedPolish);
                });
                sb.Append("；Live=");
                if (probeAccepted)
                {
                    sb.Append("服务接受任务、识别/润色效果未验证");
                }
                else
                {
                    sb.Append("未验证");
                }
            }
            catch (Exception)
            {
                // 不回显异常内容，仅标固定说明。
                sb.Append("；Live=未验证");
            }
        }
        else
        {
            sb.Append("；Live=未接入");
        }

        return sb.ToString();
    }

    // ------------------------------------------------------------------
    //  Live 探测资格：仅百炼且 BaseUrl 严格官方（https 默认域名端口、
    //  无 userInfo），其余 fail-closed 一律不探测。
    // ------------------------------------------------------------------

    /// <summary>
    /// 判断通道是否具备百炼 Live 探测资格：Id 须为 bailian，BaseUrl 须
    /// 先通过 Channel.ValidateBaseUrl 结构校验（任何异常即判不合规），
    /// 且严格指向官方 https 默认域名端口：恰以 https://dashscope.aliyuncs.com
    /// 起始，其后仅允许路径分隔符 '/' 或字符串结束。原始文本 Ordinal 精确
    /// 比对、不经 Uri 归一化，天然拒绝 userInfo、显式端口、后缀伪装域、
    /// query/fragment 与大小写变体。
    /// </summary>
    public static bool SupportsLive(Channel c)
    {
        if (c == null) { return false; }
        if (!string.Equals(c.Id, "bailian", StringComparison.OrdinalIgnoreCase)) { return false; }
        // 先过 Channel 自身结构校验（HTTPS/userInfo/query/fragment 等），
        // 任何异常一律视为不合规，fail-closed。
        try
        {
            c.ValidateBaseUrl();
        }
        catch (Exception)
        {
            return false;
        }
        return IsOfficialBailianBaseUrl(c.BaseUrl);
    }

    /// <summary>百炼官方 https 默认域名端口（authority 前缀，无显式端口）。</summary>
    private const string OfficialBailianOrigin = "https://dashscope.aliyuncs.com";

    // 前缀 + 边界字符双重比对（原始文本 Ordinal，不经 Uri 归一化）：
    //   * "https://dashscope.aliyuncs.com"      → 合规（官方根）。
    //   * "https://dashscope.aliyuncs.com/..."  → 合规（官方路径）。
    //   * "...:443"、"...:8443"                 → 拒绝（显式端口，即便等于默认值）。
    //   * userInfo（@）、query（?）、fragment（#）、后缀伪装域
    //     （...com.evil.com）、大小写变体 → 全部拒绝。
    private static bool IsOfficialBailianBaseUrl(string baseUrl)
    {
        if (string.IsNullOrEmpty(baseUrl)) { return false; }
        if (!baseUrl.StartsWith(OfficialBailianOrigin, StringComparison.Ordinal)) { return false; }
        if (baseUrl.Length == OfficialBailianOrigin.Length) { return true; }
        return baseUrl[OfficialBailianOrigin.Length] == '/';
    }

    // ------------------------------------------------------------------
    //  合成 1 秒静音 WAV（44 字节 RIFF 头 + 32 000 字节零 PCM）。
    // ------------------------------------------------------------------
    private static byte[] BuildSilenceWav()
    {
        byte[] wav = new byte[WavHeaderSize + PcmBytes];

        // RIFF header
        wav[0] = (byte)'R'; wav[1] = (byte)'I'; wav[2] = (byte)'F'; wav[3] = (byte)'F';
        WriteInt32(wav, 4, 36 + PcmBytes);
        wav[8] = (byte)'W'; wav[9] = (byte)'A'; wav[10] = (byte)'V'; wav[11] = (byte)'E';

        // fmt 子块
        wav[12] = (byte)'f'; wav[13] = (byte)'m'; wav[14] = (byte)'t'; wav[15] = (byte)' ';
        WriteInt32(wav, 16, 16);                   // 子块大小
        WriteInt16(wav, 20, 1);                    // PCM 格式
        WriteInt16(wav, 22, Channels);
        WriteInt32(wav, 24, SampleRate);
        WriteInt32(wav, 28, SampleRate * Channels * (BitsPerSample / 8)); // 字节率
        WriteInt16(wav, 32, Channels * (BitsPerSample / 8));              // 块对齐
        WriteInt16(wav, 34, BitsPerSample);

        // data 子块
        wav[36] = (byte)'d'; wav[37] = (byte)'a'; wav[38] = (byte)'t'; wav[39] = (byte)'a';
        WriteInt32(wav, 40, PcmBytes);
        // PCM 区域已为零（静音），无需额外写入。

        return wav;
    }

    private static void WriteInt16(byte[] target, int offset, int value)
    {
        target[offset]     = (byte)value;
        target[offset + 1] = (byte)(value >> 8);
    }

    private static void WriteInt32(byte[] target, int offset, int value)
    {
        target[offset]     = (byte)value;
        target[offset + 1] = (byte)(value >> 8);
        target[offset + 2] = (byte)(value >> 16);
        target[offset + 3] = (byte)(value >> 24);
    }

    // ------------------------------------------------------------------
    //  失败分类：仅使用白名单 HTTP 状态码与固定说明，不回显异常原文。
    // ------------------------------------------------------------------
    private static string ClassifyFailure(Exception ex)
    {
        if (ex == null) { return "未知异常"; }

        // 本地参数/配置校验失败（密钥未配置、BaseUrl 非法等）：非网络
        // 问题，单独分类，不再误报为「连接失败」。
        if (ex is ArgumentException) { return "配置无效"; }

        // 直接识别 AsrTimeoutException（优先级高于通用 AsrException）。
        if (ex is Recognition.AsrTimeoutException)
        {
            return "请求超时";
        }

        // 直接读取 AsrException.Status（int?），无需反射。
        Recognition.AsrException asrEx = ex as Recognition.AsrException;
        int? status = (asrEx != null) ? asrEx.Status : (int?)null;

        if (status.HasValue)
        {
            switch (status.Value)
            {
                case 401: return "密钥无效";
                case 403: return "无权访问";
                case 429: return "请求限流或额度不足";
                case 500: return "服务端错误";
                case 502: return "网关错误";
                case 503: return "服务暂不可用";
                case 504: return "网关超时";
                default:
                    if (status.Value >= 400 && status.Value < 500)
                    {
                        return "客户端错误";
                    }
                    if (status.Value >= 500)
                    {
                        return "服务端错误";
                    }
                    return "请求失败";
            }
        }

        // 无状态码：区分超时与其他连接失败。
        if (ex is TimeoutException)
        {
            return "请求超时";
        }
        if (ex.InnerException is TimeoutException)
        {
            return "请求超时";
        }
        return "连接失败";
    }

    /// <summary>安全取 Id，null 时返回 "(null)"。</summary>
    private static string SafeId(string id)
    {
        return string.IsNullOrEmpty(id) ? "(null)" : id;
    }
}
