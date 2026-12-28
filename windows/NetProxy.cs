// ============================================================================
//  NetProxy.cs —— 统一网络代理配置（直连默认 / 系统代理 / 自定义 HTTP(S) 代理）
//
//  目标环境：C# 5 / .NET Framework 4.8 / Windows，x64。
//  类型为全局类型（无命名空间）：public static class NetProxy。
//  与本目录 build.cmd 一同编译（引用 System.dll、System.Net.Http.dll）。
//
//  模式（Prefs.ProxyMode 持久化，null/未知一律视为 direct）：
//    * direct（默认）：HTTP 与 Live 全部直连，不读系统 / 命令行代理
//      （与旧版「始终直连」口径一致）；
//    * system：跟随系统（WinInet / WebRequest.DefaultWebProxy）代理；
//    * custom：用户自填 http(s)://主机[:端口]，HTTP 与 Live 共用。
//
//  覆盖面：
//    * HTTP：Recognition / Correction / ModelProbe 的共享 HttpClient 经
//      Acquire 惰性创建；代理配置变更（纪元号推进）时下一次获取即按新
//      配置重建，旧实例不主动 Dispose（在途请求持引用可继续完成，空闲
//      连接由 ServicePointManager 空闲超时回收），配置未变时同一实例
//      复用、连接池照常共享；
//    * Live：AliLive 建连前对本会话 ClientWebSocketOptions 应用当前
//      配置（wss 经 HTTP(S) 代理 CONNECT 隧道承托）；每个会话按建连
//      时刻的配置取值，设置保存后下一次听写即生效。
//
//  安全面：
//    * custom 地址仅接受 http/https 绝对 URL（校验复用 Prefs.ValidateProxyUrl，
//      与设置窗口同一口径），禁止 userInfo / query / fragment / 路径 / '@'
//      与 0 端口（防代理地址夹带凭据或路径注入）；地址无效时 fail-safe
//      降级直连（Describe 如实标注），不阻断听写主流程；
//    * 代理不携带凭据（匿名代理）；bypassOnLocal=true：本地 / 回环地址
//      不经代理，回环自建渠道（如 127.0.0.1 测试端点）保持直连可达。
//
//  用法：
//      NetProxy.ConfigureFrom(prefs);            // 启动 / 设置保存后同步
//      NetProxy.Configure(mode, url);            // 设置窗口内预览（未保存值）
//      NetProxy.Apply(handler);                  // HttpClientHandler 建链时
//      NetProxy.Apply(socket.Options);           // ClientWebSocket 建连前
//      client = NetProxy.Acquire(ref cache, ref stamp, factory);   // HTTP 客户端
// ============================================================================

using System;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;

/// <summary>
/// 统一网络代理配置：直连（默认）/ 系统 / 自定义 HTTP(S) 代理，覆盖 HTTP
/// 客户端与 Live WebSocket。Configure 后按纪元号惰性重建 HTTP 客户端，
/// 旧实例交给 GC（在途请求不受影响）。
/// </summary>
public static class NetProxy
{
    // ---------- 模式常量（Prefs.ProxyMode 取值；顺序即设置下拉序） ----------
    public const string ModeDirect = "direct";
    public const string ModeSystem = "system";
    public const string ModeCustom = "custom";

    /// <summary>模式 id 表（顺序即设置下拉序）。</summary>
    public static readonly string[] Modes = new string[]
        { ModeDirect, ModeSystem, ModeCustom };

    /// <summary>模式中文标签（顺序与 Modes 一致）。</summary>
    public static readonly string[] ModeLabels = new string[]
        { "直连（默认）", "系统代理", "自定义代理" };

    // ---------- 当前配置（锁内读写；epoch 每次实质变更 +1） ----------
    private static readonly object Sync = new object();
    private static string mode = ModeDirect;
    private static string customUrl = "";
    private static int epoch = 1;

    /// <summary>当前模式（已归一化：direct/system/custom）。</summary>
    public static string Mode
    {
        get { lock (Sync) { return mode; } }
    }

    /// <summary>当前自定义代理地址（已 Trim；非 custom 模式仅为暂存）。</summary>
    public static string CustomUrl
    {
        get { lock (Sync) { return customUrl; } }
    }

    /// <summary>
    /// 归一化模式：null / 空白 / 未知值一律 direct；大小写与首尾空白容忍。
    /// </summary>
    public static string NormalizeMode(string value)
    {
        if (string.IsNullOrEmpty(value)) { return ModeDirect; }
        string token = value.Trim().ToLowerInvariant();
        if (token == ModeSystem) { return ModeSystem; }
        if (token == ModeCustom) { return ModeCustom; }
        return ModeDirect;
    }

    /// <summary>是否为已知模式 id（精确匹配，不做归一化）。</summary>
    public static bool IsKnownMode(string value)
    {
        return value == ModeDirect || value == ModeSystem || value == ModeCustom;
    }

    /// <summary>
    /// 更新全局代理配置。mode 归一化后存入；url 仅 Trim。归一化结果与当前
    /// 一致时不推进纪元号（幂等，供设置窗口逐键预览高频调用）。
    /// </summary>
    public static void Configure(string proxyMode, string proxyUrl)
    {
        string nextMode = NormalizeMode(proxyMode);
        string nextUrl = proxyUrl == null ? "" : proxyUrl.Trim();
        lock (Sync)
        {
            if (mode == nextMode && customUrl == nextUrl) { return; }
            mode = nextMode;
            customUrl = nextUrl;
            epoch++;
        }
    }

