// 墨流听写 · Windows 全局设置
// --------------------------------------------------------------
// 纯 C# 5 / .NET Framework WinForms 代码，无第三方依赖。
// 编译引用：System.dll、System.Drawing.dll、System.Windows.Forms.dll、
//           System.Security.dll（DPAPI：System.Security.Cryptography.ProtectedData）。
//           标题徽标取自本工程 Visuals.cs：按当前系统 DPI 换算的物理边长调用
//           Visuals.Mark(size, false) 返回独立新建的 Bitmap，由本窗口持有并在
//           关闭时释放；Visuals 异常或返回空值时回退为按当前主题自绘的简约徽标。
//
// DPI：清单已启用系统 DPI 感知；布局与自绘描边按系统缩放比一次性换算为
//      物理像素，字体保持 Point 单位随 DPI 由系统渲染一次（AutoScaleMode.None），
//      不重复缩放。
//
// 用法：
//   Settings.Load();                                       // 启动时读入
//   if (!Settings.Ready && !Settings.Edit()) { ... }       // 首次运行引导
//   string text = await Recognition.Run(wav, Settings.Sf, Settings.Ds,
//       Settings.Bl, Settings.Order, ct);                  // 三平台主备转写
//   Settings.ShowStats(Timing.Summary());                  // 托盘“统计”窗口
//
// 存储（v2，对 v1 旧文件与 v1 旧程序双向兼容）：三把密钥与主备令牌先经
//       DPAPI（DataProtectionScope.CurrentUser）加密，再写入
//       %APPDATA%\inkvoice\settings.bin；只有当前 Windows 用户可解密，
//       文件被复制到其他用户账户后 Load() 一律视为未配置。
//   Sf：SiliconFlow 密钥（null 表示尚未配置）。
//   Ds：DeepSeek 密钥，允许为 null。
//   Bl：阿里云百炼密钥（qwen3-asr-flash），允许为 null。
//   Order：主备令牌 "主路"、"主路>备1" 或 "主路>备1>备2"（平台 id；缺段
//   = 其后备用关闭）。
//   明文布局在 v1 的 [sf][ds 标志][ds?] 之后追加 [bl 标志][bl?][order]：
//   v1 旧文件读到 ds 段即 EOF —— 百炼未配置，主备按默认优先序
//   siliconflow > bailian > deepseek 以可用密钥解析，仅 Sf+Ds 的旧配置
//   行为与旧版完全一致；v2 文件对 v1 旧程序亦兼容（读到 ds 段即止，
//   多余字节被忽略）。DPAPI 熵沿用 v1 值：改熵将令所有旧密文不可解。
//
// 本文件不含任何真实密钥：密钥只由最终用户在设置窗口输入，加密后落盘；
// 窗口回显一律使用密码框遮挡明文。
//
// 界面（双主题，随 Visuals.Dark 静态 bool 动态选取，每次开窗读取最新值）：
//   * 默认浅色：暖白底 #F6F5F3、白卡、描边 #E3DFD8、主字 #1E293B、
//     深蓝主按钮（次字/悬停/绿色为派生值，见 Palette.Light）；
//   * 深色（VibeRemote 规格）：底 #0B0C10、直角卡 #14161C / 描边
//     #22252E、主字 #F2F3F5、次字 #8B909C、靛蓝 #7482D6、绿 #34C759。
//   中文微软雅黑。无边框自绘直角窗口（无 Region 裁剪，描边按整数物理
//   像素对齐）：标题栏（徽标 + “墨流听写” + 关闭）可拖动，Esc 等同取
//   消/关闭；卡片、按钮、输入框一律直角。
//
// 备注：请在 [STAThread] 标记的 UI 线程上调用（与 Program.cs 消息循环同线程）。

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;

public static class Settings
{
    // 全局密钥字段（三家各自独立）：null 表示未配置。
    public static string Sf;   // SiliconFlow
    public static string Ds;   // DeepSeek
    public static string Bl;   // 阿里云百炼（qwen3-asr-flash）

    // 已解析的主备顺序（只读约定，调用方请勿改写）：元素取平台 id
    // "siliconflow"/"bailian"/"deepseek"；Order[0]=主路，Order[1]=备用1，
    // Order[2]=备用2（缺省=该级及以下备用关闭）；长度 1..3；null = 未配
    // 置任何密钥（Ready=false）。由 Load/Edit 依存储令牌与可用密钥解析
    // 得出。
    public static string[] Order;

    // 配置就绪：主路在场（Order 非空 ⇒ 主路密钥必已配置）。供上层判定
    // “未配置密钥”（替代旧版 Settings.Sf == null 判定）。
    public static bool Ready
    {
        get { return Order != null && Order.Length > 0; }
    }

