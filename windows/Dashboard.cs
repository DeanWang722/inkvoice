// ============================================================================
//  Dashboard.cs —— 墨流听写 Windows 版主面板（极简表格）
//
//  目标环境：C# 5 / .NET Framework 4.x / x64（与 build.cmd 一致）。
//  类型为全局类型（无命名空间）：public sealed class Dashboard : Form。
//
//  对接（Program.cs）：
//    new Dashboard(Func<string> 当前快捷键名, Action 快捷键设置, Action 密钥
//    设置, Action 使用统计)；Show/Hide 非模态显隐；RefreshView() 刷新视图；
//    “关闭 = 隐藏”由 Program 的 FormClosing 拦截完成，Dispose 由退出统一
//    释放。三个 Action 全部转交 Program 弹窗（快捷键选择 / 密钥编辑 / 使
//    用统计），本面板只展示与唤起、不再内嵌六键直切；切键、关设置后由
//    Program 回调 RefreshView() 刷新当前键名与用量。
//
//  主题：默认浅色——底 #F6F5F3、白表面 #FFFFFF、细边 #E3DFD8、深蓝字
//    #1E293B；右上“深色/浅色”按钮切换 Visuals.Dark 静态 bool 属性（该属性
//    及其持久化由 Visuals.cs 侧实现，本文件只读写），深色沿用 #0B0C10 底、
//    #14161C 面、#22252E 细线、#F2F3F5 主字，两套皮肤运行时即时互换。
//
//  高 DPI（进程将由清单声明系统级 DPI 感知）与可读性：
//    * 度量全部按 96dpi 设计像素 × 屏幕实际 DPI 比例取整（Skin.Px；DC 设
//      备能力读数，进程未感知时恒为 1，与现状一致）；字体按磅值创建、随
//      屏幕 DPI 自然放大，与布局同比例、不做二次缩放。
//    * 可读性对 100%（96dpi）同样生效：窗口 420x336 -> 460x376，字号整体
//      +1 磅，行高列宽同步放大；文本列固定宽度 + MiddleLeft/MiddleRight
//      对齐，杜绝 AutoSize 摆动。
//    * 按钮/卡片全自绘直角：g.Clear 整面填充 + ControlPaint.DrawBorder
//      1px 直角边框（整数坐标、无抗锯齿，恰好压满单像素行，无缺口无锯
//      齿）+ TextRenderer（GDI ClearType）文字，弃用 FlatAppearance 描
//      边与 Region 裁边；窗口同为直角、不用 Region 裁角；分割线整数坐标
//      单像素行清晰绘制；徽标按“显示像素 = 源分辨率”生成后 1:1 贴图，
//      不做二次采样。
//
//  界面（460 宽极简表格，少装饰）：
//    * 标题栏：徽标 + “墨流听写” + 深浅切换 + 关闭；
//    * 听写快捷键：当前键靛蓝键钮（Func<string> 实时名）+ “点击设置”提
//      示，两者点击均唤起 Program 的快捷键弹窗；
//    * 今日用量：两行小表（硅基流动 / DeepSeek），白表面细边、行间细线，
//      Usage.Today(key, deep) 返回 long[]{次数, 秒}，只显示次数与秒数，
//      绝不显示密钥明文；
    //    * 底部“密钥与浮窗 / 使用统计”入口，转调 Program 注入的回调。
//    30 秒定时刷新 + 唤起即刷；外部经 RefreshView() 强制刷新。
//
//  备注：仅 UI 线程调用（与 Program 消息循环同线程）；RefreshView 与主题
//    切换内部降级处理，任何异常不外抛、不影响听写主流程；不启动外部进
//    程、不调用 Shell。
// ============================================================================

