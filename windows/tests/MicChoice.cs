// ============================================================================
//  MicChoice.cs —— 麦克风按名持久选择 / 枚举 / 失联与重名拒录的合成检查
//
//  目标环境：C# 5 / .NET Framework 4.x / Windows，x64。
//  单独编译（无需 WinForms 引用）：
//      csc /target:exe /main:MicChoice /platform:x64 /optimize+
//          /langversion:5 /codepage:65001 /utf8output
//          /r:System.dll /r:System.Core.dll
//          windows\Microphone.cs windows\tests\MicChoice.cs
//  本文件是检查本体；外层命令行仅是编译运行包装，无任何外壳测试逻辑。
//
//  全程合成、零真录音、零真实设备打开：
//    * 设备枚举 / waveInOpen / 持久化读写全部经
//      Microphone.UseSyntheticDevicesForTests 注入的假源替换；
//    * 假 waveInOpen 恒返回 IntPtr.Zero（= 打开失败）：解析成功的用例在
//      waveInOpen 处确定性失败收场，真实 winmm 一次都不会被调用，
//      采集线程、缓冲投递、设备句柄一概不会建立；
//    * 拒录用例在解析阶段即抛出，连假 open 都不会被调用；
//    * 真实文件读写只发生在本检查自建的临时目录（storePath 注入），
//      绝不触碰 %LOCALAPPDATA%\inkvoice\mic-choice.txt 真实用户文件。
//
//  验证契约：
//    1. 纯解析（Microphone.ResolvePreferredDevice）：空名 → -1（WAVE_MAPPER
//       系统默认）；唯一命中 → 设备号；0 命中 → 失联拒录（Data["MicRefusal"]
//       ="lost"）；≥2 命中 → 重名拒录（"ambiguous"）；Ordinal 严格比对；
//       入参 Trim；null 设备表 / null 表项防御；默认永不因重名被拒。
//    2. 枚举与持久化（合成存取）：ListDevices 原样返回注入表；
//       SetPreferredDevice 未知 / 重名 / 超长名不落盘返回 false；Get 回读；
//       null / 空白清除回系统默认；假源异常一律吞掉不外抛。
//    3. Start 全链路（假 open）：首选名解析出的设备号原样送达 waveInOpen
//       （含系统默认 -1 / WAVE_MAPPER）；失联 / 重名在任何打开尝试之前
//       拒录（假 open 零调用）；打开失败消息携带「设备名」与 MMRESULT。
//    4. 真实文件存储（临时路径）：目录自动创建、Trim 落盘、回读一致
//       （按需读取即“进程重启”语义）、损坏文件（超长 / 控制字符 / 换行）
//       回退系统默认而不拒录、清除写空文件。
//
//  退出码：0 全部通过；1 断言失败。
// ============================================================================

using System;
using System.Collections.Generic;
using System.IO;

internal static class MicChoice
{
    // 真实文件用例的临时目录（finally 统一清理）。
    private static string _tempRoot;

    // ---------- 断言助手（与 tests\Silence.cs / Picker.cs 同风格） ----------

    private static void Check(bool valid, string label)
    {
        if (!valid) { throw new Exception(label); }
    }

    private static void Pass(string label)
    {
        Console.WriteLine("[PASS] " + label);
    }

    private static MicDevice Dev(int id, string name)
    {
        return new MicDevice(id, name);
    }

    private static MicDevice[] Devs(params MicDevice[] devices)
    {
        return devices;
    }

    // ------------------------------------------------------------------
    //  契约 1：纯解析（不触碰任何接缝，纯函数行为）。
    // ------------------------------------------------------------------

    // 断言按 preferred/devices 解析必须以 refusal（"lost"/"ambiguous"）拒录，
    // 并校验 Data 标记与消息内容；返回异常供额外检查。
    private static InvalidOperationException ExpectRefusal(
        string preferred, MicDevice[] devices, string refusal, string deviceName)
    {
        try
        {
            Microphone.ResolvePreferredDevice(preferred, devices);
        }
        catch (InvalidOperationException ex)
        {
            Check(string.Equals(ex.Data["MicRefusal"] as string, refusal, StringComparison.Ordinal),
                "MicRefusal 应为 " + refusal + "，实际 " + (ex.Data["MicRefusal"] ?? "(null)"));
            Check(string.Equals(ex.Data["MicDevice"] as string, deviceName, StringComparison.Ordinal),
                "MicDevice 应为 \"" + deviceName + "\"，实际 " + (ex.Data["MicDevice"] ?? "(null)"));
            Check(ex.Message != null && ex.Message.Contains(deviceName),
                "拒录消息应包含设备名 \"" + deviceName + "\"，实际：" + ex.Message);
            return ex;
        }
        throw new Exception("应当拒录（" + refusal + "）却没有抛出：preferred=\"" + preferred + "\"");
    }

