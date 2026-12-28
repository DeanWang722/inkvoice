using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Automation.Text;

// 一次 Live 会话只绑定按键时的输入框。每次回调都是全文快照。
// 初始化成因、草稿写成功数与 Chrome 失败阶段仅以固定枚举 token 记入现
// 有 Diag，诊断 Paste。
internal sealed class InlineDraft
{
    internal enum Result { Applied, Paste, Copy }
    private readonly IntPtr focus;
    private readonly Func<IntPtr> focusedControl;
    private Task tail;
    private int version;
    private volatile bool cancelled;
    private bool finishing;

    // 下列状态仅由串行工作队列访问。跨进程调用不能阻塞 UI 线程。
    private bool lost;
    private string draft = "";
    // 既有文本原样保留（回滚即恢复）：SetValue 路径要求光标在全文末尾，
    // prefix 即全部既有文本；Chrome 路径按折叠光标前后文本定位、兼容光标
    // 居中，suffix 为插入点后的既有文本。
    private string prefix = "";
    private string suffix = "";
    // 仅 Chrome 路径：首写「仅余草稿」重锚时暂存原前后缀——撤回清空后宿
    // 主复显原 CSS 提示+换行，按此对核对；null 表示未曾重锚。
    private string hintPrefix, hintSuffix;
    private bool chrome;          // Chrome 框架：SendInput 局部输入，禁 SetValue
    private string stage;         // 仅 Chrome：失败阶段（固定枚举 token，经 initError 汇入 Diag）
    private NativeEdit native;
    private AutomationElement element;
    private ValuePattern value;
    private TextPattern text;

    // 诊断：仅固定枚举 token 与计数（不含文本/路径/窗口信息），汇入现有
    // Diag 的 recognition 行（见 Program.RunAsync）；applied 只计草稿。
    private volatile string initReason = "pending";
    private volatile string initError;
    private volatile int applied;
    internal string InitResult { get { return initReason; } }
    internal string InitError { get { return initError; } }
    internal int AppliedCount { get { return applied; } }

    // 无障碍 SetValue 在部分宿主异步生效（实测 OpenCode 输入框 27–74ms）：
    // 写后立即读回常为旧值，选区/插入点亦偶发瞬时失效。写一次后只在
    // 串行工作线程上限时重读核对（见 WaitWritten）；初始化的短暂选区异
    // 常按同一组时限重试（见 SelectionAtEnd）。Chrome 路径的 SendInput 注
    // 入同样异步生效，选区与写后核对复用同组时限（见 WaitUntil）。窗口
    // 取实测最大值约 6 倍余量，轮询间隔不大于最小实测延迟。
    private const int VerifyTimeoutMs = 450;
    private const int VerifyPollMs = 25;

    internal InlineDraft(IntPtr target) : this(FocusReader(target)) { }

    internal InlineDraft(Func<IntPtr> focusedControl)
    {
        this.focusedControl = focusedControl;
        focus = focusedControl();
        tail = Task.Run((Action)Prepare);
    }

    private static Func<IntPtr> FocusReader(IntPtr window)
    {
        uint thread = GetWindowThreadProcessId(window, IntPtr.Zero);
        return delegate
        {
            if (thread == 0 || window == IntPtr.Zero || GetForegroundWindow() != window)
                return IntPtr.Zero;
            GuiInfo info = new GuiInfo { Size = Marshal.SizeOf(typeof(GuiInfo)) };
            return GetGUIThreadInfo(thread, ref info) ? info.Focus : IntPtr.Zero;
        };
    }

    internal bool StillFocused()
    {
        return focus != IntPtr.Zero && focusedControl() == focus;
    }

    private void Prepare()
    {
        try { initReason = Classify(); }
        catch (Exception error)
        {
            lost = true;
            initError = error.GetType().Name;
            initReason = "exception";
        }
    }

    // 初始化成因分类：每个出口返回固定枚举 token（不含文本/路径/窗口信
    // 息）；置 lost 的出口转复制兜底，未置 lost 的失败即 Paste 成因。
    private string Classify()
    {
        if (cancelled) { lost = true; return "cancelled"; }
        if (!StillFocused()) { lost = true; return "focus"; }
        var name = new StringBuilder(256);
        if (GetClassName(focus, name, name.Capacity) == 0) { lost = true; return "class"; }
        string kind = name.ToString().ToUpperInvariant();
        if (kind.StartsWith("WINDOWSFORMS10.")) kind = kind.Substring("WINDOWSFORMS10.".Length).Split('.')[0];
        if (kind == "EDIT" || kind.StartsWith("RICHEDIT"))
        {
            string nativeFail;
            bool nativeLost;
            native = NativeEdit.Open(focus, kind != "EDIT", out nativeFail, out nativeLost);
            if (native == null) { lost = nativeLost; return nativeFail; }
            return "ok_native";
        }

        // 浏览器等多个输入框可共用一个 HWND，另记实际的无障碍元素身份。
        // SetValue 会改写全框：插入点前既有文本记为前缀原样保留（回滚即
        // 恢复前缀）；文档须为纯文本（无嵌入子元素/U+FFFC、与值归一换行
        // 后一致，至多多一个虚拟尾换行），富内容绝不改写；接受可写 Edit/
        // ComboBox/Document；插入点须在正文末尾（空框/尾换行见 AtEnd）。
        // 首次取到 Pane 多为输入子元素尚未聚焦：限时内在同一 HWND 重取。
        // Chrome 框架例外：禁 SetValue（整框重写且异步生效，会重置撤销与光
        // 标），改走 SendInput 局部输入——统一以 DocumentRange 文本为基准
        // （实测 combo 值与文档段落换行不一致、Group 无 Value 有 Text），
        // Group 须显式可写，按折叠光标前后文本定位（兼容居中；空框 CSS
        // 伪占位首写消失即重锚），细则见 ClassifySplit 与 Replace 的段。
        var clock = Stopwatch.StartNew();
        while (true)
        {
            element = AutomationElement.FocusedElement;
            if (element == null || !StillFocused()) { lost = true; return "focus"; }
            if (element.Current.IsPassword) { lost = true; return "password"; }
            if (!element.Current.IsEnabled) { lost = true; return "disabled"; }
            var controlType = element.Current.ControlType;
            if (controlType == ControlType.Edit || controlType == ControlType.ComboBox
                || controlType == ControlType.Document) break;
            bool chromeFrame = string.Equals(element.Current.FrameworkId, "Chrome", StringComparison.OrdinalIgnoreCase);
            // Group 仅 Chrome 放行（role 元素常映射为 Group：无 Value 有
            // Text）；其它框架维持原判定，避免误绑包装容器。
            if (chromeFrame && controlType == ControlType.Group) break;
            if (chromeFrame)
            {
                // Chromium 富编辑（Orca/Electron）焦点常落在 contenteditable
                // 内层的 Custom/Text 子元素上，ControlType 白名单不全即误拒
                // （diag 实证 type_other）：非纯控件且自带 TextPattern 直接绑
                // 定该元素；否则向上找带 TextPattern 的编辑容器（同进程同框
                // 架）绑定，焦点回落内层子元素时的核对见 SameElement。
                object probe;
                if (!IsNonEditableControl(controlType)
                    && element.TryGetCurrentPattern(TextPattern.Pattern, out probe)) break;
                if (controlType != ControlType.Pane)
                {
                    AutomationElement ancestor = ChromeTextAncestor(element);
                    if (ancestor != null) { element = ancestor; break; }
                }
            }
            if (controlType != ControlType.Pane) return "type_other";
            if (clock.ElapsedMilliseconds >= VerifyTimeoutMs) return "type_pane";
            Thread.Sleep(VerifyPollMs);
        }
        // Chrome 框架（含 Edge/Electron 等 Chromium 宿主）走局部输入：统一
        // 以 DocumentRange 文本为基准——实测 combo 值与文档段落换行不一
        // 致，Value 不再参与内容核对；Value pattern 可缺（实测 Group 无
        // Value 有 Text），Group 须以文档 IsReadOnly 文本属性显式报告可写
        // （AutomationElement 无元素级 IsReadOnly 属性）。失败 token 不置
        // lost，与其它 UIA 初始化失败同样交粘贴兜底。
        bool frame = string.Equals(element.Current.FrameworkId, "Chrome", StringComparison.OrdinalIgnoreCase);
        object vp = null, tp;
        bool hasValue = element.TryGetCurrentPattern(ValuePattern.Pattern, out vp);
        if (!frame && !hasValue) return "no_value_pattern";
        if (!element.TryGetCurrentPattern(TextPattern.Pattern, out tp)) return "no_text_pattern";
        text = (TextPattern)tp;
        if (frame)
        {
            var pattern = hasValue ? (ValuePattern)vp : null;
            if (pattern != null && pattern.Current.IsReadOnly) { lost = true; return "readonly"; }
            if (pattern == null)
            {
                bool? readOnly = DocumentReadOnly();
                if (readOnly == true) { lost = true; return "readonly"; }
                if (readOnly != false) return "writable_unknown";
            }
            string split;
            if (!ClassifySplit(out split)) return split;
            value = pattern;
            chrome = true;
            return "ok_chrome";
        }
        var candidate = (ValuePattern)vp;
        if (candidate.Current.IsReadOnly) { lost = true; return "readonly"; }
        string initial = candidate.Current.Value;
        if (initial == null) return "value_null";
        string plain;
        bool virtualTail;
        if (!PlainDocument(initial, out plain, out virtualTail)) return plain;
        string selection;
        if (SelectionAtEnd(initial, virtualTail, out selection)) { value = candidate; prefix = initial; return "ok_uia"; }
        return selection;
    }