using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public sealed class Dashboard : Form
{
    // ---- 契约回调（Program 注入；调用处逐判空，缺席时静默无动作） ----
    private readonly Func<string> currentName;   // 当前快捷键显示名（如“右Ctrl”）
    private readonly Action settings;            // 快捷键设置弹窗（Program 弹出）
    private readonly Action keys;                // 通用设置弹窗（Program 弹出）
    private readonly Action stats;               // 使用统计弹窗（Program 弹出）
    public Action HudPosition;                   // 浮窗位置调整弹窗（可选；Program 注入）
    public Action<ToolStripItemCollection> ChooseMic;
    public void ShowMicName(string name)
    {
        micButton.Text = "麦克风 · " + (string.IsNullOrEmpty(name) ? "系统默认" : name);
    }
    private PillButton micButton, inkButton;

    public void SetStatus(string text)
    {
        titleLabel.Text = "墨流听写 · " + text;
    }

    // ---- 布局常量（96dpi 设计像素；运行时一律经 Skin.Px 按 DPI 放大） ----
    private const int WindowWidth = 480;
    private const int WindowHeight = 516;
    private const int TitleBarHeight = 60;
    private const int MarkSize = 36;             // 标题栏徽标边长（即生成分辨率）
    private const int PageMargin = 24;           // 页面左右边距
    private const int SectionLabelHeight = 24;   // 分区小标题高度
    private const int HotkeyLabelY = 78;         // “听写快捷键”小标题
    private const int HotkeyPillY = 106;
    private const int HotkeyPillWidth = 140;     // 当前键键钮
    private const int HotkeyPillHeight = 38;
    private const int HintWidth = 160;           // “点击修改”提示区
    private const int UsageLabelY = 164;         // “当前通道与今日用量”小标题
    private const int TableY = 192;              // 用量表左上（x 恒 PageMargin）
    private const int TableRowHeight = 41;
    private const int ButtonsY = 458;            // 底部三按钮
    private const int ButtonHeight = 36;
    private const int SettingsButtonWidth = 142;
    private const int HudButtonWidth = 112;
    private const int StatsButtonWidth = 106;
    private const int TopButtonY = 14;           // 标题栏右上两按钮
    private const int TopButtonHeight = 32;
    private const int CloseWidth = 38;
    private const int ThemeWidth = 52;
    private const int TitleGap = 8;
    // 表内列（TableSurface 相对坐标）
    private const int CellX = 16;
    private const int CellVInset = 4;
    private const int NameWidth = 266;
    private const int CountRight = 342;          // “N 次”列右缘
    private const int CountWidth = 56;
    private const int SecondsRight = 418;        // “N 秒”列右缘
    private const int SecondsWidth = 72;
    private const int RefreshIntervalMs = 30000;

    private const int WmNcHitTest = 0x0084;
    private const int HtCaption = 2;

    // ---- 控件与资源 ----
    private readonly PillButton closeButton;
    private readonly PillButton themeButton;
    private Bitmap mark;
    private PillButton hotkeyButton;
    private Label hintLabel;
    private Label titleLabel;
    private Label hotkeyLabel;
    private Label usageLabel;
    private TableSurface surface;
    private Label mainName, mainCount, mainSeconds;
    private Label backupName, backupCount, backupSeconds;
    private Label secondName, secondCount, secondSeconds;
    private Label liveName, liveStatus;
    private Label polishName, polishStatus;
    private PillButton settingsButton;
    private PillButton hudButton;
    private PillButton statsButton;
    private Timer timer;

    public Dashboard(Func<string> currentName, Action settings, Action keys, Action stats)
    {
        this.currentName = currentName;
        this.settings = settings;
        this.keys = keys;
        this.stats = stats;

        Skin.Scale = DetectScale();   // 先定 DPI 比例，后续所有度量经 Skin.Px

        FormBorderStyle = FormBorderStyle.None;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;   // 托盘常驻：窗口经托盘左键唤起（与其余窗口一致）
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.None;   // 布局由 Skin.Px 自理，禁框架二次缩放
        BackColor = Theme.Current().Back;
        ForeColor = Theme.Current().Text;
        Font = Skin.Body;
        DoubleBuffered = true;
        Text = "墨流听写";
        Icon = Visuals.AppIcon;
        ClientSize = new Size(Skin.Px(WindowWidth), Skin.Px(WindowHeight));

        mark = TakeMark(Skin.Px(MarkSize));

        titleLabel = new Label();
        titleLabel.SetBounds(Skin.Px(70), Skin.Px(14), Skin.Px(220), Skin.Px(32));
        titleLabel.TextAlign = ContentAlignment.MiddleLeft;
        titleLabel.AutoEllipsis = true;
        titleLabel.Font = Skin.Title;
        titleLabel.Text = "墨流听写";

        // 右上：深浅切换（文案为目标模式）+ 关闭，两者不参与 Tab 键序。
        themeButton = new PillButton(PillStyle.Ghost, "深色");
        themeButton.SetBounds(Skin.Px(WindowWidth - PageMargin - CloseWidth - TitleGap - ThemeWidth),
            Skin.Px(TopButtonY), Skin.Px(ThemeWidth), Skin.Px(TopButtonHeight));
        themeButton.Font = Skin.Small;
        themeButton.TabStop = false;
        themeButton.Click += delegate(object sender, EventArgs e) { ToggleTheme(); };

        closeButton = new PillButton(PillStyle.Ghost, "×");
        closeButton.SetBounds(Skin.Px(WindowWidth - PageMargin - CloseWidth),
            Skin.Px(TopButtonY), Skin.Px(CloseWidth), Skin.Px(TopButtonHeight));
        closeButton.Font = Skin.Glyph;
        closeButton.TabStop = false;
        closeButton.Click += delegate(object sender, EventArgs e) { Close(); };

        Controls.Add(titleLabel);
        Controls.Add(themeButton);
        Controls.Add(closeButton);

        BuildHotkeys();
        BuildUsage();
        BuildActions();

        ApplyTheme();     // 全量着色（含 Visuals.Dark 已载入的初始模式）
        RefreshView();    // 初值：当前键名与今日用量一次到位

        timer = new Timer();
        timer.Interval = RefreshIntervalMs;
        timer.Tick += delegate(object sender, EventArgs e) { RefreshView(); };
        timer.Start();
    }

    // ------------------------------------------------------------------
    //  公开契约：刷新视图（当前键名 + 三家今日用量）。切键、关闭设置、
    //  定时器与唤起都会走到这里；内部 catch-all。
    // ------------------------------------------------------------------
    public void RefreshView()
    {
        try
        {
            hotkeyButton.Text = SafeCurrentName();
            int width = TextRenderer.MeasureText(hotkeyButton.Text, hotkeyButton.Font).Width + Skin.Px(32);
            int right = ClientSize.Width - Skin.Px(PageMargin);
            hotkeyButton.Width = Math.Min(right - hotkeyButton.Left - Skin.Px(98),
                Math.Max(Skin.Px(HotkeyPillWidth), width));
            hintLabel.Left = hotkeyButton.Right + Skin.Px(12);
            hintLabel.Width = right - hintLabel.Left;
            // 主/备角色：从 Settings.Current 获取
            var prefs = Settings.Current;
            var mainCh = prefs != null ? prefs.Main : null;
            var backupCh = prefs != null ? prefs.Backup : null;
            var second = prefs != null ? prefs.Backup2 : null;
            inkButton.Text = "墨色 · " + new[] { "自动", "黑墨", "白墨" }[(int)Visuals.HudInk];
            mainName.Text = mainCh != null
                ? "主 · " + Prefs.ProviderLabel(mainCh.Id) + ShortModelTag(mainCh.Model)
                : "主 · 未配置";
            backupName.Text = backupCh != null
                ? "备一 · " + Prefs.ProviderLabel(backupCh.Id) + ShortModelTag(backupCh.Model)
                : "备一 · 已关闭";
            secondName.Text = second != null
                ? "备二 · " + Prefs.ProviderLabel(second.Id) + ShortModelTag(second.Model)
                : "备二 · 已关闭";
            UpdateUsage(second == null ? null : second.Id, second == null ? null : second.Key,
                secondCount, secondSeconds);
            string mainKey = mainCh != null ? mainCh.Key : null;
            string backupKey = backupCh != null ? backupCh.Key : null;
            UpdateUsage(mainCh != null ? mainCh.Id : null, mainKey, mainCount, mainSeconds);
            UpdateUsage(backupCh != null ? backupCh.Id : null, backupKey, backupCount, backupSeconds);
            Theme t = Theme.Current();
            bool liveSupported = Capability.SupportsLive(mainCh);
            bool liveEnabled = prefs != null && prefs.Live && liveSupported;
            liveStatus.Text = liveSupported
                ? (liveEnabled ? "● 已启用" : "可开启")
                : "仅百炼主路";
            liveStatus.ForeColor = liveEnabled ? t.Green : (liveSupported ? t.Indigo : t.Sub);
            bool polishEnabled = prefs != null && prefs.Editor != null;
            bool nativePolish = !polishEnabled && prefs != null && prefs.Polish
                && liveSupported && liveEnabled;
            polishStatus.Text = polishEnabled
                ? "● AI 修正 · " + Prefs.ProviderLabel(prefs.Editor.Id)
                : (nativePolish ? "● 原生润色" : "未启用");
            polishStatus.ForeColor = (polishEnabled || nativePolish) ? t.Green : t.Sub;
        }
        catch
        {
            // 主面板刷新绝不外抛：异常时静默保持上次视图。
        }
    }

    // ------------------------------------------------------------------
    //  分区构建
    // ------------------------------------------------------------------
    private void BuildHotkeys()
    {
        hotkeyLabel = MakeSectionLabel("听写快捷键", HotkeyLabelY);
        Controls.Add(hotkeyLabel);

        // 当前键键钮（直角）：靛蓝实底显示 Func<string> 实时键名；点击（及
        // 右侧提示）都唤起 Program 的快捷键设置弹窗，面板不再内嵌六键直切。
        hotkeyButton = new PillButton(PillStyle.Primary, "右Ctrl");
        hotkeyButton.SetBounds(Skin.Px(PageMargin), Skin.Px(HotkeyPillY),
            Skin.Px(HotkeyPillWidth), Skin.Px(HotkeyPillHeight));
        hotkeyButton.Click += delegate(object sender, EventArgs e)
        {
            if (settings != null) { settings(); }
        };
        Controls.Add(hotkeyButton);

        // “点击设置”提示：与键钮同高、垂直居中对齐，本身也可点。
        hintLabel = new Label();
        hintLabel.SetBounds(Skin.Px(PageMargin + HotkeyPillWidth + 12), Skin.Px(HotkeyPillY),
            Skin.Px(HintWidth), Skin.Px(HotkeyPillHeight));
        hintLabel.TextAlign = ContentAlignment.MiddleLeft;
        hintLabel.AutoEllipsis = true;
        hintLabel.Font = Skin.Small;
        hintLabel.Text = "点击设置";
        hintLabel.Cursor = Cursors.Hand;
        hintLabel.Click += delegate(object sender, EventArgs e)
        {
            if (settings != null) { settings(); }
        };
        hintLabel.MouseEnter += delegate(object sender, EventArgs e)
        {
            hintLabel.ForeColor = Theme.Current().Text;   // 悬浮提亮，示意可点
        };
        hintLabel.MouseLeave += delegate(object sender, EventArgs e)
        {
            hintLabel.ForeColor = Theme.Current().Sub;
        };
        Controls.Add(hintLabel);
    }

    private void BuildUsage()
    {
        usageLabel = MakeSectionLabel("当前通道与今日用量", UsageLabelY);
        Controls.Add(usageLabel);

        surface = new TableSurface();
        surface.SetBounds(Skin.Px(PageMargin), Skin.Px(TableY),
            Skin.Px(WindowWidth - PageMargin * 2), Skin.Px(TableRowHeight * 5));

        int cellY0 = CellVInset;
        int cellY1 = TableRowHeight + CellVInset;
        int secondY = TableRowHeight * 2 + CellVInset;
        int cellY2 = TableRowHeight * 3 + CellVInset;
        int cellY3 = TableRowHeight * 4 + CellVInset;
        int cellH = TableRowHeight - CellVInset * 2;
        mainName = MakeCell("主听写", CellX, cellY0, NameWidth, cellH, false);
        mainCount = MakeCell("", CountRight - CountWidth, cellY0, CountWidth, cellH, true);
        mainSeconds = MakeCell("", SecondsRight - SecondsWidth, cellY0, SecondsWidth, cellH, true);
        backupName = MakeCell("备用听写", CellX, cellY1, NameWidth, cellH, false);
        backupCount = MakeCell("", CountRight - CountWidth, cellY1, CountWidth, cellH, true);
        backupSeconds = MakeCell("", SecondsRight - SecondsWidth, cellY1, SecondsWidth, cellH, true);
        secondName = MakeCell("", CellX, secondY, NameWidth, cellH, false);
        secondCount = MakeCell("", CountRight - CountWidth, secondY, CountWidth, cellH, true);
        secondSeconds = MakeCell("", SecondsRight - SecondsWidth, secondY, SecondsWidth, cellH, true);
        surface.Controls.AddRange(new Control[] { secondName, secondCount, secondSeconds });
        liveName = MakeCell("实时流式 (Live)", CellX, cellY2, 190, cellH, false);
        liveStatus = MakeCell("", 214, cellY2, SecondsRight - 214, cellH, true);
        polishName = MakeCell("智能修正", CellX, cellY3, 190, cellH, false);
        polishStatus = MakeCell("", 214, cellY3, SecondsRight - 214, cellH, true);

        surface.Controls.Add(mainName);
        surface.Controls.Add(mainCount);
        surface.Controls.Add(mainSeconds);
        surface.Controls.Add(backupName);
        surface.Controls.Add(backupCount);
        surface.Controls.Add(backupSeconds);
        surface.Controls.Add(liveName);
        surface.Controls.Add(liveStatus);
        surface.Controls.Add(polishName);
        surface.Controls.Add(polishStatus);
        Controls.Add(surface);
    }

    private void BuildActions()
    {
        micButton = new PillButton(PillStyle.Ghost, "选择麦克风");
        micButton.SetBounds(Skin.Px(PageMargin), Skin.Px(412), Skin.Px(280), Skin.Px(ButtonHeight));
        var microphones = new ContextMenuStrip();
        micButton.Disposed += delegate { microphones.Dispose(); };
        micButton.Click += delegate
        {
            if (ChooseMic == null) return;
            ChooseMic(microphones.Items);
            microphones.Show(micButton, new Point(0, micButton.Height));
        };
        inkButton = new PillButton(PillStyle.Ghost, "");
        inkButton.SetBounds(Skin.Px(314), Skin.Px(412), Skin.Px(142), Skin.Px(ButtonHeight));
        inkButton.Click += delegate
        {
            Visuals.SetInk((Visuals.InkMode)(((int)Visuals.HudInk + 1) % 3));
            RefreshView();
        };
        Controls.AddRange(new Control[] { micButton, inkButton });
        settingsButton = new PillButton(PillStyle.Primary, "通用设置");
        settingsButton.SetBounds(Skin.Px(WindowWidth - PageMargin - SettingsButtonWidth),
            Skin.Px(ButtonsY), Skin.Px(SettingsButtonWidth), Skin.Px(ButtonHeight));
        settingsButton.Click += delegate(object sender, EventArgs e)
        {
            if (keys != null) { keys(); }
        };

        int gap = 10;
        int avail = WindowWidth - PageMargin * 2 - SettingsButtonWidth - gap * 2;
        int secW = avail / 2;
        statsButton = new PillButton(PillStyle.Ghost, "使用统计");
        statsButton.SetBounds(Skin.Px(PageMargin),
            Skin.Px(ButtonsY), Skin.Px(secW), Skin.Px(ButtonHeight));
        statsButton.Click += delegate(object sender, EventArgs e)
        {
            if (stats != null) { stats(); }
        };

        hudButton = new PillButton(PillStyle.Ghost, "浮窗位置");
        hudButton.SetBounds(Skin.Px(PageMargin + secW + gap),
            Skin.Px(ButtonsY), Skin.Px(avail - secW), Skin.Px(ButtonHeight));
        hudButton.Click += delegate(object sender, EventArgs e)
        {
            if (HudPosition != null) { HudPosition(); }
            else { VoiceHud.ShowPositionDialog(this); }
        };

        Controls.Add(statsButton);
        Controls.Add(hudButton);
        Controls.Add(settingsButton);
    }

    private static string ShortModelTag(string model)
    {
        if (string.IsNullOrEmpty(model)) { return ""; }
        string m = model.Trim();
        int slash = m.LastIndexOf('/');
        if (slash >= 0 && slash + 1 < m.Length) { m = m.Substring(slash + 1); }
        if (string.Equals(m, "qwen-audio-3.1-asr-flash-message", StringComparison.OrdinalIgnoreCase))
        {
            return " · asr-3.1-live";
        }
        if (m.Length > 18) { m = m.Substring(0, 17) + "…"; }
        return " · " + m;
    }

    // ------------------------------------------------------------------
    //  主题：右上按钮切换 Visuals.Dark（存储由 Visuals.cs 侧实现），
    //  全量重着色即时生效；两套皮肤共用同一套控件与布局。
    // ------------------------------------------------------------------
    private void ToggleTheme()
    {
        try
        {
            Visuals.Dark = !Visuals.Dark;
            ApplyTheme();
        }
        catch
        {
            // 切换/存储异常不外抛：界面保持当前视图。
        }
    }

    private void ApplyTheme()
    {
        Theme t = Theme.Current();
        BackColor = t.Back;
        ForeColor = t.Text;

        titleLabel.BackColor = t.Back;
        titleLabel.ForeColor = t.Text;
        hotkeyLabel.BackColor = t.Back;
        hotkeyLabel.ForeColor = t.Sub;
        usageLabel.BackColor = t.Back;
        usageLabel.ForeColor = t.Sub;
        hintLabel.BackColor = t.Back;
        hintLabel.ForeColor = t.Sub;

        // 小表：表面为白/深灰面，表内标签底色与表面一致、无接缝。
        surface.BackColor = t.Back;   // 兜底底色（自绘整面铺满后不再露出）
        surface.Invalidate();
        mainName.BackColor = mainCount.BackColor = mainSeconds.BackColor = t.Surface;
        backupName.BackColor = backupCount.BackColor = backupSeconds.BackColor = t.Surface;
        secondName.BackColor = secondCount.BackColor = secondSeconds.BackColor = t.Surface;
        secondName.ForeColor = secondCount.ForeColor = t.Text;
        secondSeconds.ForeColor = t.Sub;
        micButton.RefreshTheme();
        inkButton.RefreshTheme();
        liveName.BackColor = liveStatus.BackColor = t.Surface;
        polishName.BackColor = polishStatus.BackColor = t.Surface;
        mainName.ForeColor = backupName.ForeColor = liveName.ForeColor = polishName.ForeColor = t.Text;
        mainCount.ForeColor = backupCount.ForeColor = t.Text;
        mainSeconds.ForeColor = backupSeconds.ForeColor = liveStatus.ForeColor = polishStatus.ForeColor = t.Sub;

        hotkeyButton.RefreshTheme();
        settingsButton.RefreshTheme();
        if (hudButton != null) { hudButton.RefreshTheme(); }
        statsButton.RefreshTheme();
        closeButton.RefreshTheme();
        themeButton.RefreshTheme();
        themeButton.Text = t.IsDark ? "浅色" : "深色";   // 文案 = 点击后切换到的模式

        RefreshView();
        Invalidate();   // 标题下沿细线与外沿描边随主题重绘
    }

    // ------------------------------------------------------------------
    //  今日用量：Usage.Today(key, deep) 返回 long[]{实际发送请求数, 音频秒数}，
    //  永不外抛、key 为空返回 {0,0}；只显示次数与秒数，绝不经手明文。列位
    //  置固定（右对齐列锚右缘），刷新只改文本、不动布局。
    // ------------------------------------------------------------------
    private void UpdateUsage(string provider, string key, Label count, Label seconds)
    {

        long sends = 0;
        long total = 0;
        long[] today = Usage.Today(key, provider);
        if (today != null && today.Length > 0) { sends = today[0]; }
        if (today != null && today.Length > 1) { total = today[1]; }

        count.Text = String.IsNullOrEmpty(key) ? "" : sends + " 次";
        seconds.Text = String.IsNullOrEmpty(key) ? "未配置" : FormatSeconds(total);
    }

    // ------------------------------------------------------------------
    //  辅助
    // ------------------------------------------------------------------
    // 分区小标题：固定高度 + MiddleLeft，多条小标题基线自然对齐。
    private static Label MakeSectionLabel(string text, int y)
    {
        Label label = new Label();
        label.SetBounds(Skin.Px(PageMargin), Skin.Px(y),
            Skin.Px(WindowWidth - PageMargin * 2), Skin.Px(SectionLabelHeight));
        label.TextAlign = ContentAlignment.MiddleLeft;
        label.AutoEllipsis = true;
        label.Font = Skin.Small;
        label.Text = text;
        return label;
    }

    // 表内单元格（surface 子控件，底色随表面）：固定列宽，右对齐列锚右缘，单行不折行。
    private static Label MakeCell(string text, int x, int y, int width, int height, bool rightAlign)
    {
        Label label = new Label();
        label.SetBounds(Skin.Px(x), Skin.Px(y), Skin.Px(width), Skin.Px(height));
        label.TextAlign = rightAlign ? ContentAlignment.MiddleRight : ContentAlignment.MiddleLeft;
        label.AutoEllipsis = true;
        label.UseMnemonic = false;
        label.Font = Skin.Action;
        label.Text = text;
        return label;
    }

    // 保留组合键全名；读取失败时回退到默认键。
    private string SafeCurrentName()
    {
        try
        {
            if (currentName != null)
            {
                string name = currentName();
                if (!String.IsNullOrEmpty(name)) { name = name.Trim(); }
                if (!String.IsNullOrEmpty(name))
                {
                    return name;
                }
            }
        }
        catch { }
        return "右Ctrl";
    }

    // 秒数紧凑展示：不足 1 分钟按秒，满分钟按“M 分钟 / M 分 S 秒”。
    private static string FormatSeconds(long seconds)
    {
        if (seconds < 0) { seconds = 0; }
        if (seconds < 60) { return seconds + " 秒"; }
        long minutes = seconds / 60;
        long rest = seconds % 60;
        if (rest == 0) { return minutes + " 分钟"; }
        return minutes + " 分 " + rest + " 秒";
    }

    // 徽标策略：按“显示像素 = 源分辨率”取图——Visuals.Mark(边长) 每次新
    // 建独立位图（无缓存），传入的边长即当前 DPI 下的实际显示像素，之后
    // OnPaint 1:1 贴图不再缩放采样，96 与高 DPI 都锐利；位图由本窗口直接
    // 持有并在 Dispose 释放；任何异常回退自绘徽标，界面照常可用。
    private static Bitmap TakeMark(int size)
    {
        Bitmap source = null;
        try { source = Visuals.Mark(size, false); }
        catch { source = null; }
        if (source != null) { return source; }
        return DrawFallbackMark(size);
    }

    // 回退徽标：靛蓝直角方 + 白色话筒（与托盘图标同款示意，纯 GDI 自绘，
    // 以 40 设计 px 为基准随显示边长等比放大；全矩形、直角、整数思路，
    // 与整窗直角风格对齐）。
    private static Bitmap DrawFallbackMark(int size)
    {
        Bitmap bmp = new Bitmap(size, size);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            float unit = size / 40f;
            using (SolidBrush back = new SolidBrush(Theme.Current().Indigo))
            {
                // 靛蓝直角方：四周留 1 设计 px 边距，四角完整无缺口。
                g.FillRectangle(back, unit, unit, 38f * unit, 38f * unit);
            }
            using (SolidBrush front = new SolidBrush(Color.White))
            {
                g.FillRectangle(front, 16.25f * unit, 7.5f * unit, 7.5f * unit, 15f * unit);   // 话筒杆
                g.FillRectangle(front, 11.25f * unit, 25f * unit, 17.5f * unit, 5f * unit);    // 底座
            }
        }
        return bmp;
    }

    // ------------------------------------------------------------------
    //  屏幕实际 DPI（进程当前感知级别下）：用 DC 设备能力，避免位图默认
    //  96dpi 造成的假读数；进程未感知 DPI 时恒为 96（比例 1，行为与现状一
    //  致），夹到 [0.75, 3] 防御异常读数。与 VoiceHud 的 CurrentScale 同思
    //  路，各自私有实现互不依赖。
    // ------------------------------------------------------------------
    private static float DetectScale()
    {
        try
        {
            IntPtr dc = Native.GetDC(IntPtr.Zero);
            if (dc == IntPtr.Zero) { return 1f; }
            try
            {
                int dpi = Native.GetDeviceCaps(dc, Native.LogPixelsX);
                if (dpi <= 0) { return 1f; }
                float scale = (float)dpi / 96f;
                if (scale < 0.75f) { return 0.75f; }
                if (scale > 3f) { return 3f; }
                return scale;
            }
            finally
            {
                Native.ReleaseDC(IntPtr.Zero, dc);
            }
        }
        catch
        {
            return 1f;
        }
    }

    // 本文件私有的最小 P/Invoke（与 Program/VoiceHud 各自的 Native 互独立）。
    private static class Native
    {
        public const int LogPixelsX = 88;   // GetDeviceCaps(LOGPIXELSX)

        [DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        public static extern int GetDeviceCaps(IntPtr hdc, int index);
    }

    // ------------------------------------------------------------------
    //  窗体行为：无边框直角（不用 Region 裁角）+ 投影、标题栏拖动、显隐刷新
    // ------------------------------------------------------------------
    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ClassStyle |= 0x00020000;   // CS_DROPSHADOW：无边框窗口柔和投影
            return cp;
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        // 直角窗口：不再用 Region 裁角，客户区即完整矩形；外沿 1px 细边由
        // OnPaint 的 ControlPaint.DrawBorder 负责（整数 1px，无缺口无锯齿）。
        if (ClientSize.Width > 0 && ClientSize.Height > 0)
        {
            if (closeButton != null)
            {
                closeButton.Location = new Point(
                    ClientSize.Width - Skin.Px(PageMargin + CloseWidth), Skin.Px(TopButtonY));
            }
            if (themeButton != null)
            {
                themeButton.Location = new Point(
                    ClientSize.Width - Skin.Px(PageMargin + CloseWidth + TitleGap + ThemeWidth),
                    Skin.Px(TopButtonY));
            }
        }
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Graphics g = e.Graphics;   // 全直角整数绘制：不开抗锯齿，直线单像素行天然清晰
        Theme t = Theme.Current();
        if (mark != null)
        {
            // 1:1 贴图：位图即按当前显示分辨率生成，不做任何缩放采样。
            g.DrawImage(mark, Skin.Px(PageMargin), Skin.Px((TitleBarHeight - MarkSize) / 2));
        }
        using (Pen line = new Pen(t.Edge))
        {
            // 标题栏下沿细线：整数坐标、无抗锯齿 -> 1px 恰好压满单像素行。
            int y = Skin.Px(TitleBarHeight);
            g.DrawLine(line, 0, y, ClientSize.Width, y);
        }
        // 直角外沿 1px 细边：ControlPaint.DrawBorder 恰好压满最外圈单像素
        // 环，四角完整闭合，无缺口无锯齿。
        if (ClientSize.Width > 0 && ClientSize.Height > 0)
        {
            ControlPaint.DrawBorder(g, ClientRectangle, t.Edge, ButtonBorderStyle.Solid);
        }
    }

    // 标题栏空白处可拖动（WM_NCHITTEST -> HTCAPTION）；按钮正常命中不可拖。
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmNcHitTest && ClientSize.Width > 0)
        {
            Point p = PointToClient(Cursor.Position);
            if (p.Y >= 0 && p.Y < Skin.Px(TitleBarHeight) && p.X >= 0 && p.X < ClientSize.Width)
            {
                m.Result = (IntPtr)HtCaption;
                return;
            }
        }
        base.WndProc(ref m);
    }

    // 唤起即刷（数字不等下一个定时周期）；隐藏期间停表，再显示时恢复。
    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible)
        {
            RefreshView();
            if (timer != null && !timer.Enabled) { timer.Start(); }
        }
        else
        {
            if (timer != null) { timer.Stop(); }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (timer != null) { timer.Stop(); timer.Dispose(); timer = null; }
            if (mark != null) { mark.Dispose(); mark = null; }
        }
        base.Dispose(disposing);
    }

    // ------------------------------------------------------------------
    //  双主题调色板：默认浅色（#F6F5F3 底 / 白表面 / 细边 #E3DFD8 / 深蓝字
    //  #1E293B）；深色兼容（#0B0C10 底 / #14161C 面 / #22252E 细线）。
    //  靛蓝两套共用（当前键键钮与主按钮），OnIndigo 为靛蓝底上的文字色。
    // ------------------------------------------------------------------
    private sealed class Theme
    {
        public readonly bool IsDark;
        public readonly Color Back;        // 页面底
        public readonly Color Surface;     // 表面（白/深灰）
        public readonly Color Hover;       // 幽灵件悬浮面
        public readonly Color Down;        // 幽灵件按下面
        public readonly Color Edge;        // 细边/细线
        public readonly Color Text;        // 主字
        public readonly Color Sub;         // 次字
        public readonly Color Indigo;      // 柔和靛蓝（当前键/主按钮）
        public readonly Color IndigoHover;
        public readonly Color IndigoDown;
        public readonly Color OnIndigo;    // 靛蓝底上的文字
        public readonly Color Green;

        public static Theme Current()
        {
            return Visuals.Dark ? CreateDark() : CreateLight();
        }

        public static Theme CreateLight()
        {
            return new Theme(false,
                Color.FromArgb(0xF4, 0xF6, 0xFA),   // Back
                Color.FromArgb(0xFF, 0xFF, 0xFF),   // Surface
                Color.FromArgb(0xED, 0xF2, 0xF7),   // Hover
                Color.FromArgb(0xE2, 0xE8, 0xF0),   // Down
                Color.FromArgb(0xCB, 0xD5, 0xE1),   // Edge
                Color.FromArgb(0x0F, 0x17, 0x2A),   // Text
                Color.FromArgb(0x47, 0x55, 0x69),   // Sub
                Color.FromArgb(0x4F, 0x46, 0xE5),   // Indigo
                Color.FromArgb(0x63, 0x66, 0xF1),   // IndigoHover
                Color.FromArgb(0x43, 0x38, 0xCA),   // IndigoDown
                Color.FromArgb(0xFF, 0xFF, 0xFF),   // OnIndigo
                Color.FromArgb(0x16, 0xA3, 0x4A));  // Green
        }

        public static Theme CreateDark()
        {
            return new Theme(true,
                Color.FromArgb(0x0B, 0x0F, 0x19),   // Back
                Color.FromArgb(0x13, 0x19, 0x26),   // Surface
                Color.FromArgb(0x1A, 0x23, 0x36),   // Hover
                Color.FromArgb(0x22, 0x2E, 0x46),   // Down
                Color.FromArgb(0x24, 0x2F, 0x44),   // Edge
                Color.FromArgb(0xF8, 0xFA, 0xFC),   // Text
                Color.FromArgb(0x94, 0xA3, 0xB8),   // Sub
                Color.FromArgb(0x63, 0x66, 0xF1),   // Indigo
                Color.FromArgb(0x81, 0x8C, 0xF8),   // IndigoHover
                Color.FromArgb(0x4F, 0x46, 0xE5),   // IndigoDown
                Color.FromArgb(0xFF, 0xFF, 0xFF),   // OnIndigo
                Color.FromArgb(0x22, 0xC5, 0x5E));  // Green
        }

        private Theme(bool isDark, Color back, Color surface, Color hover, Color down,
            Color edge, Color text, Color sub, Color indigo,
            Color indigoHover, Color indigoDown, Color onIndigo, Color green)
        {
            IsDark = isDark;
            Back = back;
            Surface = surface;
            Hover = hover;
            Down = down;
            Edge = edge;
            Text = text;
            Sub = sub;
            Indigo = indigo;
            IndigoHover = indigoHover;
            IndigoDown = indigoDown;
            OnIndigo = onIndigo;
            Green = green;
        }
    }

    // ------------------------------------------------------------------
    //  微软雅黑字阶 + DPI 缩放（仅本文件使用；字体为进程级静态缓存，随进
    //  程退出回收，无需逐窗口释放。Scale 在 Dashboard 构造最前设定：进程
    //  内单实例、系统级感知下读数恒定）。
    // ------------------------------------------------------------------
    private static class Skin
    {
        // 屏幕实际 DPI / 96：DetectScale 一次定型（默认 1，进程未感知时为 1）。
        public static float Scale = 1f;

        // 字阶整体较旧版 +1 磅：100% 缩放下同样易读；磅值字体随屏幕 DPI 自
        // 然放大，与 Skin.Px 布局同比例，无需手工乘 Scale。
        public static readonly Font Title = MakeFont(12.5F, FontStyle.Bold);
        public static readonly Font Body = MakeFont(10F, FontStyle.Regular);
        public static readonly Font Small = MakeFont(9.5F, FontStyle.Regular);
        public static readonly Font Action = MakeFont(10.5F, FontStyle.Regular);
        public static readonly Font Glyph = MakeFont(11F, FontStyle.Regular);

        // 96dpi 设计像素 -> 当前 DPI 像素（四舍五入取整）。
        public static int Px(float value)
        {
            return (int)Math.Floor((double)(value * Scale) + 0.5);
        }

        private static Font MakeFont(float size, FontStyle style)
        {
            return new Font("Microsoft YaHei", size, style, GraphicsUnit.Point);
        }
    }

    // ------------------------------------------------------------------
    //  两行小表表面（卡片）：当前主题 Surface 经 g.Clear 整面填充 +
    //  ControlPaint.DrawBorder 1px 直角细边（整数坐标，恰好压满最外圈单
    //  像素环，无缺口无锯齿）+ 行间一道单像素清晰细线（BackColor 由
    //  ApplyTheme 维护，自绘铺满后仅作兜底）。
    // ------------------------------------------------------------------
    private sealed class TableSurface : Panel
    {
        public TableSurface()
        {
            TabStop = false;   // 纯容器：不参与 Tab 键序
            SetStyle(ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.UserPaint, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Theme t = Theme.Current();
            Graphics g = e.Graphics;
            if (Width < 1 || Height < 1) { return; }
            // 整面填充：g.Clear 直接铺表面色，与表内标签同色无缝、无缺口。
            g.Clear(t.Surface);
            // 1px 直角细边：ControlPaint.DrawBorder 整数坐标，恰好压满最外
            // 圈单像素环，四角完整闭合。
            ControlPaint.DrawBorder(g, ClientRectangle, t.Edge, ButtonBorderStyle.Solid);
            using (Pen divider = new Pen(t.Edge))
            {
                // 行间细线：与各行顶缘同基准（Skin.Px(TableRowHeight)），
                // 整数坐标、无抗锯齿 -> 单像素行清晰，不糊不锯齿。
                int y = Skin.Px(TableRowHeight);
                g.DrawLine(divider, 1, y, Width - 2, y);
                y = Skin.Px(TableRowHeight * 2);
                g.DrawLine(divider, 1, y, Width - 2, y);
                y = Skin.Px(TableRowHeight * 3);
                g.DrawLine(divider, 1, y, Width - 2, y);
                y = Skin.Px(TableRowHeight * 4);
                g.DrawLine(divider, 1, y, Width - 2, y);
            }
        }
    }

    // ------------------------------------------------------------------
    //  直角按钮（全自绘）：Primary 柔和靛蓝实底 / Ghost 页面底细线描边；
    //  g.Clear 整面填充 + ControlPaint.DrawBorder 1px 直角边框（整数坐
    //  标、无抗锯齿，恰好压满单像素行，无缺口无锯齿）。文字经
    //  TextRenderer（GDI ClearType）绘制、居中对齐，清晰不模糊；悬浮/按
    //  下沿主题色阶过渡；弃用 FlatAppearance 描边与 Region 裁边；键盘焦
    //  点以内圈细环可见标示（Tab 到达时显示，鼠标点击聚焦不打扰）。
    // ------------------------------------------------------------------
    private enum PillStyle { Primary, Ghost }

    private sealed class PillButton : Button
    {
        private readonly PillStyle style;
        private bool hovered;
        private bool pressed;

        public PillButton(PillStyle style, string text)
        {
            this.style = style;
            SetStyle(ControlStyles.UserPaint
                | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;   // 仅取平面行为，绘制完全自管
            TabStop = true;
            Cursor = Cursors.Hand;
            Font = Skin.Action;
            Text = text;
            BackColor = Theme.Current().Back;   // g.Clear 整面铺满后仅作兜底，与页面底同色
        }

        public void RefreshTheme()
        {
            BackColor = Theme.Current().Back;
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            hovered = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hovered = false;
            pressed = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left)
            {
                pressed = true;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (pressed)
            {
                pressed = false;
                Invalidate();
            }
        }

        // 焦点进出都重绘：键盘焦点环随 Focused/ShowFocusCues 显隐。
        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            Invalidate();
        }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Theme t = Theme.Current();

            Color fill;
            Color text;
            Color edge = Color.Empty;
            if (style == PillStyle.Primary)
            {
                if (pressed) { fill = t.IndigoDown; }
                else if (hovered) { fill = t.IndigoHover; }
                else { fill = t.Indigo; }
                text = t.OnIndigo;
            }
            else
            {
                if (pressed) { fill = t.Down; }
                else if (hovered) { fill = t.Hover; }
                else { fill = t.Back; }
                edge = t.Edge;
                if (hovered || pressed) { text = t.Text; }
                else { text = t.Sub; }
            }

            if (Width < 1 || Height < 1) { return; }
            // 整面填充：g.Clear 直接铺按钮底色，直角四角无缺口。
            g.Clear(fill);
            // Ghost 细线描边：1px 直角边框，整数坐标恰好压满最外圈单像素环。
            if (!edge.IsEmpty)
            {
                ControlPaint.DrawBorder(g, ClientRectangle, edge, ButtonBorderStyle.Solid);
            }
            // 键盘焦点可见标记：Tab 到达（ShowFocusCues）时在按钮内圈画一道
            // 1px 直角细环（整数坐标、单像素行）——Primary 用 OnIndigo、
            // Ghost 用 Indigo，与主题同色系；鼠标点击聚焦不显示，避免常驻
            // 干扰。
            if (Focused && ShowFocusCues)
            {
                int inset = Skin.Px(3);
                if (Width > 2 * inset + 1 && Height > 2 * inset + 1)
                {
                    Color ringColor = style == PillStyle.Primary ? t.OnIndigo : t.Indigo;
                    ControlPaint.DrawBorder(g,
                        new Rectangle(inset, inset, Width - 2 * inset - 1, Height - 2 * inset - 1),
                        ringColor, ButtonBorderStyle.Solid);
                }
            }
            // GDI 文本与直角形状互不干扰：ClearType 锐利、居中对齐。
            TextRenderer.DrawText(g, Text, Font, new Rectangle(0, 0, Width, Height), text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
                | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine
                | TextFormatFlags.EndEllipsis);
        }
    }
}