    /// <summary>
    /// 从 Prefs 同步配置：null 视为直连默认（Prefs.ProxyMode 本身可为 null）。
    /// </summary>
    public static void ConfigureFrom(Prefs prefs)
    {
        if (prefs == null) { Configure(ModeDirect, null); return; }
        Configure(prefs.ProxyMode, prefs.ProxyUrl);
    }

    /// <summary>
    /// 校验自定义代理地址：复用 Prefs.ValidateProxyUrl（与设置窗口保存前
    /// 校验同一口径，杜绝两处规则漂移）——仅 http/https 绝对 URL、主机非
    /// 空、不带路径与 '@'、端口非 0，禁 userInfo / query / fragment。合法
    /// 返回 null；非法返回中文错误说明（供界面直接展示）。端口可省略
    /// （按方案默认端口）。
    /// </summary>
    public static string ValidateCustomUrl(string url)
    {
        return Prefs.ValidateProxyUrl(url);
    }

    /// <summary>
    /// 当前生效模式的人类可读描述（设置徽标 / 诊断用）：direct → “直连”；
    /// system → “系统代理”；custom 合法 → “自定义代理 主机:端口”；
    /// custom 非法 → “自定义代理（地址无效，当前直连）”。
    /// </summary>
    public static string Describe()
    {
        string currentMode;
        lock (Sync) { currentMode = mode; }
        if (currentMode == ModeSystem) { return "系统代理"; }
        if (currentMode == ModeCustom)
        {
            Uri uri;
            if (TryCustomUri(out uri)) { return "自定义代理 " + uri.Authority; }
            return "自定义代理（地址无效，当前直连）";
        }
        return "直连";
    }

    // ---------- 应用到 HTTP / WebSocket ----------

    /// <summary>
    /// 应用到 HttpClientHandler（各模块 CreateSharedClient 内调用）：
    /// direct 关代理；system 用 WebRequest.DefaultWebProxy；custom 用
    /// 自填地址（bypassOnLocal=true）；custom 地址无效时 fail-safe 直连。
    /// </summary>
    public static void Apply(HttpClientHandler handler)
    {
        if (handler == null) { return; }
        string currentMode;
        lock (Sync) { currentMode = mode; }
        if (currentMode == ModeCustom)
        {
            Uri uri;
            if (TryCustomUri(out uri))
            {
                handler.UseProxy = true;
                handler.Proxy = new WebProxy(uri, true);
                return;
            }
            // 自定义地址无效：降级直连（fail-safe），不阻断请求
        }
        else if (currentMode == ModeSystem)
        {
            handler.UseProxy = true;
            handler.Proxy = WebRequest.DefaultWebProxy;
            return;
        }
        handler.UseProxy = false;
        handler.Proxy = null;
    }

    /// <summary>
    /// 应用到 ClientWebSocketOptions（AliLive 建连前调用）：direct 置空
    /// WebProxy（明确禁用，不落系统默认）；system 显式取系统代理；custom
    /// 用自填地址；地址无效 fail-safe 直连。
    /// </summary>
    public static void Apply(ClientWebSocketOptions options)
    {
        if (options == null) { return; }
        string currentMode;
        lock (Sync) { currentMode = mode; }
        if (currentMode == ModeCustom)
        {
            Uri uri;
            if (TryCustomUri(out uri))
            {
                options.Proxy = new WebProxy(uri, true);
                return;
            }
        }
        else if (currentMode == ModeSystem)
        {
            options.Proxy = WebRequest.DefaultWebProxy;
            return;
        }
        options.Proxy = new WebProxy();   // 空 WebProxy = 不经任何代理（直连）
    }

    /// <summary>
    /// HTTP 共享客户端缓存获取：配置纪元号未变时复用缓存实例（连接池共享、
    /// 可并发）；已变时调用 factory 按当前配置重建并替换缓存。旧实例不
    /// Dispose（在途请求持引用继续完成，空闲连接由 ServicePointManager
    /// 空闲超时回收）。factory 在锁内执行（Monitor 可重入，Apply 的取值
    /// 无死锁）。
    /// </summary>
    public static HttpClient Acquire(ref HttpClient cached, ref int stamp,
        Func<HttpClient> factory)
    {
        if (factory == null) { throw new ArgumentNullException("factory"); }
        lock (Sync)
        {
            HttpClient client = cached;
            if (client != null && stamp == epoch) { return client; }
            client = factory();
            cached = client;
            stamp = epoch;
            return client;
        }
    }

    // ---------- 内部：自定义地址解析 ----------

    // 取当前自定义地址并解析为合法 Uri；空 / 非法一律 false（调用方降级直连）。
    private static bool TryCustomUri(out Uri uri)
    {
        uri = null;
        string url;
        lock (Sync) { url = customUrl; }
        if (string.IsNullOrEmpty(url)) { return false; }
        if (ValidateCustomUrl(url) != null) { return false; }
        try { uri = new Uri(url.Trim()); return true; }
        catch (Exception) { return false; }
    }
}