    // 明确非文本输入的控件类型：Chrome 框架内这些角色绝不参与草稿绑定，
    // 白名单外的类型（Custom/Text 等 contenteditable 内层元素）改按
    // TextPattern 与祖先回溯判定，不再因 ControlType 白名单不全误拒。
    private static bool IsNonEditableControl(ControlType type)
    {
        return type == ControlType.Button || type == ControlType.CheckBox
            || type == ControlType.RadioButton || type == ControlType.Hyperlink
            || type == ControlType.TabItem || type == ControlType.MenuItem
            || type == ControlType.Menu || type == ControlType.ToolBar
            || type == ControlType.Slider || type == ControlType.ScrollBar
            || type == ControlType.TreeItem || type == ControlType.Thumb
            || type == ControlType.Header || type == ControlType.HeaderItem;
    }

    // Chrome 框架内自焦点元素向上至多 4 层找带 TextPattern 的可编辑祖先：
    // 须同进程、同为 Chrome 框架、可用、非密码、非纯控件（越界或任一不符
    // 即止，防误绑外层容器）；找到返回该祖先由调用方绑定 element，找不到
    // 返回 null 交原判定。
    private static AutomationElement ChromeTextAncestor(AutomationElement from)
    {
        int process;
        try { process = from.Current.ProcessId; }
        catch { return null; }
        var cur = from;
        for (int level = 0; level < 4; level++)
        {
            cur = TreeWalker.RawViewWalker.GetParent(cur);
            if (cur == null) return null;
            try
            {
                if (cur.Current.ProcessId != process) return null;
                if (!string.Equals(cur.Current.FrameworkId, "Chrome", StringComparison.OrdinalIgnoreCase))
                    return null;
                if (!cur.Current.IsEnabled || cur.Current.IsPassword) return null;
                if (IsNonEditableControl(cur.Current.ControlType)) return null;
            }
            catch { return null; }
            object probe;
            if (cur.TryGetCurrentPattern(TextPattern.Pattern, out probe)) return cur;
        }
        return null;
    }

    private bool CaretAtEnd(string body, bool virtualTail)
    {
        return AtEnd(text.GetSelection(), text.DocumentRange, body, virtualTail);
    }

    // 折叠选区须在正文末尾（其后仍有实际文本一律拒绝，防误写）。普通非
    // 空框端点比较即精确；空框/虚拟尾换行宿主端点 ±1 有歧义（实测 Orca），
    // 改用折叠选区前后文本核对：前只允许正文（尾换行宿主另允许正文+尾
    // 换行），后只允许空（或仅那一个尾换行）。
    private static bool AtEnd(TextPatternRange[] ranges, TextPatternRange document, string body, bool virtualTail)
    {
        if (ranges == null || ranges.Length != 1) return false;
        TextPatternRange caret = ranges[0];
        if (caret.CompareEndpoints(TextPatternRangeEndpoint.Start, caret, TextPatternRangeEndpoint.End) != 0)
            return false;
        if (body == null) return false;
        string value = Normalize(body);
        if (value.Length > 0 && !virtualTail)
            return caret.CompareEndpoints(TextPatternRangeEndpoint.End, document, TextPatternRangeEndpoint.End) == 0;
        TextPatternRange after = caret.Clone();
        after.MoveEndpointByRange(TextPatternRangeEndpoint.End, document, TextPatternRangeEndpoint.End);
        string trailing = Normalize(after.GetText(-1));
        TextPatternRange before = caret.Clone();
        before.MoveEndpointByRange(TextPatternRangeEndpoint.Start, document, TextPatternRangeEndpoint.Start);
        string leading = Normalize(before.GetText(-1));
        if (trailing == null || leading == null) throw new InvalidOperationException();
        return (trailing.Length == 0 || (virtualTail && trailing == "\n"))
            && (leading == value || (virtualTail && leading == value + "\n"));
    }