    private static void StagePureResolver()
    {
        MicDevice[] table = Devs(Dev(0, "Mic A"), Dev(1, "Mic B"), Dev(2, "Mic C"));

        Check(Microphone.ResolvePreferredDevice(null, null) == -1,
            "null 首选名应解析为系统默认（-1 / WAVE_MAPPER）");
        Check(Microphone.ResolvePreferredDevice("", table) == -1,
            "空名应解析为系统默认（-1）");
        Check(Microphone.ResolvePreferredDevice("   ", table) == -1,
            "空白名应解析为系统默认（-1）");
        Check(Microphone.ResolvePreferredDevice("Mic A", table) == 0,
            "唯一命中应得设备号 0");
        Check(Microphone.ResolvePreferredDevice("Mic B", table) == 1,
            "唯一命中应得设备号 1");
        Check(Microphone.ResolvePreferredDevice("  Mic C  ", table) == 2,
            "首选名应先 Trim 再比对");

        ExpectRefusal("Mic D", table, "lost", "Mic D");          // 失联：不在表中
        ExpectRefusal("mic b", table, "lost", "mic b");          // Ordinal：大小写不同不算命中
        ExpectRefusal("Mic A", null, "lost", "Mic A");           // null 设备表防御
        ExpectRefusal("Mic B",
            Devs(Dev(0, "Mic B"), Dev(1, "Mic A"), Dev(2, "Mic B")),
            "ambiguous", "Mic B");                                // 重名：两台同命
        ExpectRefusal("Twin",
            Devs(Dev(0, "Twin"), Dev(5, "Twin"), Dev(9, "Twin")),
            "ambiguous", "Twin");                                 // 三台同命同样拒录

        // 默认（空名）永不因重名 / 空表被拒。
        Check(Microphone.ResolvePreferredDevice("", Devs(Dev(0, "T"), Dev(1, "T"))) == -1,
            "默认选择不应因设备重名被拒");
        Check(Microphone.ResolvePreferredDevice(null, new MicDevice[0]) == -1,
            "空设备表 + 默认应得 -1");
        Check(Microphone.ResolvePreferredDevice("B", Devs(null, Dev(1, "B"), null)) == 1,
            "null 设备项应被跳过");

        // MicDevice 形状：名称 Trim、null → 空串。
        MicDevice yeti = new MicDevice(7, "  Yeti  ");
        Check(yeti.Id == 7 && yeti.Name == "Yeti", "MicDevice 构造应 Trim 设备名");
        Check(new MicDevice(3, null).Name.Length == 0, "MicDevice null 名称应为空串");

        Pass("纯解析：默认/唯一命中/失联/重名/Ordinal/Trim/防御共 16 项");
    }

    // ------------------------------------------------------------------
    //  契约 2：枚举与持久化（合成存取，内存假源）。
    // ------------------------------------------------------------------

    private sealed class MemoryStore
    {
        public string Value = "";
    }

