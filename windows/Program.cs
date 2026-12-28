using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

// ============================================================================
//  Program.cs —— 墨流听写 Windows 版主程序（托盘 + 全局按键 + 上屏）
//
//  目标环境：C# 5 / .NET Framework 4.x / x64（与 build.cmd 一致）。
//  类型为全局类型（无命名空间）：internal sealed class Program，全局单例
//  Program.Instance；入口为 [STAThread] 静态 Main（check.ps1 依赖此入口）。
//
//  依赖的接口（均无命名空间）：
//    Settings.Load() / Settings.Sf / Settings.Ds / Settings.Edit() /
//        Settings.ShowStats(stats):void 展示统计窗口                （Settings.cs）
//    Microphone : IDisposable，实例 Start() / Stop():byte[] / Level:float /
//        Rhythm:float / Accent:float，另有静态 HasSpeech(wav):bool（Microphone.cs）
//    Timing.Record(status, totalMs, releaseMs) / Timing.Summary()     （Timing.cs）
//    Recognition.RunChain(wav, main, backup, backup2, ct):Task<string>（Recognition.cs；
//        wav 即 Microphone.Stop() 返回的完整 WAV 字节；main/backup 为 Prefs
//        快照的 Channel（含 openai/groq/custom 兼容转写）；ct 为退出取消令牌）
//    VoiceHud：状态浮窗（VoiceHud.cs）。实例方法 Listening(IntPtr 目标窗口,
//        Func<float> 实时电平, Func<float> 节奏, Func<float> 重音) 开录显示、
//        Thinking() 已提交等待、
//        Result(string, bool) 简短结果、Quiet() 静默散墨淡出（静音/空白）、
//        Dismiss() 立即隐藏；本文件持有单个
//        实例复用、全部仅 UI 线程调用、退出时释放。
//    AliLive：百炼 Message Live 流式识别（AliLive.cs）。构造即后台建连；Push
//        (pcm) 直发 16k 单声道分片；Finish(ms) 阻塞收尾（超时/失败返 null）；
//        草稿句经构造回调送 InlineDraft 更新原输入框；Dispose 幂等可重入。
//    Correction.Apply(text, editor, hotWords, customPrompt, ct):Task<string>
//        （Correction.cs）：第三方文本修正，失败/超时回原文；Prefs.Editor
//        渠道就绪才启用，Prefs.HotWords / Prefs.CustomPrompt 经快照拼入
//        system 提示词（旧三参重载保留，语义不变）。
//    NetProxy.ConfigureFrom(prefs)（NetProxy.cs）：全局网络代理（直连默认/
//        系统/自定义 HTTP(S)）。启动读盘与每次设置保存成功后同步；识别、
//        修正、模型候选的共享 HTTP 客户端与百炼 Live 建连统一经其生效
//        （配置纪元号推进后下一次请求即按新配置重建）。
//    Visuals：Mark(int 边长, bool recording):Bitmap 托盘位图（替代旧
//        DrawIcon，HICON 生命周期仍归本文件）；Style(菜单, 快捷键, 设置,
//        统计, 退出) 统一托盘菜单视觉与结构。（Visuals.cs）
//    Dashboard：主界面（Dashboard.cs）。构造 new Dashboard(Func<string>
//        当前快捷键名, Action 快捷键设置, Action 密钥设置, Action 统计)；
//        Show/Hide 非模态显隐、RefreshView() 刷新视图、Dispose 释放；本
//        文件持有单实例，关闭=隐藏，退出统一释放。三个 Action 分别转交本
//        文件的快捷键录入弹窗、Settings.Edit 与统计窗口，面板只展示唤起。
//
//  行为（对齐 windows/README.md）：
//    * 托盘常驻；主界面（Dashboard）非模态单实例：启动即打开，托盘左键
//      唤起同一实例，“关闭”仅隐藏（退出才释放）；托盘菜单依次为：听写
//      快捷键（子菜单，标题随当前键名刷新）、密钥与浮窗、使用统计、分隔
//      线、退出听写，右键托盘弹出该菜单，视觉与结构由 Visuals.Style 统
//      一；托盘位图图标由 Visuals.Mark(32, recording) 生成，HICON 生命周
//      期仍归本文件；
//    * 推送键自定义：功能键（F1–F24）、左/右 Ctrl/Alt/Shift 单键与
//      Ctrl/Alt/Shift 组合键；托盘“听写快捷键”与主界面药丸都打开本文件
//      内的录入弹窗——按下候选、松开即确认（裸常规键拒绝、Alt+F4 与按
//      住 Win 拒绝），Esc 或失焦取消且不改变现有配置；仅空闲（未按住、
//      无进行中会话、无等待识别的会话）才允许打开；确认新键后才落盘覆
//      盖；按下、松开判定与轮询兜底统一以当前推送键主键为准，组合键按
//      下瞬间要求修饰键精确匹配（配置全按住、未配置全松开、Win 按住视
//      为不符），其它快捷键碰同键不会误触发录音；
//    * 持久化 %LOCALAPPDATA%\inkvoice\hotkey.txt：新格式单行
//      “key=<vk>:<mods>”（mods 位 1=Ctrl、2=Alt、4=Shift）；旧格式
//      “vkey=<十进制>” 继续兼容（仅认右 Ctrl/右 Alt/F8/F9/F10/F12，转
//      为无修饰单键）；缺失/损坏/越界一律回默认右 Ctrl；
//    * 自身窗口（主界面/浮窗/设置等本进程窗口）聚焦期间不录音，防止转写
//      被自动粘贴进自家窗口；每次切换推送键、关闭设置后及每条听写收尾
//      （RunAsync finally）都调用主界面 RefreshView() 刷新视图；
//    * 只认物理按键：钩子事件带注入标记（SendInput/keybd_event/低完整性
//      进程注入）时一律不作为按键来源（含 Esc 取消），事件本身仍全程
//      透传不吞键；
//    * 轮询兜底防卡键：钩子错过松键（线程卡顿或被系统临时摘除）时按物理
//      键位收尾会话并复位按住态，避免会话悬死或下次按下被当作自动重复
//      吞掉导致推送键“假死”；
//    * 按住推送键开始录音，松开后转写；短按（< 220ms）静默丢弃；提交前先
//      过本地语音门（Microphone.HasSpeech：20ms 去直流 RMS 连续能量门），
//      整段静音/弱噪/单击不上传识别、记 silence、浮窗只散墨淡出，轻声短
//      词照常提交；转写调用先在 UI 线程取设置与令牌快照、再交线程池执行，
//      用量写盘/网络初始化不阻塞消息循环，await 续体仍回 STA UI 线程上屏；
//    * 百炼 Message Live（Prefs 快照 Live 开且主路为百炼）：按下即建连，录
//      音期间 16k 单声道 PCM 直发，草稿原位更新；松键后异步定稿（约 4 秒
//      限期），失败/超时以整段 WAV 走主备兜底；文本修正后替换同一段草稿。
//    * 待识别（已提交未返回）期间不允许重录；设置窗口打开期间阻止录音；
//    * 录音中按 Esc 取消本条；识别等待中按 Esc 立即丢弃本条、隐藏浮窗并允许重录；
//    * 状态浮窗（VoiceHud）：开录即 Listening（锚定录音目标窗口、喂实时电
//      平/节奏/重音），提交转 Thinking；收场反馈——成功（“已输入。”/“已取
//      消本条。”）、空白识别结果与静音过滤只散墨淡出不显文字，仅复制与失
//      败保留一句短文案（失败 error=true）；短按 Dismiss 静默收起；等
//      待期按 Esc 后即使请求失败也不再提示；听写类气泡提示由浮窗取代，托
//      盘气泡仅留启动/未配置/开录音失败/切键/设置保存等非听写提示；
//    * 键盘钩子回调内只做轻量同步判定，开/停麦克风、计时落盘、气泡与浮窗
//      等重活一律投递消息队列（FIFO 保序）执行，避免钩子超时被系统摘除；
//    * 焦点保护：低级钩子全程透传不吞键；仅当前台窗口 == 录音开始时的前台
//      窗口且无修饰键按住时才模拟粘贴（Chromium 内联另用局部键盘输入），
//      且发送前（剪贴板就绪后）再次核对目标窗口与修饰键，Ctrl↓V↓V↑Ctrl↑
//      以单次批量 SendInput 原子注入；窗口已切换或粘贴被拦截时只写入剪
//      贴板，绝不把文本发到切换后的窗口；
//    * 粘贴后延迟恢复剪贴板（对齐 main.py paste/restore_text）：成功上屏
//      前先快照原纯文本与剪贴板序列号，1200ms 后仅当序列号未变（期间无
//      任何新复制/写入——用户、其他程序或下一次粘贴）才写回原文，绝不
//      覆盖新复制内容；仅复制（未自动粘贴）与失败路径不排恢复，识别文
//      本留在剪贴板供手动粘贴；恢复计划单槽替换，以最新一次成功粘贴为
//      准（旧计划随序列号失效自然让位）；
//    * 左右 Ctrl 按住时均只复制，避免与用户组合键冲突。
//    * 锁屏/断连遮断（对齐 main.py unlocked 门）：锁屏（SessionLock）与
//      远程/控制台断连（Remote/ConsoleDisconnect）两态独立跟踪，任一置
//      位即取消录音中与等待识别的会话（同 Esc 语义、防上屏）并拒绝新录
//      音；识别收尾（Deliver）再核一道遮断，绝不让文本到达锁屏界面或已
//      断开的会话；解锁只清锁屏态、重连只清断连态（独立恢复、互不牵
//      连），登录双清；任一恢复事件后自动请求重装键盘钩子，继续听写；
//    * Timing.Record 仅使用固定英文状态：ok / clipboard / empty / short /
//      silence / cancel / error / noconf；托盘菜单为短标题，统计经 Settings.ShowStats
//      展示 Timing.Summary() 的中文统计，设置/统计打开期间防重复开窗；
//    * 退出清理：取消在途识别、释放麦克风（录音中直接停采丢弃）、摘除键盘
//      钩子、释放状态浮窗与主界面、隐藏并释放托盘、销毁图标句柄，全部幂
//      等可重入。
// ============================================================================

internal sealed class Program
{
    // ---- 全局单例 ----
    private Program() { }

    // 短按阈值（毫秒）：不足即丢弃，对齐 Linux 版。
    private const int ShortPressMs = 220;
    private const int HookRefreshMs = 3 * 60 * 1000;
    // Live 异步定稿限期（毫秒）：超时即判失败，转整段 WAV 的 RunChain 兜底。
    private const int LiveFinishMs = 4000;
    // 成功粘贴后延迟恢复原纯文本的毫秒数（对齐 main.py 的 1200ms 恢复窗）。
    private const int ClipboardRestoreDelayMs = 1200;

    // 旧版六键白名单：仅用于读取旧格式 hotkey.txt（“vkey=十进制”）并转成
    // 新 Hotkey；新格式的可配置范围见 IsConfigurableVk，不受此白名单限制。
    private static readonly uint[] LegacyKeyVks = new uint[]
    {
        Native.VkRControl, Native.VkRMenu, Native.VkF8, Native.VkF9, Native.VkF10, Native.VkF12
    };

    // 默认推送键：右 Ctrl 单键（与旧版一致）。
    private static readonly Hotkey DefaultHotkey = new Hotkey { Vk = Native.VkRControl };
    private static readonly string HotkeyStorePath = MakeHotkeyStorePath();
    private static readonly uint OwnProcessId = Native.GetCurrentProcessId();
    public static readonly Program Instance = new Program();

    private Microphone _mic;
    private VoiceHud _hud;         // 状态浮窗：单实例复用，仅 UI 线程触碰
    private Dashboard _dashboard;  // 主界面：单实例非模态，关闭仅隐藏
    private NotifyIcon _tray;
    private ContextMenuStrip _menu;
    private ToolStripMenuItem _miSummary;
    private ToolStripMenuItem _miSettings;
    private ToolStripMenuItem _miExit;
    private ToolStripMenuItem _miPtt;        // “听写快捷键”：打开快捷键录入弹窗
    private Bitmap _bmpIdle;
    private Bitmap _bmpRec;
    private IntPtr _hiconIdle;
    private IntPtr _hiconRec;
    private Icon _iconIdle;
    private Icon _iconRec;
    private KeyboardHook _hook;
    private KeyboardMessageWindow _hookWindow;
    private readonly Stopwatch _hookAge = new Stopwatch();
    private bool _hookRefreshRequested;
    private System.Windows.Forms.Timer _poll;
    private System.Windows.Forms.Timer _clipboardTimer;  // 剪贴板延迟恢复（UI 线程，单槽单发）
    private string _clipboardRestoreText;   // 待恢复的原纯文本（null = 无待恢复）
    private uint _clipboardRestoreSeq;      // 写入识别文本时的剪贴板序列号
    private CancellationTokenSource _life;
    private SynchronizationContext _ui;   // 钩子重活投递目标（消息队列，FIFO）

    private Hotkey _hot = DefaultHotkey;  // 当前推送键（主键 + Ctrl/Alt/Shift 组合）
    private bool _holding;       // 推送键物理按住（UI 线程去自动重复）
    private bool _active;        // 按键会话进行中：从按下到松键/取消（UI 线程维护）
    private bool _settingsOpen;  // 设置窗口打开：阻止录音、防重复开窗
    private bool _statsOpen;     // 统计窗口打开：防重复开窗
    private bool _screenLocked;        // 锁屏遮断：置位即取消会话并拒绝录音/上屏（Unlock/Logon 复位）
    private bool _sessionDisconnected; // 断连遮断：远程/控制台断连（对应 Connect/Logon 复位；与锁屏独立）
    private volatile bool _down;          // 已进入退出清理
    private bool _exiting;       // Application.Exit 已发起：主界面关闭不再拦截为隐藏
    private Session _session;    // 当前按键会话（录音阶段）
    private Session _pending;    // 松键后等待停采或识别的会话（Esc 丢弃目标）
    private long _sessionId;
    private Task _micChain = Task.FromResult(0);
    private static readonly object DiagLock = new object();
    private static int _diagQueued;

