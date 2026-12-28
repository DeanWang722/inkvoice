using System;
using System.Collections.Generic;
using Microsoft.Win32;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class Delivery
{
    // 仅替代前台焦点查询，所有读写均向真实离屏 HWND 发送。
    private static void Pump(Task task)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            Application.DoEvents();
            if (clock.ElapsedMilliseconds > 3000) throw new TimeoutException();
            System.Threading.Thread.Sleep(1);
        }
        task.GetAwaiter().GetResult();
    }

    private static void Check(InlineDraft session, string text, bool final, InlineDraft.Result expected)
    {
        var write = session.UpdateAsync(text, final);
        Pump(write);
        if (write.Result != expected)
            throw new Exception(text + ": expected " + expected + ", got " + write.Result);
    }

    // Chrome 增量拆分共用的最长公共前缀（字素簇对齐）纯逻辑核对：全同、
    // 纯追加、中日韩尾部修正、全异、空串，及代理对/组合记号绝不拆半。
    private static void CheckPrefix(string a, string b, int expected)
    {
        int got = InlineDraft.CommonPrefixLength(a, b);
        if (got != expected)
            throw new Exception("CommonPrefixLength(\"" + a + "\", \"" + b + "\"): expected "
                + expected + ", got " + got);
    }

    private static void CommonPrefixTest()
    {
        CheckPrefix("同一句", "同一句", "同一句".Length);
        CheckPrefix("草稿", "草稿追加", "草稿".Length);
        CheckPrefix("你好世界", "你好啊", "你好".Length);
        CheckPrefix("甲乙", "丙丁", 0);
        CheckPrefix("", "非空", 0);
        CheckPrefix("非空", "", 0);
        CheckPrefix("", "", 0);
        CheckPrefix("前\uD83D\uDE00稿", "前\uD83D\uDE00稿尾", "前\uD83D\uDE00稿".Length);
        CheckPrefix("前\uD83D", "前\uD83D\uDE00", "前".Length);
        CheckPrefix("e\u0301nd", "e\u0301ls", 2);
    }

    // 钩子物理 Ctrl 位图纯逻辑核对：双侧独立置位/清除，非 Ctrl 键忽略，
    // 一侧释放不影响另一侧（VK 0xa2=左 Ctrl、0xa3=右 Ctrl）。
    private static void PhysicalCtrlTest()
    {
        InlineDraft.NotePhysicalCtrl(0xa2, true);
        InlineDraft.NotePhysicalCtrl(0xa3, true);
        InlineDraft.NotePhysicalCtrl(0x41, true);
        if (!InlineDraft.PhysicallyHeld(0xa2) || !InlineDraft.PhysicallyHeld(0xa3))
            throw new Exception("physical ctrl bits must track both sides");
        if (InlineDraft.PhysicallyHeld(0x41))
            throw new Exception("non-ctrl key must be ignored");
        InlineDraft.NotePhysicalCtrl(0xa2, false);
        if (InlineDraft.PhysicallyHeld(0xa2))
            throw new Exception("released side must clear");
        if (!InlineDraft.PhysicallyHeld(0xa3))
            throw new Exception("other side must survive release");
        InlineDraft.NotePhysicalCtrl(0xa3, false);
        if (InlineDraft.PhysicallyHeld(0xa3))
            throw new Exception("final release must clear");
    }

    // 单相编辑批纯逻辑核对：eraseSteps 对 Backspace（VK 0x08，按下/抬起
    // 成对、无 E0 扩展位 0x0001）在前，added 逐 UTF-16 单元的 Unicode 事
    // 件（扫描码=字符、flags 仅 UNICODE 0x0004 / UNICODE+UP 0x0006、不带
    // VK）在后；纯追加 0 个 Backspace，撤回仅 Backspace。
    private static void CheckBackspace(InlineDraft.Input e, bool up)
    {
        if (e.Type != 1) throw new Exception("edit event must be keyboard input");
        if (e.Key.Vk != 0x08) throw new Exception("erase event must be Backspace");
        if (e.Key.Flags != (up ? 2u : 0u))
            throw new Exception("Backspace flags must be bare down/up without extended bit");
    }

    private static void CheckUnicode(InlineDraft.Input e, char unit, bool up)
    {
        if (e.Type != 1) throw new Exception("edit event must be keyboard input");
        if (e.Key.Vk != 0) throw new Exception("unicode event must not carry a VK");
        if (e.Key.Scan != unit) throw new Exception("unicode scan code mismatch");
        if (e.Key.Flags != (up ? 6u : 4u))
            throw new Exception("unicode flags must be unicode down/up");
    }

    private static void EditBatchTest()
    {
        List<InlineDraft.Input> append = InlineDraft.EditBatch(0, "ab");
        if (append.Count != 4) throw new Exception("pure append must be added-only pairs");
        CheckUnicode(append[0], 'a', false);
        CheckUnicode(append[1], 'a', true);
        CheckUnicode(append[2], 'b', false);
        CheckUnicode(append[3], 'b', true);
        List<InlineDraft.Input> revise = InlineDraft.EditBatch(3, "x");
        if (revise.Count != 8) throw new Exception("tail revision must be 3 backspace pairs + added");
        for (int i = 0; i < 3; i++)
        {
            CheckBackspace(revise[i * 2], false);
            CheckBackspace(revise[i * 2 + 1], true);
        }
        CheckUnicode(revise[6], 'x', false);
        CheckUnicode(revise[7], 'x', true);
        List<InlineDraft.Input> rollback = InlineDraft.EditBatch(2, "");
        if (rollback.Count != 4) throw new Exception("rollback must be backspaces only");
        for (int i = 0; i < 2; i++)
        {
            CheckBackspace(rollback[i * 2], false);
            CheckBackspace(rollback[i * 2 + 1], true);
        }
    }

    // finalsOnly 契约核对：五参构造（finalsOnly=true）与四参构造（向后兼
    // 容转发）同时可用，无 key 实例一律快速失败（Finish 立即返回 null，
    // 绝不建连、不起工作线程）；纯追加批 EditBatch(0, "你好") 只产
    // Unicode 事件——零 VK_BACK，Ctrl 按住期的 Live 批绝不夹带回删键。
    private static void FinalsOnlyContractTest()
    {
        using (var finalsOnly = new AliLive(null, null, false, null, true))
        {
            if (finalsOnly.Finish(50) != null)
                throw new Exception("no-key finalsOnly instance must fail fast");
        }
        using (var legacy = new AliLive(null, null, false, null))
        {
            if (legacy.Finish(50) != null)
                throw new Exception("legacy four-argument instance must fail fast");
        }
        List<InlineDraft.Input> append = InlineDraft.EditBatch(0, "你好");
        if (append.Count != 4) throw new Exception("pure append must be added-only pairs");
        for (int i = 0; i < append.Count; i++)
        {
            if (append[i].Key.Vk == 0x08)
                throw new Exception("pure append must contain zero VK_BACK events");
            CheckUnicode(append[i], i < 2 ? '你' : '好', i % 2 == 1);
        }
    }

    private static void SequentialSessions(TextBoxBase box)
    {
        IntPtr focus = box.Handle;
        Func<InlineDraft> begin = () => new InlineDraft(() => focus);
        box.Text = "前缀";
        box.Select(box.TextLength, 0);
        var live = begin();
        Check(live, "第一句", false, InlineDraft.Result.Applied);
        Check(live, "第一句。", true, InlineDraft.Result.Applied);
        if (box.Text != "前缀第一句。") throw new Exception("first session prefix");
        if (live.InitResult != "ok_native" || live.AppliedCount != 1)
            throw new Exception("first session diagnostics");
        live = begin();
        Check(live, "第二句", false, InlineDraft.Result.Applied);
        Check(live, "第二句", false, InlineDraft.Result.Applied);
        Check(live, "第二句，", false, InlineDraft.Result.Applied);
        Check(live, "第二句！", true, InlineDraft.Result.Applied);
        if (box.Text != "前缀第一句。第二句！") throw new Exception("second session prefix");
        if (live.InitResult != "ok_native" || live.AppliedCount != 2)
            throw new Exception("second session diagnostics");
        live = begin();
        Check(live, "取消", false, InlineDraft.Result.Applied);
        Pump(live.Cancel(true));
        if (box.Text != "前缀第一句。第二句！") throw new Exception("cancel prefix rollback");
        if (live.InitResult != "ok_native" || live.AppliedCount != 1)
            throw new Exception("cancel session diagnostics");
        live = begin();
        Check(live, "第三句。", true, InlineDraft.Result.Applied);
        if (box.Text != "前缀第一句。第二句！第三句。") throw new Exception("session after cancel");
        if (live.InitResult != "ok_native" || live.AppliedCount != 0)
            throw new Exception("final session diagnostics");
    }

    private static void Inline(TextBoxBase box)
    {
        IntPtr focus = box.Handle;
        Func<InlineDraft> begin = () => new InlineDraft(() => focus);
        box.Text = "前后";
        box.Select(1, 0);
        var live = begin();
        Check(live, "明天", false, InlineDraft.Result.Applied);
        if (box.Text != "前明天后") throw new Exception("missing inline draft");
        Check(live, "明天见", false, InlineDraft.Result.Applied);
        Check(live, "明天见！", true, InlineDraft.Result.Applied);
        Check(live, "迟到", false, InlineDraft.Result.Copy);
        if (box.Text != "前明天见！后") throw new Exception("final replacement");
        live = begin();
        Check(live, "撤销", false, InlineDraft.Result.Applied);
        Pump(live.Cancel(true));
        if (box.Text != "前明天见！后") throw new Exception("rollback");
        live = begin();
        for (int i = 0; i < 32; ++i) live.UpdateAsync("排队" + i, false);
        Check(live, "定稿", true, InlineDraft.Result.Applied);
        if (box.Text != "前明天见！定稿后") throw new Exception("queued drafts");
        live = begin();
        Check(live, "保留", false, InlineDraft.Result.Applied);
        box.Select(0, 0);
        Check(live, "移动光标", true, InlineDraft.Result.Copy);
        if (box.Text != "前明天见！定稿保留后") throw new Exception("caret changed");
        live = begin();
        Check(live, "草稿", false, InlineDraft.Result.Applied);
        box.Text = "手动修改";
        Check(live, "不能覆盖", true, InlineDraft.Result.Copy);
        Pump(live.Cancel(true));
        if (box.Text != "手动修改") throw new Exception("user edit overwritten");
        box.Select(0, 1);
        Check(begin(), "已有选区", true, InlineDraft.Result.Paste);
        box.Select(0, 0);
        box.ReadOnly = true;
        Check(begin(), "只读", true, InlineDraft.Result.Copy);
        box.ReadOnly = false;
        focus = box.Handle;
        live = begin();
        Check(live, "原位置", false, InlineDraft.Result.Applied);
        focus = IntPtr.Zero;
        Check(live, "切换焦点", true, InlineDraft.Result.Copy);
        if (box.Text != "原位置手动修改") throw new Exception("focus changed");
    }

    [STAThread]
    public static void Main()
    {
        CommonPrefixTest();
        PhysicalCtrlTest();
        EditBatchTest();
        FinalsOnlyContractTest();
        bool locked = false, disconnected = false;
        Func<SessionSwitchReason, bool> change = reason =>
            Program.ApplySessionSwitch(ref locked, ref disconnected, reason);
        if (!change(SessionSwitchReason.SessionLock)
            || !change(SessionSwitchReason.RemoteDisconnect)
            || !change(SessionSwitchReason.SessionUnlock)
            || change(SessionSwitchReason.RemoteConnect)
            || !change(SessionSwitchReason.ConsoleDisconnect)
            || !change(SessionSwitchReason.SessionLock)
            || !change(SessionSwitchReason.ConsoleConnect)
            || change(SessionSwitchReason.SessionUnlock))
            throw new Exception("lock and disconnect must clear independently");
        if (!Program.CanRestore(1, 1, "old") || Program.CanRestore(1, 2, "old")
            || Program.CanRestore(0, 0, "old") || Program.CanRestore(1, 1, null))
            throw new Exception("clipboard restoration requires unchanged sequence and prior text");
        using (var dashboard = new Dashboard(() => "Ctrl", delegate {}, delegate {}, delegate {}))
        {
            dashboard.SetStatus("录音中");
            dashboard.ShowMicName("test microphone");
            dashboard.RefreshView();
            foreach (System.Windows.Forms.Control c in dashboard.Controls)
                if (!dashboard.ClientRectangle.Contains(c.Bounds))
                    throw new Exception("dashboard control outside client area: " + c.Text);
        }
        using (var box = new TextBox())
        {
            Inline(box);
            SequentialSessions(box);
            box.PasswordChar = '*';
            IntPtr handle = box.Handle;
            Check(new InlineDraft(() => handle), "密码", true, InlineDraft.Result.Copy);
        }
        using (var box = new RichTextBox())
        {
            Inline(box);
            SequentialSessions(box);
            box.Text = "首行\n前后";
            box.Select(4, 0);
            IntPtr handle = box.Handle;
            var live = new InlineDraft(() => handle);
            Check(live, "初稿\n第二行", false, InlineDraft.Result.Applied);
            Check(live, "修正", true, InlineDraft.Result.Applied);
            if (box.Text != "首行\n前修正后") throw new Exception("rich edit line offsets");
        }
        Console.WriteLine("Delivery and inline drafts OK");
    }
}