    private static void StageSyntheticStore()
    {
        MemoryStore store = new MemoryStore();
        Microphone.UseSyntheticDevicesForTests(
            () => Devs(Dev(0, "Mic A"), Dev(1, "Mic B")),
            null,
            () => store.Value,
            value => { store.Value = value; return true; },
            null);

        Check(Microphone.GetPreferredDevice().Length == 0, "空存储应读作系统默认");
        MicDevice[] listed = Microphone.ListDevices();
        Check(listed != null && listed.Length == 2, "ListDevices 应返回注入的 2 台设备");
        Check(listed[0].Id == 0 && listed[0].Name == "Mic A"
            && listed[1].Id == 1 && listed[1].Name == "Mic B",
            "ListDevices 应按注入顺序返回 id 与名称");

        Check(Microphone.SetPreferredDevice("Mic B"), "唯一命中应保存成功");
        Check(store.Value == "Mic B", "保存应写入存储");
        Check(Microphone.GetPreferredDevice() == "Mic B", "保存后应能回读");

        Check(Microphone.SetPreferredDevice(null), "null 应清除选择");
        Check(store.Value.Length == 0 && Microphone.GetPreferredDevice().Length == 0,
            "清除后应回系统默认");

        Check(Microphone.SetPreferredDevice("  Mic A "), "名称应 Trim 后保存");
        Check(store.Value == "Mic A", "落盘值应为 Trim 后名称");
        Check(Microphone.GetPreferredDevice() == "Mic A", "Trim 保存后应能回读");

        Check(!Microphone.SetPreferredDevice("NoSuch"), "未知名称应拒绝保存");
        Check(store.Value == "Mic A" && Microphone.GetPreferredDevice() == "Mic A",
            "拒绝保存不得改动存储");

        Check(!Microphone.SetPreferredDevice(new string('X', 40)), "超长名称应拒绝保存");
        Check(store.Value == "Mic A", "超长拒绝不得改动存储");

        // 空设备表：任何名称都无处安放。
        Microphone.UseSyntheticDevicesForTests(
            () => new MicDevice[0],
            null,
            () => store.Value,
            null,
            null);
        Check(Microphone.ListDevices() != null && Microphone.ListDevices().Length == 0,
            "空设备表枚举应为空数组");
        Check(!Microphone.SetPreferredDevice("Mic A"), "空设备表应拒绝保存");
        Check(store.Value == "Mic A", "空表拒绝不得改动存储");

        // 重名设备：保存即拒绝；唯一名正常保存。
        Microphone.UseSyntheticDevicesForTests(
            () => Devs(Dev(0, "Twin"), Dev(1, "Twin"), Dev(2, "Solo")),
            null,
            () => store.Value,
            value => { store.Value = value; return true; },
            null);
        Check(!Microphone.SetPreferredDevice("Twin"), "重名应拒绝保存");
        Check(store.Value == "Mic A", "重名拒绝不得改动存储");
        Check(Microphone.SetPreferredDevice("Solo"), "唯一名应保存成功");
        Check(store.Value == "Solo", "唯一名应落盘");

        // 枚举假源异常 / 返回 null：ListDevices 绝不外抛。
        Microphone.UseSyntheticDevicesForTests(
            () => { throw new InvalidOperationException("fake enumerate boom"); },
            null, () => store.Value, null, null);
        Check(Microphone.ListDevices() != null && Microphone.ListDevices().Length == 0,
            "枚举源异常应吞掉并返回空表");
        Check(!Microphone.SetPreferredDevice("Solo"), "枚举失败时保存应返回 false");
        Check(Microphone.GetPreferredDevice() == "Solo", "枚举失败不影响回读");

        // 全链解析（ResolvePreferredCaptureDevice = load + enumerate + 纯解析）。
        Microphone.UseSyntheticDevicesForTests(
            () => Devs(Dev(0, "Mic A"), Dev(1, "Mic B")), null, () => "Mic B", null, null);
        Check(Microphone.ResolvePreferredCaptureDevice() == 1, "全链解析应得设备号 1");

        Microphone.UseSyntheticDevicesForTests(
            () => Devs(Dev(0, "Mic A"), Dev(1, "Mic B")), null, () => null, null, null);
        Check(Microphone.ResolvePreferredCaptureDevice() == -1, "null 存储全链应得系统默认");

        Microphone.UseSyntheticDevicesForTests(
            () => Devs(Dev(0, "Mic A"), Dev(1, "Mic B")), null, () => "   ", null, null);
        Check(Microphone.ResolvePreferredCaptureDevice() == -1, "空白存储全链应得系统默认");

        // 枚举假源返回 null：视作空表 → 失联拒录（不崩）。
        Microphone.UseSyntheticDevicesForTests(
            () => null, null, () => "Mic B", null, null);
        try
        {
            Microphone.ResolvePreferredCaptureDevice();
            Check(false, "null 枚举 + 有名存储应失联拒录");
        }
        catch (InvalidOperationException ex)
        {
            Check(string.Equals(ex.Data["MicRefusal"] as string, "lost", StringComparison.Ordinal),
                "null 枚举应走 lost 拒录");
        }

        // 读取假源异常 → 系统默认（绝不外抛）。
        Microphone.UseSyntheticDevicesForTests(
            () => Devs(Dev(0, "Mic A")), null,
            () => { throw new IOException("fake read boom"); }, null, null);
        Check(Microphone.GetPreferredDevice().Length == 0, "读取源异常应回系统默认");
        Check(Microphone.ResolvePreferredCaptureDevice() == -1, "读取源异常全链应得系统默认");

        // 保存假源异常 → false（选择未持久化）。
        Microphone.UseSyntheticDevicesForTests(
            () => Devs(Dev(0, "Mic A")), null, () => "Mic A",
            value => { throw new IOException("fake write boom"); }, null);
        Check(!Microphone.SetPreferredDevice("Mic A"), "写入源异常应返回 false");

        Pass("合成枚举/存取：列举、保存校验、回读、清除、异常防御共 20 项");
    }