    // DPAPI 加密文件位置（Roaming，随用户配置文件漫游；DPAPI 主密钥由用户账户派生）。
    private static readonly string StorePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "inkvoice", "settings.bin");

    // DPAPI 附加熵：沿用 v1 值不动 —— 改熵会使所有已落盘密文不可解；
    // 存储格式的 v2 演进只追加字段（见 Save），不换熵。
    private static readonly byte[] Entropy =
        Encoding.UTF8.GetBytes("inkvoice/settings/v1");

    // 通用版（v3）存储：独立于旧 settings.bin，仅 Edit 保存时写入；
    // settings.v3.bin 不存在时 Load 回退读旧 StorePath（v1/v2 在 Prefs.Load
    // 内部自动迁移为 Prefs），不向旧文件回写。
    private static readonly string StorePathV3 = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "inkvoice", "settings.v3.bin");

    // 读取并解密设置。未配置、文件缺失、损坏或跨用户迁移时均视为“未配置”。
    // 优先读通用版 settings.v3.bin；不存在时首次回退旧 settings.bin：
    // v1 旧文件读到 ds 段即止、v2 读到 order 段，均自动迁移（仅 Sf+Ds 的
    // 旧配置行为与旧版完全一致）。
    public static Prefs Current;

    // 当前打开的模态窗口（UniversalDialog 或 StatsDialog），供主程序前置唤醒。
    public static Form ActiveDialog { get; private set; }

    public static void Load()
    {
        Current = File.Exists(StorePathV3)
            ? Prefs.Load(StorePathV3, Entropy)
            : Prefs.Load(StorePath, Entropy);
        ApplyLegacyFields(Current);
    }

    // 打开通用设置窗口；用户确认并成功保存时返回 true，取消或保存失败返回
    // false。窗口结果为 dialog.Result（Prefs），保存至独立的通用版
    // settings.v3.bin（旧 settings.bin 不再写入），随后按真实平台重新映射
    //（与 Load 同一条归一化路径）。
    public static bool Edit()
    {
        return Edit(null);
    }

    public static bool Edit(IWin32Window owner)
    {
        using (UniversalDialog dialog = new UniversalDialog(Current))
        {
            ActiveDialog = dialog;
            DialogResult dr;
            try
            {
                dr = owner != null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
            }
            finally
            {
                if (ReferenceEquals(ActiveDialog, dialog)) { ActiveDialog = null; }
            }
            if (dr != DialogResult.OK)
            {
                return false;
            }
            Prefs result = dialog.Result;
            try
            {
                Prefs.Save(result, StorePathV3, Entropy);
            }
            catch (Exception ex)
            {
                MessageBox.Show(dialog, "保存失败：" + ex.Message, "墨流听写 · 设置",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
            ApplyLegacyFields(result);
            return true;
        }
    }

    // 兼容旧调用方入口：等同 Edit（通用窗口 + v3 存储）。
    public static bool Configure()
    {
        return Edit();
    }

    // DPAPI（当前用户）加密后原子落盘：先写 .tmp 再替换，避免中途失败损坏旧配置。
    // 明文布局（v2，在 v1 的 [sf][ds 标志][ds?] 之后追加）：
    //   [bl 标志][bl?][order 令牌]；order = "主路"、"主路>备1" 或
    //   "主路>备1>备2"（平台 id，缺段=其后备用关闭）。v1 旧程序读到
    //   ds 段即止，多余字节被忽略。
    private static void Save(string sf, string ds, string bl, string order)
    {
        byte[] plain;
        using (MemoryStream stream = new MemoryStream())
        {
            using (BinaryWriter writer = new BinaryWriter(stream))
            {
                writer.Write(sf ?? "");
                writer.Write(ds == null ? (byte)0 : (byte)1);
                if (ds != null)
                {
                    writer.Write(ds);
                }
                writer.Write(bl == null ? (byte)0 : (byte)1);
                if (bl != null)
                {
                    writer.Write(bl);
                }
                writer.Write(order ?? "");
            }
            plain = stream.ToArray();
        }
        byte[] cipher;
        try
        {
            cipher = ProtectedData.Protect(plain, Entropy,
                DataProtectionScope.CurrentUser);
        }
        finally
        {
            Array.Clear(plain, 0, plain.Length);
        }
        string directory = Path.GetDirectoryName(StorePath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }
        string temporary = StorePath + ".tmp";
        File.WriteAllBytes(temporary, cipher);
        try
        {
            if (File.Exists(StorePath))
            {
                File.Replace(temporary, StorePath, null);
            }
            else
            {
                File.Move(temporary, StorePath);
            }
        }
        catch
        {
            try
            {
                File.Delete(temporary);
            }
            catch
            {
                // 清理失败只能忽略：主错误即将向上抛出。
            }
            throw;
        }
    }

    // ------------------------------------------------------------------
    //  状态解析（纯内存，无 IO）：三把密钥规范化（Trim、空→null）后按
    //  存储令牌解析主备，产出公开的 Sf/Ds/Bl/Order。Load 与 Edit 共用。
    //    * 令牌 "a" / "a>b" / "a>b>c"（平台 id）：显式主备链；缺段=其后
    //      备用关闭；链上无密钥/未知/重复的平台剔除、其余按序保留；
    //    * 无令牌 / 令牌非法 / 主路（首段）无密钥：按默认优先序
    //      siliconflow > bailian > deepseek 取全部可用密钥自动解析 ——
    //      仅 Sf+Ds 的旧配置因此保持“硅基流动主路 + DeepSeek 备用”
    //      （两路）不变；
    //    * 显式链不自动补默认平台（用户未选即关闭），但保留其在链中
    //      显式列出且可用的平台。
    // ------------------------------------------------------------------
    // ApplyState：保留旧三路（sf/ds/bl + order 令牌）迁移兼容入口供测试
    // 使用；经 Prefs.MigrateLegacy 产出 Prefs（含 Main/Backup）后走统一的
    // 真实平台映射。
    private static void ApplyState(string sf, string ds, string bl, string order)
    {
        ApplyLegacyFields(Prefs.MigrateLegacy(sf, ds, bl, order));
    }

    // 统一映射：以 prefs 置 Current，并按真实平台映射旧公开字段：
    // Sf/Ds/Bl 取渠道 id（siliconflow/deepseek/bailian）对应密钥，不分
    // Main/Backup 槽位（openai/groq/custom 等通用渠道不映射旧字段）；
    // Order 为真实平台 id 的主备链（Main 在前、Backup 随后，长度 1..2；
    // 未配置为 null）。主路 Key 为 null/空串/纯空白时整体视为未配置：
    // 不映射旧字段、不产出 Order（Ready=false，上层据此引导重配）。
    // v3 渠道经 Prefs.Load 原样读入 Key、不经 MigrateLegacy 归一化，
    // 故在此防御（Current 仍保留传入的 prefs 原文）。
    private static void ApplyLegacyFields(Prefs prefs)
    {
        Current = prefs;
        Sf = null;
        Ds = null;
        Bl = null;
        Order = null;
        if (prefs == null || prefs.Main == null
            || string.IsNullOrEmpty(prefs.Main.Key)
            || prefs.Main.Key.Trim().Length == 0)
        {
            return;
        }
        MapLegacyKey(prefs.Main);
        if (prefs.Backup != null)
        {
            MapLegacyKey(prefs.Backup);
        }
        MapLegacyKey(prefs.Backup2);
        var order = new System.Collections.Generic.List<string> { prefs.Main.Id };
        if (prefs.Backup != null) order.Add(prefs.Backup.Id);
        if (prefs.Backup2 != null) order.Add(prefs.Backup2.Id);
        Order = order.ToArray();
    }

    private static void MapLegacyKey(Channel channel)
    {
        if (channel == null)
        {
            return;
        }
        if (channel.Id == "siliconflow")
        {
            Sf = channel.Key;
        }
        else if (channel.Id == "deepseek")
        {
            Ds = channel.Key;
        }
        else if (channel.Id == "bailian")
        {
            Bl = channel.Key;
        }
    }

    // 打开统计窗口（模态）。summary 为 Timing.Summary() 风格的中文统计
    // 文本，按全角“；”分行以便阅读；空文本按“暂无统计数据。”处理。
    public static void ShowStats(string summary)
    {
        ShowStats(summary, null);
    }

    public static void ShowStats(string summary, IWin32Window owner)
    {
        string text = string.IsNullOrEmpty(summary) ? "暂无统计数据。" : summary;
        using (StatsDialog dialog = new StatsDialog(text))
        {
            ActiveDialog = dialog;
            try
            {
                if (owner != null) { dialog.ShowDialog(owner); }
                else { dialog.ShowDialog(); }
            }
            finally
            {
                if (ReferenceEquals(ActiveDialog, dialog)) { ActiveDialog = null; }
            }
        }
    }

    // ------------------------------------------------------------------
    //  系统 DPI 度量：仅首次开窗时经 WinForms 屏幕 Graphics 读取系统 DPI
    //  （已嵌清单的系统感知级别下为实际值）并缓存；布局与描边统一经 Px
    //  取整为物理像素（直角描边整像素对齐），字体保持 Point 单位由系统渲
    //  染，不再乘缩放比，避免重复缩放。读取失败按 96 DPI 兜底。
    // ------------------------------------------------------------------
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

    // ------------------------------------------------------------------
    //  皮肤基座：微软雅黑字阶（主题无关，进程级静态缓存，随进程退出回
    //  收，无需逐窗口释放）。全界面直角化后圆角路径 RoundPath 已无任何
    //  调用方，随之移除。
    // ------------------------------------------------------------------
    private static class Skin
    {
        public static readonly Font Title = MakeFont(11.5F, FontStyle.Bold);
        public static readonly Font Heading = MakeFont(13.5F, FontStyle.Bold);
        public static readonly Font Field = MakeFont(10.5F, FontStyle.Regular);
        public static readonly Font FieldLabel = MakeFont(9.5F, FontStyle.Regular);
        public static readonly Font Chip = MakeFont(8.5F, FontStyle.Bold);
        public static readonly Font Body = MakeFont(9F, FontStyle.Regular);
        public static readonly Font Small = MakeFont(8.5F, FontStyle.Regular);
        public static readonly Font Action = MakeFont(9.5F, FontStyle.Regular);
        public static readonly Font Glyph = MakeFont(10F, FontStyle.Regular);

        private static Font MakeFont(float size, FontStyle style)
        {
            return new Font("Microsoft YaHei", size, style, GraphicsUnit.Point);
        }
    }

    // ------------------------------------------------------------------
    //  调色板：随 Visuals.Dark（静态 bool，运行时可变）在每次开窗时经
    //  Palette.Pick() 重新选取，主题切换后新开的窗口即用新主题。
    //  规格给定的值：浅色底 #F6F5F3 / 白卡 / 描边 #E3DFD8 / 主字 #1E293B /
    //  深蓝主按钮；深色为 VibeRemote 原规格。未给定的浅色派生值（次字、
    //  蓝的悬停/按下、Ghost 悬停/按下、绿）取同族协调色。
    // ------------------------------------------------------------------
    private sealed class Palette
    {
        public Color Back;        // 窗口底 / 输入井（视觉最内层）
        public Color Card;        // 卡片 / Ghost 按钮底
        public Color CardLine;    // 卡片描边 / 分隔线 / 窗口描边
        public Color Text;        // 主字
        public Color Sub;         // 次字
        public Color Accent;      // 强调：必填角标、聚焦描边、校验提示、主按钮
        public Color AccentHover; // 主按钮悬停
        public Color AccentDown;  // 主按钮按下
        public Color OnAccent;    // 主按钮文字
        public Color CardHover;   // Ghost 按钮悬停
        public Color CardDown;    // Ghost 按钮按下
        public Color Green;       // 成功 / 本地加密标记

        // 开窗时调用：实时读取 Visuals.Dark；Visuals 初始化异常时按默认浅色。
        public static Palette Pick()
        {
            bool dark = false;
            try { dark = Visuals.Dark; }
            catch { dark = false; }
            return dark ? Dark() : Light();
        }

        // 深色（UI/UX Pro Max 语义色板）。
        private static Palette Dark()
        {
            Palette p = new Palette();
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
            return p;
        }

        // 浅色（UI/UX Pro Max 语义色板）。
        private static Palette Light()
        {
            Palette p = new Palette();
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
            return p;
        }
    }

    // ------------------------------------------------------------------
    //  无边框窗口基座：直角矩形窗口（无 Region 裁剪）+ 自绘标题栏（徽标 +
    //  “墨流听写” + 关闭），颜色取自开窗时选取的 Palette；窗口四周描边与
    //  标题栏分隔线均按整数物理像素绘制（像素对齐）。标题栏空白处可拖动
    //  （WM_NCHITTEST -> HTCAPTION），标签控件命中透传（HTTRANSPARENT）
    //  故同样可拖；按钮正常命中不可拖。
    // ------------------------------------------------------------------
    private class DarkForm : Form
    {
        private const int WmNcHitTest = 0x0084;
        private const int HtCaption = 2;
        private const int TitleBarHeightLogical = 56; // 逻辑像素（96 DPI）

        protected int TitleBarHeight { get { return Dpi.Px(TitleBarHeightLogical); } }
        protected readonly Palette colors;
        protected readonly Button closeButton;

        private Bitmap mark;      // Visuals.Mark 返回的独立位图（本窗口负责释放）
        private Label titleLabel;

        protected DarkForm()
        {
            colors = Palette.Pick();   // 每次开窗实时读取 Visuals.Dark

            FormBorderStyle = FormBorderStyle.None;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.None;   // 仅手动按 DPI 换算，避免二次缩放
            BackColor = colors.Back;
            ForeColor = colors.Text;
            Font = Skin.Body;
            DoubleBuffered = true;

            mark = TakeMark(colors);

            titleLabel = new Label();
            titleLabel.AutoSize = true;
            titleLabel.Location = new Point(Dpi.Px(72), Dpi.Px(18));
            titleLabel.Font = Skin.Title;
            titleLabel.ForeColor = colors.Text;
            titleLabel.Text = "墨流听写";

            closeButton = new PillButton(PillStyle.Ghost, "×", colors);
            closeButton.SetBounds(0, Dpi.Px(14), Dpi.Px(40), Dpi.Px(32));
            closeButton.Font = Skin.Glyph;
            closeButton.TabStop = false;   // 不参与 Tab 键序（Esc 已可关闭）
            closeButton.Click += OnCloseClick;

            Controls.Add(titleLabel);
            Controls.Add(closeButton);
        }

        // Esc/关闭均等同取消（模态关闭）；不影响 Edit()/ShowStats 的返回语义。
        private void OnCloseClick(object sender, EventArgs e)
        {
            DialogResult = DialogResult.Cancel;
            Close();
        }

        // 徽标契约：按系统 DPI 换算的物理边长 size 调用 Visuals.Mark(size, false)，
        // 每次返回独立新建的 Bitmap，由本窗口持有并在 Dispose 释放；异常、空值或
        // 尺寸异常时回退按当前主题自绘，界面照常可用。位图不再二次缩放绘制。
        private static Bitmap TakeMark(Palette palette)
        {
            int size = Dpi.Px(40);
            Bitmap source = null;
            try { source = Visuals.Mark(size, false); }
            catch { source = null; }
            if (source != null && source.Width > 0 && source.Height > 0)
            {
                return source;
            }
            if (source != null)
            {
                try { source.Dispose(); } catch { }   // 尺寸异常：释放后回退
            }
            return DrawFallbackMark(palette, size);
        }

        // 回退徽标：当前主题强调色满幅直角方 + 浅色话筒（与 Visuals.Mark
        // 直角方底同款示意）；以 40 逻辑像素坐标绘制，按物理边长一次变换
        // 到位，底板 0/40 边缘精确落在位图整像素上。
        private static Bitmap DrawFallbackMark(Palette palette, int size)
        {
            if (size < 1) { size = 1; }
            Bitmap bmp = new Bitmap(size, size);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.ScaleTransform(size / 40f, size / 40f);
                using (SolidBrush back = new SolidBrush(palette.Accent))
                {
                    g.FillRectangle(back, 0f, 0f, 40f, 40f);   // 满幅直角底板
                }
                using (SolidBrush front = new SolidBrush(palette.OnAccent))
                {
                    g.FillRectangle(front, 16.25f, 7.5f, 7.5f, 15f);   // 话筒杆
                    g.FillRectangle(front, 11.25f, 25f, 17.5f, 5f);    // 底座
                }
            }
            return bmp;
        }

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
            // 直角窗口：不再用 Region 裁剪形状，仅随宽度同步关闭按钮位置。
            if (closeButton != null && ClientSize.Width > 0)
            {
                closeButton.Location = new Point(
                    ClientSize.Width - Dpi.Px(48), Dpi.Px(14));
            }
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.None;   // 直角描边：像素对齐，不抗锯齿
            if (mark != null)
            {
                int markSize = Dpi.Px(40);
                g.DrawImage(mark, Dpi.Px(20), Dpi.Px(8), markSize, markSize);
            }
            // 描边厚度一律取整物理像素，并全部用整数矩形的 FillRectangle
            // 绘制：无亚像素偏移，任意系统 DPI 下边缘都精确落在整像素上。
            int borderWidth = Math.Max(1, Dpi.Px(1));
            int width = ClientSize.Width;
            int height = ClientSize.Height;
            if (width > borderWidth && height > borderWidth)
            {
                using (SolidBrush edge = new SolidBrush(colors.CardLine))
                {
                    // 窗口四周直角描边（贴边内侧）
                    g.FillRectangle(edge, 0, 0, width, borderWidth);
                    g.FillRectangle(edge, 0, height - borderWidth,
                        width, borderWidth);
                    g.FillRectangle(edge, 0, 0, borderWidth, height);
                    g.FillRectangle(edge, width - borderWidth, 0,
                        borderWidth, height);
                    // 标题栏底部分隔线（不与底边描边重叠）
                    int separatorY = TitleBarHeight;
                    if (separatorY + borderWidth <= height - borderWidth)
                    {
                        g.FillRectangle(edge, 0, separatorY, width, borderWidth);
                    }
                }
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmNcHitTest && ClientSize.Width > 0)
            {
                Point p = PointToClient(Cursor.Position);
                if (p.Y >= 0 && p.Y < TitleBarHeight && p.X >= 0 && p.X < ClientSize.Width)
                {
                    m.Result = (IntPtr)HtCaption;
                    return;
                }
            }
            base.WndProc(ref m);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && mark != null)
            {
                mark.Dispose();   // Visuals.Mark 的独立位图由本窗口释放
                mark = null;
            }
            base.Dispose(disposing);
        }
    }

    // ------------------------------------------------------------------
    //  深色/浅色卡片：直角 + 1px 描边（颜色随主题，整数物理像素厚度）。
    // ------------------------------------------------------------------
    private sealed class DarkCard : Panel
    {
        private readonly Palette colors;

        public DarkCard(Palette palette)
        {
            colors = palette;
            BackColor = colors.Card;
            TabStop = false;   // 纯容器：不参与 Tab 键序
            SetStyle(ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.UserPaint, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.None;   // 直角描边：像素对齐
            int borderWidth = Math.Max(1, Dpi.Px(1));
            if (Width > borderWidth && Height > borderWidth)
            {
                using (SolidBrush fill = new SolidBrush(colors.Card))
                {
                    g.FillRectangle(fill, 0, 0, Width, Height);
                }
                using (SolidBrush edge = new SolidBrush(colors.CardLine))
                {
                    // 四周直角描边：贴卡片内侧，整数坐标/厚度，像素精确
                    g.FillRectangle(edge, 0, 0, Width, borderWidth);
                    g.FillRectangle(edge, 0, Height - borderWidth,
                        Width, borderWidth);
                    g.FillRectangle(edge, 0, 0, borderWidth, Height);
                    g.FillRectangle(edge, Width - borderWidth, 0,
                        borderWidth, Height);
                }
            }
        }
    }

    // ------------------------------------------------------------------
    //  输入域：直角内凹井 + 内嵌无边框密码框，聚焦时描边转强调色并加厚；
    //  点击域内空白同样聚焦输入框。描边厚度取整物理像素，像素对齐。
    // ------------------------------------------------------------------
    private sealed class DarkField : Panel
    {
        private readonly Palette colors;
        private readonly TextBox box = new TextBox();
        private bool focused;

        public DarkField(bool password, Palette palette)
        {
            colors = palette;
            BackColor = colors.Back;
            Cursor = Cursors.IBeam;
            TabStop = false;   // 纯容器：Tab 直接进入内嵌输入框
            SetStyle(ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.UserPaint, true);

            box.BorderStyle = BorderStyle.None;
            box.BackColor = colors.Back;
            box.ForeColor = colors.Text;
            box.Font = Skin.Field;
            box.MaxLength = 512;
            if (password)
            {
                box.UseSystemPasswordChar = true;   // 永不在屏幕回显明文
            }
            box.GotFocus += delegate(object sender, EventArgs e)
            {
                focused = true;
                Invalidate();
            };
            box.LostFocus += delegate(object sender, EventArgs e)
            {
                focused = false;
                Invalidate();
            };
            Controls.Add(box);

            Click += delegate(object sender, EventArgs e) { box.Focus(); };
        }

        public TextBox Box
        {
            get { return box; }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            int pad = Dpi.Px(14);
            int textHeight = box.PreferredHeight;   // PreferredHeight 已随字体/DPI 换算
            if (Width > pad * 2 && Height > textHeight)
            {
                box.SetBounds(pad, (Height - textHeight) / 2,
                    Width - pad * 2, textHeight);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.None;   // 直角描边：像素对齐
            // 聚焦时加厚到 2 逻辑像素；厚度取整物理像素，避免 1.6f 这类
            // 亚像素宽度在直角描边下出现半透明边缘。
            int borderWidth = focused ? Math.Max(1, Dpi.Px(2)) : Math.Max(1, Dpi.Px(1));
            if (Width > borderWidth && Height > borderWidth)
            {
                using (SolidBrush fill = new SolidBrush(colors.Back))
                {
                    g.FillRectangle(fill, 0, 0, Width, Height);
                }
                using (SolidBrush edge = new SolidBrush(
                    focused ? colors.Accent : colors.CardLine))
                {
                    // 四周直角描边：贴域内侧，整数坐标/厚度，像素精确
                    g.FillRectangle(edge, 0, 0, Width, borderWidth);
                    g.FillRectangle(edge, 0, Height - borderWidth,
                        Width, borderWidth);
                    g.FillRectangle(edge, 0, 0, borderWidth, Height);
                    g.FillRectangle(edge, Width - borderWidth, 0,
                        borderWidth, Height);
                }
            }
        }
    }

    // ------------------------------------------------------------------
    //  直角按钮（类名沿用 PillButton）：Primary 强调色实底 / Ghost 卡片底
    //  1px 描边，颜色随主题；默认矩形即原生命中区，无 Region 圆角裁剪。
    // ------------------------------------------------------------------
    private enum PillStyle { Primary, Ghost }

    private sealed class PillButton : Button
    {
        public PillButton(PillStyle style, string text, Palette palette)
        {
            FlatStyle = FlatStyle.Flat;
            TabStop = true;
            Font = Skin.Action;
            Text = text;
            if (style == PillStyle.Primary)
            {
                BackColor = palette.Accent;
                ForeColor = palette.OnAccent;
                FlatAppearance.BorderSize = 0;
                FlatAppearance.MouseOverBackColor = palette.AccentHover;
                FlatAppearance.MouseDownBackColor = palette.AccentDown;
            }
            else
            {
                BackColor = palette.Card;
                ForeColor = palette.Sub;
                FlatAppearance.BorderSize = Math.Max(1, Dpi.Px(1));
                FlatAppearance.BorderColor = palette.CardLine;
                FlatAppearance.MouseOverBackColor = palette.CardHover;
                FlatAppearance.MouseDownBackColor = palette.CardDown;
            }
        }
    }

    // ------------------------------------------------------------------
    //  中文设置窗口：三平台密钥垂直排列（标签 + 密码域）+ 主备顺序选择行
    //  （主路/备用1/备用2 三个下拉；备1、备2 可“关闭”，关闭备用1 级联
    //  关闭备用2）；三个密钥框均为密码框，不在屏幕上回显明文。密钥字符
    //  校验与 vault.py 对齐；主路平台密钥必填、启用的备用平台密钥必填、
    //  三个所选平台互不相同；平台角标随主备选择动态显示（主路/备1/备2/
    //  可选）。校验提示为窗口内强调色提示行（含聚焦出错输入框）。另设
    //  “浮窗位置”入口行（Ghost 直角按钮 + 拖动说明文字）：点击以本窗口
    //  为所有者调用 VoiceHud.ShowPositionDialog 打开浮窗定位界面；该行
    //  不触碰密钥校验与保存逻辑。
    // ------------------------------------------------------------------
    private sealed class SettingsDialog : DarkForm
    {
        private const int WindowWidth = 460;
        private const int WindowHeight = 592;
        private const string BackupDisableText = "关闭";

        private readonly DarkField fieldSf;
        private readonly DarkField fieldDs;
        private readonly DarkField fieldBl;
        private readonly ComboBox comboPrimary;
        private readonly ComboBox comboBackup1;
        private readonly ComboBox comboBackup2;
        private readonly Label chipSf;
        private readonly Label chipDs;
        private readonly Label chipBl;
        private readonly Label fee;
        private readonly Label status;

        public string KeySf { get; private set; }
        public string KeyDs { get; private set; }
        public string KeyBl { get; private set; }
        public string KeyOrder { get; private set; }

        public SettingsDialog(string sf, string ds, string bl, string[] order)
        {
            // 固定逻辑尺寸一次换算为物理像素；AutoScaleMode.None 防 WinForms 二次缩放。
            int width = Dpi.Px(WindowWidth);
            int height = Dpi.Px(WindowHeight);
            int margin = Dpi.Px(24);
            int cardWidth = Dpi.Px(WindowWidth - 40);
            int cardHeight = Dpi.Px(312);
            int chipWidth = Dpi.Px(96);
            int chipHeight = Dpi.Px(18);
            int innerPad = Dpi.Px(20);
            int fieldWidth = cardWidth - Dpi.Px(40);

            Text = "墨流听写 · 设置";
            ClientSize = new Size(width, height);

            Label heading = new Label();
            heading.AutoSize = true;
            heading.Location = new Point(margin, Dpi.Px(72));
            heading.Font = Skin.Heading;
            heading.ForeColor = colors.Text;
            heading.Text = "密钥与路由";

            Label dot = new Label();
            dot.AutoSize = true;
            dot.Location = new Point(margin, Dpi.Px(103));
            dot.Font = Skin.Small;
            dot.ForeColor = colors.Green;
            dot.Text = "●";

            Label secure = new Label();
            secure.AutoSize = true;
            secure.Location = new Point(Dpi.Px(40), Dpi.Px(103));
            secure.Font = Skin.Small;
            secure.ForeColor = colors.Sub;
            secure.Text = "密钥经 DPAPI 加密，仅当前 Windows 用户可解密";

            DarkCard card = new DarkCard(colors);
            card.SetBounds(Dpi.Px(20), Dpi.Px(128), cardWidth, cardHeight);

            Label labelSf = new Label();
            labelSf.AutoSize = true;
            labelSf.Location = new Point(innerPad, Dpi.Px(18));
            labelSf.Font = Skin.FieldLabel;
            labelSf.ForeColor = colors.Text;
            labelSf.Text = "硅基流动 API 密钥";

            chipSf = MakeChip(cardWidth, Dpi.Px(20), chipWidth, chipHeight);

            fieldSf = new DarkField(true, colors);
            fieldSf.SetBounds(innerPad, Dpi.Px(40), fieldWidth, Dpi.Px(42));
            fieldSf.Box.TabIndex = 0;
            fieldSf.Box.Text = sf ?? "";

            Label labelDs = new Label();
            labelDs.AutoSize = true;
            labelDs.Location = new Point(innerPad, Dpi.Px(94));
            labelDs.Font = Skin.FieldLabel;
            labelDs.ForeColor = colors.Text;
            labelDs.Text = "DeepSeek API 密钥";

            chipDs = MakeChip(cardWidth, Dpi.Px(96), chipWidth, chipHeight);

            fieldDs = new DarkField(true, colors);
            fieldDs.SetBounds(innerPad, Dpi.Px(116), fieldWidth, Dpi.Px(42));
            fieldDs.Box.TabIndex = 1;
            fieldDs.Box.Text = ds ?? "";

            Label labelBl = new Label();
            labelBl.AutoSize = true;
            labelBl.Location = new Point(innerPad, Dpi.Px(170));
            labelBl.Font = Skin.FieldLabel;
            labelBl.ForeColor = colors.Text;
            labelBl.Text = "百炼 API 密钥（qwen3-asr-flash）";

            chipBl = MakeChip(cardWidth, Dpi.Px(172), chipWidth, chipHeight);

            fieldBl = new DarkField(true, colors);
            fieldBl.SetBounds(innerPad, Dpi.Px(192), fieldWidth, Dpi.Px(42));
            fieldBl.Box.TabIndex = 2;
            fieldBl.Box.Text = bl ?? "";

            // 主备选择行：主路/备用1/备用2 三个下拉（两个备用末项“关闭”）。
            comboPrimary = MakeCombo(colors);
            comboBackup1 = MakeCombo(colors);
            comboBackup2 = MakeCombo(colors);
            int orderRowY = Dpi.Px(246);
            int comboH = comboPrimary.PreferredHeight;
            comboPrimary.SetBounds(innerPad + Dpi.Px(34), orderRowY, Dpi.Px(90), comboH);
            comboPrimary.TabIndex = 3;
            comboBackup1.SetBounds(innerPad + Dpi.Px(160), orderRowY, Dpi.Px(90), comboH);
            comboBackup1.TabIndex = 4;
            comboBackup2.SetBounds(innerPad + Dpi.Px(286), orderRowY, Dpi.Px(90), comboH);
            comboBackup2.TabIndex = 5;
            Label labelPrimary = MakeOrderLabel("主路", innerPad, orderRowY,
                Dpi.Px(32), comboH);
            Label labelBackup1 = MakeOrderLabel("备1", innerPad + Dpi.Px(130),
                orderRowY, Dpi.Px(28), comboH);
            Label labelBackup2 = MakeOrderLabel("备2", innerPad + Dpi.Px(256),
                orderRowY, Dpi.Px(28), comboH);
            for (int i = 0; i < Recognition.Providers.Length; i++)
            {
                comboPrimary.Items.Add(Recognition.Providers[i].Label);
                comboBackup1.Items.Add(Recognition.Providers[i].Label);
                comboBackup2.Items.Add(Recognition.Providers[i].Label);
            }
            comboBackup1.Items.Add(BackupDisableText);
            comboBackup2.Items.Add(BackupDisableText);

            fee = new Label();
            fee.AutoSize = true;
            fee.Location = new Point(innerPad, Dpi.Px(282));
            fee.Font = Skin.Small;
            fee.ForeColor = colors.Sub;
            fee.Text = "";

            card.Controls.Add(labelSf);
            card.Controls.Add(chipSf);
            card.Controls.Add(fieldSf);
            card.Controls.Add(labelDs);
            card.Controls.Add(chipDs);
            card.Controls.Add(fieldDs);
            card.Controls.Add(labelBl);
            card.Controls.Add(chipBl);
            card.Controls.Add(fieldBl);
            card.Controls.Add(labelPrimary);
            card.Controls.Add(comboPrimary);
            card.Controls.Add(labelBackup1);
            card.Controls.Add(comboBackup1);
            card.Controls.Add(labelBackup2);
            card.Controls.Add(comboBackup2);
            card.Controls.Add(fee);

            // 浮窗位置入口行（密钥卡片下方）：Ghost 直角按钮 + 一行拖动说
            // 明。点击把本窗口作为所有者传给 VoiceHud.ShowPositionDialog，
            // 由其弹出可拖动定位的浮窗界面；本行不参与也不改动密钥的校
            // 验与保存逻辑。
            int hudY = Dpi.Px(456);
            int hudH = Dpi.Px(36);
            Button hudPosition = new PillButton(PillStyle.Ghost, "浮窗位置", colors);
            hudPosition.SetBounds(margin, hudY, Dpi.Px(104), hudH);
            hudPosition.TabIndex = 6;
            hudPosition.Click += delegate(object sender, EventArgs e)
            {
                VoiceHud.ShowPositionDialog(this);
            };

            Label hudHint = new Label();
            hudHint.SetBounds(Dpi.Px(140), hudY, Dpi.Px(296), hudH);
            hudHint.Font = Skin.Small;
            hudHint.ForeColor = colors.Sub;
            hudHint.TextAlign = ContentAlignment.MiddleLeft;
            hudHint.Text = "拖动预览即可定位，无需录音";

            status = new Label();
            int statusLine = TextRenderer.MeasureText("国", Skin.Body).Height;
            int statusHeight = Math.Max(Dpi.Px(34), statusLine * 2 + Dpi.Px(2));
            status.SetBounds(margin, Dpi.Px(500), Dpi.Px(WindowWidth - 48),
                statusHeight);
            status.Font = Skin.Body;
            status.ForeColor = colors.Accent;
            status.TextAlign = ContentAlignment.MiddleLeft;
            status.Text = "";

            int buttonY = Dpi.Px(544);
            int buttonH = Dpi.Px(36);
            int saveW = Dpi.Px(106);
            int cancelW = Dpi.Px(96);
            int buttonGap = Dpi.Px(12);

            Button save = new PillButton(PillStyle.Primary, "保存", colors);
            save.SetBounds(width - margin - saveW, buttonY, saveW, buttonH);
            save.TabIndex = 7;
            save.Click += OnOk;

            Button cancel = new PillButton(PillStyle.Ghost, "取消", colors);
            cancel.SetBounds(width - margin - saveW - buttonGap - cancelW,
                buttonY, cancelW, buttonH);
            cancel.TabIndex = 8;
            cancel.DialogResult = DialogResult.Cancel;

            // 输入/选择变化即清除上一条校验提示（预填与初始选择先于挂接，
            // 不会误清）；主备选择另触发级联关闭、角标与费用说明同步。
            EventHandler clearStatus = delegate(object sender, EventArgs e)
            {
                status.Text = "";
            };
            fieldSf.Box.TextChanged += clearStatus;
            fieldDs.Box.TextChanged += clearStatus;
            fieldBl.Box.TextChanged += clearStatus;
            comboPrimary.SelectedIndexChanged += OnOrderChanged;
            comboBackup1.SelectedIndexChanged += OnOrderChanged;
            comboBackup2.SelectedIndexChanged += OnOrderChanged;

            comboPrimary.SelectedIndex = IndexOfProvider(
                order != null && order.Length > 0 ? order[0] : null, 0);
            comboBackup1.SelectedIndex = IndexOfProvider(
                order != null && order.Length > 1 ? order[1] : null,
                comboBackup1.Items.Count - 1);   // 缺省/未知：关闭备用1
            comboBackup2.SelectedIndex = IndexOfProvider(
                order != null && order.Length > 2 ? order[2] : null,
                comboBackup2.Items.Count - 1);   // 缺省/未知：关闭备用2
            UpdateOrderUi();

            Controls.Add(heading);
            Controls.Add(dot);
            Controls.Add(secure);
            Controls.Add(card);
            Controls.Add(hudPosition);
            Controls.Add(hudHint);
            Controls.Add(status);
            Controls.Add(save);
            Controls.Add(cancel);
            AcceptButton = save;
            CancelButton = cancel;
        }

        // 校验规则（与 vault.py 对齐并扩展三平台三级链）：主路平台必填密
        // 钥；三个所选平台互不相同；启用的备用平台密钥必填（否则应“关
        // 闭”）；备用2 仅在备用1 启用时可用（关闭级联通常已保证，此处
        // 防御）。非空密钥须为可打印 ASCII 且不含空格与 *，且两两不同。
        // KeyOrder 令牌 = "主路"、"主路>备1" 或 "主路>备1>备2"（平台 id；
        // 缺段=其后备用关闭）。
        private void OnOk(object sender, EventArgs e)
        {
            string sf = fieldSf.Box.Text.Trim();
            string ds = fieldDs.Box.Text.Trim();
            string bl = fieldBl.Box.Text.Trim();
            Recognition.Provider primary = SelectedPrimary();
            Recognition.Provider backup1 = SelectedBackup(comboBackup1);
            Recognition.Provider backup2 = SelectedBackup(comboBackup2);
            if (primary == null)
            {
                Warn("请选择主路平台。", comboPrimary);
                return;
            }
            if (backup1 != null && backup1 == primary)
            {
                Warn("备用 1 不能与主路是同一平台。", comboBackup1);
                return;
            }
            if (backup2 != null && backup2 == primary)
            {
                Warn("备用 2 不能与主路是同一平台。", comboBackup2);
                return;
            }
            if (backup2 != null && backup1 != null && backup2 == backup1)
            {
                Warn("备用 1 与备用 2 不能是同一平台。", comboBackup2);
                return;
            }
            if (backup2 != null && backup1 == null)
            {
                Warn("请先选择备用 1，或同时关闭备用 2。", comboBackup1);
                return;
            }
            if (KeyText(primary, sf, ds, bl).Length == 0)
            {
                Warn("请填写" + primary.Label + " API 密钥（主路必填）。", FieldFor(primary).Box);
                return;
            }
            if (backup1 != null && KeyText(backup1, sf, ds, bl).Length == 0)
            {
                Warn("请填写" + backup1.Label + " API 密钥，或关闭备用 1。", FieldFor(backup1).Box);
                return;
            }
            if (backup2 != null && KeyText(backup2, sf, ds, bl).Length == 0)
            {
                Warn("请填写" + backup2.Label + " API 密钥，或关闭备用 2。", FieldFor(backup2).Box);
                return;
            }
            if (!IsAsciiKey(sf))
            {
                Warn("硅基流动密钥须为不含空格与 * 的可打印 ASCII 字符。", fieldSf.Box);
                return;
            }
            if (!IsAsciiKey(ds))
            {
                Warn("DeepSeek 密钥须为不含空格与 * 的可打印 ASCII 字符。", fieldDs.Box);
                return;
            }
            if (!IsAsciiKey(bl))
            {
                Warn("百炼密钥须为不含空格与 * 的可打印 ASCII 字符。", fieldBl.Box);
                return;
            }
            if (SameNonEmpty(sf, ds) || SameNonEmpty(sf, bl) || SameNonEmpty(ds, bl))
            {
                Warn("不同平台的 API 密钥不能相同。", fieldSf.Box);
                return;
            }
            KeySf = sf.Length == 0 ? null : sf;
            KeyDs = ds.Length == 0 ? null : ds;
            KeyBl = bl.Length == 0 ? null : bl;
            KeyOrder = primary.Id;
            if (backup1 != null) { KeyOrder += ">" + backup1.Id; }
            if (backup2 != null) { KeyOrder += ">" + backup2.Id; }
            DialogResult = DialogResult.OK;
        }

        // 主备选择 → 注册表平台（未选/“关闭”返回 null）。
        private Recognition.Provider SelectedPrimary()
        {
            int index = comboPrimary.SelectedIndex;
            if (index >= 0 && index < Recognition.Providers.Length)
            {
                return Recognition.Providers[index];
            }
            return null;
        }

        private Recognition.Provider SelectedBackup(ComboBox combo)
        {
            int index = combo.SelectedIndex;
            if (index >= 0 && index < Recognition.Providers.Length)
            {
                return Recognition.Providers[index];
            }
            return null;   // “关闭”或未选
        }

        // 备用槽位是否关闭（“关闭”项或未选）。
        private static bool IsBackupClosed(ComboBox combo)
        {
            return combo.SelectedIndex < 0
                || combo.SelectedIndex >= Recognition.Providers.Length;
        }

        // 依 order 首两项定位下拉序号；未知/缺失回 fallback。
        private static int IndexOfProvider(string idOrShort, int fallback)
        {
            Recognition.Provider provider = Recognition.Find(idOrShort);
            if (provider == null) { return fallback; }
            for (int i = 0; i < Recognition.Providers.Length; i++)
            {
                if (Recognition.Providers[i].Id == provider.Id) { return i; }
            }
            return fallback;
        }

        private void OnOrderChanged(object sender, EventArgs e)
        {
            status.Text = "";
            // 关闭备用 1 时级联关闭备用 2（链不允许跳过第一备用）；重入幂等。
            if (IsBackupClosed(comboBackup1) && !IsBackupClosed(comboBackup2))
            {
                comboBackup2.SelectedIndex = comboBackup2.Items.Count - 1;
            }
            UpdateOrderUi();
        }

        // 依当前主备选择刷新平台角标与费用说明。
        private void UpdateOrderUi()
        {
            Recognition.Provider primary = SelectedPrimary();
            Recognition.Provider backup1 = SelectedBackup(comboBackup1);
            Recognition.Provider backup2 = SelectedBackup(comboBackup2);
            SetChip(chipSf, Recognition.SiliconFlow, primary, backup1, backup2);
            SetChip(chipDs, Recognition.DeepSeek, primary, backup1, backup2);
            SetChip(chipBl, Recognition.Bailian, primary, backup1, backup2);
            if (backup1 == null)
            {
                fee.Text = "备用已关闭：仅主路识别，主路限流时不转投。";
            }
            else if (backup2 == null)
            {
                fee.Text = "限流或 2 秒慢响应时将录音上传" + backup1.Label + "，可能产生费用。";
            }
            else
            {
                fee.Text = "限流或慢响应时按 " + backup1.Label + " → " + backup2.Label + " 依次转投，可能产生费用。";
            }
        }

        private void SetChip(Label chip, Recognition.Provider provider,
            Recognition.Provider primary, Recognition.Provider backup1,
            Recognition.Provider backup2)
        {
            if (primary != null && provider.Id == primary.Id)
            {
                chip.Text = "主路";
                chip.ForeColor = colors.Accent;
            }
            else if (backup1 != null && provider.Id == backup1.Id)
            {
                chip.Text = "备1";
                chip.ForeColor = colors.Green;
            }
            else if (backup2 != null && provider.Id == backup2.Id)
            {
                chip.Text = "备2";
                chip.ForeColor = colors.Green;
            }
            else
            {
                chip.Text = "可选";
                chip.ForeColor = colors.Sub;
            }
        }

        // 平台角标（卡片右上角，右对齐）：文本随主备选择动态切换。
        private Label MakeChip(int cardWidth, int y, int chipWidth, int chipHeight)
        {
            Label chip = new Label();
            chip.SetBounds(cardWidth - Dpi.Px(24) - chipWidth, y, chipWidth, chipHeight);
            chip.Font = Skin.Chip;
            chip.ForeColor = colors.Sub;
            chip.TextAlign = ContentAlignment.MiddleRight;
            chip.Text = "可选";
            return chip;
        }

        private static Label MakeOrderLabel(string text, int x, int y, int width, int height)
        {
            Label label = new Label();
            label.SetBounds(x, y, width, height);
            label.Font = Skin.FieldLabel;
            label.TextAlign = ContentAlignment.MiddleLeft;
            label.Text = text;
            return label;
        }

        // 主备下拉：DropDownList 只读选择，底/字色随主题（下拉列表本身由
        // 系统渲染，深色主题下为系统配色）。
        private static ComboBox MakeCombo(Palette palette)
        {
            ComboBox combo = new ComboBox();
            combo.DropDownStyle = ComboBoxStyle.DropDownList;
            combo.FlatStyle = FlatStyle.Flat;
            combo.BackColor = palette.Card;
            combo.ForeColor = palette.Text;
            combo.Font = Skin.Field;
            combo.IntegralHeight = false;
            combo.MaxDropDownItems = 4;
            return combo;
        }

        private static string KeyText(Recognition.Provider provider, string sf, string ds, string bl)
        {
            if (provider == null) { return ""; }
            if (provider.Id == Recognition.SiliconFlow.Id) { return sf; }
            if (provider.Id == Recognition.Bailian.Id) { return bl; }
            if (provider.Id == Recognition.DeepSeek.Id) { return ds; }
            return "";
        }

        private DarkField FieldFor(Recognition.Provider provider)
        {
            if (provider != null && provider.Id == Recognition.Bailian.Id) { return fieldBl; }
            if (provider != null && provider.Id == Recognition.DeepSeek.Id) { return fieldDs; }
            return fieldSf;
        }

        private static bool SameNonEmpty(string a, string b)
        {
            return a.Length > 0 && b.Length > 0 && a == b;
        }

        // 窗口内提示行 + 聚焦出错输入框（规则与文案随三平台扩展）。
        private void Warn(string message, Control focus)
        {
            status.Text = message;
            if (focus != null)
            {
                focus.Focus();
            }
        }

        // 空串视为“未填写”；非空时要求 0x21–0x7E（可打印 ASCII，天然排除空格），
        // 再显式排除 '*' —— 与 vault.validate 的本地校验一致。
        private static bool IsAsciiKey(string key)
        {
            if (key == null || key.Length == 0)
            {
                return true;
            }
            foreach (char c in key)
            {
                if (c == '*' || c < (char)0x21 || c > (char)0x7E)
                {
                    return false;
                }
            }
            return true;
        }
    }

    // ------------------------------------------------------------------
    //  统计窗口：卡片内只读文本（微软雅黑 10.5pt，中文按“；”分行，易读
    //  且可选中复制）；“复制”整段入剪贴板（绿色反馈）。颜色随主题。
    // ------------------------------------------------------------------
    private sealed class StatsDialog : DarkForm
    {
        private const int WindowWidth = 440;
        private const int WindowHeight = 360;

        private readonly string fullText;
        private readonly TextBox body;
        private readonly Label status;

        public StatsDialog(string summary)
        {
            // 固定逻辑尺寸一次换算为物理像素；字体保持 Point 单位随 DPI 渲染。
            int width = Dpi.Px(WindowWidth);
            int height = Dpi.Px(WindowHeight);
            int margin = Dpi.Px(24);
            int cardWidth = Dpi.Px(WindowWidth - 40);
            int cardHeight = Dpi.Px(140);

            Text = "墨流听写 · 统计";
            ClientSize = new Size(width, height);
            fullText = FormatSummary(summary);

            Label heading = new Label();
            heading.AutoSize = true;
            heading.Location = new Point(margin, Dpi.Px(72));
            heading.Font = Skin.Heading;
            heading.ForeColor = colors.Text;
            heading.Text = "运行统计";

            Label sub = new Label();
            sub.AutoSize = true;
            sub.Location = new Point(margin, Dpi.Px(103));
            sub.Font = Skin.Small;
            sub.ForeColor = colors.Sub;
            sub.Text = "近一小时的听写记录";

            DarkCard card = new DarkCard(colors);
            card.SetBounds(Dpi.Px(20), Dpi.Px(128), cardWidth, cardHeight);

            body = new TextBox();
            body.ReadOnly = true;
            body.Multiline = true;
            body.WordWrap = true;
            body.ScrollBars = ScrollBars.Vertical;
            body.BorderStyle = BorderStyle.None;
            body.BackColor = colors.Card;
            body.ForeColor = colors.Text;
            body.Font = Skin.Field;
            body.Text = fullText;
            body.TabIndex = 0;
            body.SetBounds(Dpi.Px(14), Dpi.Px(12),
                cardWidth - Dpi.Px(28), cardHeight - Dpi.Px(24));
            card.Controls.Add(body);

            status = new Label();
            int statusLine = TextRenderer.MeasureText("国", Skin.Small).Height;
            status.SetBounds(margin, Dpi.Px(276), Dpi.Px(WindowWidth - 48),
                Math.Max(Dpi.Px(18), statusLine + Dpi.Px(2)));
            status.Font = Skin.Small;
            status.ForeColor = colors.Sub;
            status.TextAlign = ContentAlignment.MiddleLeft;
            status.Text = "文本可选中复制";

            int buttonY = Dpi.Px(300);
            int buttonH = Dpi.Px(36);
            int copyW = Dpi.Px(96);
            int closeW = Dpi.Px(104);
            int buttonGap = Dpi.Px(12);

            Button copy = new PillButton(PillStyle.Ghost, "复制", colors);
            copy.SetBounds(width - margin - closeW - buttonGap - copyW,
                buttonY, copyW, buttonH);
            copy.TabIndex = 1;
            copy.Click += OnCopy;

            Button close = new PillButton(PillStyle.Primary, "关闭", colors);
            close.SetBounds(width - margin - closeW, buttonY, closeW, buttonH);
            close.TabIndex = 2;
            close.DialogResult = DialogResult.Cancel;

            Controls.Add(heading);
            Controls.Add(sub);
            Controls.Add(card);
            Controls.Add(status);
            Controls.Add(copy);
            Controls.Add(close);
            AcceptButton = close;
            CancelButton = close;
        }

        // 整段复制（与窗口展示的分行文本一致）；剪贴板偶发占用时给出次字提示。
        private void OnCopy(object sender, EventArgs e)
        {
            try
            {
                Clipboard.SetText(fullText);
                status.ForeColor = colors.Green;
                status.Text = "已复制到剪贴板";
            }
            catch (Exception ex)
            {
                status.ForeColor = colors.Sub;
                status.Text = "复制失败：" + ex.Message;
            }
        }

        // 中文统计按全角“；”分行展示：仅做分行，逐字保留原文；无分隔符或
        // 空白文本原样/兜底返回。
        private static string FormatSummary(string summary)
        {
            if (summary == null) { return "暂无统计数据。"; }
            string text = summary.Trim();
            if (text.Length == 0) { return "暂无统计数据。"; }
            string[] parts = text.Split(new char[] { '；' },
                StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length <= 1) { return text; }
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i].Trim();
                if (part.Length == 0) { continue; }
                if (sb.Length > 0) { sb.Append("\r\n"); }
                sb.Append(part);
            }
            return sb.Length > 0 ? sb.ToString() : text;
        }
    }
}
