// ============================================================================
//  VoiceHud.cs —— 听写过程浮窗 HUD（全局类型，无命名空间；墨浪 InkWave 版）
//
//  目标环境：C# 5 / .NET Framework 4.x / x64（与 build.cmd 一致；build.cmd
//  的编译清单已包含本文件与 InkWave.cs，InkVoice.csproj 的 <Compile>
//  清单尚未登记，接入时统一对齐）。依赖 System.Drawing / System.Windows.Forms /
//  System.Core（均在现有引用清单内）。视觉全部由主会话提供的 InkWave 渲染：
//      * 契约：InkWave 实现 IDisposable；Begin()/Scatter()/Fade() 三态切换，
//        bool Finished 标记淡出完成；Draw(Graphics g, float scale,
//        float level, float rhythm, float accent, bool dark) 内部自计时；
//        420x150 模型按 60% 缩放到 252x90，再按系统 DPI 换算像素。
//        Draw 前清透明，按墨迹命中拖动。
//      * 映射：Listening -> Begin，Thinking -> Scatter，成功 Result 与
//        Quiet -> Fade 到 Finished 再隐藏；其余 Result 保留纯文字反馈并淡出。
//
//  对外接口（构造须在 UI 线程；实例方法可在任意线程调用，自动经
//  BeginInvoke 转回 UI 线程，全部绝不抛出异常）：
//      VoiceHud hud = new VoiceHud();
//      hud.Listening(IntPtr target, Func<float> level)            // 录音中
//      hud.Listening(IntPtr target, Func<float> level,
//                    Func<float> rhythm, Func<float> accent)      // 同上+节奏/强调
//      hud.Thinking()                                            // 识别等待中
//      hud.Result(string text, bool error)                        // 结果反馈/成功淡出
//      hud.Quiet()                                               // 静默散墨淡出（静音/空白）
//      hud.Dismiss()                                             // 立即隐藏
//      VoiceHud.ShowPositionDialog(IWin32Window owner)            // 静态：位置设置
//
//  各状态语义（对齐 Program 的消息队列路径）：
//    * Listening：target 为录音开始时的前台窗口（见 Session.TargetWnd），
//      用于选定“当前输入屏”；level/rhythm/accent 均在 UI 线程按帧调用
//      （15ms 连续刷新，约 66 Hz）返回 0..1，可为 null（按 0 处理），任何
//      异常一律按 0 处理。level 保留约 -48dBFS 噪声门（门下精确 0），其余
//      动态（VU 平滑、扩张）全部交给 InkWave 内部计时，本类原样送帧。
//      每次开录重读一次落盘位置（拖动与设置对话框均为权威源）。
//    * Thinking：识别已提交未返回。仅 Scatter 墨浪动画，无任何文字
//      （不显示计时，也不显示“Transcribing…”——已按要求移除）。
//    * Result：识别结束。text 为调用方已脱敏的提示；成功主线
//      （“已输入。”/“已取消本条。”，error=false）调 Fade，待 InkWave.Finished
//      后隐藏（约 6 秒兜底防挂）；仅复制与错误保留纯文字反馈
//      （约 1.4 秒 / 3 秒后自动隐藏），墨浪同时淡出。
//    * Quiet：静默收场（静音过滤/空白识别结果）。不显任何文字，墨浪直接
//      散开淡出（Fade 内含 Scatter），完成后隐藏（约 6 秒兜底防挂）。
//    * Dismiss：取消录音、Esc 丢弃、会话收尾或退出时调用，幂等。
//
//  位置与拖动：
//    * 默认定位：目标窗口所在屏（缺失时依次退到前台窗口中心、鼠标位置、
//      主屏）工作区底部居中，距底部 18 逻辑像素；多屏跨屏时跟随录音开始
//      时的输入屏，同一会话内不漂移；
//    * 直接拖动不抢焦点：帧循环按 GetCursorPos 轮询，光标位于墨浪实像素
//      （alpha >= 16，InkWave 中心拖动区 alpha=255 恒可抓取）之上时临时
//      摘除 WS_EX_TRANSPARENT，WM_NCHITTEST 命中即返回 HTCAPTION 走系统
//      原生移动；WS_EX_NOACTIVATE + WM_MOUSEACTIVATE/MA_NOACTIVATE 双保险，
//      拖动全程绝不激活、绝不抢焦点；光标离开墨浪或松手后自动恢复点击
//      穿透，透明区域照旧完全穿透（拖动期间冻结帧推送，分层表面随窗
//      原子移动，无残影无回跳）；
//    * 位置持久化：拖动落点即刻落盘 %LOCALAPPDATA%\inkvoice\
//      hud-position.txt（"x,y" 明文；"auto" 或缺失 = 默认定位，读写失败
//      静默按默认/会话内值兜底），下次 Listening 重读并夹回所在屏工作区；
//    * ShowPositionDialog(owner)：设置窗口（Settings.cs 的“浮窗位置”入口
//      已接线）模态弹出；屏幕上另起一个真实 VoiceHud 预览实例（真实
//      尺寸、真实墨浪、真实拖动手感，电平为内置模拟），循环演示
//      录音 -> 识别 -> 成功淡出；对话框提供“恢复默认 / 取消 / 确定”，
//      仅“确定”把预览落点落盘（含“恢复默认”后的 auto）。
//
//  窗体特性（沿用原架构）：
//    * 顶层浮窗：WS_EX_LAYERED|WS_EX_TRANSPARENT|WS_EX_NOACTIVATE
//      |WS_EX_TOPMOST|WS_EX_TOOLWINDOW + ShowWithoutActivation +
//      WM_MOUSEACTIVATE/MA_NOACTIVATE；不出现在任务栏与 Alt+Tab；
//    * 缩放：全部度量以 96dpi 逻辑像素 × 屏幕实际 DPI 比例计算，字体按
//      像素尺寸随缩放重建；进程系统 DPI 感知由应用清单统一声明；
//    * 精绘防闪烁：内容整帧绘入 32bpp ARGB 离屏位图（每帧先整帧清透明），
//      逐像素预乘后经 UpdateLayeredWindow 原子提交（位置+尺寸+像素一次
//      到位），全程无 WM_PAINT/WM_ERASEBKGND 参与；动画态逐帧重绘，静
//      态态整帧跳过，句柄重建或推送失败下一拍自动重推自愈；
//    * 构造期安全：OnResize 在渲染资源就绪前一律空吞；HUD 仅装饰性，
//      任何内部异常一律吞掉、绝不外抛（含 ShowPositionDialog）。
// ============================================================================

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

/// <summary>
/// 听写过程浮窗：三态墨浪（InkWave）——录音 Begin/识别 Scatter/收场 Fade，
/// 成功主线与静默收场（Quiet：静音过滤/空白结果）只散墨淡出，仅复制与错
/// 误保留纯文字反馈。默认贴当前输入屏底部居中，可直接按住墨浪拖动
/// （不抢焦点），落点持久化；ShowPositionDialog 提供可拖真实预览与重置。
/// 仅装饰性组件，所有公开成员在任何内部错误下均不抛出异常。
/// </summary>
public sealed class VoiceHud : Form
{
    // ------------------------------------------------------------------
    //  度量常量（96dpi 逻辑像素，渲染时乘以缩放比）
    // ------------------------------------------------------------------
    private const float CanvasW = 252f;
    private const float CanvasH = 90f;
    private const float LabelFontPx = 16f;     // 结果反馈文字（粗体，像素）
    private const float TextPadX = 18f;       // 结果文字左右留白
    private const float BottomMargin = 18f;    // 默认定位距工作区底部
    private const float TextSlack = 2f;        // 文字测量余量（像素）
    private const int ResultOkMs = 1400;       // 非错误反馈停留
    private const int ResultErrMs = 3000;     // 错误反馈停留
    private const int QuietFadeMaxMs = 6000;  // 成功淡出兜底上限（防 Finished 卡死）
    private const int AnimFastMs = 15;         // 动画帧距（含结果态淡出）
    private const int DpiRecheckMs = 2000;     // DPI 复核间隔
    private const int LogPixelsX = 88;         // GetDeviceCaps(LOGPIXELSX)
    private const int HitAlpha = 1;            // 中心透明拖动区也可抓取

    // 电平采样（level/rhythm/accent 均为 0..1；仅保留噪声门，动态交 InkWave）
    private const float LevelGate = 0.004f;     // 噪声门 ≈ -48dBFS：门下视为静音

    // ------------------------------------------------------------------
    //  可变状态（全部仅在 UI 线程访问）
    // ------------------------------------------------------------------
    private Phase _phase;
    private IntPtr _target;          // 录音开始时的前台窗口（选屏基准）
    private Func<float> _level;      // 实时电平回调（0..1，可为 null）
    private Func<float> _rhythm;    // 节奏回调（0..1，可为 null）
    private Func<float> _accent;    // 强调回调（0..1，可为 null）
    private Screen _screen;          // 当前输入屏（会话内保持不变）
    private Stopwatch _animClock;    // 预览模拟电平的连续时基
    private float _levelNow;         // 本帧采样电平（0..1）
    private float _rhythmNow;        // 本帧采样节奏（0..1）
    private float _accentNow;        // 本帧采样强调（0..1）
    private string _resultText;      // 结果反馈文案（已脱敏，原样展示）
    private bool _quiet;            // 成功主线：淡出即隐、不显文字
    private int _hideAt;            // 非静默反馈自动隐藏时刻（TickCount）
    private int _quietDeadline;     // 成功淡出兜底时刻（TickCount）
    private Point? _userPos;        // 自定义位置（null = 默认底部居中）
    private bool _dragging;         // 原生标题拖动进行中（冻结帧推送）
    private bool _hitThrough = true;// 当前 WS_EX_TRANSPARENT 实际状态
    private bool _preview;          // 预览实例（ShowPositionDialog 专用）
    private InkWave _ink;           // 墨浪渲染器（主会话提供，IDisposable）

    // ------------------------------------------------------------------
    //  渲染资源（_frame/_anim 保留原名，供验收定位）
    // ------------------------------------------------------------------
    private Bitmap _scratch;                   // 测量用小位图
    private Graphics _scratchG;                // 测量用 Graphics
    private StringFormat _sf;                  // 排版：垂直居中/超宽省略号兜底
    private Bitmap _frame;                     // 当前离屏帧（直通 ARGB）
    private Graphics _frameG;                  // 帧常驻 Graphics（随帧重建）
    private Font _fontLabel;                   // 结果反馈文字（粗体）
    private float _fontScale;                  // 字体构建时的缩放比
    private SolidBrush _brushTextMain;         // 结果主文字（亮色）
    private SolidBrush _brushShadow;           // 细阴影（暗色）
    private System.Windows.Forms.Timer _anim;   // 动画/自动隐藏计时