    // ------------------------------------------------------------------
    //  契约 3：Start 全链路（假 open 恒失败；真实 winmm 零调用）。
    // ------------------------------------------------------------------

    private static void StageStartWiring()
    {
        List<int> openRequests = new List<int>();
        MemoryStore store = new MemoryStore();

        Microphone.UseSyntheticDevicesForTests(
            () => Devs(Dev(0, "Mic A"), Dev(1, "Mic B")),
            deviceId => { openRequests.Add(deviceId); return IntPtr.Zero; },
            () => store.Value,
            value => { store.Value = value; return true; },
            null);

        // --- 显式选择：解析出的设备号原样送达 waveInOpen ---

        openRequests.Clear();
        store.Value = "Mic B";
        using (Microphone mic = new Microphone())
        {
            InvalidOperationException openFailure = null;
            try { mic.Start(); }
            catch (InvalidOperationException ex) { openFailure = ex; }
            Check(openFailure != null, "假 open 恒失败，Start 应以打开失败收场（而非拒录）");
            Check(openFailure.Data["MicRefusal"] == null, "解析成功后不应出现拒录标记");
            Check(openFailure.Message != null && openFailure.Message.Contains("「Mic B」"),
                "打开失败消息应携带设备名「Mic B」，实际：" + openFailure.Message);
            Check(openFailure.Message != null && openFailure.Message.Contains("MMRESULT=32"),
                "假 open 失败应映射为 MMRESULT=32，实际：" + openFailure.Message);
        }
        Check(openRequests.Count > 0, "设备号必须送达 waveInOpen（假 open 被请求）");
        for (int i = 0; i < openRequests.Count; i++)
        {
            Check(openRequests[i] == 1,
                "waveInOpen 应请求设备号 1（Mic B），实际 " + openRequests[i]);
        }
        Pass("Start 全链：首选 \"Mic B\" → waveInOpen(设备号 1)，失败消息含设备名");

        // --- 系统默认：WAVE_MAPPER（-1）送达 waveInOpen ---

        openRequests.Clear();
        store.Value = "";
        using (Microphone mic = new Microphone())
        {
            InvalidOperationException openFailure = null;
            try { mic.Start(); }
            catch (InvalidOperationException ex) { openFailure = ex; }
            Check(openFailure != null, "假 open 恒失败，Start 应以打开失败收场（默认设备）");
            Check(openFailure.Data["MicRefusal"] == null, "默认选择不应出现拒录标记");
        }
        Check(openRequests.Count > 0, "默认设备也必须送达 waveInOpen");
        for (int i = 0; i < openRequests.Count; i++)
        {
            Check(openRequests[i] == -1,
                "系统默认应请求 WAVE_MAPPER（-1），实际 " + openRequests[i]);
        }
        Pass("Start 全链：空选择 → waveInOpen(WAVE_MAPPER=-1)");

        // --- 失联：任何打开尝试之前拒录 ---

        openRequests.Clear();
        store.Value = "Ghost";
        using (Microphone mic = new Microphone())
        {
            InvalidOperationException refusal = null;
            try { mic.Start(); }
            catch (InvalidOperationException ex) { refusal = ex; }
            Check(refusal != null, "失联必须拒录");
            Check(string.Equals(refusal.Data["MicRefusal"] as string, "lost", StringComparison.Ordinal),
                "失联拒录标记应为 lost");
            Check(string.Equals(refusal.Data["MicDevice"] as string, "Ghost", StringComparison.Ordinal),
                "失联拒录应记录设备名 Ghost");
            Check(refusal.Message != null && refusal.Message.Contains("Ghost"),
                "失联消息应含设备名，实际：" + refusal.Message);
        }
        Check(openRequests.Count == 0, "失联拒录必须发生在任何 waveInOpen 之前");
        Pass("失联拒录：Start 在打开前抛出，waveInOpen 零调用");

        // --- 重名：任何打开尝试之前拒录 ---

        openRequests.Clear();
        Microphone.UseSyntheticDevicesForTests(
            () => Devs(Dev(0, "Twin"), Dev(1, "Mic A"), Dev(2, "Twin")),
            deviceId => { openRequests.Add(deviceId); return IntPtr.Zero; },
            () => "Twin",
            null,
            null);
        using (Microphone mic = new Microphone())
        {
            InvalidOperationException refusal = null;
            try { mic.Start(); }
            catch (InvalidOperationException ex) { refusal = ex; }
            Check(refusal != null, "重名必须拒录");
            Check(string.Equals(refusal.Data["MicRefusal"] as string, "ambiguous", StringComparison.Ordinal),
                "重名拒录标记应为 ambiguous");
            Check(string.Equals(refusal.Data["MicDevice"] as string, "Twin", StringComparison.Ordinal),
                "重名拒录应记录设备名 Twin");
        }
        Check(openRequests.Count == 0, "重名拒录必须发生在任何 waveInOpen 之前");
        Pass("重名拒录：Start 在打开前抛出，waveInOpen 零调用");
    }