    // ---- 快捷键录入弹窗（本文件内实现）状态：仅 UI 线程触碰 ----
    private bool _capturing;     // 录入弹窗打开：钩子只喂录入不开录音；防重复开窗
    private Form _capDialog;     // 录入弹窗（仅打开期间非空）
    private Label _capPreview;   // 实时预览/提示标签（弹窗内）
    private uint _capVk;         // 候选主键（0 = 尚无候选）
    private bool _capCtrl;       // 候选修饰键（主键按下时刻的快照）
    private bool _capAlt;
    private bool _capShift;
    private bool _capArmed;      // 候选合法：主键松开即确认
    private string _capHint;     // 候选非法原因（预览显示）
    private Hotkey _capChosen;   // 录入确认的新推送键
    private bool _capConfirmed;  // 弹窗以“确认”收场（否则一律视为取消）
    private bool _capClosing;    // 主动关闭放行标记（Esc/失焦/确认走此标记）

    // ------------------------------------------------------------------
    //  入口：单实例互斥 + STA WinForms 消息循环
    // ------------------------------------------------------------------
    [STAThread]
    private static void Main()
    {
        bool createdNew;
        using (Mutex single = new Mutex(true, @"Local\InkVoice.SingleInstance", out createdNew))
        {
            if (!createdNew)
            {
                return;   // 已有实例在运行
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += OnUiException;
            try
            {
                Instance.Run();
            }
            finally
            {
                Instance.Shutdown();
            }
        }
    }

    private static void OnUiException(object sender, ThreadExceptionEventArgs e)
    {
        Instance.Balloon("内部错误：" + e.Exception.Message, ToolTipIcon.Error, 3000);
    }

    // ------------------------------------------------------------------
    //  启动：装载设置 -> 首次引导 -> 钩子/托盘/兜底轮询 -> 消息循环
    // ------------------------------------------------------------------
    private void Run()
    {
        Settings.Load();
        SyncNetProxy();          // 启动读盘后立即同步：全部请求按已存代理配置生效
        _hot = LoadHotkey();     // 先定推送键再装钩子：按下/松开/轮询全部以它为准
        if (!Settings.Ready)
        {
            // 首次运行引导；取消则保持未配置，按推送键时另行提示。
            // 此时钩子尚未安装，包一层 _settingsOpen 仅作统一语义。
            _settingsOpen = true;
            try
            {
                if (Settings.Edit()) { SyncNetProxy(); }   // 保存成功：代理配置立即生效
            }
            finally { _settingsOpen = false; }
        }

        _life = new CancellationTokenSource();
        _mic = new Microphone();

        BuildTray();
        _hud = new VoiceHud();   // 状态浮窗：托盘就绪后创建，Listening 时才显示
        _dashboard = new Dashboard(GetHotkeyName, ChangeHotkey, EditSettings, ShowSummaryDialog);
        _dashboard.HudPosition = EditHudPosition;
        _dashboard.ShowMicName(Microphone.GetPreferredDevice());
        _dashboard.ChooseMic = FillMicrophones;
        UpdateStatus();
        // 主界面“关闭”仅隐藏；退出（_exiting）时放行真正关闭，由统一清理释放。
        _dashboard.FormClosing += delegate(object sender, FormClosingEventArgs e)
        {
            if (!_exiting)
            {
                e.Cancel = true;
                HideDashboard();
            }
        };
        ShowDashboard();   // 启动即打开主界面；托盘左键唤起的是同一实例
        _ui = SynchronizationContext.Current;   // 控件已创建，取 WinForms 同步上下文

        _hookWindow = new KeyboardMessageWindow(this);
        _hook = new KeyboardHook(_hookWindow.Handle);
        int error;
        if (!_hook.Install(out error))
        {
            Balloon("全局键盘钩子安装失败，程序退出（GetLastError="
                + error + "）。", ToolTipIcon.Error, 5000);
            _exiting = true;
            return;
        }
        _hookAge.Start();

        _poll = new System.Windows.Forms.Timer();
        _poll.Interval = 500;
        _poll.Tick += OnPollTick;
        _poll.Start();

        // 剪贴板延迟恢复计时：仅成功上屏后启动，单发触发（UI 线程）。
        _clipboardTimer = new System.Windows.Forms.Timer();
        _clipboardTimer.Interval = ClipboardRestoreDelayMs;
        _clipboardTimer.Tick += OnClipboardRestoreTick;

        SystemEvents.SessionEnding += OnSessionEnding;
        SystemEvents.SessionSwitch += OnSessionSwitch;

        Balloon(!Settings.Ready
            ? "已启动（未配置密钥）：点击托盘图标打开主界面设置密钥。"
            : "已启动：按住" + HotkeyName(_hot) + " 说话，松开上屏；录音中按 Esc 取消。",
            ToolTipIcon.Info, 2500);

        Application.Run();   // WinForms UI 消息循环
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        ExitApp();   // 会话结束：走统一退出清理
    }

    // 会话遮断状态转移（纯逻辑，离线测试直接覆盖）：锁屏与断连各自独立
    // 置位/复位——解锁只清锁屏态、重连只清断连态（互不牵连），登录双清
    // （新会话从零开始）；其余原因不改状态。返回当前是否处于遮断（拒绝
    // 新录音、取消在途会话、拒绝上屏）。
    internal static bool ApplySessionSwitch(ref bool locked, ref bool disconnected,
        SessionSwitchReason reason)
    {
        switch (reason)
        {
            case SessionSwitchReason.SessionLock:
                locked = true;
                break;
            case SessionSwitchReason.SessionUnlock:
                locked = false;
                break;
            case SessionSwitchReason.SessionLogon:
                locked = false;
                disconnected = false;
                break;
            case SessionSwitchReason.RemoteDisconnect:
            case SessionSwitchReason.ConsoleDisconnect:
                disconnected = true;
                break;
            case SessionSwitchReason.RemoteConnect:
            case SessionSwitchReason.ConsoleConnect:
                disconnected = false;
                break;
        }
        return locked || disconnected;
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (_down) return;
        if (_dashboard != null && _dashboard.InvokeRequired)
        {
            PostToUi(delegate { OnSessionSwitch(sender, e); });
            return;
        }
        if (ApplySessionSwitch(ref _screenLocked, ref _sessionDisconnected, e.Reason))
        {
            _holding = false;
            CancelCurrent();
            DismissHud();
        }
        else
        {
            _hookRefreshRequested = true;
            RefreshHookIfIdle();
        }
        UpdateStatus();
    }

    private bool Blocked { get { return _screenLocked || _sessionDisconnected; } }

    private void RefreshHookIfIdle()
    {
        if (_holding || _active || _pending != null || _capturing) { return; }
        if (!_hookRefreshRequested && _hookAge.ElapsedMilliseconds < HookRefreshMs) { return; }

        int reason = _hookRefreshRequested ? 2 : 1;
        int error;
        _hookRefreshRequested = !_hook.Reinstall(reason) && !_hook.Install(out error);
        _hookAge.Restart();
    }

    // 统一退出入口：先置 _exiting（放行主界面“关闭=隐藏”的拦截，防止
    // Application.Exit 被窗体取消挡住），再停消息循环；Main 的 finally 随后
    // 走 Shutdown 做幂等清理。
    private void ExitApp()
    {
        _exiting = true;
        Application.Exit();
    }

    // ------------------------------------------------------------------
    //  按键状态和会话转换仅在 UI 线程处理。
    // ------------------------------------------------------------------
    private void CancelCurrent()
    {
        if (_active)
        {
            Session s = _session;
            _active = false;
            _session = null;
            DoCancel(s);
        }
        if (_pending != null)
        {
            Session s = _pending;
            s.Discarded = true;
            _pending = null;
            DismissHud();
            CancelDraft(s);
            DisposePendingLive(s);
            s.CancelSource.Cancel();
            long elapsed = s.ElapsedMs;
            Timing.Record("cancel", elapsed, elapsed - s.ReleaseElapsedMs);
            RefreshDashboard();
            Diag("recognition session=" + s.Id + " status=discarded elapsed_ms="
                + (elapsed - s.ReleaseElapsedMs));
        }
        UpdateStatus();
    }

    private void OnKeyDown(uint vk, int tick, IntPtr targetWnd, Modifiers modifiers)
    {
        if (Blocked) return;
        if (_capturing)
        {
            OnCaptureKeyDown(vk, modifiers);
            return;
        }
        if (vk == Native.VkEscape)
        {
            CancelCurrent();
            return;
        }
        if (vk != _hot.Vk || _holding) { return; }
        _holding = true;
        string rejection = null;
        if (!ModsMatch(modifiers)) { rejection = "modifiers"; }
        else if (_active) { rejection = "active"; }
        else if (_settingsOpen || _statsOpen) { rejection = "settings"; }
        else if (_pending != null)
        {
            long waitMs = unchecked((uint)(tick - _pending.ReleaseTick));
            if (waitMs > 30000)
            {
                Session stale = _pending;
                stale.Discarded = true;
                _pending = null;
                CancelDraft(stale);
                try { stale.CancelSource.Cancel(); } catch { }
                DisposePendingLive(stale);
                Diag("pending watchdog reset session=" + stale.Id + " wait_ms=" + waitMs);
            }
            else
            {
                rejection = "pending";
            }
        }
        else if (IsOwnForeground(targetWnd)) { rejection = "own_window"; }
        if (rejection != null)
        {
            Diag("key rejected=" + rejection);
            // “settings”拦截改为静默：不提示、不唤起弹窗、不置顶、不抢
            // 前台焦点，推送键被直接吞掉；托盘菜单的显式唤起仍走
            // BringActiveModalToFront，不受影响。
            if (rejection == "pending")
            {
                HudThinking();
            }
            return;
        }

        Session session = new Session(++_sessionId, tick, targetWnd);
        _session = session;
        _active = true;
        DoBegin(session);
        UpdateStatus();
    }

    private void OnKeyUp(uint vk, int tick)
    {
        if (_capturing)
        {
            OnCaptureKeyUp(vk);
            return;
        }

        if (vk == _hot.Vk) { ReleaseHotkey(tick); }
    }

    private void ReleaseHotkey(int tick)
    {
        _holding = false;
        if (!_active) { return; }

        Session s = _session;
        s.ReleaseElapsedMs = s.ElapsedAt(tick);
        s.ReleaseTick = tick;
        s.ShortReleased = s.ReleaseElapsedMs < ShortPressMs;
        if (!s.ShortReleased) { _pending = s; }
        _session = null;
        _active = false;
        DoFinish(s);
        UpdateStatus();
    }

    // 漏收松键时按物理键位收尾；同步补齐启动前或漏收的修饰键。
    private void OnPollTick(object sender, EventArgs e)
    {
        _hook.SyncModifiers();
        // Chrome 局部输入批次会抬起用户按住的单侧 Ctrl（抬起→分块键入→
        // 就在 Ctrl 抬起窗口内写后核对→按物理位图恢复，见
        // InlineDraft.Flush）：异步键态
        // 在窗口内见"松开"。按住态的松键兜底在键位前后各采样一次（批次
        // 标记+物理键位），两次均见非批次且松开才收尾——批次恰在两次采样
        // 之间收尾时，恢复注入已把键态放回按下，第二次采样即纠正；真实
        // 物理松键仍由钩子松键事件（注入事件带 LLKHF_INJECTED 已被过滤）
        // 即时收尾。
        if (_holding && !InlineDraft.InjectingBatch && !IsDown(_hot.Vk)
            && !InlineDraft.InjectingBatch && !IsDown(_hot.Vk))
        {
            ReleaseHotkey(Environment.TickCount);
        }
        RefreshHookIfIdle();
    }

    private void PostToUi(SendOrPostCallback work)
    {
        SynchronizationContext ctx = _ui;
        if (_down || ctx == null) { return; }
        try { ctx.Post(work, null); }
        catch (InvalidOperationException) { }   // UI 已关闭
    }

    // 入队只在 UI 线程，设备操作则按原顺序在工作线程执行。
    private void EnqueueMic(Action work)
    {
        _micChain = _micChain.ContinueWith(delegate { work(); },
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private static void LogMicrophone(Session s, string action, Stopwatch clock, byte[] wav, Exception error)
    {
        Diag("mic session=" + s.Id + " action=" + action + " elapsed_ms=" + clock.ElapsedMilliseconds
            + " wav_bytes=" + (wav == null ? 0 : wav.Length) + DiagError(error));
    }

    private static string DiagError(Exception error)
    {
        if (error == null) { return ""; }
        // 仅记录异常类型及数值错误码。异常消息可能包含服务端响应或密钥。
        Recognition.AsrException asr = error as Recognition.AsrException;
        string detail = " error=" + error.GetType().Name;
        if (asr != null && asr.Status.HasValue) { detail += " http=" + asr.Status.Value; }
        return detail;
    }

    private static void Diag(string entry)
    {
        if (Interlocked.Increment(ref _diagQueued) > 32)
        {
            Interlocked.Decrement(ref _diagQueued);
            return;
        }
        try
        {
            if (ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string when = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
                    byte[] line = Encoding.UTF8.GetBytes(when + " " + entry + Environment.NewLine);
                    lock (DiagLock)
                    {
                        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                            "inkvoice");
                        Directory.CreateDirectory(dir);
                        using (FileStream log = File.Open(Path.Combine(dir, "diag.log"),
                            FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read))
                        {
                            if (log.Length + line.Length > 128 * 1024) { log.SetLength(0); }
                            log.Seek(0, SeekOrigin.End);
                            log.Write(line, 0, line.Length);
                        }
                    }
                }
                catch { }
                finally { Interlocked.Decrement(ref _diagQueued); }
            })) { return; }
        }
        catch { }
        Interlocked.Decrement(ref _diagQueued);
    }

    private void DoBegin(Session s)
    {
        if (!Settings.Ready)
        {
            _active = false;
            _session = null;
            Diag("key rejected=unconfigured");
            Timing.Record("noconf", s.ElapsedMs, 0);
            Balloon("未配置密钥：点击托盘图标打开主界面设置密钥。", ToolTipIcon.Warning, 2500);
            return;
        }
        // Live 在按下时绑定原输入框，不等首条识别结果到达后再找焦点。
        // finalsOnly=true：听写期只上屏确认句（定稿合并、严格单调追加），
        // 约 200ms 一变的易变草稿绝不回调——Ctrl 按住期零回删，注入频次
        // 降约一个数量级。
        Snapshot snap = TakeSnapshot();
        s.Snap = snap;   // 会话内唯一快照：RunAsync 复用，不再二次取
        AliLive live = null;
        if (snap != null && snap.Live && snap.Main != null
            && Capability.SupportsLive(snap.Main) && !string.IsNullOrEmpty(snap.Main.Key))
        {
            s.Draft = new InlineDraft(s.TargetWnd);
            live = new AliLive(snap.Main.Key, snap.Workspace, snap.Polish,
                delegate(string draft) { OnLiveDraft(s, draft); }, true);
            s.Live = live;
        }
        EnqueueMic(delegate
        {
            if (_down || s.Cancelled || s.ShortReleased || s.Discarded)
            {
                DisposeSessionLive(s);   // 开录前已取消/短按/丢弃：防直接 return 泄漏
                return;
            }
            // 流式挂接先于 Start：Live 直发不漏首块；非 Live 会话显式清挂。
            if (live != null)
            {
                _mic.SetStreamSink(delegate(byte[] pcm) { PushLive(s, pcm); });
            }
            else
            {
                _mic.SetStreamSink(null);
            }
            Stopwatch clock = Stopwatch.StartNew();
            try
            {
                _mic.Start();
                s.Started = true;
                LogMicrophone(s, "start", clock, null, null);
            }
            catch (Exception ex)
            {
                _mic.SetStreamSink(null);
                LogMicrophone(s, "start", clock, null, ex);
                DisposeSessionLive(s);
                PostToUi(delegate { OnBeginFailed(s, ex); });
            }
        });
        SetIcon(true);
        HudListening(s.TargetWnd, () => _mic.Level, () => _mic.Rhythm, () => _mic.Accent);
    }

    private bool IsPending(Session s)
    {
        return !_down && !Blocked && !s.Discarded && _pending != null && _pending.Id == s.Id
            && _sessionId == s.Id;
    }

    private void OnBeginFailed(Session s, Exception ex)
    {
        if (_down || _sessionId != s.Id) { return; }
        if (_session != null && _session.Id == s.Id)
        {
            _active = false;
            _session = null;
        }
        else if (IsPending(s))
        {
            _pending = null;
        }
        else { return; }

        SetIcon(false);
        Timing.Record("error", s.ElapsedMs, 0);
        HudResult("无法开始录音：" + ex.Message, true);
        Balloon("无法开始录音：" + ex.Message, ToolTipIcon.Error, 3000);
        RefreshDashboard();
        DisposeSessionLive(s);   // 开录失败：Live 会话就地回收
        CancelDraft(s);
    }

    private void DoCancel(Session s)
    {
        s.Cancelled = true;
        EnqueueMic(delegate
        {
            try { StopMicrophone(s); }
            catch { }
            finally { DisposeSessionLive(s); }
        });
        SetIcon(false);
        Timing.Record("cancel", s.ElapsedMs, 0);
        HudResult("已取消本条。", false);
        CancelDraft(s);
    }

    private void DoFinish(Session s)
    {
        EnqueueMic(delegate
        {
            if (!s.Started)
            {
                DisposeSessionLive(s);
                if (!s.ShortReleased && !s.Cancelled && !s.Discarded)
                {
                    PostToUi(delegate
                    {
                        if (!IsPending(s)) { return; }
                        _pending = null;
                        DismissHud();
                        CancelDraft(s);
                        RefreshDashboard();
                    });
                }
                return;
            }   // 开录失败由 OnBeginFailed 收尾
            byte[] wav;
            bool hasSpeech;
            try
            {
                wav = StopMicrophone(s);
                if (s.ShortReleased || s.Discarded)
                {
                    DisposeSessionLive(s);   // 短按/已丢弃：Live 会话就地回收
                    return;
                }
                hasSpeech = wav != null && wav.Length > 44 && Microphone.HasSpeech(wav);
            }
            catch (Exception ex)
            {
                DisposeSessionLive(s);
                PostToUi(delegate
                {
                    if (!IsPending(s)) { return; }
                    CancelDraft(s);
                    _pending = null;
                    long elapsed = s.ElapsedMs;
                    Timing.Record("error", elapsed, elapsed - s.ReleaseElapsedMs);
                    HudResult("结束录音失败：" + ex.Message, true);
                    RefreshDashboard();
                });
                return;
            }
            PostToUi(delegate { Submit(s, wav, hasSpeech); });
        });
        SetIcon(false);
        if (s.ShortReleased)
        {
            Timing.Record("short", s.ReleaseElapsedMs, 0);
            DismissHud();
            CancelDraft(s);
        }
    }

    // 仅串行麦克风队列调用，旧会话也必须释放自己打开的设备。
    private byte[] StopMicrophone(Session s)
    {
        if (!s.Started) { return null; }
        s.Started = false;
        Stopwatch clock = Stopwatch.StartNew();
        try
        {
            byte[] wav = _mic.Stop();
            // StopCore 已等采集泵线程退出：此刻起不再有流式回调，解除挂接
            // 防止旧会话残余分片串入下一会话。
            _mic.SetStreamSink(null);
            LogMicrophone(s, "stop", clock, wav, null);
            return wav;
        }
        catch (Exception ex)
        {
            _mic.SetStreamSink(null);
            LogMicrophone(s, "stop", clock, null, ex);
            throw;
        }
    }

    private void Submit(Session s, byte[] wav, bool hasSpeech)
    {
        if (!IsPending(s)) { return; }
        if (s.Live != null)
        {
            // Live 会话豁免本机静音门（音频已实时上送），直接异步定稿。
            HudThinking();
            RunAsync(s, wav);
            return;
        }
        if (wav == null || wav.Length <= 44)
        {
            _pending = null;
            long elapsed = s.ElapsedMs;
            Timing.Record("empty", elapsed, elapsed - s.ReleaseElapsedMs);
            Diag("recognition session=" + s.Id + " status=empty_pcm elapsed_ms="
                + (elapsed - s.ReleaseElapsedMs));
            HudResult("未录到声音，请检查麦克风权限或设备。", true);
            RefreshDashboard();
            return;
        }
        // 保留本地语音门：静音、弱噪和单击只散墨淡出。
        if (!hasSpeech)
        {
            _pending = null;
            UpdateStatus();
            long elapsed = s.ElapsedMs;
            Timing.Record("silence", elapsed, 0);
            Diag("recognition session=" + s.Id + " status=silence elapsed_ms="
                + (elapsed - s.ReleaseElapsedMs));
            HudQuiet();
            return;
        }
        HudThinking();
        RunAsync(s, wav);
    }

    // ------------------------------------------------------------------
    //  Prefs 快照（UI 线程一次取全，会话内不再读取可变设置）
    // ------------------------------------------------------------------
    private sealed class Snapshot
    {
        public Channel Main;      // 主听写渠道（克隆副本）
        public Channel Backup;    // 备用渠道；null = 备用禁用
        public Channel Backup2;
        public Channel Editor;    // 文本修正渠道；null = 修正关闭
        public string Workspace;  // 百炼工作空间
        public bool Polish;       // Live 润色（去口语废话）
        public bool Live;         // Message Live 开关
        public string HotWords;      // 修正热词（Prefs.HotWords，Trim 后；空=不启用）
        public string CustomPrompt;  // 自定义修正提示词（Prefs.CustomPrompt，Trim 后；空=不启用）
    }

    // 读取当前 Prefs 并克隆渠道：备用/修正渠道仅在密钥就绪时纳入（缺失时
    // 静默禁用，避免无效渠道把整次识别打成参数异常）；主路原样交付，密钥
    // 缺失由 RunChain/AliLive 各自报错。Current 缺失返回 null（调用方按错
    // 误收场）。
    private static Snapshot TakeSnapshot()
    {
        Prefs prefs = Settings.Current;
        if (prefs == null || prefs.Main == null) { return null; }
        Snapshot snap = new Snapshot();
        snap.Main = prefs.Main.Clone();
        snap.Backup = KeyReady(prefs.Backup) ? prefs.Backup.Clone() : null;
        snap.Backup2 = KeyReady(prefs.Backup2) ? prefs.Backup2.Clone() : null;
        snap.Editor = KeyReady(prefs.Editor) ? prefs.Editor.Clone() : null;
        snap.Workspace = prefs.Workspace == null ? "" : prefs.Workspace.Trim();
        snap.Polish = prefs.Polish;
        snap.Live = prefs.Live;
        snap.HotWords = prefs.HotWords == null ? "" : prefs.HotWords.Trim();
        snap.CustomPrompt = prefs.CustomPrompt == null ? "" : prefs.CustomPrompt.Trim();
        return snap;
    }

    private static bool KeyReady(Channel channel)
    {
        return channel != null && channel.Key != null && channel.Key.Trim().Length > 0;
    }

    // 同步网络代理配置：启动读盘后与每次设置保存成功后调用（Settings.Edit
    // 内部已把保存结果写回 Current）。Configure 幂等：配置未变时不推进
    // 纪元号；变更后下一次 HTTP 请求 / Live 建连即按新配置生效。
    private static void SyncNetProxy()
    {
        NetProxy.ConfigureFrom(Settings.Current);
    }

    // ------------------------------------------------------------------
    //  Live 直发 / 内联草稿 / 会话级回收
    // ------------------------------------------------------------------
    // Live 分片直发：采集泵线程调用；会话取消/短按/丢弃后静默停发。
    private void PushLive(Session s, byte[] pcm)
    {
        AliLive live = s.Live;
        if (live == null || pcm == null || pcm.Length == 0) { return; }
        if (s.Cancelled || s.Discarded || s.ShortReleased) { return; }
        try { live.Push(pcm); } catch { }
    }

    // 松键后不再接受草稿，避免收尾消息覆盖整段回退或文本修正的结果。
    private void OnLiveDraft(Session s, string draft)
    {
        if (_down || s.Cancelled || s.Discarded || draft == null) return;
        PostToUi(delegate
        {
            if (_down || Blocked || _session != s || s.Cancelled || s.Discarded
                || s.ElapsedMs < ShortPressMs || s.Draft == null) return;
            s.Draft.UpdateAsync(draft, false);
            s.LiveDrafts++;
        });
    }

    private void CancelDraft(Session s, bool rollback = true)
    {
        if (s != null && s.Draft != null) s.Draft.Cancel(rollback && !Blocked && !_down);
    }

    // 会话级 Live 实例回收（幂等）：串行麦克风队列或退出清理线程调用。
    private static void DisposeSessionLive(Session s)
    {
        if (s == null) { return; }
        AliLive live = s.Live;
        s.Live = null;
        if (live != null) { try { live.Dispose(); } catch { } }
    }

    // 退出清理：掐断在途会话的 Live（放到线程池异步 Dispose，不阻塞麦克风队列）。
    private void DisposePendingLive(Session s)
    {
        AliLive live = s == null ? null : s.Live;
        if (live == null) { return; }
        s.Live = null;
        ThreadPool.QueueUserWorkItem(delegate { try { live.Dispose(); } catch { } });
    }

    // Live 会话用量入账（对齐 README「Message Live 请求同样计入对应平台」）：
    // 按整段 WAV 秒数向上取整；入账绝不外抛、不影响主流程。
    private static void RecordLiveUsage(Snapshot snap, byte[] wav)
    {
        try
        {
            if (snap == null || snap.Main == null || string.IsNullOrEmpty(snap.Main.Key)) { return; }
            long seconds = wav == null || wav.Length <= 44 ? 0 : (wav.Length - 44 + 31999) / 32000;
            Usage.Record(snap.Main.Key, "bailian", seconds);
        }
        catch { }
    }

    // ------------------------------------------------------------------
    //  转写主线（await 续体回到 STA UI 线程，只有当前会话可以更新窗体或
    //  上屏）：
    //    * 快照：入口（UI 线程）一次取全 Prefs，识别/修正全程同一份配置；
    //    * Live：先异步定稿（线程池等待不阻塞消息循环），失败/超时才以整
    //      段 WAV 走 RunChain 主备兜底；
    //    * 修正：结果非空且快照含 Editor 渠道时再跑一次 Correction；
    //    * 防串：每次 await 之后重验 IsPending——被 Esc 丢弃或退出清理的
    //      旧会话绝不二次上屏、不重复记统计；定稿/兜底/修正一票到底。
    // ------------------------------------------------------------------
    // 会话令牌（Esc 丢弃即取消）与程序生命周期令牌的联合源。调用方
    // （RunAsync）须保存返回源并在转写收尾的 finally 里 Dispose——链接源
    // 在 _life.Token 上挂有注册，不释放会随每个会话在 _life（存活整个进程）
    // 上累积长期引用。_life 已释放（退出期防御）时返回 null，调用方回退
    // 裸 _life 令牌。
    private CancellationTokenSource CreateSessionTokenSource(Session s)
    {
        try
        {
            CancellationToken life = _life != null ? _life.Token : CancellationToken.None;
            return CancellationTokenSource.CreateLinkedTokenSource(life, s.CancelSource.Token);
        }
        catch (ObjectDisposedException)
        {
            return null;   // 防御：程序退出后 _life 已释放
        }
    }

    private async void RunAsync(Session s, byte[] wav)
    {
        // 复用 DoBegin 存入会话的快照（会话期设置窗口被阻止，配置不变）；
        // 缺失时兜底现取一次并回存。
        Snapshot snap = s.Snap;
        if (snap == null)
        {
            snap = TakeSnapshot();
            s.Snap = snap;
        }
        // 联合令牌源：Esc 丢弃 / 程序退出即取消；源本体由本会话持有，
        // finally 统一释放（见 CreateSessionTokenSource 注释）。
        CancellationTokenSource link = CreateSessionTokenSource(s);
        CancellationToken token = link != null ? link.Token
            : (_life != null ? _life.Token : CancellationToken.None);
        Stopwatch clock = Stopwatch.StartNew();
        string status = "cancel";
        string deliveryMode = "none";
        Exception error = null;
        try
        {
            if (snap == null) { throw new InvalidOperationException("设置快照不可用，请重新保存设置。"); }
            Channel main = snap.Main;
            Channel backup = snap.Backup;
            string result;
            if (s.Live != null)
            {
                AliLive live = s.Live;
                result = await Task.Run(delegate { return live.Finish(LiveFinishMs); });
                RecordLiveUsage(snap, wav);   // 请求已实发，失败亦入账
                if (!IsPending(s)) { return; }
                if (result == null)
                {
                    // 定稿失败/超时：Live 会话已就地取消，整段 RunChain 兜底。
                    if (wav == null || wav.Length <= 44)
                    {
                        throw new InvalidOperationException("录音数据不可用，Live 定稿失败。");
                    }
                    Diag("recognition session=" + s.Id + " status=live_fallback");
                    result = await Task.Run(delegate
                        { return Recognition.RunChain(wav, main, backup, snap.Backup2, token); });
                    if (!IsPending(s)) { return; }
                }
            }
            else
            {
                result = await Task.Run(delegate
                    { return Recognition.RunChain(wav, main, backup, snap.Backup2, token); });
                if (!IsPending(s)) { return; }
            }

            // 第三方文本修正：仅结果非空且修正渠道就绪时发起（一次）；修正
            // 热词与自定义提示词经快照传入（会话内不读可变设置）。
            if (!string.IsNullOrWhiteSpace(result) && snap.Editor != null)
            {
                if (!IsPending(s)) { return; }
                Channel editor = snap.Editor;
                string hotWords = snap.HotWords;
                string customPrompt = snap.CustomPrompt;
                result = await Task.Run(delegate
                    { return Correction.Apply(result, editor, hotWords, customPrompt, token); });
                if (!IsPending(s)) { return; }
            }

            long elapsed = s.ElapsedMs;
            long releaseMs = elapsed - s.ReleaseElapsedMs;
            if (string.IsNullOrWhiteSpace(result))
            {
                status = "empty";
                Timing.Record("empty", elapsed, releaseMs);
                CancelDraft(s);
                HudQuiet();
                return;
            }
            status = "recognized";
            InlineDraft.Result delivery = InlineDraft.Result.Paste;
            if (s.Draft != null)
            {
                // 终稿写可能含分块回删+整句重打（写后核对时限最高 1400ms，
                // 见 InlineDraft.Replace 的 verifyMs），外层等待放宽到
                // 2500ms 给长句定稿留足余量。
                var write = s.Draft.UpdateAsync(result, true);
                if (await Task.WhenAny(write, Task.Delay(2500)) == write) delivery = await write;
                else
                {
                    CancelDraft(s, false);
                    delivery = InlineDraft.Result.Copy;
                }
                if (!IsPending(s)) return;
            }
            deliveryMode = delivery.ToString();
            Deliver(s, result, elapsed, releaseMs, delivery);
        }
        catch (OperationCanceledException) { CancelDraft(s); }
        catch (Exception ex)
        {
            error = ex;
            if (!IsPending(s)) { return; }
            status = "error";
            long elapsed = s.ElapsedMs;
            Timing.Record("error", elapsed, elapsed - s.ReleaseElapsedMs);
            CancelDraft(s);
            HudResult("识别失败：" + ex.Message, true);
        }
        finally
        {
            // 固定枚举诊断：draft_init 为初始化成因（none=未启用内联，ok_*
            // =成功，其余=Paste 成因）；draft_applied 只计实际写入的草稿
            // （定稿/撤回/同值不计，live_drafts 为提交数）；draft_error
            // 记录异常类型或内联失败阶段。
            InlineDraft draft = s.Draft;
            Diag("recognition session=" + s.Id + " status=" + status
                + " elapsed_ms=" + clock.ElapsedMilliseconds
                + " live_drafts=" + s.LiveDrafts
                + " draft_init=" + (draft == null ? "none" : draft.InitResult)
                + " draft_applied=" + (draft == null ? 0 : draft.AppliedCount)
                + " delivery=" + deliveryMode
                + (draft == null || draft.InitError == null ? "" : " draft_error=" + draft.InitError)
                + DiagError(error));
            if (IsPending(s))
            {
                _pending = null;
                RefreshDashboard();
            }
            // 联合令牌源释放：解除在 _life / 会话 CancelSource 上的注册挂靠，
            // 防每会话在 _life 上累积长期引用（Esc 丢弃路径同样经此收尾）。
            if (link != null) { try { link.Dispose(); } catch { } }
            // Live 实例统一回收（放到线程池异步执行，避免 Join 阻塞麦克风队列）。
            AliLive live = s.Live;
            if (live != null)
            {
                s.Live = null;
                ThreadPool.QueueUserWorkItem(delegate { try { live.Dispose(); } catch { } });
            }
        }
    }

    // ------------------------------------------------------------------
    //  焦点保护上屏
    // ------------------------------------------------------------------
    private void Deliver(Session s, string text, long totalMs, long releaseMs, InlineDraft.Result delivery)
    {
        if (!IsPending(s)) return;
        if (delivery == InlineDraft.Result.Applied)
        {
            Timing.Record("ok", totalMs, releaseMs);
            HudResult("已输入。", false);
            return;
        }
        if (delivery == InlineDraft.Result.Copy || !TargetFocused(s))
        {
            if (TryCopyClipboard(text))
            {
                Timing.Record("clipboard", totalMs, releaseMs);
                // 目标区域本就只读（初始化即 readonly）且仍聚焦时，与
                // “位置失确认”区分提示。
                HudResult(s.Draft != null && s.Draft.InitResult == "readonly" && TargetFocused(s)
                    ? "目标区域不可编辑，定稿已复制。" : "无法确认原输入位置，定稿已复制。", false);
            }
            else
            {
                Timing.Record("error", totalMs, releaseMs);
                HudResult("剪贴板写入失败，结果已丢弃。", true);
            }
            return;
        }

        // 修饰键按住：合成 Ctrl+V 会与用户按键交叠，降级为仅剪贴板。
        if (AnyModifierHeld())
        {
            if (TryCopyClipboard(text))
            {
                Timing.Record("clipboard", totalMs, releaseMs);
                HudResult("修饰键按住，仅复制到剪贴板。", false);
            }
            else
            {
                Timing.Record("error", totalMs, releaseMs);
                HudResult("剪贴板写入失败，结果已丢弃。", true);
            }
            return;
        }

        PasteResult result = PasteViaClipboard(s, text);
        if (result == PasteResult.Pasted)
        {
            Timing.Record("ok", totalMs, releaseMs);
            HudResult("已输入。", false);   // 成功：仅确认已上屏，不回显原文
        }
        else if (result == PasteResult.CopiedOnly)
        {
            Timing.Record("clipboard", totalMs, releaseMs);
            HudResult("未自动粘贴，结果已复制到剪贴板。", false);
        }
        else
        {
            Timing.Record("error", totalMs, releaseMs);
            HudResult("剪贴板被占用，本次结果已丢弃。", true);
        }
    }

    private enum PasteResult { Pasted, CopiedOnly, Failed }

    private static bool TargetFocused(Session s)
    {
        return s.TargetWnd != IntPtr.Zero && Native.GetForegroundWindow() == s.TargetWnd
            && (s.Draft == null || s.Draft.StillFocused());
    }

    // 剪贴板写入 -> 发送前再次核对焦点/修饰键 -> 单次批量 SendInput 注入。
    private PasteResult PasteViaClipboard(Session s, string text)
    {
        string old = null;
        uint before = Native.GetClipboardSequenceNumber();
        try
        {
            if (CanRestore(_clipboardRestoreSeq, before, _clipboardRestoreText))
                old = _clipboardRestoreText;
            else if (Clipboard.ContainsText()) old = Clipboard.GetText();
        }
        catch (ExternalException) { }
        if (!IsPending(s) || before != Native.GetClipboardSequenceNumber()) return PasteResult.Failed;
        if (!TryCopyClipboard(text)) { return PasteResult.Failed; }
        uint written = Native.GetClipboardSequenceNumber();
        Thread.Sleep(30);   // 给剪贴板与目标窗口一点稳定时间
        // 发送前再次核对：目标窗口仍是录音开始时的前台窗口，且无修饰键按住。
        if (written == 0 || written != Native.GetClipboardSequenceNumber()) return PasteResult.Failed;
        if (!IsPending(s) || !TargetFocused(s))
            return PasteResult.CopiedOnly;
        if (AnyModifierHeld()) { return PasteResult.CopiedOnly; }
        if (!SendCtrlVBatch()) return PasteResult.CopiedOnly;
        _clipboardTimer.Stop();
        _clipboardRestoreText = old;
        _clipboardRestoreSeq = written;
        if (!string.IsNullOrEmpty(old)) _clipboardTimer.Start();
        return PasteResult.Pasted;
    }

    internal static bool CanRestore(uint written, uint current, string old)
    {
        return written != 0 && written == current && !string.IsNullOrEmpty(old);
    }

    private void OnClipboardRestoreTick(object sender, EventArgs e)
    {
        _clipboardTimer.Stop();
        string old = _clipboardRestoreText;
        _clipboardRestoreText = null;
        if (!CanRestore(_clipboardRestoreSeq, Native.GetClipboardSequenceNumber(), old)) return;
        try { Clipboard.SetDataObject(old, true, 0, 0); }
        catch (ExternalException) { }
    }

    // 单次批量注入 Ctrl↓V↓V↑Ctrl↑：四个事件原子送达、不被用户输入插队；
    // 被 UIPI 拦截（目标为提权窗口）时返回 false，文本仍留在剪贴板。
    private static bool SendCtrlVBatch()
    {
        Native.Input[] batch = new Native.Input[4];
        for (int i = 0; i < 4; i++)
        {
            Native.Input input = new Native.Input();
            input.type = Native.InputKeyboard;
            input.ki.wVk = 0;
            input.ki.wScan = 0;
            input.ki.dwFlags = 0;
            input.ki.time = 0;
            input.ki.dwExtraInfo = IntPtr.Zero;
            batch[i] = input;
        }
        batch[0].ki.wVk = (ushort)Native.VkLControl;
        batch[1].ki.wVk = (ushort)Native.VkVKey;
        batch[2].ki.wVk = (ushort)Native.VkVKey;
        batch[2].ki.dwFlags = Native.KeyEventfKeyUp;
        batch[3].ki.wVk = (ushort)Native.VkLControl;
        batch[3].ki.dwFlags = Native.KeyEventfKeyUp;
        return Native.SendInput(4, batch, Marshal.SizeOf(typeof(Native.Input))) == 4;
    }

    // 剪贴板偶发被其他进程占用：短退避重试。
    private static bool TryCopyClipboard(string text)
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try { Clipboard.SetText(text); return true; }
            catch { Thread.Sleep(20); }
        }
        try { Clipboard.SetText(text); return true; }
        catch { return false; }
    }

    private static bool AnyModifierHeld()
    {
        return IsDown(Native.VkShift) || IsDown(Native.VkMenu) || IsDown(Native.VkLWin)
            || IsDown(Native.VkRWin) || IsDown(Native.VkLControl) || IsDown(Native.VkRControl);
    }

    private static bool IsDown(uint vk)
    {
        return (Native.GetAsyncKeyState(vk) & 0x8000) != 0;
    }

    // 前台窗口属于本进程（主界面/浮窗/设置等自身窗口）：聚焦期间不开录，
    // 与上屏目标共用物理按键按下时的前台窗口快照。
    private static bool IsOwnForeground(IntPtr foreground)
    {
        if (foreground == IntPtr.Zero) { return false; }
        uint pid;
        Native.GetWindowThreadProcessId(foreground, out pid);
        return pid == OwnProcessId;
    }

    // ------------------------------------------------------------------
    //  托盘 / 菜单
    // ------------------------------------------------------------------
    private void FillMicrophones(ToolStripItemCollection items)
    {
        for (int i = items.Count - 1; i >= 0; i--) items[i].Dispose();
        items.Clear();
        string selected = Microphone.GetPreferredDevice();
        MicDevice[] devices = Microphone.ListDevices();
        AddMicOption(items, "", "系统默认", selected, true);
        bool found = false;
        var seen = new System.Collections.Generic.HashSet<string>();
        foreach (MicDevice device in devices)
        {
            string name = device.Name;
            if (name.Length == 0 || !seen.Add(name)) continue;
            if (name == selected) found = true;
            bool unique = Array.FindAll(devices, d => d.Name == name).Length == 1;
            AddMicOption(items, name, name + (unique ? "" : "（重名）"), selected, unique);
        }
        if (!found && selected.Length != 0)
            AddMicOption(items, selected, selected + "（已断开）", selected, false);
    }

    private void AddMicOption(ToolStripItemCollection items, string name, string label,
        string selected, bool available)
    {
        var option = new ToolStripMenuItem(label.Replace("&", "&&"));
        option.Checked = name == selected;
        option.Enabled = available && !_active;
        option.Click += delegate
        {
            if (_active || Blocked) return;
            if (Microphone.SetPreferredDevice(name)) _dashboard.ShowMicName(name);
            else Balloon("麦克风选择未保存，请检查设备连接或文件权限。", ToolTipIcon.Warning, 3000);
        };
        items.Add(option);
    }

    private void BuildTray()
    {
        _bmpIdle = Visuals.Mark(32, false);
        _bmpRec = Visuals.Mark(32, true);
        _hiconIdle = _bmpIdle.GetHicon();
        _hiconRec = _bmpRec.GetHicon();
        _iconIdle = Icon.FromHandle(_hiconIdle);
        _iconRec = Icon.FromHandle(_hiconRec);

        _menu = new ContextMenuStrip();
        ToolStripMenuItem miDashboard = new ToolStripMenuItem("打开主面板");
        miDashboard.Click += delegate(object sender, EventArgs e) { ShowDashboard(); };
        _miSummary = new ToolStripMenuItem("使用统计");
        _miSettings = new ToolStripMenuItem("通用设置");
        ToolStripMenuItem miHudPos = new ToolStripMenuItem("浮窗位置");
        miHudPos.Click += delegate(object sender, EventArgs e) { EditHudPosition(); };
        _miExit = new ToolStripMenuItem("退出听写");
        _miSummary.Click += delegate(object sender, EventArgs e) { ShowSummaryDialog(); };
        _miSettings.Click += delegate(object sender, EventArgs e) { EditSettings(); };
        _miExit.Click += delegate(object sender, EventArgs e) { ExitApp(); };

        // “听写快捷键”：单入口打开快捷键录入弹窗（自定义单键/组合键），
        // 标题随当前键名刷新（见 UpdatePttMenuText）。
        _miPtt = new ToolStripMenuItem("听写快捷键（" + HotkeyName(_hot) + "）");
        _miPtt.Click += delegate(object sender, EventArgs e) { ChangeHotkey(); };

        // 菜单结构：打开主面板、听写快捷键、通用设置、浮窗位置、浮窗墨色、使用统计、分隔线、退出听写；
        // 主菜单与子菜单视觉统一交 Visuals.Style 8 参数重载收尾。
        _menu.Items.Add(miDashboard);
        _menu.Items.Add(_miPtt);
        _menu.Items.Add(_miSettings);
        _menu.Items.Add(miHudPos);
        var microphones = new ToolStripMenuItem("麦克风");
        microphones.DropDownItems.Add("系统默认");
        microphones.DropDownOpening += delegate { FillMicrophones(microphones.DropDownItems); };
        _menu.Items.Add(microphones);
        ToolStripMenuItem inkMenu = new ToolStripMenuItem("浮窗墨色");
        string[] labels = { "自动适应背景", "黑墨", "白墨" };
        for (int index = 0; index < labels.Length; index++)
        {
            Visuals.InkMode mode = (Visuals.InkMode)index;
            ToolStripMenuItem option = new ToolStripMenuItem(labels[index]);
            option.Checked = Visuals.HudInk == mode;
            option.Click += delegate
            {
                Visuals.SetInk(mode);
                RefreshDashboard();
                foreach (ToolStripMenuItem item in inkMenu.DropDownItems)
                    item.Checked = item == option;
            };
            inkMenu.DropDownItems.Add(option);
        }
        _menu.Items.Add(inkMenu);
        inkMenu.DropDownOpening += delegate
        {
            for (int i = 0; i < inkMenu.DropDownItems.Count; i++)
                ((ToolStripMenuItem)inkMenu.DropDownItems[i]).Checked = i == (int)Visuals.HudInk;
        };
        _menu.Items.Add(_miSummary);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_miExit);
        Visuals.Style(_menu, miDashboard, _miPtt, _miSettings, miHudPos, inkMenu, _miSummary, _miExit);

        _tray = new NotifyIcon();
        _tray.Icon = _iconIdle;
        _tray.Text = "墨流听写 · " + HotkeyName(_hot);
        _tray.ContextMenuStrip = _menu;   // 右键：原菜单保留
        // 左键：唤起主界面（非模态，与启动打开的同一实例）；右键行为不变。
        _tray.MouseUp += delegate(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                ShowDashboard();
            }
        };
        _tray.Visible = true;
    }

    // 完整中文统计由 Settings.ShowStats 展示（模态）；设置/统计任一打开期
    // 间（模态下托盘菜单仍可被点到）唤起已有窗口，不再叠加开窗。
    private void ShowSummaryDialog()
    {
        if (_capturing || _settingsOpen || _statsOpen)
        {
            BringActiveModalToFront();
            return;
        }
        _statsOpen = true;
        try
        {
            Settings.ShowStats(Timing.Summary(), GetModalOwner());
        }
        finally
        {
            _statsOpen = false;
        }
    }

    private void EditSettings()
    {
        // 已打开录入/设置/统计（模态期间托盘/主界面仍可能被点到）：唤起已有窗口。
        if (_capturing || _settingsOpen || _statsOpen)
        {
            BringActiveModalToFront();
            return;
        }
        // 听写进行中（录音中 / 等待识别）不开设置：设置窗口的浮窗预览会与
        // 真实录音浮窗同屏重叠，提示先结束本条听写再打开。
        if (_active || _pending != null)
        {
            Balloon("请先结束本条听写，再打开设置。", ToolTipIcon.Warning, 2500);
            return;
        }
        // 设置窗口打开期间阻止录音（推送键不触发新会话）。
        _settingsOpen = true;
        try
        {
            if (Settings.Edit(GetModalOwner()))
            {
                SyncNetProxy();   // 保存成功：代理配置立即生效（下一次请求按新配置）
                Balloon("设置已保存。", ToolTipIcon.Info, 1500);
            }
        }
        finally
        {
            _settingsOpen = false;
        }
        RefreshDashboard();   // 设置关闭后刷新主界面（保存与否都无害）
    }

    // 独立浮窗位置调整入口（供托盘菜单与主面板直接唤起）。
    private void EditHudPosition()
    {
        if (_capturing || _settingsOpen || _statsOpen)
        {
            BringActiveModalToFront();
            return;
        }
        if (_active || _pending != null)
        {
            Balloon("请先结束本条听写，再调整浮窗位置。", ToolTipIcon.Warning, 2500);
            return;
        }
        _settingsOpen = true;
        try
        {
            VoiceHud.ShowPositionDialog(GetModalOwner());
        }
        finally
        {
            _settingsOpen = false;
        }
    }

    // ------------------------------------------------------------------
    //  快捷键录入（托盘“听写快捷键”/主界面药丸 → 本文件内的捕获弹窗）。
    //  规则（对齐 windows/README.md）：
    //    * 单独可用：功能键 F1–F24、左/右 Ctrl、左/右 Alt、左/右 Shift 单键；
    //    * 其余常规键（字母/数字/空格等）必须搭配 Ctrl/Alt/Shift，防止打
    //      字误触发录音；Alt+F4 与按住 Win 的组合一律拒绝；
    //    * 交互为“按下候选、松开确认”：候选修饰键取主键按下时刻的快照，
    //      先松修饰键后松主键同样按快照确认；
    //    * Esc 取消、弹窗失焦取消：均不改变现有配置；仅确认新键才落盘；
    //    * 仅空闲（未按住、无进行中会话、无等待识别的会话）才允许打开。
    //  线程：录入期间低级钩子回调与本弹窗同在 UI 线程的消息泵内分发，回
    //  调就地更新预览、就地关窗，轻量且不越线程。
    // ------------------------------------------------------------------
    private void ChangeHotkey()
    {
        if (_capturing || _settingsOpen || _statsOpen)
        {
            BringActiveModalToFront();
            return;
        }
        if (_holding || _active || _pending != null)
        {
            // 空闲才允许换键：按住或会话进行中换键，旧键随后的松键事件将与
            // 新键失配，按住态残留即“卡键”；等待识别期间同样禁止（浮窗处
            // 于等待态，须待整条听写收尾后再换键）。
            Balloon("按住、录音或等待识别期间不能切换按键，请稍后再选。",
                ToolTipIcon.Warning, 2500);
            return;
        }
        _capturing = true;
        try
        {
            RunCaptureDialog();
        }
        finally
        {
            _capturing = false;
            _capDialog = null;
            _capPreview = null;
            _capVk = 0;
            _capArmed = false;
            _capHint = null;
        }
        if (!_capConfirmed) { return; }   // Esc/失焦/中途关闭：视为取消，不动现有配置
        ApplyHotkey(_capChosen);
    }

    // 模态录入弹窗：ShowDialog 的消息泵同样分发低级钩子回调（同线程），
    // 预览标签与关窗都由钩子回调就地驱动；弹窗只经内部主动路径关闭。
    private void RunCaptureDialog()
    {
        _capVk = 0;
        _capArmed = false;
        _capHint = null;
        _capChosen = _hot;
        _capConfirmed = false;
        _capClosing = false;

        Form dialog = new Form();
        Font body = new Font("Microsoft YaHei", 9F);
        Font titleFont = new Font("Microsoft YaHei", 10.5F, FontStyle.Bold);
        Font big = new Font("Microsoft YaHei", 11.5F, FontStyle.Bold);
        Bitmap capMark = null;
        try
        {
            bool dark = Visuals.Dark;
            Color bg = dark ? Color.FromArgb(0x0B, 0x0F, 0x19) : Color.FromArgb(0xF4, 0xF6, 0xFA);
            Color card = dark ? Color.FromArgb(0x13, 0x19, 0x26) : Color.FromArgb(0xFF, 0xFF, 0xFF);
            Color well = dark ? Color.FromArgb(0x09, 0x0D, 0x16) : Color.FromArgb(0xF8, 0xFA, 0xFC);
            Color edge = dark ? Color.FromArgb(0x24, 0x2F, 0x44) : Color.FromArgb(0xCB, 0xD5, 0xE1);
            Color fg = dark ? Color.FromArgb(0xF8, 0xFA, 0xFC) : Color.FromArgb(0x0F, 0x17, 0x2A);
            Color sub = dark ? Color.FromArgb(0x94, 0xA3, 0xB8) : Color.FromArgb(0x47, 0x55, 0x69);
            Color accent = dark ? Color.FromArgb(0x63, 0x66, 0xF1) : Color.FromArgb(0x4F, 0x46, 0xE5);

            dialog.Text = "墨流听写 · 听写快捷键";
            dialog.FormBorderStyle = FormBorderStyle.None;
            dialog.MaximizeBox = false;
            dialog.MinimizeBox = false;
            dialog.ControlBox = false;
            IWin32Window owner = GetModalOwner();
            dialog.ShowInTaskbar = (owner == null);
            // 显式赋值 exe 内嵌徽标：无属主独立弹出时任务栏/Alt-Tab 呈品牌
            // 图标；提取失败保持系统默认，任务栏显隐与托盘 HICON 行为不变。
            if (Visuals.AppIcon != null) { dialog.Icon = Visuals.AppIcon; }
            dialog.StartPosition = FormStartPosition.CenterScreen;
            dialog.AutoScaleMode = AutoScaleMode.None;
            dialog.Font = body;
            float scale = 1f;
            try
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                {
                    if (g.DpiX > 0f) { scale = g.DpiX / 96f; }
                }
            }
            catch { }
            Func<int, int> px = delegate(int v) { return (int)Math.Round(v * scale); };
            int w = px(460);
            int h = px(236);
            int barH = px(48);
            dialog.ClientSize = new Size(w, h);
            dialog.BackColor = bg;
            dialog.ForeColor = fg;

            try { capMark = Visuals.Mark(px(26), false); } catch { capMark = null; }

            dialog.Paint += delegate(object s, PaintEventArgs pe)
            {
                Graphics g = pe.Graphics;
                if (capMark != null) { g.DrawImage(capMark, px(18), px(11), px(26), px(26)); }
                using (SolidBrush br = new SolidBrush(edge))
                {
                    g.FillRectangle(br, 0, 0, w, 1);
                    g.FillRectangle(br, 0, h - 1, w, 1);
                    g.FillRectangle(br, 0, 0, 1, h);
                    g.FillRectangle(br, w - 1, 0, 1, h);
                    g.FillRectangle(br, 0, barH, w, 1);
                }
            };

            Label title = new Label();
            title.SetBounds(px(54), px(12), px(340), px(24));
            title.Font = titleFont;
            title.ForeColor = fg;
            title.BackColor = Color.Transparent;
            title.TextAlign = ContentAlignment.MiddleLeft;
            title.Text = "墨流听写 · 听写快捷键";
            dialog.Controls.Add(title);

            Label current = new Label();
            current.SetBounds(px(24), px(62), px(412), px(20));
            current.ForeColor = fg;
            current.BackColor = Color.Transparent;
            current.Text = "当前快捷键：" + HotkeyName(_hot);
            dialog.Controls.Add(current);

            Label guide = new Label();
            guide.SetBounds(px(24), px(86), px(412), px(36));
            guide.ForeColor = sub;
            guide.BackColor = Color.Transparent;
            guide.Text = "按下新快捷键，松开即确认；F1–F24 与左右 Ctrl/Alt/Shift 可单键使用，常规键需配合修饰键。按 Esc 取消。";
            dialog.Controls.Add(guide);

            Panel keyWell = new Panel();
            keyWell.SetBounds(px(24), px(130), px(412), px(48));
            keyWell.BackColor = well;
            keyWell.Paint += delegate(object s, PaintEventArgs pe)
            {
                Color rim = _capVk == 0 ? edge : (_capArmed ? accent : Color.FromArgb(0xF4, 0x3F, 0x5E));
                ControlPaint.DrawBorder(pe.Graphics, keyWell.ClientRectangle, rim, ButtonBorderStyle.Solid);
            };
            dialog.Controls.Add(keyWell);

            _capPreview = new Label();
            _capPreview.SetBounds(px(12), px(4), px(388), px(40));
            _capPreview.Font = big;
            _capPreview.BackColor = Color.Transparent;
            _capPreview.TextAlign = ContentAlignment.MiddleCenter;
            _capPreview.Tag = keyWell;
            keyWell.Controls.Add(_capPreview);

            Button cancel = new Button();
            cancel.Text = "取消";
            cancel.FlatStyle = FlatStyle.Flat;
            cancel.BackColor = card;
            cancel.ForeColor = sub;
            cancel.Cursor = Cursors.Hand;
            cancel.FlatAppearance.BorderColor = edge;
            cancel.FlatAppearance.BorderSize = 1;
            cancel.SetBounds(px(344), px(190), px(92), px(32));
            cancel.Paint += delegate(object s, PaintEventArgs pe)
            {
                pe.Graphics.Clear(card);
                ControlPaint.DrawBorder(pe.Graphics, cancel.ClientRectangle, edge, ButtonBorderStyle.Solid);
                TextRenderer.DrawText(pe.Graphics, cancel.Text, cancel.Font,
                    cancel.ClientRectangle, fg,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            };
            cancel.Click += delegate { _capConfirmed = false; CloseCaptureDialog(); };
            cancel.TabStop = false;
            dialog.Controls.Add(cancel);

            dialog.Deactivate += delegate(object sender, EventArgs e)
            {
                if (_capClosing) { return; }
                _capConfirmed = false;
                CloseCaptureDialog();
            };
            dialog.FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                if (!_capClosing && !_exiting) { e.Cancel = true; }
            };

            _capDialog = dialog;
            UpdateCapturePreview();
            if (owner != null) { dialog.ShowDialog(owner); }
            else { dialog.ShowDialog(); }
        }
        finally
        {
            _capDialog = null;
            _capPreview = null;
            try { dialog.Dispose(); } catch { }
            if (capMark != null) { capMark.Dispose(); }
            body.Dispose();
            titleFont.Dispose();
            big.Dispose();
        }
    }

    private void CloseCaptureDialog()
    {
        _capClosing = true;
        Form dialog = _capDialog;
        if (dialog != null)
        {
            try { dialog.Close(); } catch { }
        }
    }

    // 录入期间 KeyDown（物理键，注入事件已被钩子过滤）：更新或重判候选。
    private void OnCaptureKeyDown(uint vk, Modifiers modifiers)
    {
        try
        {
            if (_capClosing) { return; }
            if (vk == Native.VkEscape)
            {
                _capConfirmed = false;   // Esc 取消：不改变现有配置
                CloseCaptureDialog();
                return;
            }
            // 录入右 Alt 单键时，兼容 AltGr 布局伴随的左 Ctrl。
            Modifiers ctrlMask = vk == Native.VkRMenu ? Modifiers.RCtrl : Modifiers.Ctrl;
            bool ctrl = (modifiers & ctrlMask) != 0;
            bool alt = (modifiers & Modifiers.Alt) != 0;
            bool shift = (modifiers & Modifiers.Shift) != 0;
            if (IsModifierVk(vk))
            {
                if (_capVk != 0 && !IsModifierVk(_capVk))
                {
                    // 常规键主键已按住：修饰键按下即并入组合，按当前状态重判
                    _capCtrl = ctrl;
                    _capAlt = alt;
                    _capShift = shift;
                    ValidateCandidate(modifiers);
                }
                else
                {
                    // 修饰键单键候选：多个修饰键家族同按时不予成立（松开也
                    // 不确认），避免误选。
                    _capVk = vk;
                    _capCtrl = false;
                    _capAlt = false;
                    _capShift = false;
                    if (FamiliesHeld(ctrl, alt, shift) > 1)
                    {
                        _capArmed = false;
                        _capHint = "多个修饰键同按：单独按住一个，或加按常规键。";
                    }
                    else
                    {
                        _capArmed = true;
                        _capHint = null;
                    }
                }
            }
            else
            {
                // 常规/功能键主键：修饰键快照取按下时刻，松开主键时确认。
                _capVk = vk;
                _capCtrl = ctrl;
                _capAlt = alt;
                _capShift = shift;
                ValidateCandidate(modifiers);
            }
            UpdateCapturePreview();
        }
        catch { /* 录入弹窗可能正在关闭 */ }
    }

    // 录入期间 KeyUp：候选主键松开即确认；非法候选松开后回到等待状态。
    private void OnCaptureKeyUp(uint vk)
    {
        try
        {
            if (_capClosing) { return; }
            if (vk == _capVk && _capVk != 0)
            {
                if (_capArmed)
                {
                    _capChosen = new Hotkey
                    {
                        Vk = _capVk, Ctrl = _capCtrl, Alt = _capAlt, Shift = _capShift
                    };
                    _capConfirmed = true;
                    CloseCaptureDialog();
                }
                else
                {
                    _capVk = 0;   // 非法候选已松开：清除候选，重新等待
                    UpdateCapturePreview();
                }
                return;
            }
            UpdateCapturePreview();   // 先松修饰键等：仅刷新预览（快照不变）
        }
        catch { /* 录入弹窗可能正在关闭 */ }
    }

    // 候选合法性（禁误录）：按住 Win、Alt+F4、裸常规键一律拒绝。
    private void ValidateCandidate(Modifiers modifiers)
    {
        _capArmed = true;
        _capHint = null;
        if (!IsConfigurableVk((int)_capVk) || (modifiers & Modifiers.Win) != 0)
        {
            _capArmed = false;
            _capHint = "不支持 Win 组合：松开 Win 后重新按下。";
            return;
        }
        if (_capVk == Native.VkF4 && _capAlt)
        {
            _capArmed = false;
            _capHint = "Alt+F4 会关闭窗口，请换一个组合。";
            return;
        }
        if (!IsModifierVk(_capVk) && !IsFunctionVk(_capVk)
            && !_capCtrl && !_capAlt && !_capShift)
        {
            _capArmed = false;
            _capHint = "常规键需搭配 Ctrl/Alt/Shift，避免打字误触发。";
        }
    }

    private void UpdateCapturePreview()
    {
        Label preview = _capPreview;
        if (preview == null) { return; }
        try
        {
            bool dark = Visuals.Dark;
            Color waitingColor = dark ? Color.FromArgb(0x94, 0xA3, 0xB8) : Color.FromArgb(0x47, 0x55, 0x69);
            Color armedColor = dark ? Color.FromArgb(0x81, 0x8C, 0xF8) : Color.FromArgb(0x4F, 0x46, 0xE5);
            Color dangerColor = dark ? Color.FromArgb(0xFB, 0x71, 0x85) : Color.FromArgb(0xE1, 0x1D, 0x48);

            if (_capVk == 0)
            {
                preview.ForeColor = waitingColor;
                preview.Text = "等待按键…";
            }
            else if (_capArmed)
            {
                preview.ForeColor = armedColor;
                preview.Text = "已按下 " + HotkeyName(new Hotkey
                {
                    Vk = _capVk, Ctrl = _capCtrl, Alt = _capAlt, Shift = _capShift
                }) + "，松开即确认";
            }
            else
            {
                preview.ForeColor = dangerColor;
                preview.Text = String.IsNullOrEmpty(_capHint)
                    ? "该组合不可用，请换一个键。" : _capHint;
            }
            Control well = preview.Tag as Control;
            if (well != null) { well.Invalidate(); }
        }
        catch { }
    }

    // 确认新键后的应用与持久化（取消路径绝不进入）。
    private void ApplyHotkey(Hotkey chosen)
    {
        if (SameHotkey(chosen, _hot)) { return; }   // 与当前一致：幂等，不写盘
        Hotkey previous = _hot;
        _hot = chosen;
        // 确认发生在新键 KeyUp 的同一消息节拍内：主键此刻必然已松开，直接
        // 清按住态（GetAsyncKeyState 在本事件内可能仍报按下，若照抄会把下
        // 一次真实按下误当自动重复吞掉）。
        _holding = false;
        UpdatePttMenuText();            // 菜单标题随当前键名刷新
        SetIcon(false);                // 无会话进行中：刷待机图标并更新托盘文本里的按键名
        RefreshDashboard();           // 主界面随新键刷新（菜单/主界面发起的切换同路）
        if (TrySaveHotkey(chosen))
        {
            Balloon("按键已切换：" + HotkeyName(chosen) + "。", ToolTipIcon.Info, 1500);
        }
        else
        {
            Balloon("按键已切换：" + HotkeyName(chosen) + "；保存失败，重启后恢复为"
                + HotkeyName(previous) + "。", ToolTipIcon.Warning, 3000);
        }
    }

    private static bool SameHotkey(Hotkey a, Hotkey b)
    {
        return a.Vk == b.Vk && a.Ctrl == b.Ctrl && a.Alt == b.Alt && a.Shift == b.Shift;
    }

    // 主界面药丸的当前键名（Dashboard 构造注入的 Func<string>）。
    private string GetHotkeyName()
    {
        return HotkeyName(_hot);
    }

    // 菜单标题随当前键名刷新：菜单首项直接可见当前推送键。
    private void UpdatePttMenuText()
    {
        ToolStripMenuItem item = _miPtt;
        if (item == null) { return; }
        item.Text = "听写快捷键（" + HotkeyName(_hot) + "）";
    }

    // 组合键按下瞬间的精确匹配（禁误录）：配置的修饰键须全部按住、未配
    // 置的须全部松开；Win 不参与配置，按住即视为不符。主键本身是修饰键
    // （旧版右 Ctrl/右 Alt 单键或新录入的修饰键单键）时不把主键计入其
    // 所属家族，按住其它修饰键（如 LCtrl+右Ctrl）不会误触发单键推送。
    private bool ModsMatch(Modifiers modifiers)
    {
        modifiers &= ~ModifierForKey(_hot.Vk);
        if (_hot.Vk == Native.VkRMenu && !_hot.Ctrl) { modifiers &= ~Modifiers.LCtrl; }
        return (modifiers & Modifiers.Win) == 0
            && ((modifiers & Modifiers.Ctrl) != 0) == _hot.Ctrl
            && ((modifiers & Modifiers.Alt) != 0) == _hot.Alt
            && ((modifiers & Modifiers.Shift) != 0) == _hot.Shift;
    }

    // 左/右修饰键（VK_LSHIFT..VK_RMENU）：可作单键推送键，也可作组合修饰。
    private static bool IsModifierVk(uint vk)
    {
        return vk == Native.VkLShift || vk == Native.VkRShift
            || vk == Native.VkLControl || vk == Native.VkRControl
            || vk == Native.VkLMenu || vk == Native.VkRMenu;
    }

    // 功能键 F1–F24：可单独用作推送键，不与常规输入冲突。
    private static bool IsFunctionVk(uint vk)
    {
        return vk >= Native.VkF1 && vk <= Native.VkF24;
    }

    // 修饰键家族计数（Ctrl/Alt/Shift 各算一族，左右同族不重复计）。
    private static int FamiliesHeld(bool ctrl, bool alt, bool shift)
    {
        return (ctrl ? 1 : 0) + (alt ? 1 : 0) + (shift ? 1 : 0);
    }

    // ------------------------------------------------------------------
    //  键名：组合 = Ctrl+Alt+Shift 前缀 + 主键名；修饰键单键显示左右
    //  （如“右Ctrl”，与旧版名称一致）。
    // ------------------------------------------------------------------
    private static string HotkeyName(Hotkey h)
    {
        if (IsModifierVk(h.Vk)) { return SoloModifierName(h.Vk); }
        StringBuilder sb = new StringBuilder();
        if (h.Ctrl) { sb.Append("Ctrl+"); }
        if (h.Alt) { sb.Append("Alt+"); }
        if (h.Shift) { sb.Append("Shift+"); }
        sb.Append(VkName(h.Vk));
        return sb.ToString();
    }

    private static string SoloModifierName(uint vk)
    {
        if (vk == Native.VkLControl) { return "左Ctrl"; }
        if (vk == Native.VkRControl) { return "右Ctrl"; }
        if (vk == Native.VkLMenu) { return "左Alt"; }
        if (vk == Native.VkRMenu) { return "右Alt"; }
        if (vk == Native.VkLShift) { return "左Shift"; }
        if (vk == Native.VkRShift) { return "右Shift"; }
        return VkName(vk);
    }

    // 主键名：覆盖常用键位；未覆盖值回退“键<十进制>”（仅手改配置可见）。
    private static string VkName(uint vk)
    {
        if (vk >= Native.VkF1 && vk <= Native.VkF24)
        {
            return "F" + (vk - Native.VkF1 + 1).ToString(CultureInfo.InvariantCulture);
        }
        if (vk >= 0x30 && vk <= 0x39) { return ((char)('0' + (vk - 0x30))).ToString(); }
        if (vk >= 0x41 && vk <= 0x5A) { return ((char)('A' + (vk - 0x41))).ToString(); }
        if (vk == 0x20) { return "空格"; }
        if (vk == 0x0D) { return "回车"; }
        if (vk == 0x08) { return "退格"; }
        if (vk == 0x09) { return "Tab"; }
        if (vk == 0x14) { return "CapsLock"; }
        if (vk == 0x1B) { return "Esc"; }
        if (vk == 0x13) { return "Pause"; }
        if (vk == 0x2C) { return "PrtSc"; }
        if (vk == 0x91) { return "ScrollLock"; }
        if (vk == 0x90) { return "NumLock"; }
        if (vk == 0x21) { return "PgUp"; }
        if (vk == 0x22) { return "PgDn"; }
        if (vk == 0x23) { return "End"; }
        if (vk == 0x24) { return "Home"; }
        if (vk == 0x25) { return "←"; }
        if (vk == 0x26) { return "↑"; }
        if (vk == 0x27) { return "→"; }
        if (vk == 0x28) { return "↓"; }
        if (vk == 0x2D) { return "Insert"; }
        if (vk == 0x2E) { return "Delete"; }
        if (vk >= 0x60 && vk <= 0x69)
        {
            return "小键盘" + (vk - 0x60).ToString(CultureInfo.InvariantCulture);
        }
        if (vk == 0x6A) { return "小键盘*"; }
        if (vk == 0x6B) { return "小键盘+"; }
        if (vk == 0x6D) { return "小键盘-"; }
        if (vk == 0x6E) { return "小键盘."; }
        if (vk == 0x6F) { return "小键盘/"; }
        switch (vk)
        {
            case 0xBA: return ";";
            case 0xBB: return "=";
            case 0xBC: return ",";
            case 0xBD: return "-";
            case 0xBE: return ".";
            case 0xBF: return "/";
            case 0xC0: return "`";
            case 0xDB: return "[";
            case 0xDC: return "\\";
            case 0xDD: return "]";
            case 0xDE: return "'";
            default: return "键" + vk.ToString(CultureInfo.InvariantCulture);
        }
    }

    // ------------------------------------------------------------------
    //  持久化：%LOCALAPPDATA%\inkvoice\hotkey.txt，单行。
    //  新格式 “key=<vk>:<mods>”（mods 位：1=Ctrl、2=Alt、4=Shift）；旧格
    //  式 “vkey=<十进制>” 继续兼容（仅认旧白名单六值，转为无修饰单键）。
    //  缺失/损坏/手改越界一律回默认右 Ctrl；可配置范围见 IsConfigurableVk。
    //  写入先落 .tmp 再覆盖，中途失败不损坏旧文件；任何失败只降级（提示/
    //  回默认），绝不外抛、不影响本次会话内的切换。
    // ------------------------------------------------------------------
    private static string MakeHotkeyStorePath()
    {
        try
        {
            string baseDir = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(baseDir)) { return null; }
            return Path.Combine(Path.Combine(baseDir, "inkvoice"), "hotkey.txt");
        }
        catch
        {
            return null;   // LocalAppData 不可用：本次会话仍可切换，仅不持久化
        }
    }

    private static Hotkey LoadHotkey()
    {
        string path = HotkeyStorePath;
        if (path == null) { return DefaultHotkey; }
        try
        {
            string text = File.ReadAllText(path).Trim();
            if (text.StartsWith("key=", StringComparison.Ordinal))
            {
                return ParseHotkeyLine(text.Substring(4));
            }
            if (text.StartsWith("vkey=", StringComparison.Ordinal))
            {
                return LoadLegacyHotkey(text.Substring(5));
            }
            return DefaultHotkey;
        }
        catch
        {
            return DefaultHotkey;   // 读失败（占用/损坏等）按未配置处理
        }
    }

    // 新格式行体 “<vk>:<mods>”。
    private static Hotkey ParseHotkeyLine(string body)
    {
        string[] parts = body.Trim().Split(':');
        if (parts.Length != 2) { return DefaultHotkey; }
        int vk;
        int mods;
        if (!int.TryParse(parts[0].Trim(), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out vk))
        {
            return DefaultHotkey;
        }
        if (!int.TryParse(parts[1].Trim(), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out mods))
        {
            return DefaultHotkey;
        }
        if (!IsConfigurableVk(vk) || mods < 0 || mods > 7
            || (mods == 0 && !IsFunctionVk((uint)vk) && !IsModifierVk((uint)vk))
            || (mods != 0 && IsModifierVk((uint)vk))
            || (vk == Native.VkF4 && (mods & 2) != 0))
        {
            return DefaultHotkey;
        }
        return new Hotkey
        {
            Vk = (uint)vk,
            Ctrl = (mods & 1) != 0,
            Alt = (mods & 2) != 0,
            Shift = (mods & 4) != 0
        };
    }

    // 旧格式行体 “<十进制>”：仅认旧白名单六值（右 Ctrl/右 Alt/F8/F9/F10/
    // F12），一律转成无修饰单键；其余值与旧版行为一致回默认右 Ctrl。
    private static Hotkey LoadLegacyHotkey(string body)
    {
        int code;
        if (!int.TryParse(body.Trim(), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out code) || code <= 0)
        {
            return DefaultHotkey;
        }
        uint vk = (uint)code;
        for (int i = 0; i < LegacyKeyVks.Length; i++)
        {
            if (LegacyKeyVks[i] == vk)
            {
                return new Hotkey { Vk = vk };
            }
        }
        return DefaultHotkey;
    }

    // 可配置主键范围：0x08–0xFF，排除 Esc（录音取消保留键）、中性修饰键
    // 码 0x10–0x12（低级钩子不会以它们上报物理按键）与左右 Win。
    private static bool IsConfigurableVk(int vk)
    {
        if (vk < 0x08 || vk > 0xFF) { return false; }
        if (vk == 0x1B) { return false; }
        if (vk == 0x10 || vk == 0x11 || vk == 0x12) { return false; }
        if (vk == 0x5B || vk == 0x5C) { return false; }
        return true;
    }

    private static bool TrySaveHotkey(Hotkey h)
    {
        string path = HotkeyStorePath;
        if (path == null) { return false; }
        string temporary = path + ".tmp";
        try
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }
            int mods = (h.Ctrl ? 1 : 0) | (h.Alt ? 2 : 0) | (h.Shift ? 4 : 0);
            File.WriteAllText(temporary,
                "key=" + h.Vk.ToString(CultureInfo.InvariantCulture)
                + ":" + mods.ToString(CultureInfo.InvariantCulture) + "\n",
                Encoding.ASCII);
            File.Copy(temporary, path, true);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { if (File.Exists(temporary)) { File.Delete(temporary); } } catch { }
        }
    }

    private void SetIcon(bool recording)
    {
        NotifyIcon tray = _tray;
        if (tray == null) { return; }
        try
        {
            tray.Icon = recording ? _iconRec : _iconIdle;
            tray.Text = recording ? "墨流听写 · 录音中" : "墨流听写 · " + HotkeyName(_hot);
        }
        catch { }
    }

    // 托盘提示可能早于托盘创建（钩子失败路径）：降级为消息框。
    private void Balloon(string text, ToolTipIcon icon, int ms)
    {
        NotifyIcon tray = _tray;
        if (tray == null)
        {
            MessageBoxIcon box = icon == ToolTipIcon.Error ? MessageBoxIcon.Error
                : (icon == ToolTipIcon.Warning ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            MessageBox.Show(text, "墨流听写", MessageBoxButtons.OK, box);
            return;
        }
        try { tray.ShowBalloonTip(ms, "墨流听写", text, icon); }
        catch { }
    }

    // ------------------------------------------------------------------
    //  主界面（Dashboard）与状态浮窗（VoiceHud）薄封装：全部仅 UI 线程调用
    //  会话反馈（包括等待期 Esc 的隐藏）均由 UI 线程执行；窗体异常降级为无反
    //  馈/无动作，绝不影响听写主流程；两者均单实例复用，退出统一 Dispose
    //  （见 Shutdown）。
    // ------------------------------------------------------------------
    private IWin32Window GetModalOwner()
    {
        Dashboard dashboard = _dashboard;
        if (dashboard != null && !dashboard.IsDisposed && dashboard.Visible)
        {
            if (dashboard.WindowState == FormWindowState.Minimized)
            {
                dashboard.WindowState = FormWindowState.Normal;
            }
            return dashboard;
        }
        return null;
    }

    private Form GetActiveModal()
    {
        Form pos = VoiceHud.ActivePositionDialog;
        if (pos != null && !pos.IsDisposed) { return pos; }
        Form settings = Settings.ActiveDialog;
        if (settings != null && !settings.IsDisposed)
        {
            // 优先返回设置窗挂出的可见模态子窗（如“高级”面板 ShowDialog(this)）：
            // 模态子窗在台前期间 owner 已被系统禁用，对 owner 调 Show/Activate
            // 无法唤起弹窗本体，须直接前置子窗；多个可见时取最新（列表尾部
            // 为最近弹出）。
            Form[] owned = settings.OwnedForms;
            for (int i = owned.Length - 1; i >= 0; i--)
            {
                Form child = owned[i];
                if (child != null && !child.IsDisposed && child.Visible) { return child; }
            }
            return settings;
        }
        Form cap = _capDialog;
        if (cap != null && !cap.IsDisposed) { return cap; }
        return null;
    }

    private bool BringActiveModalToFront()
    {
        Form modal = GetActiveModal();
        if (modal == null) { return false; }
        try
        {
            if (modal.WindowState == FormWindowState.Minimized)
            {
                modal.WindowState = FormWindowState.Normal;
            }
            // 显式唤起只做常规激活：不置顶、不 SetForegroundWindow，
            // 避免置顶闪烁与抢夺前台焦点（托盘显式 Activate 语义保留）。
            modal.Show();
            modal.BringToFront();
            modal.Activate();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ShowDashboard()
    {
        if ((_capturing || _settingsOpen || _statsOpen) && BringActiveModalToFront())
        {
            return;
        }
        Dashboard dashboard = _dashboard;
        if (dashboard == null) { return; }
        try
        {
            dashboard.Show();   // 非模态：与启动打开的同一实例
            if (dashboard.WindowState == FormWindowState.Minimized)
            {
                dashboard.WindowState = FormWindowState.Normal;
            }
            dashboard.Activate();
        }
        catch { }
    }

    private void HideDashboard()
    {
        Dashboard dashboard = _dashboard;
        if (dashboard == null) { return; }
        try { dashboard.Hide(); } catch { }
    }

    // 切换推送键、关闭设置后刷新主界面视图。
    private void RefreshDashboard()
    {
        UpdateStatus();
        Dashboard dashboard = _dashboard;
        if (dashboard == null) { return; }
        try { dashboard.RefreshView(); } catch { }
    }

    private void UpdateStatus()
    {
        if (_dashboard != null && !_dashboard.IsDisposed)
            _dashboard.SetStatus(Blocked ? "已暂停" : _active ? "录音中" :
                _pending != null ? "识别中" : Settings.Ready ? "就绪" : "待配置");
    }

    private void HudListening(IntPtr target, Func<float> level,
        Func<float> rhythm, Func<float> accent)
    {
        VoiceHud hud = _hud;
        if (hud == null) { return; }
        try { hud.Listening(target, level, rhythm, accent); }
        catch { }
    }

    private void HudThinking()
    {
        VoiceHud hud = _hud;
        if (hud == null) { return; }
        try { hud.Thinking(); } catch { }
    }

    private void HudResult(string text, bool error)
    {
        VoiceHud hud = _hud;
        if (hud == null) { return; }
        try { hud.Result(text, error); } catch { }
    }

    // 静默收场：静音过滤与空白识别结果共用，浮窗只散墨淡出、不显文字。
    private void HudQuiet()
    {
        VoiceHud hud = _hud;
        if (hud == null) { return; }
        try { hud.Quiet(); } catch { }
    }

    private void DismissHud()
    {
        VoiceHud hud = _hud;
        if (hud == null) { return; }
        try { hud.Dismiss(); } catch { }
    }

    // ------------------------------------------------------------------
    //  退出清理（幂等）
    // ------------------------------------------------------------------
    private void Shutdown()
    {
        if (_down) { return; }
        _down = true;

        try { if (_life != null) { _life.Cancel(); } } catch { }   // 取消在途识别
        try { SystemEvents.SessionSwitch -= OnSessionSwitch; } catch { }
        if (_clipboardTimer != null) _clipboardTimer.Dispose();
        try { if (_hook != null) { _hook.Uninstall(); } } catch { }
        try { if (_hookWindow != null) { _hookWindow.DestroyHandle(); } } catch { }
        // 在途会话的 Live 直发就地掐断（串行队列执行 Dispose，UI 线程不等 Join）。
        CancelDraft(_session);
        CancelDraft(_pending);
        DisposePendingLive(_session);
        DisposePendingLive(_pending);
        _session = null;
        _pending = null;
        if (_mic != null)
        {
            EnqueueMic(delegate { try { _mic.Dispose(); } catch { } });
            Task cleanup = _micChain;
            // 给后台停采留出有界清理时间，UI 线程可以直接退出。
            Thread waiter = new Thread(delegate() { cleanup.Wait(3000); });
            waiter.Start();
        }
        try
        {
            if (_poll != null)
            {
                _poll.Stop();
                _poll.Dispose();
            }
        }
        catch { }
        try
        {
            if (_tray != null)
            {
                _tray.Visible = false;
                _tray.Dispose();
                _tray = null;
            }
        }
        catch { }
        try { if (_menu != null) { _menu.Dispose(); } } catch { }
        try
        {
            // 状态浮窗窗体回收（与托盘/菜单同在 UI 线程，幂等可重入）。
            if (_hud != null) { _hud.Dispose(); _hud = null; }
        }
        catch { }
        try
        {
            // 主界面窗体回收：若已在退出关闭流程中释放，重复 Dispose 幂等无害。
            if (_dashboard != null) { _dashboard.Dispose(); _dashboard = null; }
        }
        catch { }
        try { SystemEvents.SessionEnding -= OnSessionEnding; } catch { }
        try
        {
            // 先释放托盘再销毁图标句柄，避免托盘仍引用已销毁 HICON。
            if (_hiconIdle != IntPtr.Zero) { Native.DestroyIcon(_hiconIdle); _hiconIdle = IntPtr.Zero; }
            if (_hiconRec != IntPtr.Zero) { Native.DestroyIcon(_hiconRec); _hiconRec = IntPtr.Zero; }
            if (_bmpIdle != null) { _bmpIdle.Dispose(); }
            if (_bmpRec != null) { _bmpRec.Dispose(); }
        }
        catch { }
        try { if (_life != null) { _life.Dispose(); } } catch { }
    }

    // ------------------------------------------------------------------
    //  推送键（主键 + Ctrl/Alt/Shift 组合）。修饰键不区分左右：任一侧按
    //  下即视为该修饰成立；主键可为功能键、搭配修饰键的常规键，或左/右
    //  修饰键单键（旧版右 Ctrl/右 Alt 兼容）。
    // ------------------------------------------------------------------
    private struct Hotkey
    {
        public uint Vk;      // 主键虚拟键码
        public bool Ctrl;    // 配置了 Ctrl 修饰
        public bool Alt;     // 配置了 Alt 修饰
        public bool Shift;   // 配置了 Shift 修饰
    }

    // ------------------------------------------------------------------
    //  一次听写会话（按键转换在 UI 线程，设备状态由串行队列持有）
    // ------------------------------------------------------------------
    private sealed class Session
    {
        public readonly long Id;
        public readonly IntPtr TargetWnd;
        private readonly int _pressTick;
        public int ReleaseTick;
        public long ReleaseElapsedMs;
        public bool Started;                   // 仅串行麦克风队列访问
        public volatile bool Cancelled;
        public volatile bool ShortReleased;
        public volatile bool Discarded;
        public volatile AliLive Live;   // 百炼 Live 会话（UI 线程建，串行队列/退出清理回收）
        public InlineDraft Draft;
        public int LiveDrafts;          // 实际提交到内联草稿的 Live 草稿数（仅 UI 线程读写）
        public Snapshot Snap;           // 会话配置快照（DoBegin 存入，RunAsync 复用）
        public readonly CancellationTokenSource CancelSource;   // 会话令牌：Esc 丢弃即取消（防备用派发）

        public Session(long id, int pressTick, IntPtr targetWnd)
        {
            Id = id;
            _pressTick = pressTick;
            TargetWnd = targetWnd;
            CancelSource = new CancellationTokenSource();
        }

        public long ElapsedAt(int tick) { return unchecked((uint)(tick - _pressTick)); }
        public long ElapsedMs { get { return ElapsedAt(Environment.TickCount); } }
    }

    [Flags]
    private enum Modifiers
    {
        None = 0,
        LCtrl = 1 << 0, RCtrl = 1 << 1,
        LAlt = 1 << 2, RAlt = 1 << 3,
        LShift = 1 << 4, RShift = 1 << 5,
        LWin = 1 << 6, RWin = 1 << 7,
        Ctrl = LCtrl | RCtrl, Alt = LAlt | RAlt, Shift = LShift | RShift, Win = LWin | RWin
    }

    private static Modifiers ModifierForKey(uint vk)
    {
        switch (vk)
        {
            case Native.VkLControl: return Modifiers.LCtrl;
            case Native.VkRControl: return Modifiers.RCtrl;
            case Native.VkLMenu: return Modifiers.LAlt;
            case Native.VkRMenu: return Modifiers.RAlt;
            case Native.VkLShift: return Modifiers.LShift;
            case Native.VkRShift: return Modifiers.RShift;
            case Native.VkLWin: return Modifiers.LWin;
            case Native.VkRWin: return Modifiers.RWin;
            default: return Modifiers.None;
        }
    }

    private sealed class KeyboardMessageWindow : NativeWindow
    {
        private readonly Program _owner;

        public KeyboardMessageWindow(Program owner)
        {
            _owner = owner;
            CreateParams parameters = new CreateParams();
            parameters.Parent = new IntPtr(-3);   // HWND_MESSAGE
            CreateHandle(parameters);
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg != Native.WmPhysicalKey)
            {
                base.WndProc(ref message);
                return;
            }
            if (_owner._down) { return; }
            uint key = unchecked((uint)message.WParam.ToInt64());
            uint vk = key & 0xff;
            int tick = Native.GetMessageTime();
            if ((key & 0x100) != 0)
            {
                _owner.OnKeyDown(vk, tick, message.LParam, (Modifiers)(key >> 9));
            }
            else { _owner.OnKeyUp(vk, tick); }
        }
    }

    // ------------------------------------------------------------------
    //  WH_KEYBOARD_LL 专用 Win32 消息泵。回调只投递物理按键并透传。
    // ------------------------------------------------------------------
    private sealed class KeyboardHook
    {
        private readonly IntPtr _target;
        private readonly Native.LowLevelKeyboardProc _proc;
        private Thread _thread;
        private volatile uint _threadId;
        private volatile bool _stopping;
        private Modifiers _modifiers;   // 只在钩子消息泵线程更新

        public KeyboardHook(IntPtr target)
        {
            _target = target;
            _proc = HookProc;
        }

        public bool Install(out int error)
        {
            if (_thread != null && _thread.IsAlive)
            {
                error = 0;
                return false;
            }

            _stopping = false;
            TaskCompletionSource<int> ready = new TaskCompletionSource<int>();
            _thread = new Thread(() => Pump(ready));
            _thread.IsBackground = true;
            _thread.Name = "KeyboardHook.Win32Pump";
            _thread.Start();
            if (!ready.Task.Wait(1000))
            {
                error = 1460;   // ERROR_TIMEOUT
                Uninstall();
                return false;
            }
            error = ready.Task.Result;
            return error == 0;
        }

        public bool Reinstall(int reason)
        {
            uint threadId = _threadId;
            return threadId != 0 && Native.PostThreadMessage(threadId, Native.WmReloadHook,
                new IntPtr(reason), IntPtr.Zero);
        }

        public void SyncModifiers()
        {
            uint threadId = _threadId;
            if (threadId != 0)
            {
                Native.PostThreadMessage(threadId, Native.WmSyncModifiers, IntPtr.Zero, IntPtr.Zero);
            }
        }

        public void Uninstall()
        {
            _stopping = true;
            uint threadId = _threadId;
            if (threadId != 0)
            {
                Native.PostThreadMessage(threadId, Native.WmQuit, IntPtr.Zero, IntPtr.Zero);
            }
            if (_thread != null && _thread.IsAlive) { _thread.Join(1000); }
        }

        private void Pump(TaskCompletionSource<int> ready)
        {
            IntPtr hook = IntPtr.Zero;
            try
            {
                Native.PumpMessage message;
                Native.PeekMessage(out message, IntPtr.Zero, 0, 0, 0);   // 先创建线程消息队列
                _threadId = Native.GetCurrentThreadId();
                if (_stopping) { return; }
                int error;
                RefreshModifiers();
                hook = InstallNativeHook(0, out error);
                ready.TrySetResult(error);
                if (hook == IntPtr.Zero) { return; }

                while (!_stopping && Native.GetMessage(out message, IntPtr.Zero, 0, 0) > 0)
                {
                    if (message.Id == Native.WmReloadHook)
                    {
                        IntPtr replacement = InstallNativeHook(message.WParam.ToInt32(), out error);
                        if (replacement != IntPtr.Zero)
                        {
                            if (hook != IntPtr.Zero) { Native.UnhookWindowsHookEx(hook); }
                            hook = replacement;
                        }
                    }
                    else if (message.Id == Native.WmSyncModifiers)
                    {
                        RefreshModifiers();
                    }
                    else
                    {
                        Native.DispatchMessage(ref message);
                    }
                }
            }
            finally
            {
                if (hook != IntPtr.Zero) { Native.UnhookWindowsHookEx(hook); }
                _threadId = 0;
                ready.TrySetResult(1460);
            }
        }

        private IntPtr InstallNativeHook(int reason, out int error)
        {
            IntPtr hook = Native.SetWindowsHookEx(Native.WhKeyboardLl, _proc, Native.GetModuleHandleW(null), 0);
            error = hook == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
            Diag("hook action=" + (reason == 0 ? "install" : reason == 1 ? "timer" : "session")
                + " win32=" + error);
            return hook;
        }

        private void RefreshModifiers()
        {
            Modifiers current = Modifiers.None;
            if (IsDown(Native.VkRControl)) { current |= Modifiers.RCtrl; }
            if (IsDown(Native.VkLMenu)) { current |= Modifiers.LAlt; }
            if (IsDown(Native.VkRMenu)) { current |= Modifiers.RAlt; }
            // AltGr 的合成左 Ctrl 可出现在异步键态里，只保留已观察到的物理左 Ctrl。
            if (IsDown(Native.VkLControl)
                && ((current & Modifiers.RAlt) == 0 || (_modifiers & Modifiers.LCtrl) != 0))
            {
                current |= Modifiers.LCtrl;
            }
            if (IsDown(Native.VkLShift)) { current |= Modifiers.LShift; }
            if (IsDown(Native.VkRShift)) { current |= Modifiers.RShift; }
            if (IsDown(Native.VkLWin)) { current |= Modifiers.LWin; }
            if (IsDown(Native.VkRWin)) { current |= Modifiers.RWin; }
            _modifiers = current;
        }

        private void PostKey(uint vk, bool isDown)
        {
            Modifiers bit = ModifierForKey(vk);
            _modifiers = isDown ? _modifiers | bit : _modifiers & ~bit;
            // 物理按住的 Ctrl 侧同步给 InlineDraft：Chrome 批末是否恢复
            // Ctrl 不信任被注入污染的异步键态（见 InlineDraft.Flush）。
            InlineDraft.NotePhysicalCtrl(vk, isDown);
            IntPtr targetWnd = isDown ? Native.GetForegroundWindow() : IntPtr.Zero;
            // WParam 包含键码、按下标志和修饰键快照；LParam 携带前台窗口快照。
            int key = (int)vk | (isDown ? 0x100 : 0) | ((int)_modifiers << 9);
            Native.PostMessage(_target, Native.WmPhysicalKey, new IntPtr(key), targetWnd);
        }

        private IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam)
        {
            if (!_stopping && code == 0 && lParam != IntPtr.Zero)
            {
                int flags = Marshal.ReadInt32(lParam, 8);
                if ((flags & (Native.LlkhfInjected | Native.LlkhfLowerIlInjected)) == 0)
                {
                    int msg = wParam.ToInt32();
                    if (msg == Native.WmKeyDown || msg == Native.WmSysKeyDown)
                    {
                        PostKey((uint)Marshal.ReadInt32(lParam), true);
                    }
                    else if (msg == Native.WmKeyUp || msg == Native.WmSysKeyUp)
                    {
                        PostKey((uint)Marshal.ReadInt32(lParam), false);
                    }
                }
            }
            return Native.CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }
    }

    // ------------------------------------------------------------------
    //  Win32 互操作。INPUT 按 x64 布局（build.cmd 固定 /platform:x64）：
    //  type(4) + 填充(4) + keybd(24) = 40 字节；批量注入走结构体数组重载。
    // ------------------------------------------------------------------
    private static class Native
    {
        public const int WhKeyboardLl = 13;
        public const int WmQuit = 0x0012;
        public const int WmPhysicalKey = 0x8001;
        public const int WmReloadHook = 0x8002;
        public const int WmSyncModifiers = 0x8003;
        public const int WmKeyDown = 0x0100;
        public const int WmKeyUp = 0x0101;
        public const int WmSysKeyDown = 0x0104;
        public const int WmSysKeyUp = 0x0105;

        public const uint VkEscape = 0x1B;
        public const uint VkRControl = 0xA3;
        public const uint VkLControl = 0xA2;
        public const uint VkShift = 0x10;    // 中性 Shift（GetAsyncKeyState 双侧合并）
        public const uint VkMenu = 0x12;     // 中性 Alt（GetAsyncKeyState 双侧合并）
        public const uint VkLWin = 0x5B;
        public const uint VkRWin = 0x5C;
        public const uint VkVKey = 0x56;
        public const uint VkRMenu = 0xA5;   // 右 Alt（VK_RMENU）
        public const uint VkLMenu = 0xA4;    // 左 Alt（VK_LMENU）
        public const uint VkLShift = 0xA0;   // 左 Shift（VK_LSHIFT）
        public const uint VkRShift = 0xA1;   // 右 Shift（VK_RSHIFT）
        public const uint VkF1 = 0x70;      // 功能键下界（F1）
        public const uint VkF24 = 0x87;     // 功能键上界（F24）
        public const uint VkF4 = 0x73;
        public const uint VkF8 = 0x77;
        public const uint VkF9 = 0x78;
        public const uint VkF10 = 0x79;
        public const uint VkF12 = 0x7B;

        public const uint InputKeyboard = 1;
        public const uint KeyEventfKeyUp = 0x0002;

        // KBDLLHOOKSTRUCT.flags 的注入标记：命中即不作为按键来源（事件仍透传）。
        public const int LlkhfInjected = 0x10;          // SendInput / keybd_event 注入
        public const int LlkhfLowerIlInjected = 0x02;   // 低完整性进程注入

        public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct PumpMessage
        {
            public IntPtr Window;
            public uint Id;
            public IntPtr WParam;
            public IntPtr LParam;
            public uint Time;
            public Point Point;
            public uint Private;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PeekMessage(out PumpMessage message, IntPtr window, uint first, uint last, uint remove);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetMessage(out PumpMessage message, IntPtr window, uint first, uint last);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr DispatchMessage(ref PumpMessage message);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostThreadMessage(uint threadId, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern int GetMessageTime();

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn,
            IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode,
            IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr GetModuleHandleW(string lpModuleName);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern uint GetClipboardSequenceNumber();

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(uint vKey);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentProcessId();

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint SendInput(uint nInputs, Input[] pInputs, int cbSize);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DestroyIcon(IntPtr hIcon);

        [StructLayout(LayoutKind.Sequential)]
        public struct KeybdInput
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Explicit, Size = 40)]
        public struct Input
        {
            [FieldOffset(0)] public uint type;
            [FieldOffset(8)] public KeybdInput ki;
        }
    }
}