    // 文字测量缓存（字体重建时失效）：帧循环不再逐帧 MeasureString
    private string _mKeyLabel; private float _mWLabel;

    // ------------------------------------------------------------------
    //  DPI 缓存与整帧变化检测（分层表面 ULW 后持续有效）
    // ------------------------------------------------------------------
    private bool _dpiCached;
    private float _dpiScale = 1f;
    private int _dpiCheckAt;
    private IntPtr _pushHandle;                // 上次成功推送时的窗口句柄
    private Phase _pushPhase;
    private float _pushScale;
    private int _pushW;
    private int _pushH;
    private int _pushX;
    private int _pushY;
    private string _pushLabel;

    // ------------------------------------------------------------------
    //  分层窗口推送资源（DIB + 内存 DC；_stage 兼作拖动命中的 alpha 查询源）
    // ------------------------------------------------------------------
    private IntPtr _dib;          // CreateDIBSection 位图句柄
    private IntPtr _dibBits;      // 像素缓冲首地址（预乘 BGRA）
    private IntPtr _memDc;        // 内存 DC（选入 _dib）
    private IntPtr _memOld;       // 内存 DC 原默认位图
    private int _dibW;            // 当前 DIB 宽
    private int _dibH;            // 当前 DIB 高
    private byte[] _stage;         // 预乘暂存（复用，避免每帧分配）

    private static string _familyName;   // 解析一次的字体族名

    private enum Phase { Hidden, Listening, Thinking, ResultShown }

    // ------------------------------------------------------------------
    //  构造（请在 UI 线程调用）。进程系统 DPI 感知由应用清单统一声明，
    //  本文件不做任何 DPI 感知级调用。InkWave 构建失败时按空画布降级，
    //  绝不外抛。
    // ------------------------------------------------------------------
    public VoiceHud()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        AutoScaleMode = AutoScaleMode.None;

        _scratch = new Bitmap(4, 4, PixelFormat.Format32bppArgb);
        _scratchG = Graphics.FromImage(_scratch);

        _sf = new StringFormat(StringFormat.GenericTypographic);
        _sf.FormatFlags |= StringFormatFlags.NoWrap;
        _sf.Alignment = StringAlignment.Near;
        _sf.LineAlignment = StringAlignment.Center;
        _sf.Trimming = StringTrimming.EllipsisCharacter;

        try { _ink = new InkWave(); }
        catch { _ink = null; }

        _brushTextMain = new SolidBrush(Color.FromArgb(0xF2, 0xF4, 0xF8));
        _brushShadow = new SolidBrush(Color.FromArgb(150, 0, 0, 0));