    // ------------------------------------------------------------------
    //  契约 4：真实文件存储（临时路径注入；绝不触碰用户真实存储文件）。
    // ------------------------------------------------------------------

    private static void StageRealFileStore()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(),
            "micchoice-" + Guid.NewGuid().ToString("N"));
        string storeDir = Path.Combine(_tempRoot, "sub");   // 故意不存在：验证自动建目录
        string storeFile = Path.Combine(storeDir, "mic-choice.txt");
        Check(!Directory.Exists(storeDir), "临时子目录初始应不存在");

        Microphone.UseSyntheticDevicesForTests(
            () => Devs(Dev(0, "Mic A"), Dev(1, "Mic B")),
            null, null, null, storeFile);

        Check(Microphone.GetPreferredDevice().Length == 0, "文件不存在应读作系统默认");
        Check(Microphone.SetPreferredDevice("Mic B"), "真实文件保存应成功");
        Check(Directory.Exists(storeDir), "保存应自动创建存储目录");
        Check(File.Exists(storeFile), "保存应创建存储文件");
        Check(File.ReadAllText(storeFile).Trim() == "Mic B", "落盘内容应为设备名");
        Check(Microphone.GetPreferredDevice() == "Mic B", "落盘后应能回读");
        // load 为按需读取：再次读取同一文件即“进程重启后恢复选择”的语义。
        Check(Microphone.ResolvePreferredCaptureDevice() == 1, "重启后全链解析仍得设备号 1");

        // 损坏存储（超长）→ 系统默认，绝不拒录、绝不外抛。
        File.WriteAllText(storeFile, new string('X', 40));
        Check(Microphone.GetPreferredDevice().Length == 0, "超长存储应视为损坏回系统默认");
        Check(Microphone.ResolvePreferredCaptureDevice() == -1,
            "损坏存储应回系统默认而非拒录（拒录仅针对真实失联）");

        // 损坏存储（控制字符）→ 系统默认。
        File.WriteAllText(storeFile, "Bad\u0001Mic");
        Check(Microphone.GetPreferredDevice().Length == 0, "含控制字符的存储应回系统默认");

        // 换行同样是控制字符：消毒为损坏。
        File.WriteAllText(storeFile, "Mic A\nMic B");
        Check(Microphone.GetPreferredDevice().Length == 0, "含换行的存储应视为损坏");

        // 两端空白 → Trim。
        File.WriteAllText(storeFile, "  Mic A  ");
        Check(Microphone.GetPreferredDevice() == "Mic A", "读取应 Trim 两端空白");

        // 清除 → 空文件 → 系统默认。
        Check(Microphone.SetPreferredDevice(""), "清除应成功");
        Check(File.ReadAllText(storeFile).Length == 0, "清除应写入空文件");
        Check(Microphone.GetPreferredDevice().Length == 0, "清除后应回系统默认");

        Pass("真实文件存储：建目录、落盘、回读、损坏回退、清除写空共 12 项");
    }

    // ------------------------------------------------------------------
    //  入口。
    // ------------------------------------------------------------------

    public static int Main()
    {
        try
        {
            StagePureResolver();
            StageSyntheticStore();
            StageStartWiring();
            StageRealFileStore();
            Console.WriteLine("MicChoice OK");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("MicChoice FAILED: " + ex.GetType().FullName + ": " + ex.Message);
            Console.Error.WriteLine(ex.StackTrace);
            Exception inner = ex.InnerException;
            while (inner != null)
            {
                Console.Error.WriteLine("CAUSE: " + inner.GetType().FullName + ": " + inner.Message);
                inner = inner.InnerException;
            }
            return 1;
        }
        finally
        {
            // 还原真实行为（生产路径恒为 null），并清理临时目录；
            // 绝不触碰用户真实存储文件。
            Microphone.UseSyntheticDevicesForTests(null, null, null, null, null);
            if (_tempRoot != null)
            {
                try
                {
                    if (Directory.Exists(_tempRoot)) { Directory.Delete(_tempRoot, true); }
                }
                catch (Exception) { }
            }
        }
    }
}