    // 初始化时选区偶发瞬时读不出（元素忙、尚未建立）：仅对这类异常按上
    // 述时限重试；真实选区（多选区/非退化/不在正文末尾）一次判定即拒绝，
    // 焦点丢失立即退出；reason 返回固定枚举 token。
    private bool SelectionAtEnd(string body, bool virtualTail, out string reason)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                var ranges = text.GetSelection();
                if (ranges != null && ranges.Length != 0)
                {
                    if (AtEnd(ranges, text.DocumentRange, body, virtualTail)) { reason = null; return true; }
                    reason = "selection";   // 真实选区不符：一次判定即拒绝
                    return false;
                }
            }
            catch { /* 瞬时不可读：时限内重读，超时交粘贴兜底。 */ }
            if (!StillFocused()) { reason = "focus"; return false; }
            if (clock.ElapsedMilliseconds >= VerifyTimeoutMs) { reason = "selection_timeout"; return false; }
            Thread.Sleep(VerifyPollMs);
        }
    }

    // ------------------------------------------------------------------
    //  Chrome 局部输入：定位与核对（注入见文末 SendInput 段）
    // ------------------------------------------------------------------

    // 折叠光标前后文本：唯一退化选区，前 = 文档首至选区首，后 = 选区尾至
    // 文档尾。结构不符（多选区/非退化）返回 false，一次判定即拒；选区尚
    // 未建立（空数组）或文本读不出抛异常，由调用方限时重试或判败。
    private bool SplitNow(out string before, out string after)
    {
        before = null;
        after = null;
        TextPatternRange[] ranges = text.GetSelection();
        if (ranges == null || ranges.Length == 0) throw new InvalidOperationException();
        if (ranges.Length != 1) return false;
        TextPatternRange caret = ranges[0];
        if (caret.CompareEndpoints(TextPatternRangeEndpoint.Start, caret, TextPatternRangeEndpoint.End) != 0)
            return false;
        before = LeadingText(caret);
        after = TrailingText(caret);
        return true;
    }

    // 文档首至范围首的文本（归一换行）。
    private string LeadingText(TextPatternRange mark)
    {
        TextPatternRange left = text.DocumentRange.Clone();
        left.MoveEndpointByRange(TextPatternRangeEndpoint.End, mark, TextPatternRangeEndpoint.Start);
        string leading = left.GetText(-1);
        if (leading == null) throw new InvalidOperationException();
        return Normalize(leading);
    }

    // 范围尾至文档尾的文本（归一换行）。
    private string TrailingText(TextPatternRange mark)
    {
        TextPatternRange right = text.DocumentRange.Clone();
        right.MoveEndpointByRange(TextPatternRangeEndpoint.Start, mark, TextPatternRangeEndpoint.End);
        string trailing = right.GetText(-1);
        if (trailing == null) throw new InvalidOperationException();
        return Normalize(trailing);
    }

    // 前后文本与模型吻合（光标应在草稿末尾，头 = 前缀+草稿，尾 = 后缀）：
    // 虚拟尾换行允许落在光标任一侧——(头,尾)/(头,尾+换行)/(头+换行,尾)；
    // 全空模型额外接受伪占位候选文本重现于光标后（撤回清空后宿主复显）。
    private bool SplitMatches(string before, string after, string head, string tail)
    {
        if (before == head && (after == tail || after == tail + "\n")) return true;
        if (before == head + "\n" && after == tail) return true;
        return head.Length == 0 && tail.Length == 0 && hintPrefix != null
            && before + after == hintPrefix + hintSuffix;
    }

    // Chrome 初始化定位（文档即基准）：折叠光标前后文本即前缀/后缀（兼容
    // 光标居中与虚拟尾换行）。前后缀中的 U+FFFC（@提及芯片/内嵌挂件等富
    // 编辑嵌入对象）不再拒绝：本路径只在光标处 SendInput 局部打字、绝不
    // SetValue 改写全文，既有嵌入对象原样不动（SetValue 路径的纯文本核对
    // 仍见 PlainDocument）。首写后再核对是否有消失的伪占位。
    // 瞬时不可读按时限重试；结构不符一次即拒；reason 为固定枚举 token。
    private bool ClassifySplit(out string reason)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                string before, after;
                if (SplitNow(out before, out after))
                {
                    prefix = before;
                    suffix = after;
                    reason = null;
                    return true;
                }
                reason = "selection";   // 多选区/非退化：一次判定即拒绝
                return false;
            }
            catch { /* 瞬时不可读：时限内重读，超时交粘贴兜底。 */ }
            if (!StillFocused()) { reason = "focus"; return false; }
            if (clock.ElapsedMilliseconds >= VerifyTimeoutMs) { reason = "selection_timeout"; return false; }
            Thread.Sleep(VerifyPollMs);
        }
    }

    // Chrome 写前门槛（一次核对，绝不放宽）：焦点、非密码、可写、折叠光
    // 标前后文本与模型吻合（文档即基准，不读 Value），全过才允许注入；
    // before/after 传出同一次采样，注入路径据此另做光标前文的严格判定
    // （前侧不容换行容差，见 Replace）。
    private bool ChromeGate(out string before, out string after)
    {
        before = null;
        after = null;
        if (!SameElement()) return false;
        if (element.Current.IsPassword || !WritableNow()) return false;
        if (!SplitNow(out before, out after)) return false;
        if (!SplitMatches(before, after, prefix + draft, suffix)) return false;
        return SameElement();
    }

    // 写后核对样本（头 = 前缀+新草稿，撤回时即前缀）：折叠光标须在头末
    // 尾、后缀原样。首次写入另接受「仅余草稿」重锚：原 CSS 提示（带换
    // 行与否皆可）随写入消失——原光标须在文档首或尾（紧邻一侧为空，或
    // 该侧仅一个换行），且写后整份文档精确仅余本次新草稿（至多另余一
    // 个尾换行，并入后缀）才重锚；此后撤回仍只删草稿（前缀/后缀原样
    // 保留）。首写失败按重锚前置/光标/尾侧/全文细分 token，经 stage 汇
    // 入 draft_error 定位。
    private bool Written(string head, bool first)
    {
        if (!SameElement()) return false;
        string before, after;
        if (!SplitNow(out before, out after)) return false;
        if (SplitMatches(before, after, head, suffix)) return true;
        if (first && hintPrefix == null)
        {
            // 重锚前置：原光标在文档首或尾——一侧为空，或紧邻侧仅一个换
            // 行（提示带换行时光标可在提示与换行之间）。
            if (prefix.Length != 0 && prefix != "\n" && suffix.Length != 0 && suffix != "\n")
            { stage = "written_anchor"; return false; }
            if (after.Length != 0 && after != "\n") { stage = "written_tail"; return false; }
            string newDraft = head.Substring(prefix.Length);
            // 光标前后与「仅余新草稿」吻合，虚拟尾换行允许落在任一侧（同
            // SplitMatches 的容差）。
            if (!SplitMatches(before, after, newDraft, "")) { stage = "written_caret"; return false; }
            if (Normalize(text.DocumentRange.GetText(-1)) != before + after)
            { stage = "written_doc"; return false; }
            hintPrefix = prefix;
            hintSuffix = suffix;
            prefix = "";
            suffix = after;   // 尾换行并入后缀：模型与文档一致（追加路径无换行容差）
            return true;
        }
        return false;
    }

    // 注入后限时重读：SendInput 异步生效，瞬时不可读视为尚未生效继续等；
    // 取消或超时返回 false（非终稿非撤回的 Live 批转重同步，其余 Lose 转
    // 复制；无论何处绝不重发第二批）。时限由调用方传入：非终稿批用默认
    // VerifyTimeoutMs，终稿/撤回批按回删+新增规模放大（见 Replace）；
    // lift≠0 时在 Flush 的 Ctrl 抬起窗口内就地执行（恢复键绝不早于宿主
    // 消化完全部注入字符）。
    private bool WaitUntil(Func<bool> check, bool rollback, int timeoutMs)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (cancelled != rollback) return false;
            try { if (check()) return true; }
            catch { /* 瞬时不可读：视为尚未生效，时限内继续重读。 */ }
            if (clock.ElapsedMilliseconds >= timeoutMs) return false;
            Thread.Sleep(VerifyPollMs);
        }
    }

    // 写后核对超时的非破坏性重同步（仅非终稿非撤回的 Live 增量调用）：
    // 再次采样折叠光标前后文本——只要焦点仍在原元素、前缀原样未动且后
    // 缀至多多一个尾换行（外部改动未越出草稿区），即以输入框真实内容重
    // 立草稿模型：写已完整落地（草稿=新文）、部分落地或未落地（草稿=实
    // 况）皆收敛，后续快照与定稿继续差分，绝不熔断会话。草稿区左前多出
    // 的单个虚拟尾换行在目标文不以换行结尾时按虚拟剔除（换行容差见
    // SplitMatches，模型与文档仍一致）。首写「仅余草稿」（原 CSS 提示随
    // 写入消失）同样在此重锚。焦点离开、前后缀被外部改动或采样仍不可读
    // 返回 false 交调用方 Fail 转复制；终稿/撤回不经此路径。
    private bool ResyncAfterWrite(string next, bool first)
    {
        try
        {
            string curBefore, curAfter;
            if (!SameElement() || !SplitNow(out curBefore, out curAfter)) return false;
            if (curBefore.StartsWith(prefix, StringComparison.Ordinal)
                && (curAfter == suffix || curAfter == suffix + "\n"))
            {
                string actual = curBefore.Substring(prefix.Length);
                if (actual.Length != 0 && actual[actual.Length - 1] == '\n'
                    && curAfter == suffix && !next.EndsWith("\n"))
                    actual = actual.Substring(0, actual.Length - 1);
                draft = actual;
                initError = stage;   // 记录重同步成因，后续成功批清除
                return true;
            }
            if (first && hintPrefix == null && curBefore.Length > 0
                && (curAfter == "" || curAfter == "\n")
                && (prefix.Length == 0 || prefix == "\n" || suffix.Length == 0 || suffix == "\n"))
            {
                hintPrefix = prefix;
                hintSuffix = suffix;
                prefix = "";
                suffix = curAfter;
                draft = curBefore;
                initError = stage;
                return true;
            }
        }
        catch { /* 采样仍不可读：交调用方 Fail 转复制。 */ }
        return false;
    }

    // 失败阶段 token（固定枚举）汇入现有 draft_error 诊断位：失败即记、成
    // 功批清除，验收可据 token 定位失败环节。
    private Result Fail()
    {
        initError = stage;
        return Lose();
    }

    // 可重试拒绝（修饰/控制字符）：不置 lost，下一快照再试。
    private Result Reject()
    {
        initError = stage;
        return Result.Copy;
    }

    // 注入前复核并单次批量注入：物理修饰键须与组批时一致（批间键态可能
    // 已变），取消或焦点（SameElement）失效即不再注入，注入不完整按当前
    // 阶段 Lose。写后核对回调（verify）与限时（verifyTimeoutMs）一并交
    // Flush：lift≠0 时核对就在 Ctrl 抬起窗口内完成，恢复键绝不早于宿主
    // 消化完全部注入字符；核对结果经 verified 传回，超时由调用方按终稿/
    // 非终稿决定重同步或转复制。批末是否恢复 Ctrl 不看异步键态（已被本
    // 批注入抬起污染），由 Flush 依钩子维护的物理位图判定（PhysicallyHeld）。
    private Result Inject(List<Input> batch, uint lift, bool rollback,
        Func<bool> verify, int verifyTimeoutMs, out bool verified)
    {
        verified = false;
        uint current;
        if (!SameElement() || !BatchAllowed(out current) || current != lift
            || cancelled != rollback) return Fail();
        if (!Flush(batch, lift, verify, verifyTimeoutMs, rollback, out verified)) return Fail();
        return Result.Applied;
    }

    // 写前可写核对：有 Value 走 ValuePattern.IsReadOnly；无 Value（Group 等）
    // 须文档的 IsReadOnly 文本属性显式为假（混合或未知状态不写入）。
    private bool? DocumentReadOnly()
    {
        return text.DocumentRange.GetAttributeValue(TextPattern.IsReadOnlyAttribute) as bool?;
    }

    private bool WritableNow()
    {
        if (value != null) return !value.Current.IsReadOnly;
        return DocumentReadOnly() == false;
    }

    // 纯文本文档核对：无嵌入子元素、无 U+FFFC，可见文本与值仅归一换行
    // 后逐字一致；唯一允许的偏差是恰好多一个虚拟尾换行（virtualTail 传
    // 出）。初始化与每次写前均须通过，任一不符即富内容或宿主改写，不
    // 改写、交粘贴兜底；reason 为固定枚举 token。
    private bool PlainDocument(string body, out string reason, out bool virtualTail)
    {
        virtualTail = false;
        try
        {
            TextPatternRange range = text.DocumentRange;   // 同一范围：先查嵌入，再读文本
            var children = range.GetChildren();
            if (children != null && children.Length != 0) { reason = "embedded_children"; return false; }
            string document = range.GetText(-1);
            if (document == null) { reason = "document_null"; return false; }
            if (document.IndexOf('\ufffc') >= 0) { reason = "embedded_object"; return false; }
            string value = Normalize(body);
            string visible = Normalize(document);
            if (visible == value) { reason = null; return true; }
            if (visible == value + "\n") { reason = null; virtualTail = true; return true; }
            reason = "text_mismatch";
            return false;
        }
        catch { reason = "document_error"; return false; }
    }

    private static string Normalize(string input)
    {
        return input == null ? null : input.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    // 绑定元素与当前焦点元素核对：同一即真；Chrome 绑定的常是编辑容器而
    // 实际焦点落在其内层子元素（Custom/Text）上，故再自焦点元素向上至多
    // 4 层（同 ChromeTextAncestor 的深度）找绑定元素即视为同一编辑处——
    // 容器本身不必报告 HasKeyboardFocus（diag 实证其上为假）。找不到即焦
    // 点已离开该编辑。
    private bool SameElement()
    {
        if (!StillFocused()) return false;
        if (element == null) return true;
        var focused = AutomationElement.FocusedElement;
        if (focused == null) return false;
        if (Automation.Compare(element, focused)) return true;
        if (!chrome) return false;
        var cur = focused;
        for (int level = 0; level < 4; level++)
        {
            cur = TreeWalker.RawViewWalker.GetParent(cur);
            if (cur == null) return false;
            if (Automation.Compare(element, cur)) return true;
        }
        return false;
    }

    // 调用方均在 UI 线程。积压时只处理最新快照；定稿排在已开始的写入之后
    // （无障碍写后核对至多约 0.5 秒；Chrome 非终稿批含三段式注入与窗口
    // 内写后核对至多约 0.5 秒，终稿/撤回批含分块回删与放大时限的核对至
    // 多约 1.4 秒，均在串行工作线程完成）。
    internal Task<Result> UpdateAsync(string snapshot, bool final)
    {
        if (cancelled || finishing) return Task.FromResult(Result.Copy);
        finishing = final;
        int current = Interlocked.Increment(ref version);
        var next = tail.ContinueWith(delegate(Task previous)
        {
            if (current != Volatile.Read(ref version) || cancelled) return Result.Copy;
            return Replace(snapshot, false, final);
        }, TaskScheduler.Default);
        tail = next;
        return next;
    }

    internal Task Cancel(bool rollback)
    {
        if (cancelled) return tail;
        cancelled = true;
        if (rollback)
        {
            tail = tail.ContinueWith(delegate(Task previous)
            {
                if (draft.Length != 0) Replace("", true, false);
            }, TaskScheduler.Default);
        }
        return tail;
    }

    private Result Replace(string next, bool rollback, bool final)
    {
        if (lost || cancelled != rollback) return Result.Copy;
        stage = null;
        try
        {
            if (next == null || next.IndexOf('\0') >= 0 || !SameElement()) return Lose();
            if (native == null && !chrome && value == null) return Result.Paste;
            bool wrote = false;
            if (native != null)
            {
                if (!native.Replace(draft, next, () => cancelled == rollback && StillFocused(), out wrote))
                    return Lose();
            }
            else if (chrome)
            {
                // Chrome 局部输入（禁 SetValue）：写前门槛一次核对焦点、可
                // 写与折叠光标前后文本（文档即基准），同值空写不注入。新旧
                // 草稿按最长公共前缀拆为保留段/待删段/新增段（字素对齐：
                // 代理对/组合记号绝不拆半，见 CommonPrefixLength）。单相编
                // 辑批（EditBatch）：待删段按文本元素数改发 Backspace 自光
                // 标回删、新增段整批 Unicode 键入，一次 Flush 完成注入（超
                // 长批由 SendChunked 分块节流）——
                // 不再两相 Shift+Left 选中再核对（Ctrl 按住时有 Ctrl+Shift
                // 输入法切换风险，且实测 select_verify 偶发失败即熔断整
                // 场）。回删与纯追加均要求光标恰在草稿末尾：前文与前缀+草
                // 稿严格一致（前侧多出的尾换行会被回删吞掉、追加会落到换
                // 行之后，皆错位宁转复制），后侧容一个尾换行（门槛
                // SplitMatches 已保证）。Ctrl 按住（单侧）时三段式注入：抬
                // 起→分块键入→就在 Ctrl 仍抬起的窗口内限时写后核对→才恢复
                // （见 Flush）——恢复绝不早于宿主消化完全部注入字符，
                // Ctrl+<键>（切换对话框等应用快捷键）与 Ctrl+Backspace（吞
                // 掉前文）无从触发；非终稿非撤回的易变回改（eraseSteps>0）
                // 直接跳过不注入，按住期纯追加零回删。写后限时核对前后缀，
                // 首写遇「仅
                // 余草稿」（原 CSS 提示随写入消失，带换行与否皆可）即重
                // 锚；非终稿非撤回的核对超时不再熔断，改走非破坏性重同步
                // （ResyncAfterWrite）以输入框真实内容重立模型继续差分收
                // 敛。失败阶段 token 记入 draft_error 位方便验收；修饰/控
                // 制字符拒绝不置 lost 可重试，失确认 Lose 转复制，绝不重发。
                stage = "gate";
                string before, after;
                if (cancelled != rollback || !ChromeGate(out before, out after)) return Fail();
                if (draft == next) return Result.Applied;
                stage = "modifiers";
                uint lift;
                if (!BatchAllowed(out lift) || !Typeable(next)) return Reject();
                bool first = draft.Length == 0;
                int common = CommonPrefixLength(draft, next);
                string removed = draft.Substring(common);
                string added = next.Substring(common);
                int eraseSteps = TextElements(removed);
                if (!final && !rollback && eraseSteps > 0)
                {
                    // 非终稿非撤回的易变回改（Live 服务端每约 200ms 修订早
                    // 前标点/同音字，快照非单调）：Ctrl 按住期间绝不回删——
                    // 直接跳过本批（草稿模型与文档都不动、不计写入），待后
                    // 续定稿句（finalsOnly 下严格单调追加）或松键后的终稿
                    // （lift=0）统一收敛。至此按住 Ctrl 的语音期 Chrome 路
                    // 径为纯 Unicode 追加，零回删。
                    return Result.Applied;
                }
                if (!first && before != prefix + draft)
                {
                    // 回删自光标向前删除、追加落点即在光标：前文必须与前
                    // 缀+草稿严格一致（前侧不容 SplitMatches 的换行容差），
                    // 否则宁转复制也不注入。
                    stage = eraseSteps == 0 && !rollback ? "append" : "caret";
                    return Fail();
                }
                stage = "edit";
                // 终稿/撤回批的写后核对时限按回删+新增规模放大（600ms 基础
                // + 每事件 8ms，上限 1400ms）：长句定稿的分块回删+重打在默
                // 认 450ms 内读不回，绝不因时限误判超时转复制。
                int verifyMs = (final || rollback)
                    ? Math.Min(1400, Math.Max(VerifyTimeoutMs, 600 + (eraseSteps + added.Length) * 8))
                    : VerifyTimeoutMs;
                bool verified = false;
                Result sent = Inject(EditBatch(eraseSteps, added), lift, rollback,
                    delegate { return Written(prefix + next, first); }, verifyMs, out verified);
                if (sent != Result.Applied) return sent;
                stage = "written";
                if (!verified)
                {
                    // 非终稿非撤回的核对超时不熔断：非破坏性重同步按输入
                    // 框真实内容重立草稿模型（写已落、部分落或未落皆可收
                    // 敛，下一快照继续差分）；终稿/撤回或采样不符仍转复制。
                    stage = "resync";
                    if (!rollback && !final && ResyncAfterWrite(next, first)) return Result.Applied;
                    return Fail();
                }
                initError = null;   // 本批成功：清除失败阶段 token
                wrote = true;
            }
            else
            {
                // 写前门槛：焦点、现值（前缀+草稿）、末尾插入点与纯文本文档
                // 一次核对全过才写；容忍窗口只用于写后重读，绝不放宽写入
                // 条件（防误删）。
                string current = value.Current.Value;
                string plain;
                bool virtualTail;
                if (element.Current.IsPassword || value.Current.IsReadOnly
                    || current != prefix + draft
                    || !PlainDocument(current, out plain, out virtualTail)
                    || !CaretAtEnd(current, virtualTail) || !SameElement()
                    || cancelled != rollback) return Lose();
                if (draft != next)
                {
                    string full = prefix + next;   // 前缀原样保留，草稿只占其后
                    value.SetValue(full);          // 只写这一次，超时也不重写
                    if (!rollback && !WaitWritten(full, virtualTail)) return Lose();
                    wrote = true;
                }
            }
            draft = next;
            if (wrote && !rollback && !final) applied++;   // 仅实际写入的草稿
            return Result.Applied;
        }
        catch { if (chrome) initError = stage ?? "exception"; return Lose(); }
    }

    // 写后限时核对：SetValue 已完成且绝不重写，这里只读。焦点、值与末尾
    // 插入点须在同一采样点同时成立；瞬时不可读一律视为「尚未生效」继续
    // 重读，超时返回 false 交调用方 Lose。回滚不经此核对；virtualTail 为
    // 写前核对所得尾换行状态。
    private bool WaitWritten(string full, bool virtualTail)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                if (SameElement() && value.Current.Value == full
                    && CaretAtEnd(full, virtualTail)) return true;
            }
            catch { /* 瞬时不可读：视为尚未生效，继续在时限内重读。 */ }
            if (clock.ElapsedMilliseconds >= VerifyTimeoutMs) return false;
            Thread.Sleep(VerifyPollMs);
        }
    }

    // 失去对草稿的确认时不可再粘贴，避免在用户的新内容后追加第二份定稿。
    private Result Lose()
    {
        lost = true;
        return Result.Copy;
    }

    // 仅向最初的编辑控件发送系统可跨进程封送的消息。无需发送按键，也不
    // 改动用户的剪贴板或物理 Ctrl 状态。EM_GETSEL 的打包返回值限 16 位。
    private sealed class NativeEdit
    {
        private const int MaxText = 32767;
        private const int GetSel = 0xb0, SetSel = 0xb1, ReplaceSel = 0xc2, GetLimit = 0xd5;
        private const int Password = 0x20, ReadOnly = 0x800, Number = 0x2000;
        private readonly IntPtr handle;
        private readonly bool rich;
        private string before, after;

        private NativeEdit(IntPtr handle, bool rich)
        {
            this.handle = handle;
            this.rich = rich;
        }

        // 打开失败经 reason 返回固定枚举 token；needLost=true 沿用旧外抛
        // 语义（调用方置 lost 转复制），false 与旧版返回 null 相同（交粘贴）。
        internal static NativeEdit Open(IntPtr handle, bool rich, out string reason, out bool needLost)
        {
            var edit = new NativeEdit(handle, rich);
            reason = null;
            needLost = false;
            try
            {
                if (!edit.Writable()) { reason = "native_locked"; needLost = true; return null; }
                reason = "native_selection";
                int sel = edit.Send(GetSel, 0, 0);
                int index = sel & 0xffff;
                if (sel < 0 || index != sel >> 16) return null;
                reason = "native_read";
                string original = edit.Read();
                if (original == null) return null;
                if (index > original.Length) { reason = "native_selection"; return null; }
                reason = null;
                edit.before = original.Substring(0, index);
                edit.after = original.Substring(index);
                return edit;
            }
            catch
            {
                // 原实现直接外抛、由 Prepare 捕获置 lost：语义不变，就地分类。
                reason = "native_timeout";
                needLost = true;
                return null;
            }
        }

        private bool Writable()
        {
            int style = GetWindowLong(handle, -16);
            return style != 0 && (style & (Password | ReadOnly | Number)) == 0
                && IsWindowEnabled(handle) && Send(0xd2, 0, 0) == 0; // EM_GETPASSWORDCHAR
        }

        private string Read()
        {
            int length = Send(0xe, 0, 0); // WM_GETTEXTLENGTH
            if (length < 0 || length > MaxText) return null;
            var buffer = new StringBuilder(length + 2);
            IntPtr copied;
            if (ReadMessage(handle, 0xd, (IntPtr)buffer.Capacity, buffer, Flags, TimeoutMs, out copied) == IntPtr.Zero
                || copied.ToInt32() != length || buffer.Length != length) return null;
            string result = buffer.ToString();
            return rich ? result.Replace("\r\n", "\r") : result;
        }

        private string Normalize(string input)
        {
            string lines = input.Replace("\r\n", "\n").Replace('\r', '\n');
            return lines.Replace("\n", rich ? "\r" : "\r\n");
        }

        private bool Matches(string body, int start, int end)
        {
            return Writable() && Read() == before + body + after
                && Send(GetSel, 0, 0) == (start | end << 16);
        }

        // 返回是否写成功；wrote 区分实际写入与同值空写（计数用）。
        internal bool Replace(string previous, string next, Func<bool> allowed, out bool wrote)
        {
            wrote = false;
            string old = Normalize(previous), replacement = Normalize(next);
            int start = before.Length, end = start + old.Length;
            int size = start + replacement.Length + after.Length;
            if (size > MaxText || size > Send(GetLimit, 0, 0)
                || !Matches(old, end, end) || !allowed()) return false;
            if (replacement == old) return true;
            if (old.Length > 0)
            {
                Send(SetSel, start, end);
                if (!Matches(old, start, end)) return false;
                if (!allowed()) { Send(SetSel, end, end); return false; }
            }
            IntPtr result;
            if (WriteMessage(handle, ReplaceSel, (IntPtr)1, replacement, Flags, TimeoutMs, out result) == IntPtr.Zero)
                return false;
            int caret = start + replacement.Length;
            if (!Matches(replacement, caret, caret)) return false;
            wrote = true;
            return true;
        }

        private int Send(int msg, int first, int second)
        {
            IntPtr result;
            if (SendMessageTimeoutW(handle, msg, (IntPtr)first, (IntPtr)second, Flags, TimeoutMs, out result) == IntPtr.Zero)
                throw new InvalidOperationException();
            return unchecked((int)result.ToInt64());
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiInfo
    {
        public int Size, Flags;
        public IntPtr Active, Focus, Capture, Menu, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    private const uint Flags = 0x23; // SMTO_BLOCK | SMTO_ABORTIFHUNG | SMTO_ERRORONEXIT
    private const uint TimeoutMs = 80;
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, IntPtr pid);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int size);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, int msg,
        IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr ReadMessage(IntPtr hwnd, int msg, IntPtr w, StringBuilder l, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr WriteMessage(IntPtr hwnd, int msg, IntPtr w, string l, uint flags, uint timeout, out IntPtr result);

    // ------------------------------------------------------------------
    //  SendInput 局部输入（仅 Chrome 路径；结构按 x64 显式对齐）
    // ------------------------------------------------------------------

    // 批次标记：三段式注入（抬起 Ctrl → 键入 → 恢复，约 30ms）执行中。
    // 注入的松键会让异步键态短暂见“松开”，Program.OnPollTick 的漏收兜底
    // 在键位前后各采样一次（批次标记 + 物理键位）、任一次命中批次即跳过
    // 该轮松键判定；真实物理松键仍由钩子松键事件（注入事件带
    // LLKHF_INJECTED 已被过滤）正常收尾。仅串行工作线程在 Flush 内读写。
    internal static volatile bool InjectingBatch;

    // 物理按住的 Ctrl 侧位图（位 1=左 Ctrl、位 2=右 Ctrl）：仅 Program 低
    // 级键盘钩子线程在物理（非注入）Ctrl 按下/抬起时经 NotePhysicalCtrl
    // 更新。批末是否恢复 Ctrl 不能读 GetAsyncKeyState——本批注入的抬起已
    // 污染异步键态，物理位图是唯一可靠来源；钩子未装时位图为空（彼时亦
    // 无会话可注入），恢复即跳过。单写多读：唯一写线程的 volatile 读改写
    // 不丢失，读者只见旧值或新值。
    private static volatile int physicalCtrl;

    internal static void NotePhysicalCtrl(uint vk, bool down)
    {
        int bit = vk == VkLControl ? 1 : (vk == VkRControl ? 2 : 0);
        if (bit == 0) return;
        physicalCtrl = down ? physicalCtrl | bit : physicalCtrl & ~bit;
    }

    internal static bool PhysicallyHeld(uint key)
    {
        int bit = key == VkLControl ? 1 : (key == VkRControl ? 2 : 0);
        return bit != 0 && (physicalCtrl & bit) != 0;
    }

    private const uint VkBack = 0x08;
    private const uint VkLShift = 0xa0, VkRShift = 0xa1, VkLMenu = 0xa4, VkRMenu = 0xa5;
    private const uint VkLWin = 0x5b, VkRWin = 0x5c, VkLControl = 0xa2, VkRControl = 0xa3;
    private const uint InputKeyboard = 1;
    private const uint KeyEventfExtendedKey = 0x0001, KeyEventfKeyUp = 0x0002, KeyEventfUnicode = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    internal struct KeybdInput
    {
        public ushort Vk;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public IntPtr Extra;
    }

    // x64 的 INPUT 为 type(4)+对齐填充(4)+联合体(32)：联合体尺寸取决于含
    // ULONG_PTR 的 MOUSEINPUT（按 8 字节对齐），键盘成员落在偏移 8，总大
    // 小恒 40 字节；cbSize 不等于 sizeof(INPUT) 时 SendInput 整批拒绝。
    // Sequential 直排在 x64 只有 32 字节，必须显式声明大小与偏移。
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    internal struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public KeybdInput Key;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] events, int size);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(uint key);

    private static bool Held(uint key)
    {
        return (GetAsyncKeyState(key) & 0x8000) != 0;
    }

    // 每批注入前核对物理修饰键：仅单侧 Ctrl（推送键最常见的按住形态）允
    // 许临时抬起、批末恢复；双侧 Ctrl 同按，或 Shift/Alt/Win 任一按住即
    // 拒绝本批——合成按键会与用户按键交叠成快捷键（Ctrl+Shift+方向等）。
    private static bool BatchAllowed(out uint lift)
    {
        lift = 0;
        if (Held(VkLShift) || Held(VkRShift) || Held(VkLMenu) || Held(VkRMenu)
            || Held(VkLWin) || Held(VkRWin)) return false;
        bool left = Held(VkLControl), right = Held(VkRControl);
        if (left && right) return false;
        lift = left ? VkLControl : (right ? VkRControl : 0);
        return true;
    }

    // E0 扩展键（右 Ctrl）注入须带 KEYEVENTF_EXTENDEDKEY，否则宿主按扫描
    // 码视作左 Ctrl。
    private static uint Extended(uint key)
    {
        return key == VkRControl ? KeyEventfExtendedKey : 0;
    }

    private static Input KeyEvent(uint key, uint flags)
    {
        var input = new Input();
        input.Type = InputKeyboard;
        input.Key.Vk = (ushort)key;
        input.Key.Flags = flags | Extended(key);
        return input;
    }

    private static Input UnicodeEvent(char unit, bool up)
    {
        var input = new Input();
        input.Type = InputKeyboard;
        input.Key.Scan = unit;
        input.Key.Flags = KeyEventfUnicode | (up ? KeyEventfKeyUp : 0);
        return input;
    }

    // 三段式批量注入：payload 只含编辑键（绝不夹带 Ctrl 事件），回删段在
    // 前、Unicode 段在后（见 EditBatch）。lift≠0（用户单侧 Ctrl 按住）时：
    // ①注入抬起 Ctrl（不足数即败，键态未变）；②睡 25ms 让宿主观察到真实
    // 松开；③分块注入编辑键（回删 ≤16 对/块、Unicode ≤60 事件/块，块间
    // 睡 20ms，见 SendChunked）；④就在 Ctrl 仍抬起、批次标记仍置位的窗口
    // 内跑写后核对（verify，限时 verifyTimeoutMs）——Chromium 处理完全部
    // 注入字符、文本落进 DOM 后核对即过（实测约 30–80ms），此间 Ctrl 从
    // 未恢复，Ctrl+<键>（切换对话框等应用快捷键）与 Ctrl+Backspace（吞
    // 掉整词/整句前文）物理上无从触发；⑤核对通过或超时后才收尾：超时另
    // 睡 15ms 等宿主清完残余注入队列，物理位图仍按住且未取消才恢复 Ctrl
    // 按下（异步键态已被①污染不可读，见 PhysicallyHeld）。整个窗口以
    // try/finally 维护批次标记，供 OnPollTick 区分注入松键与物理松键；③
    // 被拦时仍先尽力恢复，绝不把按住键留在“抬起”态。lift=0 时直接分块注
    // 入、返回前照常完成核对（无 Ctrl 窗口，时序等价）。返回值只报注入是
    // 否完整，核对结果经 verified 传出（verify 为 null 时恒为 true）。
    private bool Flush(List<Input> payload, uint lift, Func<bool> verify,
        int verifyTimeoutMs, bool rollback, out bool verified)
    {
        verified = verify == null;
        var events = payload.ToArray();
        int size = Marshal.SizeOf(typeof(Input));
        if (lift == 0)
        {
            if (!SendChunked(events, size)) return false;
            if (verify != null) verified = WaitUntil(verify, rollback, verifyTimeoutMs);
            return true;
        }
        InjectingBatch = true;
        try
        {
            if (SendOne(lift, KeyEventfKeyUp) != 1u) return false;
            Thread.Sleep(25);
            if (!SendChunked(events, size))
            {
                // 整批被拦（UIPI 等）但抬起已生效：尽力恢复按住态，避免
                // 松键兜底误判物理松键提前收尾会话；恢复成败不改失败结论。
                if (PhysicallyHeld(lift) && !cancelled) SendOne(lift, 0);
                return false;
            }
            if (verify != null) verified = WaitUntil(verify, rollback, verifyTimeoutMs);
            if (!verified) Thread.Sleep(15);   // 核对超时：等宿主清完残余注入队列再恢复
            if (!PhysicallyHeld(lift) || cancelled) return true;
            return SendOne(lift, 0) == 1u;
        }
        finally
        {
            InjectingBatch = false;
        }
    }

    // 单键注入（抬起/恢复 Ctrl 用）：返回 SendInput 实际注入数。
    private static uint SendOne(uint key, uint flags)
    {
        var events = new Input[1];
        events[0] = KeyEvent(key, flags);
        return SendInput(1, events, Marshal.SizeOf(typeof(Input)));
    }

    // 分块节流注入：回删段（成对 Backspace 事件居前，见 EditBatch）按
    // ≤16 对（32 事件）成块，其余 Unicode 段按 ≤60 事件成块，块间睡
    // 20ms。Chromium 每个回删键都要做一次删字工作、超长 Unicode 批也要
    // 分帧消化，一口气塞满输入队列会被挤压延后数十毫秒才生效（核对窗口
    // 内读不回）。短批（≤60 事件）单次 SendInput 原子完成、无块间睡眠。
    // 任一块注入不足数即止并返回 false（已落地部分交上层失败路径，绝不
    // 重发）。
    private static bool SendChunked(Input[] events, int size)
    {
        int erase = 0;
        while (erase < events.Length && events[erase].Key.Vk == VkBack) erase++;
        int index = 0;
        while (index < events.Length)
        {
            // 回删块不超 16 对（32 事件）且不与 Unicode 段混块。
            int limit = index < erase ? Math.Min(32, erase - index) : 60;
            int take = Math.Min(limit, events.Length - index);
            var slice = new Input[take];
            Array.Copy(events, index, slice, 0, take);
            if (SendInput((uint)take, slice, size) != (uint)take) return false;
            index += take;
            if (index < events.Length) Thread.Sleep(20);
        }
        return true;
    }

    // 单相编辑批：eraseSteps 对 Backspace（0x08，非扩展键）按下/抬起自光
    // 标回删待删段，added 逐 UTF-16 单元成对注入 Unicode——一次 Flush 完
    // 成「删旧尾+打新增」（超长批由 Flush 经 SendChunked 分块节流；纯追
    // 加 eraseSteps=0 只打新增；撤回仅回删
    // 整段草稿、added 空）。Ctrl 抬起/恢复由 Flush 三段式包裹，批内绝不
    // 夹带。
    internal static List<Input> EditBatch(int eraseSteps, string added)
    {
        var batch = new List<Input>();
        for (int i = 0; i < eraseSteps; i++)
        {
            batch.Add(KeyEvent(VkBack, 0));
            batch.Add(KeyEvent(VkBack, KeyEventfKeyUp));
        }
        for (int i = 0; i < added.Length; i++)
        {
            batch.Add(UnicodeEvent(added[i], false));
            batch.Add(UnicodeEvent(added[i], true));
        }
        return batch;
    }

    // 可经 KEYEVENTF_UNICODE 注入的文本：拒绝 U+FFFC 与全部 C0/DEL/C1 控
    // 制字符（换行、制表等不可靠字符交粘贴兜底）；代理对按两个 UTF-16 单
    // 元先后注入，由宿主自行配对。
    private static bool Typeable(string body)
    {
        for (int i = 0; i < body.Length; i++)
        {
            char unit = body[i];
            if (unit == '\ufffc' || unit < ' ' || (unit >= (char)0x7f && unit <= (char)0x9f))
                return false;
        }
        return true;
    }

    // 新旧草稿的最长公共前缀长度（UTF-16 char 索引）：按 StringInfo 文本
    // 元素（字素簇）边界对齐——逐元素比较（元素内逐 char），代理对/组合
    // 序列绝不拆半；元素解析失败退化为不拆代理对的码点对齐。任一为空即
    // 0。Replace 据此把增量拆为保留段/待删段/新增段。
    internal static int CommonPrefixLength(string a, string b)
    {
        if (a == null || b == null || a.Length == 0 || b.Length == 0) return 0;
        int[] left, right;
        try { left = StringInfo.ParseCombiningCharacters(a); }
        catch (ArgumentException) { left = null; }
        try { right = StringInfo.ParseCombiningCharacters(b); }
        catch (ArgumentException) { right = null; }
        if (left != null && right != null)
        {
            int common = 0;
            int count = Math.Min(left.Length, right.Length);
            for (int i = 0; i < count; i++)
            {
                int endA = i + 1 < left.Length ? left[i + 1] : a.Length;
                int endB = i + 1 < right.Length ? right[i + 1] : b.Length;
                if (endA - left[i] != endB - right[i]) break;
                bool same = true;
                for (int j = 0; j < endA - left[i]; j++)
                    if (a[left[i] + j] != b[right[i] + j]) { same = false; break; }
                if (!same) break;
                common = endA;
            }
            return common;
        }
        int limit = Math.Min(a.Length, b.Length);
        int plain = 0;
        while (plain < limit)
        {
            if (a[plain] != b[plain]) break;
            if (char.IsHighSurrogate(a[plain]))
            {
                if (plain + 1 >= limit) break;               // 后续不足成对：停在代理对前
                if (!char.IsLowSurrogate(a[plain + 1])) { plain++; continue; }
                if (a[plain + 1] != b[plain + 1]) break;     // b 配不成对：停在代理对前
                plain += 2;
                continue;
            }
            plain++;
        }
        return plain;
    }

    // Backspace 的次数按待删段文本元素数（代理对/组合记号计 1），与宿主
    // 回删按字素删除的粒度一致；无法按元素解析时退化为按码点计数。
    private static int TextElements(string body)
    {
        try { return StringInfo.ParseCombiningCharacters(body).Length; }
        catch (ArgumentException) { }
        int count = 0;
        for (int i = 0; i < body.Length; i++)
        {
            count++;
            if (char.IsHighSurrogate(body[i]) && i + 1 < body.Length
                && char.IsLowSurrogate(body[i + 1])) i++;
        }
        return count;
    }
}