        _anim = new System.Windows.Forms.Timer();
        _anim.Tick += OnAnimTick;
    }

    // ------------------------------------------------------------------
    //  公开接口（实例方法任意线程可调，自动转回 UI 线程；绝不抛出）
    // ------------------------------------------------------------------

    /// <summary>
    /// 录音中：贴 target 窗口所在屏底部居中（自定义位置时贴其所在屏），
    /// 墨浪 Begin。level 按帧返回 0..1 线性峰值，可为 null（按静默处理），
    /// 任何异常一律按 0 处理；rhythm/accent 恒按 0 处理。
    /// </summary>
    public void Listening(IntPtr target, Func<float> level)
    {
        Listening(target, level, null, null);
    }

    /// <summary>
    /// 录音中（四参重载）：rhythm/accent 与 level 同一采样路径，按帧返回
    /// 0..1，可为 null，任何异常一律按 0 处理；原样透传给 InkWave.Draw。
    /// </summary>
    public void Listening(IntPtr target, Func<float> level,
        Func<float> rhythm, Func<float> accent)
    {
        RunOnUi(delegate
        {
            _target = target;
            _level = level;
            _rhythm = rhythm;
            _accent = accent;
            _screen = ScreenForTarget(target);
            Point? loaded;
            if (TryLoadUserPos(out loaded)) { _userPos = loaded; }
            _resultText = null;
            _quiet = false;
            ResetBackground();
            try { if (_ink != null) { _ink.Begin(); } } catch { }
            if (_animClock == null) { _animClock = Stopwatch.StartNew(); }
            else { _animClock.Restart(); }
            _levelNow = 0f;
            _rhythmNow = 0f;
            _accentNow = 0f;
            _phase = Phase.Listening;
            StartAnim(AnimFastMs);
            PresentFrame();
        });
    }

    /// <summary>
    /// 识别等待中：仅墨浪 Scatter 动画，无任何文字（不显示计时与
    /// “Transcribing…”）。沿用 Listening 选定的屏幕；未经 Listening 直接
    /// 调用时按前台窗口/主屏选屏。
    /// </summary>
    public void Thinking()
    {
        RunOnUi(delegate
        {
            if (_screen == null) { _screen = ScreenForTarget(_target); }
            try { if (_ink != null) { _ink.Scatter(); } } catch { }
            if (_animClock == null) { _animClock = Stopwatch.StartNew(); }
            else { _animClock.Restart(); }
            _phase = Phase.Thinking;
            StartAnim(AnimFastMs);
            PresentFrame();
        });
    }

    /// <summary>
    /// 结果反馈：墨浪一律 Fade 淡出。成功主线（“已输入。”/“已取消本条。”，
    /// error=false）不显文字，待 InkWave.Finished 后隐藏（约 6 秒兜底）；
    /// 仅复制与错误保留全透明纯文字反馈（带细阴影、按实测宽度
    /// 居中、超宽省略号兜底），非错误约 1.4 秒、错误约 3 秒后自动隐藏。
    /// text 为调用方已脱敏的提示语，一律原样展示、不计字数。
    /// </summary>
    public void Result(string text, bool error)
    {
        RunOnUi(delegate
        {
            // 错误一律保留反馈；成功主线与空白文案静默淡出。
            bool quiet = !error && IsQuietResult(text);
            if (_screen == null) { _screen = ScreenForTarget(_target); }
            try { if (_ink != null) { _ink.Fade(); } } catch { }
            if (_animClock == null) { _animClock = Stopwatch.StartNew(); }
            else { _animClock.Restart(); }
            _resultText = text;
            _quiet = quiet;
            _phase = Phase.ResultShown;
            if (quiet)
            {
                _hideAt = 0;
                _quietDeadline = Environment.TickCount + QuietFadeMaxMs;
            }
            else
            {
                _hideAt = Environment.TickCount + (error ? ResultErrMs : ResultOkMs);
            }
            StartAnim(AnimFastMs);
            PresentFrame();
        });
    }

    /// <summary>
    /// 静默收场（静音过滤/空白识别结果）：不显任何文字，墨浪散开并淡出
    /// （Fade 内含 Scatter），完成后隐藏（约 6 秒兜底防挂）。直接以空白
    /// 文案走 Result 的静默主线（IsQuietResult 判空白文案为静默）；幂等，
    /// 绝不抛出异常。
    /// </summary>
    public void Quiet()
    {
        Result(string.Empty, false);
    }

    // 静默主线判定：空白文案（Quiet 的静音过滤/空白识别结果）与“已输
    // 入。”/“已取消本条。”（对齐 Program 的固定文案）一律不显字、淡出即
    // 隐藏，其余（仅复制/错误）保留反馈。
    private static bool IsQuietResult(string text)
    {
        return string.IsNullOrWhiteSpace(text)
            || string.Equals(text, "已输入。", StringComparison.Ordinal)
            || string.Equals(text, "已取消本条。", StringComparison.Ordinal);
    }

    /// <summary>
    /// 立即隐藏并停止动画。幂等；隐藏态调用无任何效果。
    /// </summary>
    public void Dismiss()
    {
        RunOnUi(delegate
        {
            _phase = Phase.Hidden;
            ResetBackground();
            _pushHandle = IntPtr.Zero;   // 复位推送态：下次显示必走完整路径
            _dragging = false;
            try { SetHitThrough(true); } catch { }
            try { if (_anim.Enabled) { _anim.Stop(); } } catch { }
            try { if (Visible) { Hide(); } } catch { }
        });
    }

    /// <summary>
    /// 浮窗位置设置（仅 UI 线程；返回 OK = 已把预览落点落盘，其余一律不
    /// 落盘）。屏幕上显示真实预览（真实尺寸、真实墨浪与拖动手感、模拟
    /// 电平，不抢焦点）；对话框提供“恢复默认/取消/确定”。任何内部故障
    /// 均不外抛，返回 Cancel。
    /// </summary>
    // 当前打开的浮窗位置对话框，供主程序在 Z 序被遮挡时前置唤醒。
    public static Form ActivePositionDialog { get; private set; }

    public static DialogResult ShowPositionDialog(IWin32Window owner)
    {
        try
        {
            using (VoiceHud preview = new VoiceHud())
            using (HudPositionDialog dialog = new HudPositionDialog(preview))
            {
                ActivePositionDialog = dialog;
                try
                {
                    try { preview.BeginPreview(); } catch { }
                    DialogResult result = owner != null
                        ? dialog.ShowDialog(owner)
                        : dialog.ShowDialog();
                    if (result == DialogResult.OK)
                    {
                        try { preview.CommitPreviewPosition(); } catch { }
                    }
                    return result;
                }
                finally
                {
                    if (ReferenceEquals(ActivePositionDialog, dialog))
                    {
                        ActivePositionDialog = null;
                    }
                }
            }
        }
        catch
        {
            // HUD 契约：设置界面任何内部故障不外抛。
            return DialogResult.Cancel;
        }
    }

    // ------------------------------------------------------------------
    //  线程投递与动画驱动
    // ------------------------------------------------------------------
    private void RunOnUi(MethodInvoker work)
    {
        try
        {
            if (IsHandleCreated && InvokeRequired)
            {
                BeginInvoke(work);
                return;
            }
            work();
        }
        catch
        {
            // HUD 纯装饰：任何投递失败静默丢弃。
        }
    }

    private void StartAnim(int interval)
    {
        if (_anim.Interval != interval) { _anim.Interval = interval; }
        if (!_anim.Enabled) { _anim.Start(); }
    }

    private void OnAnimTick(object sender, EventArgs e)
    {
        if (_anim == null) { return; }   // 构造/释放期防御：未就绪不驱动
        try
        {
            if (_dragging) { return; }   // 原生拖动中：冻结帧推送与穿透切换
            if (_preview) { PreviewTick(); return; }
            switch (_phase)
            {
                case Phase.Listening:
                    SampleInputs();
                    PresentFrame();
                    break;
                case Phase.Thinking:
                    PresentFrame();   // 连续动画：整帧重绘（InkWave 自计时）
                    break;
                case Phase.ResultShown:
                    if (_quiet)
                    {
                        // 成功主线：淡出完成即隐藏（带兜底防卡）。
                        if (InkFinished() || Environment.TickCount - _quietDeadline >= 0)
                        {
                            Dismiss();
                        }
                        else
                        {
                            PresentFrame();
                        }
                    }
                    else if (Environment.TickCount - _hideAt >= 0)
                    {
                        Dismiss();
                    }
                    else
                    {
                        // 淡出 + 文字停留：按拍复查，淡出完成后整帧跳过。
                        PresentFrame();
                    }
                    break;
                default:
                    try { if (_anim.Enabled) { _anim.Stop(); } } catch { }
                    break;
            }
            UpdateHitThrough();
        }
        catch
        {
            // 单帧故障：吞掉，下一拍自然重试（PresentFrame 内部已全兜底）。
        }
    }

    // ------------------------------------------------------------------
    //  输入采样：level/rhythm/accent 同一路径（null/异常/NaN/Inf -> 0，
    //  夹取 0..1；level 另过约 -48dBFS 噪声门，门下精确 0）。
    // ------------------------------------------------------------------
    private void SampleInputs()
    {
        _levelNow = SampleClamped(_level, true);
        _rhythmNow = SampleClamped(_rhythm, false);
        _accentNow = SampleClamped(_accent, false);
    }

    private static float SampleClamped(Func<float> pick, bool gate)
    {
        float raw = 0f;
        if (pick != null)
        {
            try
            {
                float sample = pick();
                if (!float.IsNaN(sample) && !float.IsInfinity(sample)) { raw = sample; }
            }
            catch
            {
                raw = 0f;
            }
        }
        if (raw < 0f) { raw = 0f; }
        if (raw > 1f) { raw = 1f; }
        if (gate && raw < LevelGate) { raw = 0f; }
        return raw;
    }

    private static float Clamp01(float v)
    {
        if (float.IsNaN(v) || v < 0f) { return 0f; }
        if (v > 1f) { return 1f; }
        return v;
    }

    // InkWave 是否已完成淡出（含 6 秒兜底的判定源）。任何异常按已完成
    // 处理，绝不悬挂 HUD。
    private bool InkFinished()
    {
        try { return _ink == null || _ink.Finished; }
        catch { return true; }
    }

    // ------------------------------------------------------------------
    //  渲染管线：整帧绘制（清透明 -> InkWave -> 可选结果文字）-> 预乘 ->
    //  UpdateLayeredWindow 原子提交（无变化整帧跳过）
    // ------------------------------------------------------------------
    private void PresentFrame()
    {
        try
        {
            if (_phase == Phase.Hidden || _dragging) { return; }

            float scale = CurrentScale();
            EnsureFonts(scale);
            int w = Round(CanvasW * scale);
            int h = Round(CanvasH * scale);
            if (w < 8 || h < 8) { return; }

            int x;
            int y;
            if (!ComputePlacement(w, h, scale, out x, out y)) { return; }
            SyncBackgroundMode();
            if (_phase == Phase.Listening || _phase == Phase.Thinking)
                CheckBackground(new Rectangle(x, y, w, h));

            // 变化检测：动画态（录音/识别/淡出中）逐帧重绘；结果淡出完成
            // 后的静态帧无变化整帧跳过（分层表面持续有效），句柄重建或未
            // 显示时走完整路径。
            bool animating = _phase == Phase.Listening || _phase == Phase.Thinking
                || !InkFinished();
            if (Visible && _pushHandle == Handle && !animating
                && !NeedsRedrawStatic(scale, w, h, x, y))
            {
                return;
            }

            EnsureFrame(w, h);
            EnsureBuffers(w, h);
            if (_frame == null || _frameG == null || _dibBits == IntPtr.Zero) { return; }

            DrawFrame(_frameG, w, h, scale);
            BlitPremultiplied(w, h);

            if (!Visible)
            {
                // 隐藏态先静默就位再显示：分层窗口在首次 ULW 前不绘制，
                // 与紧随的 ULW 同在一条消息内完成，无任何中间残影。
                SuspendLayout();
                try { SetBounds(x, y, w, h, BoundsSpecified.All); }
                finally { ResumeLayout(false); }
                Visible = true;   // ShowWithoutActivation：SW_SHOWNOACTIVATE
            }
            if (!PushLayered(x, y, w, h)) { return; }

            // 推送成功才记录帧签名：失败时下一拍自动重试（自愈）。
            _pushHandle = Handle;
            _pushPhase = _phase;
            _pushScale = scale;
            _pushW = w;
            _pushH = h;
            _pushX = x;
            _pushY = y;
            _pushLabel = (_phase == Phase.ResultShown && !_quiet) ? ResultCaption() : null;
        }
        catch
        {
            // 渲染故障只丢一帧：HUD 绝不外抛、绝不影响主流程。
        }
    }

    // 静态帧变化检测（仅结果淡出完成后使用）：任一视觉输入变化才重推。
    private bool NeedsRedrawStatic(float scale, int w, int h, int x, int y)
    {
        if (_phase != _pushPhase) { return true; }
        if (scale != _pushScale) { return true; }
        if (w != _pushW || h != _pushH) { return true; }
        if (x != _pushX || y != _pushY) { return true; }
        string label = (_phase == Phase.ResultShown && !_quiet) ? ResultCaption() : null;
        if (!string.Equals(label, _pushLabel, StringComparison.Ordinal)) { return true; }
        return false;
    }

    // 整帧绘制：先整帧清透明（无底板残影，InkWave 契约），再画墨浪；非
    // 静默结果态叠加居中文字反馈（超宽省略号兜底），线字均带细阴影。
    private void DrawFrame(Graphics g, int w, int h, float scale)
    {
        g.Clear(Color.Transparent);

        float level = 0f;
        float rhythm = 0f;
        float accent = 0f;
        if (_phase == Phase.Listening)
        {
            level = _levelNow;
            rhythm = _rhythmNow;
            accent = _accentNow;
        }
        if (_ink != null)
        {
            try { _ink.Draw(g, scale * .6f, level, rhythm, accent, DarkFlag()); }
            catch { }
        }

        if (_phase == Phase.ResultShown && !_quiet)
        {
            string text = ResultCaption();
            if (!string.IsNullOrEmpty(text))
            {
                float padX = TextPadX * scale;
                float maxW = (float)w - 2f * padX;
                if (maxW > 8f)
                {
                    float textW = MeasureLabel(text);
                    float boxW = Math.Min(textW, maxW);
                    float tx = textW <= maxW ? ((float)w - textW) / 2f : padX;
                    DrawShadowText(g, text, _fontLabel, tx, 0f, h, boxW, scale);
                }
            }
        }
    }

    // 透明态文字：亮色主字 + 四向对角细阴影垫底（主字覆盖阴影内部，
    // 外圈 1 像素暗环托出字形——黑桌面靠亮主字、白桌面靠暗环），黑白
    // 桌面皆清晰；超宽省略号兜底。
    private void DrawShadowText(Graphics g, string text, Font font,
        float x, float y, float h, float width, float scale)
    {
        if (string.IsNullOrEmpty(text) || width <= 4f) { return; }
        float off = Math.Max(1f, 0.9f * scale);
        g.DrawString(text, font, _brushShadow, new RectangleF(x - off, y - off, width, h), _sf);
        g.DrawString(text, font, _brushShadow, new RectangleF(x + off, y - off, width, h), _sf);
        g.DrawString(text, font, _brushShadow, new RectangleF(x - off, y + off, width, h), _sf);
        g.DrawString(text, font, _brushShadow, new RectangleF(x + off, y + off, width, h), _sf);
        g.DrawString(text, font, _brushTextMain, new RectangleF(x, y, width, h), _sf);
    }

    // 结果反馈文案：调用方传入的已是脱敏提示（未识别/仅复制/错误等），
    // 一律原样展示、不计字数；空值退化为“完成”。超宽由绘制端省略号兜底。
    private string ResultCaption()
    {
        string text = _resultText;
        if (string.IsNullOrEmpty(text)) { return "完成"; }
        return text;
    }

    // auto 背景采样：只读浮窗矩形，60×30 行主序亮度格；每格横向 1/4、
    // 2/4、3/4 与纵向 1/3、2/3 六探针取中值。原始像素不离开工作线程。
    private const int BackgroundSampleMs = 100;
    private const int BackgroundCols = 60;
    private const int BackgroundRows = 30;
    private const int BackgroundCells = BackgroundCols * BackgroundRows;
    private const int OcclusionAlpha = 16;
    private const int PureTolerance = 20;
    private const int PureMinimum = 60;

    private bool _whiteInk = Visuals.Dark;
    private volatile bool _sampling;
    private Rectangle _sampleRect;
    private readonly Stopwatch _sampleAge = new Stopwatch();
    private byte[] _background;
    private int _sampleId;
    private Visuals.InkMode _backgroundMode = Visuals.HudInk;

    private bool DarkFlag()
    {
        return Visuals.HudInk == Visuals.InkMode.Auto ? _whiteInk : Visuals.HudInk == Visuals.InkMode.White;
    }

    internal static bool UseWhite(int brightness, bool previous)
    {
        return UseWhite((double)brightness, previous);
    }

    private static bool UseWhite(double brightness, bool previous)
    {
        return brightness < 105 || (brightness <= 143 && previous);
    }

    // 隐藏、手动墨色与位置变化都使旧格及在途采样失效。_sampling 不在
    // 此处强清，保证任意时刻至多一个工作线程；旧结果回投时按 token 丢弃。
    private void ResetBackground()
    {
        _sampleId++;
        _sampleRect = Rectangle.Empty;
        _background = null;
        if (_ink != null) _ink.SetBackground(null);
    }

    // Visuals.SetInk 没有事件；逐帧检测手动/自动切换，立即退回整幅单色。
    private void SyncBackgroundMode()
    {
        Visuals.InkMode mode = Visuals.HudInk;
        if (mode == _backgroundMode) { return; }
        _backgroundMode = mode;
        ResetBackground();
        _pushHandle = IntPtr.Zero;
    }

    private void CheckBackground(Rectangle bounds)
    {
        if (Visuals.HudInk != Visuals.InkMode.Auto) { return; }
        if (bounds != _sampleRect)
        {
            // 同一位置之外的旧背景不能沿用；即使采样在途也先换 token。
            if (!_sampleRect.IsEmpty) ResetBackground();
            _sampleRect = bounds;
        }
        if (_sampling || (_sampleAge.IsRunning
            && _sampleAge.ElapsedMilliseconds < BackgroundSampleMs)) { return; }
        _sampleAge.Restart();
        byte[] occlusion = Visible && _pushHandle == Handle
            && bounds == new Rectangle(_pushX, _pushY, _pushW, _pushH)
            ? InkOcclusion(_stage, _dibW, _dibH) : null;
        _sampling = true;
        int token = _sampleId;
        try
        {
            if (!System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                byte[] sample = null;
                try { sample = SampleBackground(bounds); }
                catch { sample = null; }
                finally
                {
                    try
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            _sampling = false;
                            try
                            {
                                if (sample == null || token != _sampleId
                                    || Visuals.HudInk != Visuals.InkMode.Auto
                                    || !Visible || _dragging || _pushHandle != Handle
                                    || _pushX != bounds.X || _pushY != bounds.Y
                                    || _pushW != bounds.Width || _pushH != bounds.Height)
                                {
                                    return;
                                }
                                byte[] merged = MergeBackground(sample, _background, occlusion);
                                _background = merged;
                                long sum = 0;
                                for (int i = 0; i < merged.Length; i++) { sum += merged[i]; }
                                _whiteInk = UseWhite((double)sum / merged.Length, _whiteInk);
                                if (_ink != null) _ink.SetBackground(merged);
                            }
                            catch { }
                        });
                    }
                    catch { _sampling = false; }
                }
            }))
            {
                _sampling = false;
            }
        }
        catch { _sampling = false; }
    }

    // 仅在工作线程读取浮窗矩形，回投 UI 的只有 1800 字节亮度格。
    private static byte[] SampleBackground(Rectangle bounds)
    {
        int w = bounds.Width;
        int h = bounds.Height;
        if (w <= 0 || h <= 0) { return null; }
        using (Bitmap bitmap = new Bitmap(w, h, PixelFormat.Format32bppArgb))
        {
            using (Graphics screen = Graphics.FromImage(bitmap))
            {
                screen.CopyFromScreen(bounds.X, bounds.Y, 0, 0,
                    new Size(w, h), CopyPixelOperation.SourceCopy);
            }
            BitmapData data = bitmap.LockBits(new Rectangle(0, 0, w, h),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                return SampleLuma(data);
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }
    }

    // 亮度和墨面遮挡必须使用相同的设备像素坐标，包括非整数 DPI。
    private static int ProbeX(int col, int k, int w)
    {
        return (4 * col + k) * w / (4 * BackgroundCols);
    }

    private static int ProbeY(int row, int m, int h)
    {
        return (3 * row + m) * h / (3 * BackgroundRows);
    }

    internal static byte[] SampleLuma(BitmapData data)
    {
        int w = data.Width, h = data.Height;
        int rowBytes = checked(w * 4);
        // 只复用两条扫描线，避免每次采样都在大对象堆上分配整帧。
        byte[] raw = new byte[checked(rowBytes * 2)];
        int[] probeX = new int[BackgroundCols * 3];
        for (int col = 0; col < BackgroundCols; col++)
        {
            for (int k = 1; k <= 3; k++)
            {
                probeX[col * 3 + k - 1] = ProbeX(col, k, w);
            }
        }
        byte[] grid = new byte[BackgroundCells];
        int[] probes = new int[6];
        for (int row = 0; row < BackgroundRows; row++)
        {
            for (int line = 0; line < 2; line++)
            {
                int y = ProbeY(row, line + 1, h);
                IntPtr ptr = IntPtr.Add(data.Scan0, checked(y * data.Stride));
                Marshal.Copy(ptr, raw, line * rowBytes, rowBytes);
            }
            for (int col = 0; col < BackgroundCols; col++)
            {
                int at = 0;
                for (int line = 0; line < 2; line++)
                {
                    int rowBase = line * rowBytes;
                    for (int k = 0; k < 3; k++)
                    {
                        int offset = rowBase + probeX[col * 3 + k] * 4;
                        probes[at++] = (54 * raw[offset + 2]
                            + 183 * raw[offset + 1] + 19 * raw[offset]) >> 8;
                    }
                }
                Array.Sort(probes);
                grid[row * BackgroundCols + col] = (byte)((probes[2] + probes[3]) >> 1);
            }
        }
        return grid;
    }

    // 最近已绘制帧的 alpha 遮挡格，与 SampleBackground 六探针完全同位。
    // 中心拖动保底区注入的 alpha=1 低于阈值，不会误判为墨迹。
    internal static byte[] InkOcclusion(byte[] stage, int w, int h)
    {
        if (stage == null || w <= 0 || h <= 0 || stage.Length < checked(w * h * 4))
        {
            return null;
        }
        byte[] occ = new byte[BackgroundCells];
        for (int row = 0; row < BackgroundRows; row++)
        for (int col = 0; col < BackgroundCols; col++)
        {
            int index = row * BackgroundCols + col;
            for (int m = 1; m <= 2 && occ[index] == 0; m++)
            {
                int y = ProbeY(row, m, h);
                for (int k = 1; k <= 3; k++)
                {
                    int x = ProbeX(col, k, w);
                    if (stage[(y * w + x) * 4 + 3] >= OcclusionAlpha)
                    {
                        occ[index] = 1;
                        break;
                    }
                }
            }
        }
        return occ;
    }

    // 自采遮挡合并（对齐 ink_hud.merge_background）：近纯灰底由未遮挡
    // 中值统一全格；花底/分屏的遮挡格优先取同列一致中值，否则沿用旧格，
    // 首采退同列未遮挡均值，全列遮挡退全格未遮挡中值。
    internal static byte[] MergeBackground(byte[] sample, byte[] old, byte[] occ)
    {
        if (sample == null || sample.Length != BackgroundCells)
        {
            throw new ArgumentException("sample must be a 60x30 byte grid", "sample");
        }
        if (occ == null) { return (byte[])sample.Clone(); }
        if (occ.Length != BackgroundCells)
        {
            throw new ArgumentException("occ must be a 60x30 byte grid", "occ");
        }
        if (old != null && old.Length != BackgroundCells)
        {
            throw new ArgumentException("old must be a 60x30 byte grid", "old");
        }

        int[] clean = new int[BackgroundCells];
        int cleanCount = 0;
        for (int i = 0; i < BackgroundCells; i++)
        {
            if (occ[i] == 0) { clean[cleanCount++] = sample[i]; }
        }
        if (cleanCount == 0)
        {
            return old != null ? (byte[])old.Clone() : (byte[])sample.Clone();
        }
        Array.Sort(clean, 0, cleanCount);
        int mid = clean[cleanCount / 2];
        int trim = cleanCount / 40;
        if (cleanCount >= PureMinimum
            && clean[cleanCount - 1 - trim] - clean[trim] <= PureTolerance)
        {
            byte[] solid = new byte[BackgroundCells];
            for (int i = 0; i < solid.Length; i++) { solid[i] = (byte)mid; }
            return solid;
        }

        byte[] merged = (byte[])sample.Clone();
        int[] column = new int[BackgroundRows];
        for (int col = 0; col < BackgroundCols; col++)
        {
            int count = 0;
            int sum = 0;
            for (int row = 0; row < BackgroundRows; row++)
            {
                int index = row * BackgroundCols + col;
                if (occ[index] == 0)
                {
                    column[count++] = sample[index];
                    sum += sample[index];
                }
            }
            Array.Sort(column, 0, count);
            bool consistent = count >= 8
                && column[count - 2] - column[1] <= PureTolerance;
            int estimate = count != 0 ? (sum + count / 2) / count : mid;
            for (int row = 0; row < BackgroundRows; row++)
            {
                int index = row * BackgroundCols + col;
                if (occ[index] != 0)
                {
                    merged[index] = consistent ? (byte)column[count / 2]
                        : old != null ? old[index] : (byte)estimate;
                }
            }
        }
        return merged;
    }

    // ------------------------------------------------------------------
    //  度量 / 字体 / 缩放
    // ------------------------------------------------------------------
    private static int Round(float v)
    {
        return (int)Math.Floor((double)v + 0.5);
    }

    // 屏幕实际 DPI（进程当前感知级别下）：结果缓存 DpiRecheckMs 再复核，
    // 帧循环不再逐帧 GetDC/GetDeviceCaps。进程 DPI 感知由应用清单声明。
    private float CurrentScale()
    {
        int now = Environment.TickCount;
        if (_dpiCached && now - _dpiCheckAt >= 0 && now - _dpiCheckAt < DpiRecheckMs)
        {
            return _dpiScale;
        }
        try
        {
            IntPtr dc = Native.GetDC(IntPtr.Zero);
            if (dc != IntPtr.Zero)
            {
                try
                {
                    int dpi = Native.GetDeviceCaps(dc, LogPixelsX);
                    if (dpi > 0)
                    {
                        float scale = (float)dpi / 96f;
                        if (scale < 0.75f) { scale = 0.75f; }
                        if (scale > 3f) { scale = 3f; }
                        _dpiScale = scale;
                    }
                }
                finally
                {
                    Native.ReleaseDC(IntPtr.Zero, dc);
                }
            }
        }
        catch
        {
            // 读取失败：沿用上次缓存值。
        }
        _dpiCheckAt = now;
        _dpiCached = true;
        return _dpiScale;
    }

    private void EnsureFonts(float scale)
    {
        if (_fontLabel != null && Math.Abs(_fontScale - scale) < 0.01f) { return; }
        if (_fontLabel != null) { _fontLabel.Dispose(); _fontLabel = null; }
        string family = ResolveFamily();
        _fontLabel = new Font(family, LabelFontPx * scale, FontStyle.Bold, GraphicsUnit.Pixel);
        _fontScale = scale;

        // 字体已变：文字测量缓存随之失效。
        _mKeyLabel = null;
    }

    // 字体族解析（只做一次）：微软雅黑 UI -> 微软雅黑 -> 通用无衬线兜底。
    private static string ResolveFamily()
    {
        if (_familyName != null) { return _familyName; }
        string[] candidates = new string[] { "Microsoft YaHei UI", "Microsoft YaHei" };
        for (int i = 0; i < candidates.Length; i++)
        {
            try
            {
                using (FontFamily family = new FontFamily(candidates[i]))
                {
                    _familyName = family.Name;
                    return _familyName;
                }
            }
            catch
            {
                // 该族不存在：试下一个。
            }
        }
        _familyName = "Segoe UI";
        return _familyName;
    }

    private float Measure(string text, Font font)
    {
        if (string.IsNullOrEmpty(text)) { return 0f; }
        SizeF s = _scratchG.MeasureString(text, font, int.MaxValue, _sf);
        return s.Width + TextSlack;
    }

    // 分字体的测量缓存：帧循环内重复文本不再逐帧 MeasureString。
    private float MeasureLabel(string text)
    {
        if (string.Equals(_mKeyLabel, text, StringComparison.Ordinal)) { return _mWLabel; }
        _mWLabel = Measure(text, _fontLabel);
        _mKeyLabel = text;
        return _mWLabel;
    }

    // ------------------------------------------------------------------
    //  屏幕定位：自定义位置优先（夹回所在屏工作区），否则输入屏底部居中
    // ------------------------------------------------------------------
    private static Screen ScreenForTarget(IntPtr target)
    {
        Screen[] screens = Screen.AllScreens;
        return ScreenForWindow(target, screens) ?? ScreenForCurrentInput(screens);
    }

    private static Screen ScreenForWindow(IntPtr target, Screen[] screens)
    {
        if (target == IntPtr.Zero) { return null; }
        try
        {
            Native.Rect r;
            if (!Native.GetWindowRect(target, out r) || r.Right <= r.Left || r.Bottom <= r.Top
                || r.Left <= -10000) { return null; }
            return ScreenAtPoint(new Point((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2), screens);
        }
        catch { return null; }
    }

    private static Screen ScreenAtPoint(Point point, Screen[] screens)
    {
        foreach (Screen screen in screens)
        {
            if (screen.Bounds.Contains(point)) { return screen; }
        }
        return null;
    }

    private static Screen ScreenForCurrentInput()
    {
        return ScreenForCurrentInput(Screen.AllScreens);
    }

    private static Screen ScreenForCurrentInput(Screen[] screens)
    {
        try
        {
            Screen foreground = ScreenForWindow(Native.GetForegroundWindow(), screens);
            if (foreground != null) { return foreground; }
        }
        catch { }
        foreach (Screen screen in screens)
        {
            if (screen.Primary) { return screen; }
        }
        return screens.Length > 0 ? screens[0] : null;
    }

    private static void PlaceBottomCenter(Screen screen, int w, int h, float scale,
        out int x, out int y)
    {
        Rectangle wa = screen.WorkingArea;
        int margin = Round(BottomMargin * scale);
        x = wa.Left + (wa.Width - w) / 2;
        y = wa.Bottom - h - margin;
        if (x < wa.Left) { x = wa.Left; }
        int xMax = wa.Right - w;
        if (x > xMax) { x = Math.Max(wa.Left, xMax); }
        if (y < wa.Top) { y = wa.Top; }
    }

    // 计算落位：自定义位置 -> 夹回所在屏工作区（多屏布局变化后不丢窗）；
    // 无自定义 -> 输入屏工作区底部居中。返回 false = 无法定位（丢弃本帧）。
    private bool ComputePlacement(int w, int h, float scale, out int x, out int y)
    {
        x = 0;
        y = 0;
        Screen[] screens = Screen.AllScreens;
        Screen current = null;
        if (_screen != null)
        {
            foreach (Screen screen in screens)
            {
                if (string.Equals(screen.DeviceName, _screen.DeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    current = screen;
                    break;
                }
            }
            if (current == null) { current = ScreenForCurrentInput(screens); }
        }
        else
        {
            current = ScreenForWindow(_target, screens) ?? ScreenForCurrentInput(screens);
        }
        _screen = current;

        Point? user = _userPos;
        if (user == null)
        {
            if (current == null) { return false; }
            PlaceBottomCenter(current, w, h, scale, out x, out y);
            return true;
        }

        Screen pick = ScreenAtPoint(new Point(user.Value.X + w / 2, user.Value.Y + h / 2), screens)
            ?? current;
        if (pick == null) { return false; }

        Rectangle wa = pick.WorkingArea;
        x = user.Value.X;
        y = user.Value.Y;
        if (x < wa.Left) { x = wa.Left; }
        if (y < wa.Top) { y = wa.Top; }
        int xMax = wa.Right - w;
        if (xMax < wa.Left) { xMax = wa.Left; }
        if (x > xMax) { x = xMax; }
        int yMax = wa.Bottom - h;
        if (yMax < wa.Top) { yMax = wa.Top; }
        if (y > yMax) { y = yMax; }
        return true;
    }

    // ------------------------------------------------------------------
    //  位置持久化：%LOCALAPPDATA%\inkvoice\hud-position.txt
    //  （"x,y" 明文；"auto"/缺失 = 默认定位。对齐 Visuals 的 theme.txt
    //  惯例：明文、随用户漫游、IO 失败静默。读取失败返回 false 以保留
    //  会话内已知值，写入失败仅不落盘。）
    // ------------------------------------------------------------------
    private static readonly string PositionFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "inkvoice", "hud-position.txt");

    // 读取落盘位置。返回 false = 文件在但读取失败（保留会话内值）；
    // 文件缺失 / "auto" / 内容非法 = 合法的默认定位（true + null）。
    private static bool TryLoadUserPos(out Point? pos)
    {
        pos = null;
        try
        {
            if (!File.Exists(PositionFile)) { return true; }
            string text = File.ReadAllText(PositionFile);
            string trimmed = text.Trim();
            if (string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase)) { return true; }
            string[] parts = trimmed.Split(new char[] { ',' });
            if (parts.Length != 2) { return true; }
            int x;
            int y;
            if (!int.TryParse(parts[0].Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out x)) { return true; }
            if (!int.TryParse(parts[1].Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out y)) { return true; }
            if (x < -100000 || x > 100000 || y < -100000 || y > 100000) { return true; }
            pos = new Point(x, y);
            return true;
        }
        catch
        {
            // 读取失败：交由调用方保留会话内已知值。
            return false;
        }
    }

    private static void SaveUserPos(Point? pos)
    {
        try
        {
            string directory = Path.GetDirectoryName(PositionFile);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }
            string text = pos != null
                ? pos.Value.X.ToString(CultureInfo.InvariantCulture) + ","
                    + pos.Value.Y.ToString(CultureInfo.InvariantCulture)
                : "auto";
            File.WriteAllText(PositionFile, text);
        }
        catch
        {
            // 写入失败：本次会话内仍生效，仅不落盘。
        }
    }

    // ------------------------------------------------------------------
    //  拖动命中：帧循环轮询光标，位于墨浪实像素之上时临时摘除
    //  WS_EX_TRANSPARENT（该像素随后经 WM_NCHITTEST -> HTCAPTION 走系统
    //  原生移动，全程不激活）；离开或隐藏时恢复完全穿透。_stage 即最近
    //  一次推送的预乘 BGRA（alpha 在 +3 字节），与屏幕画面逐像素一致。
    // ------------------------------------------------------------------
    private void UpdateHitThrough()
    {
        if (!Visible || _dragging) { return; }
        bool overInk = false;
        try
        {
            Point cursor;
            if (Native.GetCursorPos(out cursor))
            {
                Point local = PointToClient(cursor);
                if (local.X >= 0 && local.Y >= 0
                    && local.X < _dibW && local.Y < _dibH
                    && AlphaAt(local.X, local.Y) >= HitAlpha)
                {
                    overInk = true;
                }
            }
        }
        catch { }
        SetHitThrough(!overInk);
    }

    private void SetHitThrough(bool transparent)
    {
        if (transparent == _hitThrough) { return; }
        try
        {
            if (IsHandleCreated)
            {
                IntPtr current = Native.GetWindowLongPtr(Handle, Native.GwlExStyle);
                long style = current.ToInt64();
                if (transparent) { style |= Native.WsExTransparent; }
                else { style &= ~Native.WsExTransparent; }
                Native.SetWindowLongPtr(Handle, Native.GwlExStyle, new IntPtr(style));
            }
        }
        catch { }
        _hitThrough = transparent;   // 失败也记账：避免每拍重试风暴
    }

    // 最近推送帧的 (x,y) 处 alpha（越界/未就绪按 0 = 穿透）。
    private int AlphaAt(int x, int y)
    {
        try
        {
            if (_stage == null || _dibW <= 0 || _dibH <= 0) { return 0; }
            if (x < 0 || y < 0 || x >= _dibW || y >= _dibH) { return 0; }
            int index = (y * _dibW + x) * 4 + 3;
            if (index >= _stage.Length) { return 0; }
            return _stage[index];
        }
        catch { return 0; }
    }

    // 拖动收尾：窗口落点即自定义位置（预览实例只改候选值，由对话框的
    // “确定”落盘；实窗直接落盘），并同步推送签名避免下一拍回跳。
    private void SyncAfterDrag()
    {
        try
        {
            Point loc = Location;
            _userPos = loc;
            _pushX = loc.X;
            _pushY = loc.Y;
            if (!_preview) { SaveUserPos(_userPos); }
        }
        catch { }
    }

    // ------------------------------------------------------------------
    //  预览模式（ShowPositionDialog 专用，仅 UI 线程）：真实尺寸、真实
    //  墨浪与拖动手感的完整实例，循环演示 录音 -> 识别 -> 成功淡出；
    //  电平/节奏/强调为内置模拟曲线（真实回调不可用，见“预览用模拟
    //  电平”的要求）。拖动经与实窗完全相同的命中路径，不抢焦点。
    // ------------------------------------------------------------------
    private Point? CandidatePosition
    {
        get { return _userPos; }
    }

    private void BeginPreview()
    {
        _preview = true;
        _target = IntPtr.Zero;
        _screen = ScreenForCurrentInput();
        Point? loaded;
        if (TryLoadUserPos(out loaded)) { _userPos = loaded; }
        _resultText = null;
        _quiet = false;
        try { if (_ink != null) { _ink.Begin(); } } catch { }
        if (_animClock == null) { _animClock = Stopwatch.StartNew(); }
        else { _animClock.Restart(); }
        _levelNow = 0f;
        _rhythmNow = 0f;
        _accentNow = 0f;
        _phase = Phase.Listening;
        StartAnim(AnimFastMs);
        PresentFrame();
    }

    private void EndPreview()
    {
        _preview = false;
        ResetBackground();
        _phase = Phase.Hidden;
        _pushHandle = IntPtr.Zero;
        _dragging = false;
        try { SetHitThrough(true); } catch { }
        try { if (_anim.Enabled) { _anim.Stop(); } } catch { }
        try { if (Visible) { Hide(); } } catch { }
    }

    private void ResetPreviewPosition()
    {
        _userPos = null;   // 恢复默认：预览即刻回到底部居中
        PresentFrame();
    }

    // 快捷锚点定位：0 = 底部居中（默认 auto），1 = 顶部居中，2 = 右下角。
    private void SetPreviewAnchor(int mode)
    {
        try
        {
            if (mode == 0)
            {
                _userPos = null;
                PresentFrame();
                return;
            }
            Screen screen = _screen ?? ScreenForCurrentInput();
            if (screen == null) { return; }
            float scale = CurrentScale();
            int w = Round(CanvasW * scale);
            int h = Round(CanvasH * scale);
            int margin = Round(BottomMargin * scale);
            Rectangle wa = screen.WorkingArea;
            int x;
            int y;
            if (mode == 1)
            {
                x = wa.Left + (wa.Width - w) / 2;
                y = wa.Top + margin;
            }
            else
            {
                x = wa.Right - w - margin;
                y = wa.Bottom - h - margin;
            }
            if (x < wa.Left) { x = wa.Left; }
            if (y < wa.Top) { y = wa.Top; }
            _userPos = new Point(x, y);
            PresentFrame();
        }
        catch { }
    }

    private void CommitPreviewPosition()
    {
        SaveUserPos(_userPos);   // 候选值含 null（恢复默认）一并落盘
    }

    // 预览循环一拍（_anim 15ms 驱动；拖动中由 OnAnimTick 冻结）。
    // 定位预览期间始终保持柔和呼吸波形常亮可见，不再周期性淡出隐藏，
    // 避免用户正拖拽定位时浮窗突然消失或难以命中。
    private void PreviewTick()
    {
        try
        {
            if (_phase != Phase.Listening)
            {
                try { if (_ink != null) { _ink.Begin(); } } catch { }
                _phase = Phase.Listening;
            }
            SamplePreview();
            PresentFrame();
            UpdateHitThrough();
        }
        catch
        {
            // 预览纯装饰：单拍故障吞掉，下一拍自然重试。
        }
    }

    // 模拟电平：语音样式的包络 x 音节脉冲（0..1）；节奏/强调为同源慢波，
    // 仅用于让墨浪真实律动（InkWave 对三值的语义由其实现定义）。
    private void SamplePreview()
    {
        double t = _animClock != null ? _animClock.Elapsed.TotalSeconds : 0.0;
        double breath = 0.45 + 0.35 * Math.Sin(2.0 * Math.PI * 0.45 * t);
        double syl = 0.5 + 0.5 * Math.Sin(2.0 * Math.PI * 2.1 * t + 1.1);
        _levelNow = Clamp01((float)(breath * syl * .27));
        if (_levelNow < LevelGate || t % 3.0 > 2.18) _levelNow = 0;
        _rhythmNow = Clamp01((float)(0.5 + 0.5 * Math.Sin(2.0 * Math.PI * 0.32 * t + 0.7)));
        _accentNow = _levelNow > 0 && syl > .4 && Math.Cos(2 * Math.PI * 2.1 * t + 1.1) > 0
            ? (float)(.42 + .58 * breath) : 0;
    }

    // ------------------------------------------------------------------
    //  离屏帧与分层推送
    // ------------------------------------------------------------------
    // 帧位图与常驻 Graphics 同步重建：质量属性创建时一次设好，帧循环
    // 直接复用，不再逐帧 FromImage/设质量。
    private void EnsureFrame(int w, int h)
    {
        if (_frame != null && _frameG != null && _frame.Width == w && _frame.Height == h) { return; }
        if (_frameG != null) { _frameG.Dispose(); _frameG = null; }
        if (_frame != null) { _frame.Dispose(); _frame = null; }
        _frame = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        _frameG = Graphics.FromImage(_frame);
        _frameG.SmoothingMode = SmoothingMode.AntiAlias;
        _frameG.TextRenderingHint = TextRenderingHint.AntiAlias;
        _frameG.PixelOffsetMode = PixelOffsetMode.Half;
    }

    private void EnsureBuffers(int w, int h)
    {
        if (_dib != IntPtr.Zero && _dibW == w && _dibH == h) { return; }
        DiscardBuffers();

        Native.BitmapInfoHeader bi = new Native.BitmapInfoHeader();
        bi.Size = (uint)Marshal.SizeOf(typeof(Native.BitmapInfoHeader));
        bi.Width = w;
        bi.Height = -h;   // 负高 = 顶向下，与 GDI+ 位图行序一致
        bi.Planes = 1;
        bi.BitCount = 32;
        bi.Compression = 0u;   // BI_RGB
        bi.SizeImage = (uint)(w * h * 4);

        IntPtr bits;
        IntPtr dib = Native.CreateDIBSection(IntPtr.Zero, ref bi, 0u, out bits,
            IntPtr.Zero, 0u);
        if (dib == IntPtr.Zero) { return; }
        IntPtr dc = Native.CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero)
        {
            Native.DeleteObject(dib);
            return;
        }
        IntPtr old = Native.SelectObject(dc, dib);
        _dib = dib;
        _dibBits = bits;
        _memDc = dc;
        _memOld = old;
        _dibW = w;
        _dibH = h;
    }

    private void DiscardBuffers()
    {
        if (_memDc != IntPtr.Zero)
        {
            try { if (_memOld != IntPtr.Zero) { Native.SelectObject(_memDc, _memOld); } }
            catch { }
            try { Native.DeleteDC(_memDc); } catch { }
            _memDc = IntPtr.Zero;
            _memOld = IntPtr.Zero;
        }
        if (_dib != IntPtr.Zero)
        {
            try { Native.DeleteObject(_dib); } catch { }
            _dib = IntPtr.Zero;
        }
        _dibBits = IntPtr.Zero;
        _dibW = 0;
        _dibH = 0;
    }

    // 直通 ARGB -> 预乘 BGRA（UpdateLayeredWindow/AC_SRC_ALPHA 的要求），
    // 拷入 DIB 像素缓冲。HUD 尺寸小，逐像素软件预乘成本可忽略。
    private void BlitPremultiplied(int w, int h)
    {
        if (_frame == null || _dibBits == IntPtr.Zero) { return; }
        BitmapData bd = null;
        try
        {
            Rectangle whole = new Rectangle(0, 0, w, h);
            bd = _frame.LockBits(whole, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            int bytes = w * h * 4;
            if (_stage == null || _stage.Length < bytes) { _stage = new byte[bytes]; }
            Marshal.Copy(bd.Scan0, _stage, 0, bytes);
            for (int i = 0; i < bytes; i += 4)
            {
                int a = _stage[i + 3];
                if (a == 255) { continue; }
                if (a == 0)
                {
                    _stage[i] = 0;
                    _stage[i + 1] = 0;
                    _stage[i + 2] = 0;
                    // 粒子间隙也可拖动；透明边缘依旧穿透。
                    int pixel = i >> 2;
                    if (_phase != Phase.ResultShown && Math.Abs(pixel / w - h / 2) < h / 6
                        && Math.Abs(pixel % w - w / 2) < w / 3)
                        _stage[i + 3] = 1;
                    continue;
                }
                _stage[i] = (byte)((_stage[i] * a + 127) / 255);
                _stage[i + 1] = (byte)((_stage[i + 1] * a + 127) / 255);
                _stage[i + 2] = (byte)((_stage[i + 2] * a + 127) / 255);
            }
            Marshal.Copy(_stage, 0, _dibBits, bytes);
        }
        finally
        {
            if (bd != null) { _frame.UnlockBits(bd); }
        }
    }

    // 原子提交：一次调用同时落位（位置+尺寸+整帧像素），天然防闪烁。
    // 返回是否成功：失败时调用方不记录帧签名，下一拍自动重推自愈。
    private bool PushLayered(int x, int y, int w, int h)
    {
        if (!IsHandleCreated || _memDc == IntPtr.Zero) { return false; }
        Native.BlendFunction blend = new Native.BlendFunction();
        blend.BlendOp = Native.AcSrcOver;
        blend.BlendFlags = 0;
        blend.SourceConstantAlpha = 255;
        blend.AlphaFormat = Native.AcSrcAlpha;

        Point dst = new Point(x, y);
        Point src = new Point(0, 0);
        Size size = new Size(w, h);

        IntPtr screenDc = Native.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) { return false; }
        try
        {
            return Native.UpdateLayeredWindow(Handle, screenDc, ref dst, ref size,
                _memDc, ref src, 0u, ref blend, Native.UlwAlpha);
        }
        finally
        {
            Native.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    // ------------------------------------------------------------------
    //  WinForms 防护：无焦点 / 按像素命中 / 拖动不激活 / 不参与 WM_PAINT
    // ------------------------------------------------------------------
    protected override bool ShowWithoutActivation
    {
        get { return true; }
    }

    protected override CreateParams CreateParams
    {
        get
        {
            // WS_EX_TRANSPARENT 默认全穿透；帧轮询在光标位于墨浪实像素上
            // 时临时摘除（见 UpdateHitThrough），实现“实像素可拖、透明区
            // 域照旧穿透”。
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= Native.WsExTopMost | Native.WsExTransparent | Native.WsExToolWindow
                | Native.WsExLayered | Native.WsExNoActivate;
            return cp;
        }
    }

    private const int WmEraseBkgnd = 0x0014;
    private const int WmMouseActivate = 0x0021;
    private const int WmNcHitTest = 0x0084;
    private const int WmNcLButtonDblClk = 0x00A3;
    private const int WmEnterSizeMove = 0x0231;
    private const int WmExitSizeMove = 0x0232;
    private const int MaNoActivate = 3;
    private const int HtCaption = 2;
    private const int HtTransparent = -1;

    // WM_NCHITTEST 的 lParam 屏幕坐标（有符号，多屏可为负）。
    private static Point ScreenPointFromLParam(IntPtr lparam)
    {
        long v = lparam.ToInt64();
        int x = (short)(v & 0xFFFF);
        int y = (short)((v >> 16) & 0xFFFF);
        return new Point(x, y);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmMouseActivate)
        {
            m.Result = (IntPtr)MaNoActivate;   // 双保险：点击/拖动永不激活
            return;
        }
        if (m.Msg == WmEraseBkgnd)
        {
            m.Result = (IntPtr)1;              // 背景擦除交给 ULW 整帧
            return;
        }
        if (m.Msg == WmNcLButtonDblClk)
        {
            return;   // 墨浪上双击不触发最大化/还原
        }
        if (m.Msg == WmNcHitTest)
        {
            // 仅在轮询已摘除穿透时才会到达：墨浪实像素 -> HTCAPTION 走
            // 系统原生移动（配合 WS_EX_NOACTIVATE/MA_NOACTIVATE 不抢焦
            // 点）；透明像素尽力透传，不吞击。
            try
            {
                Point local = PointToClient(ScreenPointFromLParam(m.LParam));
                bool ink = local.X >= 0 && local.Y >= 0
                    && local.X < _dibW && local.Y < _dibH
                    && AlphaAt(local.X, local.Y) >= HitAlpha;
                m.Result = (IntPtr)(ink ? HtCaption : HtTransparent);
                return;
            }
            catch
            {
                // 异常时交给默认处理。
            }
        }
        if (m.Msg == WmEnterSizeMove)
        {
            ResetBackground();
            _dragging = true;   // 原生移动循环期间冻结帧推送与穿透切换
        }
        else if (m.Msg == WmExitSizeMove)
        {
            _dragging = false;
            SyncAfterDrag();    // 落点即自定义位置（预览仅改候选值）
        }
        base.WndProc(ref m);
    }

    protected override void OnResize(EventArgs e)
    {
        // 构造期空值安全：基类构造或外部强制建柄路径可能在渲染资源就绪
        // 前派发 Resize/SizeChanged，此时直接空吞、不触任何空引用。就绪
        // 后该事件对本窗亦无意义（分层窗口尺寸全部由 ULW 原子落位），
        // 仅保留基类默认派发。
        if (_scratchG == null) { return; }
        base.OnResize(e);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // 分层窗口：显示内容全部来自 UpdateLayeredWindow，无背景擦除。
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        // 同上：禁用 WinForms 自绘路径，防止与 ULW 争抢表面。
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { if (_anim != null) { _anim.Stop(); _anim.Dispose(); _anim = null; } }
            catch { }
            try { if (_scratchG != null) { _scratchG.Dispose(); _scratchG = null; } }
            catch { }
            try { if (_scratch != null) { _scratch.Dispose(); _scratch = null; } }
            catch { }
            try { if (_sf != null) { _sf.Dispose(); _sf = null; } }
            catch { }
            try { if (_frameG != null) { _frameG.Dispose(); _frameG = null; } }
            catch { }
            try { if (_frame != null) { _frame.Dispose(); _frame = null; } }
            catch { }
            try
            {
                if (_fontLabel != null) { _fontLabel.Dispose(); _fontLabel = null; }
            }
            catch { }
            try
            {
                if (_brushTextMain != null) { _brushTextMain.Dispose(); _brushTextMain = null; }
                if (_brushShadow != null) { _brushShadow.Dispose(); _brushShadow = null; }
            }
            catch { }
            try
            {
                if (_ink != null) { _ink.Dispose(); _ink = null; }   // IDisposable 契约
            }
            catch { }
            DiscardBuffers();
        }
        base.Dispose(disposing);
    }

    // ------------------------------------------------------------------
    //  浮窗位置设置对话框（ShowPositionDialog 的实现，嵌套私有类型）：
    //  应用统一的无边框直角风格（对齐 Settings 的 DarkForm 视觉：微软雅
    //  黑、随 Visuals.Dark 取色、整像素描边、标题栏拖动、Esc 取消）。
    //  屏幕上的真实预览即外层 VoiceHud 实例（真实尺寸、真实墨浪动画、
    //  真实拖动手感、不抢焦点）；本对话框只负责说明、状态显示与
    //  “恢复默认 / 取消 / 确定”（仅“确定”落盘）。
    // ------------------------------------------------------------------
    private sealed class HudPositionDialog : Form
    {
        private const int TitleBarLogical = 52;   // 标题栏高（96dpi 逻辑像素）
        private const int WindowWidth = 480;
        private const int WindowHeight = 268;

        // 配色（对齐 UI/UX Pro Max 语义色板，随 Visuals.Dark 选取）。
        private sealed class Palette
        {
            public Color Back;
            public Color Card;
            public Color CardLine;
            public Color Text;
            public Color Sub;
            public Color Accent;
            public Color AccentHover;
            public Color AccentDown;
            public Color OnAccent;
            public Color CardHover;
            public Color CardDown;
            public Color Green;
        }

        private static Palette PickPalette()
        {
            bool dark = false;
            try { dark = Visuals.Dark; }
            catch { dark = false; }
            Palette p = new Palette();
            if (dark)
            {
                p.Back = Color.FromArgb(0x0B, 0x0F, 0x19);
                p.Card = Color.FromArgb(0x13, 0x19, 0x26);
                p.CardLine = Color.FromArgb(0x24, 0x2F, 0x44);
                p.Text = Color.FromArgb(0xF8, 0xFA, 0xFC);
                p.Sub = Color.FromArgb(0x94, 0xA3, 0xB8);
                p.Accent = Color.FromArgb(0x63, 0x66, 0xF1);
                p.AccentHover = Color.FromArgb(0x81, 0x8C, 0xF8);
                p.AccentDown = Color.FromArgb(0x4F, 0x46, 0xE5);
                p.OnAccent = Color.FromArgb(0xFF, 0xFF, 0xFF);
                p.CardHover = Color.FromArgb(0x1A, 0x23, 0x36);
                p.CardDown = Color.FromArgb(0x22, 0x2E, 0x46);
                p.Green = Color.FromArgb(0x22, 0xC5, 0x5E);
            }
            else
            {
                p.Back = Color.FromArgb(0xF4, 0xF6, 0xFA);
                p.Card = Color.FromArgb(0xFF, 0xFF, 0xFF);
                p.CardLine = Color.FromArgb(0xCB, 0xD5, 0xE1);
                p.Text = Color.FromArgb(0x0F, 0x17, 0x2A);
                p.Sub = Color.FromArgb(0x47, 0x55, 0x69);
                p.Accent = Color.FromArgb(0x4F, 0x46, 0xE5);
                p.AccentHover = Color.FromArgb(0x63, 0x66, 0xF1);
                p.AccentDown = Color.FromArgb(0x43, 0x38, 0xCA);
                p.OnAccent = Color.FromArgb(0xFF, 0xFF, 0xFF);
                p.CardHover = Color.FromArgb(0xED, 0xF2, 0xF7);
                p.CardDown = Color.FromArgb(0xE2, 0xE8, 0xF0);
                p.Green = Color.FromArgb(0x16, 0xA3, 0x4A);
            }
            return p;
        }

        private static class Dpi
        {
            private static double factor;

            public static double Factor
            {
                get
                {
                    if (factor <= 0.0)
                    {
                        double dpi = 96.0;
                        try
                        {
                            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                            {
                                if (g.DpiX > 0f) { dpi = g.DpiX; }
                            }
                        }
                        catch { dpi = 96.0; }
                        factor = dpi / 96.0;
                        if (factor < 0.75) { factor = 0.75; }
                        if (factor > 3.0) { factor = 3.0; }
                    }
                    return factor;
                }
            }

            public static int Px(int logical)
            {
                return (int)Math.Round(logical * Factor, MidpointRounding.AwayFromZero);
            }
        }

        private static class Skin
        {
            public static readonly Font Title = Make(11F, FontStyle.Bold);
            public static readonly Font Heading = Make(13F, FontStyle.Bold);
            public static readonly Font Small = Make(8.75F, FontStyle.Regular);
            public static readonly Font Action = Make(9.25F, FontStyle.Regular);
            public static readonly Font Glyph = Make(11F, FontStyle.Regular);

            private static Font Make(float size, FontStyle style)
            {
                return new Font("Microsoft YaHei", size, style, GraphicsUnit.Point);
            }
        }

        private enum BtnStyle { Primary, Ghost }

        private sealed class CrispButton : Button
        {
            private readonly BtnStyle style;
            private readonly Palette palette;
            private bool hovered;
            private bool pressed;

            public CrispButton(BtnStyle style, string text, Palette palette)
            {
                this.style = style;
                this.palette = palette;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                    | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                FlatStyle = FlatStyle.Flat;
                Font = Skin.Action;
                Text = text;
                TabStop = true;
                Cursor = Cursors.Hand;
                BackColor = palette.Card;
            }

            protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; Invalidate(); }
            protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = false; pressed = false; Invalidate(); }
            protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { pressed = true; Invalidate(); } }
            protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); if (pressed) { pressed = false; Invalidate(); } }
            protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
            protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
            protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

            protected override void OnPaint(PaintEventArgs e)
            {
                if (Width < 1 || Height < 1) { return; }
                Color fill;
                Color fore;
                Color border = Color.Empty;
                if (style == BtnStyle.Primary)
                {
                    fill = !Enabled ? palette.CardLine
                        : (pressed ? palette.AccentDown : (hovered ? palette.AccentHover : palette.Accent));
                    fore = !Enabled ? palette.Sub : palette.OnAccent;
                }
                else
                {
                    fill = pressed ? palette.CardDown : (hovered ? palette.CardHover : palette.Card);
                    fore = !Enabled ? palette.CardLine : (hovered || pressed ? palette.Text : palette.Sub);
                    border = hovered && Enabled ? palette.Accent : palette.CardLine;
                }
                e.Graphics.Clear(fill);
                if (!border.IsEmpty)
                {
                    ControlPaint.DrawBorder(e.Graphics, ClientRectangle, border, ButtonBorderStyle.Solid);
                }
                if (Focused && ShowFocusCues && Width > 8 && Height > 8)
                {
                    ControlPaint.DrawBorder(e.Graphics,
                        new Rectangle(2, 2, Width - 4, Height - 4),
                        style == BtnStyle.Primary ? palette.OnAccent : palette.Accent,
                        ButtonBorderStyle.Solid);
                }
                TextRenderer.DrawText(e.Graphics, Text, Font,
                    new Rectangle(0, 0, Width, Height), fore,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
                    | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            }
        }

        private readonly VoiceHud hud;
        private readonly Palette colors;
        private readonly Label status;
        private readonly Button reset;
        private readonly System.Windows.Forms.Timer poll;
        private Bitmap mark;

        public HudPositionDialog(VoiceHud previewHud)
        {
            hud = previewHud;
            colors = PickPalette();

            FormBorderStyle = FormBorderStyle.None;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;
            BackColor = colors.Back;
            ForeColor = colors.Text;
            Text = "墨流听写 · 浮窗位置";

            int width = Dpi.Px(WindowWidth);
            int height = Dpi.Px(WindowHeight);
            int margin = Dpi.Px(24);
            ClientSize = new Size(width, height);

            // 打开时置于屏幕中上方，避免遮挡底部默认粒子浮窗
            try
            {
                Screen screen = Screen.FromPoint(Cursor.Position) ?? Screen.PrimaryScreen;
                Rectangle wa = screen.WorkingArea;
                int sx = wa.Left + (wa.Width - width) / 2;
                int sy = wa.Top + Math.Max(Dpi.Px(36), (int)(wa.Height * 0.22));
                if (sy + height > wa.Bottom - Dpi.Px(24)) { sy = Math.Max(wa.Top, wa.Bottom - height - Dpi.Px(24)); }
                Location = new Point(sx, sy);
            }
            catch { }

            mark = TakeMark();

            Label title = new Label();
            title.SetBounds(Dpi.Px(60), Dpi.Px(14), Dpi.Px(320), Dpi.Px(24));
            title.Font = Skin.Title;
            title.ForeColor = colors.Text;
            title.BackColor = Color.Transparent;
            title.TextAlign = ContentAlignment.MiddleLeft;
            title.Text = "墨流听写 · 浮窗位置";

            Button close = new CrispButton(BtnStyle.Ghost, "×", colors);
            close.SetBounds(width - Dpi.Px(46), Dpi.Px(10), Dpi.Px(34), Dpi.Px(30));
            close.Font = Skin.Glyph;
            close.TabStop = false;
            close.Click += delegate(object sender, EventArgs e)
            {
                DialogResult = DialogResult.Cancel;
                Close();
            };

            Label heading = new Label();
            heading.SetBounds(margin, Dpi.Px(68), width - margin * 2, Dpi.Px(26));
            heading.Font = Skin.Heading;
            heading.ForeColor = colors.Text;
            heading.BackColor = Color.Transparent;
            heading.TextAlign = ContentAlignment.MiddleLeft;
            heading.Text = "调整墨浪位置";

            Label sub = new Label();
            sub.SetBounds(margin, Dpi.Px(98), width - margin * 2, Dpi.Px(20));
            sub.Font = Skin.Small;
            sub.ForeColor = colors.Sub;
            sub.BackColor = Color.Transparent;
            sub.TextAlign = ContentAlignment.MiddleLeft;
            sub.Text = "墨浪预览会保持显示，可直接拖动或使用下方快捷锚点。";

            Panel statusCard = new Panel();
            statusCard.SetBounds(margin, Dpi.Px(126), width - margin * 2, Dpi.Px(34));
            statusCard.BackColor = colors.Card;
            statusCard.Paint += delegate(object s, PaintEventArgs pe)
            {
                ControlPaint.DrawBorder(pe.Graphics, statusCard.ClientRectangle,
                    colors.CardLine, ButtonBorderStyle.Solid);
            };
            status = new Label();
            status.SetBounds(Dpi.Px(12), Dpi.Px(2), statusCard.Width - Dpi.Px(24), Dpi.Px(30));
            status.Font = Skin.Small;
            status.ForeColor = colors.Green;
            status.BackColor = Color.Transparent;
            status.TextAlign = ContentAlignment.MiddleLeft;
            statusCard.Controls.Add(status);

            // 快捷锚点行
            int anchorY = Dpi.Px(172);
            int anchorH = Dpi.Px(32);
            int anchorGap = Dpi.Px(8);
            int anchorW = (width - margin * 2 - anchorGap * 2) / 3;

            reset = new CrispButton(BtnStyle.Ghost, "底部居中 (默认)", colors);
            reset.SetBounds(margin, anchorY, anchorW, anchorH);
            reset.Click += delegate(object sender, EventArgs e)
            {
                try { hud.SetPreviewAnchor(0); } catch { }
                UpdateStatus();
            };

            Button topCenter = new CrispButton(BtnStyle.Ghost, "顶部居中", colors);
            topCenter.SetBounds(margin + anchorW + anchorGap, anchorY, anchorW, anchorH);
            topCenter.Click += delegate(object sender, EventArgs e)
            {
                try { hud.SetPreviewAnchor(1); } catch { }
                UpdateStatus();
            };

            Button bottomRight = new CrispButton(BtnStyle.Ghost, "右下角", colors);
            bottomRight.SetBounds(margin + (anchorW + anchorGap) * 2, anchorY, anchorW, anchorH);
            bottomRight.Click += delegate(object sender, EventArgs e)
            {
                try { hud.SetPreviewAnchor(2); } catch { }
                UpdateStatus();
            };

            int buttonY = Dpi.Px(220);
            int buttonH = Dpi.Px(34);
            int buttonW = Dpi.Px(96);
            int buttonGap = Dpi.Px(10);

            Button cancel = new CrispButton(BtnStyle.Ghost, "取消", colors);
            cancel.SetBounds(width - margin - buttonW - buttonGap - buttonW,
                buttonY, buttonW, buttonH);
            cancel.DialogResult = DialogResult.Cancel;

            Button ok = new CrispButton(BtnStyle.Primary, "保存位置", colors);
            ok.SetBounds(width - margin - buttonW, buttonY, buttonW, buttonH);
            ok.Click += delegate(object sender, EventArgs e)
            {
                DialogResult = DialogResult.OK;
                Close();
            };

            Controls.Add(title);
            Controls.Add(close);
            Controls.Add(heading);
            Controls.Add(sub);
            Controls.Add(statusCard);
            Controls.Add(reset);
            Controls.Add(topCenter);
            Controls.Add(bottomRight);
            Controls.Add(cancel);
            Controls.Add(ok);
            AcceptButton = ok;
            CancelButton = cancel;

            poll = new System.Windows.Forms.Timer();
            poll.Interval = 200;
            poll.Tick += delegate(object sender, EventArgs e) { UpdateStatus(); };
            poll.Start();

            FormClosed += delegate(object sender, FormClosedEventArgs e)
            {
                try { poll.Stop(); poll.Dispose(); } catch { }
                try { hud.EndPreview(); } catch { }
            };
            UpdateStatus();
        }

        private void UpdateStatus()
        {
            try
            {
                Point? pos = hud.CandidatePosition;
                if (pos.HasValue)
                {
                    status.ForeColor = colors.Text;
                    status.Text = "●  自定义坐标：(" + pos.Value.X + ", " + pos.Value.Y + ")  ·  可继续拖动预览";
                    reset.Enabled = true;
                }
                else
                {
                    status.ForeColor = colors.Green;
                    status.Text = "●  默认位置：跟随当前输入屏底部居中";
                    reset.Enabled = true;
                }
            }
            catch { }
        }

        private Bitmap TakeMark()
        {
            int size = Dpi.Px(30);
            Bitmap source = null;
            try { source = Visuals.Mark(size, false); }
            catch { source = null; }
            if (source != null && source.Width > 0 && source.Height > 0)
            {
                return source;
            }
            if (source != null)
            {
                try { source.Dispose(); } catch { }
            }
            return DrawFallbackMark(size);
        }

        private Bitmap DrawFallbackMark(int size)
        {
            if (size < 1) { size = 1; }
            Bitmap bmp = new Bitmap(size, size);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                g.ScaleTransform(size / 40f, size / 40f);
                using (SolidBrush back = new SolidBrush(colors.Accent))
                {
                    g.FillRectangle(back, 2f, 2f, 36f, 36f);
                }
                using (SolidBrush front = new SolidBrush(colors.OnAccent))
                {
                    g.FillRectangle(front, 10f, 15f, 4f, 10f);
                    g.FillRectangle(front, 18f, 9f, 4f, 22f);
                    g.FillRectangle(front, 26f, 13f, 4f, 14f);
                }
            }
            return bmp;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ClassStyle |= 0x00020000;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == VoiceHud.WmNcHitTest && ClientSize.Width > 0)
            {
                try
                {
                    Point p = PointToClient(Cursor.Position);
                    if (p.Y >= 0 && p.Y < Dpi.Px(TitleBarLogical)
                        && p.X >= 0 && p.X < ClientSize.Width)
                    {
                        m.Result = (IntPtr)VoiceHud.HtCaption;
                        return;
                    }
                }
                catch { }
            }
            base.WndProc(ref m);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.None;
            if (mark != null)
            {
                int markSize = Dpi.Px(30);
                g.DrawImage(mark, Dpi.Px(20), Dpi.Px(11), markSize, markSize);
            }
            int borderWidth = Math.Max(1, Dpi.Px(1));
            int width = ClientSize.Width;
            int height = ClientSize.Height;
            if (width > borderWidth && height > borderWidth)
            {
                using (SolidBrush edge = new SolidBrush(colors.CardLine))
                {
                    g.FillRectangle(edge, 0, 0, width, borderWidth);
                    g.FillRectangle(edge, 0, height - borderWidth, width, borderWidth);
                    g.FillRectangle(edge, 0, 0, borderWidth, height);
                    g.FillRectangle(edge, width - borderWidth, 0, borderWidth, height);
                    int separatorY = Dpi.Px(TitleBarLogical);
                    if (separatorY + borderWidth <= height - borderWidth)
                    {
                        g.FillRectangle(edge, 0, separatorY, width, borderWidth);
                    }
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && mark != null)
            {
                try { mark.Dispose(); } catch { }
                mark = null;
            }
            base.Dispose(disposing);
        }
    }

    // ------------------------------------------------------------------
    //  Win32 互操作（仅本文件所需；与 Program 的嵌套 Native 互不冲突）
    // ------------------------------------------------------------------
    private static class Native
    {
        public const int WsExTopMost = 0x00000008;
        public const int WsExTransparent = 0x00000020;
        public const int WsExToolWindow = 0x00000080;
        public const int WsExLayered = 0x00080000;
        public const int WsExNoActivate = 0x08000000;

        public const int GwlExStyle = -20;

        public const uint UlwAlpha = 0x00000002;
        public const byte AcSrcOver = 0x00;
        public const byte AcSrcAlpha = 0x01;

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BitmapInfoHeader
        {
            public uint Size;
            public int Width;
            public int Height;
            public ushort Planes;
            public ushort BitCount;
            public uint Compression;
            public uint SizeImage;
            public int XPelsPerMeter;
            public int YPelsPerMeter;
            public uint ClrUsed;
            public uint ClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BlendFunction
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(IntPtr hWnd, out Rect lpRect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetCursorPos(out Point lpPoint);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);

        [DllImport("gdi32.dll")]
        public static extern int GetDeviceCaps(IntPtr hdc, int index);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UpdateLayeredWindow(
            IntPtr hWnd, IntPtr hdcDst, ref Point pptDst, ref Size psize,
            IntPtr hdcSrc, ref Point pprSrc, uint crKey, ref BlendFunction pBlend,
            uint dwFlags);

        [DllImport("gdi32.dll", SetLastError = true)]
        public static extern IntPtr CreateDIBSection(IntPtr hdc,
            ref BitmapInfoHeader pbmi, uint usage, out IntPtr bits,
            IntPtr hSection, uint offset);

        [DllImport("gdi32.dll", SetLastError = true)]
        public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        public static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiObj);

        [DllImport("gdi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeleteObject(IntPtr hObject);
    }
}
