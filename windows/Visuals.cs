using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

internal static class Visuals
{
    static readonly string ThemeFile = System.IO.Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "inkvoice", "theme.txt");
    static bool dark;
    internal enum InkMode { Auto, Black, White }
    private static readonly string InkFile = System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(ThemeFile), "ink-mode.txt");
    internal static InkMode HudInk { get; private set; }

    internal static void SetInk(InkMode mode)
    {
        HudInk = mode;
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(InkFile));
            System.IO.File.WriteAllText(InkFile, mode.ToString());
        }
        catch (System.IO.IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    static Visuals()
    {
        try
        {
            InkMode value;
            if (Enum.TryParse(System.IO.File.ReadAllText(InkFile).Trim(), out value)
                && Enum.IsDefined(typeof(InkMode), value)) HudInk = value;
        }
        catch (System.IO.IOException) { }
        catch (UnauthorizedAccessException) { }
        try { dark = System.IO.File.ReadAllText(ThemeFile).Trim() == "dark"; }
        catch (System.IO.IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static bool Dark
    {
        get { return dark; }
        set
        {
            dark = value;
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(ThemeFile));
                System.IO.File.WriteAllText(ThemeFile, value ? "dark" : "light");
            }
            catch (System.IO.IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // ExtractAssociatedIcon 不接受 UNC 路径。所有窗体共享同一份多尺寸 ICO。
    private static readonly Lazy<Icon> appIcon = new Lazy<Icon>(LoadAppIcon);

    public static Icon AppIcon
    {
        get { return appIcon.Value; }
    }

    private static Icon LoadAppIcon()
    {
        var assembly = typeof(Visuals).Assembly;
        try
        {
            using (var stream = assembly.GetManifestResourceStream("InkVoice.ico"))
            {
                if (stream != null) return new Icon(stream, SystemInformation.IconSize);
            }
        }
        catch { }
        // 兼容不带托管资源的独立测试构建。
        try { return Icon.ExtractAssociatedIcon(assembly.Location); }
        catch { return null; }
    }

    // ---- UI/UX Pro Max 双主题语义色板 ----
    static Color Back { get { return Dark ? Color.FromArgb(0x0B, 0x0F, 0x19) : Color.FromArgb(0xF4, 0xF6, 0xFA); } }
    static Color Surface { get { return Dark ? Color.FromArgb(0x1A, 0x23, 0x36) : Color.FromArgb(0xED, 0xF2, 0xF7); } }
    static Color MenuBack { get { return Dark ? Color.FromArgb(0x13, 0x19, 0x26) : Color.FromArgb(0xFF, 0xFF, 0xFF); } }
    static Color Edge { get { return Dark ? Color.FromArgb(0x24, 0x2F, 0x44) : Color.FromArgb(0xCB, 0xD5, 0xE1); } }
    static Color Ink { get { return Dark ? Color.FromArgb(0xF8, 0xFA, 0xFC) : Color.FromArgb(0x0F, 0x17, 0x2A); } }
    static Color Muted { get { return Dark ? Color.FromArgb(0x94, 0xA3, 0xB8) : Color.FromArgb(0x47, 0x55, 0x69); } }
    static Color Accent { get { return Dark ? Color.FromArgb(0x63, 0x66, 0xF1) : Color.FromArgb(0x4F, 0x46, 0xE5); } }
    static readonly Color Coral = Color.FromArgb(0xF4, 0x3F, 0x5E);
    static readonly Color CoralDeep = Color.FromArgb(0xE1, 0x1D, 0x48);

    static GraphicsPath Round(RectangleF r, float radius)
    {
        GraphicsPath p = new GraphicsPath();
        float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
        if (d <= 0.1f)
        {
            p.AddRectangle(r);
            return p;
        }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    // ---- 全新品牌 Logo：墨流声波徽标（3 根连续圆角声波柱，无圆孔/无簇状） ----
    public static Bitmap Mark(int size, bool recording)
    {
        if (size < 1) throw new ArgumentOutOfRangeException("size");
        Bitmap bitmap = new Bitmap(size, size);
        using (Graphics g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.Clear(Color.Transparent);
            g.ScaleTransform(size / 64f, size / 64f);

            RectangleF badgeRect = new RectangleF(2f, 2f, 60f, 60f);
            using (GraphicsPath badge = Round(badgeRect, 14f))
            {
                Color topColor = recording ? Coral : Color.FromArgb(0x11, 0x18, 0x27);
                Color bottomColor = recording ? CoralDeep : Color.FromArgb(0x1E, 0x1B, 0x4B);
                using (LinearGradientBrush bg = new LinearGradientBrush(
                    badgeRect, topColor, bottomColor, LinearGradientMode.Vertical))
                {
                    g.FillPath(bg, badge);
                }

                // 顶部柔和微光边线（增强深邃立体层次）
                Color rimColor = recording
                    ? Color.FromArgb(110, 255, 255, 255)
                    : Color.FromArgb(140, 0x63, 0x66, 0xF1);
                using (Pen rim = new Pen(rimColor, size <= 20 ? 2.2f : 1.5f))
                {
                    rim.Alignment = PenAlignment.Inset;
                    g.DrawPath(rim, badge);
                }
            }

            // 居中 3 根流畅圆角声波柱（小尺寸托盘略加宽以保证极清锐利度）
            float barW = size <= 20 ? 8f : 7f;
            float r = barW / 2f;
            float x1 = size <= 20 ? 14f : 16f;
            float x2 = 32f - barW / 2f;
            float x3 = size <= 20 ? 42f : 41f;

            RectangleF[] bars = new RectangleF[]
            {
                new RectangleF(x1, 24f, barW, 16f),
                new RectangleF(x2, 14f, barW, 36f),
                new RectangleF(x3, 20f, barW, 24f)
            };

            Color barTop = recording ? Color.White : Color.FromArgb(0xE0, 0xE7, 0xFF);
            Color barBottom = recording ? Color.FromArgb(0xFF, 0xE4, 0xE6) : Color.FromArgb(0x81, 0x8C, 0xF8);
            using (LinearGradientBrush barBrush = new LinearGradientBrush(
                new RectangleF(0f, 12f, 64f, 40f), barTop, barBottom, LinearGradientMode.Vertical))
            {
                for (int i = 0; i < bars.Length; i++)
                {
                    using (GraphicsPath bar = Round(bars[i], r))
                    {
                        g.FillPath(barBrush, bar);
                    }
                }
            }
        }
        return bitmap;
    }

    // 兼容旧 5 参数签名
    public static void Style(ContextMenuStrip menu, ToolStripMenuItem hotkey,
        ToolStripMenuItem settings, ToolStripMenuItem stats, ToolStripMenuItem quit)
    {
        Style(menu, null, hotkey, settings, null, null, stats, quit);
    }

    // 扩展 8 参数重载：统一美化主菜单与「浮窗墨色」子菜单及全部线性矢量图标
    public static void Style(ContextMenuStrip menu,
        ToolStripMenuItem dashboardItem,
        ToolStripMenuItem hotkey,
        ToolStripMenuItem settings,
        ToolStripMenuItem hudPos,
        ToolStripMenuItem inkMenu,
        ToolStripMenuItem stats,
        ToolStripMenuItem quit)
    {
        if (menu == null || hotkey == null || settings == null || stats == null || quit == null)
            throw new ArgumentNullException();
        Renderer renderer = new Renderer(dashboardItem, hotkey, settings, hudPos, inkMenu, stats, quit);
        Font font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
        menu.Disposed += delegate { font.Dispose(); };
        Prepare(menu, renderer, font);
        if (hotkey.DropDown != null && hotkey.HasDropDownItems)
        {
            Prepare(hotkey.DropDown, renderer, font);
        }
        if (inkMenu != null && inkMenu.DropDown != null)
        {
            Prepare(inkMenu.DropDown, renderer, font);
        }
    }

    static string Shortcut(ToolStripMenuItem item)
    {
        if (!item.ShowShortcutKeys) return "";
        if (!String.IsNullOrEmpty(item.ShortcutKeyDisplayString)) return item.ShortcutKeyDisplayString;
        return item.ShortcutKeys == Keys.None ? "" :
            TypeDescriptor.GetConverter(typeof(Keys)).ConvertToString(item.ShortcutKeys);
    }

    static void Prepare(ToolStripDropDown menu, Renderer renderer, Font font)
    {
        menu.Font = font;
        menu.BackColor = MenuBack;
        menu.ForeColor = Ink;
        menu.Renderer = renderer;
        menu.ShowItemToolTips = false;
        ToolStripDropDownMenu dropdown = menu as ToolStripDropDownMenu;
        if (dropdown != null) { dropdown.ShowImageMargin = false; dropdown.ShowCheckMargin = false; }
        CancelEventHandler layout = delegate
        {
            menu.BackColor = MenuBack;
            menu.ForeColor = Ink;
            float scale;
            using (Graphics g = menu.CreateGraphics()) scale = g.DpiX / 96f;
            int pad = (int)Math.Ceiling(6 * scale);
            menu.Padding = new Padding(pad);
            int label = 0, shortcut = 0;
            foreach (ToolStripItem item in menu.Items)
            {
                ToolStripMenuItem m = item as ToolStripMenuItem;
                if (m == null) continue;
                label = Math.Max(label, TextRenderer.MeasureText(m.Text, font).Width);
                shortcut = Math.Max(shortcut, TextRenderer.MeasureText(Shortcut(m), font).Width);
            }
            int minW = (int)Math.Ceiling((menu is ContextMenuStrip ? 228 : 148) * scale);
            int width = Math.Max(minW, label + shortcut + (int)Math.Ceiling(92 * scale));
            menu.MinimumSize = new Size(width + menu.Padding.Horizontal, 0);
            foreach (ToolStripItem item in menu.Items)
            {
                item.Font = font;
                item.AutoSize = false;
                item.Margin = Padding.Empty;
                item.Size = new Size(width, item is ToolStripSeparator ?
                    (int)Math.Ceiling(10 * scale) :
                    Math.Max((int)Math.Ceiling(34 * scale), font.Height + (int)Math.Ceiling(14 * scale)));
            }
        };
        menu.Opening += layout;
        layout(menu, new CancelEventArgs());
    }

    sealed class Renderer : ToolStripRenderer
    {
        readonly ToolStripMenuItem dashboardItem, hotkey, settings, hudPos, inkMenu, stats, quit;

        public Renderer(ToolStripMenuItem d, ToolStripMenuItem h, ToolStripMenuItem s,
            ToolStripMenuItem p, ToolStripMenuItem k, ToolStripMenuItem t, ToolStripMenuItem q)
        {
            dashboardItem = d;
            hotkey = h;
            settings = s;
            hudPos = p;
            inkMenu = k;
            stats = t;
            quit = q;
        }

        static float Scale(Graphics g) { return g.DpiX / 96f; }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            e.Graphics.Clear(MenuBack);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            ControlPaint.DrawBorder(e.Graphics, e.ToolStrip.ClientRectangle, Edge, ButtonBorderStyle.Solid);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            Graphics g = e.Graphics;
            float s = Scale(g);
            GraphicsState state = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;

            if (e.Item.Selected && e.Item.Enabled)
            {
                Color hoverFill = e.Item == quit
                    ? (Dark ? Color.FromArgb(46, 0xF4, 0x3F, 0x5E) : Color.FromArgb(24, 0xE1, 0x1D, 0x48))
                    : Surface;
                RectangleF hi = new RectangleF(4f * s, 1.5f * s, e.Item.Width - 8f * s, e.Item.Height - 3f * s);
                using (GraphicsPath hp = Round(hi, 5f * s))
                using (Brush b = new SolidBrush(hoverFill))
                {
                    g.FillPath(b, hp);
                }
            }

            g.TranslateTransform(13f * s, (e.Item.Height - 16f * s) / 2f);
            g.ScaleTransform(s, s);
            Color iconColor = !e.Item.Enabled ? Muted
                : (e.Item == quit && e.Item.Selected ? Coral
                : (e.Item.Selected ? Accent : Muted));

            using (Pen p = new Pen(iconColor, 1.55f))
            {
                p.StartCap = p.EndCap = LineCap.Round;
                p.LineJoin = LineJoin.Round;

                if (e.Item == dashboardItem)
                {
                    // 主面板：简洁窗口框架 + 顶栏线 + 内容横条
                    g.DrawRectangle(p, 1.5f, 2f, 13f, 12f);
                    g.DrawLine(p, 1.5f, 6f, 14.5f, 6f);
                    g.DrawLine(p, 4.5f, 10f, 10.5f, 10f);
                }
                else if (e.Item == hotkey)
                {
                    // 快捷键：键帽框 + 简洁键位线
                    g.DrawRectangle(p, 1f, 3f, 14f, 10f);
                    g.DrawLine(p, 4f, 6.5f, 6f, 6.5f);
                    g.DrawLine(p, 9f, 6.5f, 12f, 6.5f);
                    g.DrawLine(p, 4f, 10f, 12f, 10f);
                }
                else if (e.Item == settings)
                {
                    // 通用设置：双横轨线性滑块（绝无圆盘/旋钮元素）
                    g.DrawLine(p, 1.5f, 5f, 14.5f, 5f);
                    g.DrawLine(p, 1.5f, 11f, 14.5f, 11f);
                    g.DrawLine(p, 5.5f, 2.5f, 5.5f, 7.5f);
                    g.DrawLine(p, 10.5f, 8.5f, 10.5f, 13.5f);
                }
                else if (e.Item == hudPos)
                {
                    // 浮窗位置：屏幕外框 + 底部居中锚定短条
                    g.DrawRectangle(p, 1.5f, 2.5f, 13f, 11f);
                    g.DrawLine(p, 5f, 10.5f, 11f, 10.5f);
                    g.DrawLine(p, 8f, 5.5f, 8f, 8.5f);
                }
                else if (e.Item == inkMenu)
                {
                    // 浮窗墨色：流畅菱形对比徽记
                    g.DrawPolygon(p, new PointF[]
                    {
                        new PointF(8f, 1.5f),
                        new PointF(14f, 8f),
                        new PointF(8f, 14.5f),
                        new PointF(2f, 8f)
                    });
                    g.DrawLine(p, 8f, 1.5f, 8f, 14.5f);
                }
                else if (e.Item == stats)
                {
                    // 使用统计：极简折线图
                    g.DrawLine(p, 2f, 2f, 2f, 14f);
                    g.DrawLine(p, 2f, 14f, 14.5f, 14f);
                    g.DrawLines(p, new PointF[]
                    {
                        new PointF(4.5f, 10.5f),
                        new PointF(7.5f, 7f),
                        new PointF(10.5f, 8.8f),
                        new PointF(14f, 4f)
                    });
                }
                else if (e.Item == quit)
                {
                    // 退出听写：电源图标
                    g.DrawArc(p, 2.5f, 3f, 11f, 11f, -50, 280);
                    g.DrawLine(p, 8f, 1.5f, 8f, 7.5f);
                }
                else if (e.Item is ToolStripMenuItem && ((ToolStripMenuItem)e.Item).Checked)
                {
                    // 子菜单勾选项
                    p.Color = e.Item.Enabled ? Accent : Muted;
                    g.DrawLines(p, new PointF[]
                    {
                        new PointF(3f, 8.2f),
                        new PointF(6.5f, 11.7f),
                        new PointF(13f, 4.5f)
                    });
                }
            }

            g.Restore(state);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            float s = Scale(e.Graphics);
            bool primary = e.Text == e.Item.Text;
            ToolStripMenuItem item = e.Item as ToolStripMenuItem;
            int reserve = item == null ? 0 : TextRenderer.MeasureText(Shortcut(item), e.TextFont).Width;
            int rightReserve = (item != null && item.HasDropDownItems ? 24 : 14);
            Rectangle r = new Rectangle(
                (int)(38 * s), 0,
                Math.Max(10, e.Item.Width - (int)((38 + rightReserve) * s) - (primary && reserve > 0 ? reserve + (int)(16 * s) : 0)),
                e.Item.Height);
            TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
            flags |= primary ? TextFormatFlags.Left : TextFormatFlags.Right | TextFormatFlags.NoPrefix;
            Color textColor = !e.Item.Enabled || !primary ? Muted
                : (e.Item == quit && e.Item.Selected ? Coral : Ink);
            TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, r, textColor, flags);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int pad = (int)Math.Round(12 * Scale(e.Graphics));
            using (Brush b = new SolidBrush(Edge))
                e.Graphics.FillRectangle(b, pad, e.Item.Height / 2, Math.Max(1, e.Item.Width - pad * 2), 1);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            float s = Scale(e.Graphics), x = e.Item.Width - 15f * s, y = e.Item.Height / 2f;
            GraphicsState state = e.Graphics.Save();
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (Pen p = new Pen(e.Item.Enabled && e.Item.Selected ? Accent : Muted, 1.5f * s))
            {
                p.StartCap = p.EndCap = LineCap.Round;
                p.LineJoin = LineJoin.Round;
                e.Graphics.DrawLines(p, new PointF[]
                {
                    new PointF(x - 2f * s, y - 3.5f * s),
                    new PointF(x + 2f * s, y),
                    new PointF(x - 2f * s, y + 3.5f * s)
                });
            }
            e.Graphics.Restore(state);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e) { }
        protected override void OnRenderItemImage(ToolStripItemImageRenderEventArgs e) { }
        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }
    }
}
