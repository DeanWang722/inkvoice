// ============================================================================
//  Microphone.cs —— WinMM (waveIn*) 麦克风录音封装
//
//  目标环境：C# 5 / .NET Framework 4.8 / Windows（P/Invoke winmm.dll），x64。
//  类型为全局类型（无命名空间）：public sealed class Microphone : IDisposable。
//
//  用法：
//      using (Microphone mic = new Microphone())
//      {
//          mic.Start();
//          // ... 说话 ...（最长 5 分钟，到上限自动停止采集）
//          byte[] wav = mic.Stop();   // 16kHz / 单声道 / 16-bit PCM 的完整 WAV
//      }
//
//  实现要点：
//    * waveInOpen(WAVE_MAPPER, 协商 PCM16 格式, CALLBACK_EVENT) + 34×30ms 缓冲池
//      （约 1.02 秒排队）；内部单个后台线程轮询已完成缓冲（WHDR_DONE），按提交顺序（FIFO 游标）
//      收回并重新投递，避免跨环回绕（如 33→0）时同批完成的缓冲乱序。
//    * 不使用 CALLBACK_FUNCTION，规避“回调内禁止调用系统函数”的文档限制，
//      也不存在委托被 GC 回收的经典问题。
//    * SetStreamSink(Action<byte[]>)：录音期间把每块设备 PCM 增量转成
//      16kHz/单声道/16-bit PCM 直发回调（整数相位与 BuildCaptureWav 同式、
//      跨块连续无漂移）；回调在采集泵线程内执行，接收方自行保证线程安全；
//      null 解除挂接，Stop() 返回（采集泵已退出）后解除即不重不漏。
//    * 采集字节数硬上限按设备字节率 × 300 秒计算，输出统一转为 16kHz/单声道；
//      达到上限后内部线程自动 waveInReset 停住设备，之后 Stop() 仍可正常取回。
//    * Level 返回最近一块 PCM16 的线性峰值（0..1）；距上次取回数据超过 300ms
//      （设备停更或已达上限）时读 0，避免 UI 电平卡在旧值。
//    * Rhythm / Accent 返回音节起音分析出的节奏 / 重音强度（0..1）：每块
//      PCM16 无分配单遍计算 RMS 与峰值，RMS 对慢速包络的陡升判定音节起音，
//      由起音间隔的语速带与规律度更新 Rhythm、由起音对包络的能量对比更新
//      Accent；无声块按时间常数衰减（静音衰减），与 Level 相同距上次取回
//      数据超过 300ms 读 0；分析只读样本，音频内容不受影响。
//    * 静态 HasSpeech(wav) 判定 Stop() 返回的 WAV 是否含语音：20ms 分帧、
//      帧内去直流算 RMS，起始帧过 ≈-48dBFS 门槛起段，段内后续帧只需过更
//      低的保持门（滞回），连续 4 帧且至少 3 帧达起始门槛才判有声——静
//      音/弱噪止于门槛之下，单击等瞬态撑不满连续段，短促轻声的帧间强弱
//      起伏不至断链丢失；DoFinish 提交识别前调用，无声按 silence 收场不
//      上传。
//    * 释放顺序（StopCore）：停止投递 -> 退出内部线程 -> waveInReset -> 等待
//      全部 WHDR_DONE -> 取回尾部数据 -> 逐个 unprepare（对 STILLPLAYING 重试）
//      -> waveInClose -> FreeHGlobal。等待超时由后台任务继续清理，驱动仍持有
//      的缓冲和通知事件继续保留。
//    * 设备按名持久选择（供托盘调用）：全局类型 MicDevice（Id / Name）+
//      静态 ListDevices / GetPreferredDevice / SetPreferredDevice；选择持久
//      化在 %LOCALAPPDATA%\inkvoice\mic-choice.txt（一行 Trim 后的设备名，
//      空 = 系统默认 WAVE_MAPPER）。Start() 在分配任何资源前先解析首选名：
//      空选择 → WAVE_MAPPER；唯一命中 → 打开该设备号；0 命中（设备失联）
//      或 ≥2 命中（同名无法区分）→ 拒录（InvalidOperationException，
//      Data["MicRefusal"]="lost"/"ambiguous"，Data["MicDevice"]=设备名），
//      绝不静默改用其他设备。SetPreferredDevice 落盘前同样校验（未知 /
//      重名返回 false 不落盘）。合成测试接缝 UseSyntheticDevicesForTests
//      （internal）可注入假枚举 / 假 waveInOpen / 假存取与临时存储路径，
//      tests\MicChoice.cs 借此全程不调用真实 winmm、不做任何真实录音。
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// WinMM 麦克风录音：Start() 开始采集，Stop() 停止并返回 16kHz/单声道/16-bit
/// PCM 的 WAV 文件字节。单次录音最长 5 分钟。
/// </summary>
public sealed class Microphone : IDisposable
{
    // ---------- PCM / WAV 参数 ----------
    private const int SampleRate = 16000;                                  // 16 kHz
    private const int ChannelCount = 1;                                    // 单声道
    private const int BitsPerSample = 16;                                  // 16-bit
    private const int BlockAlign = ChannelCount * (BitsPerSample / 8);     // 2 字节/帧
    private const int BytesPerSecond = SampleRate * BlockAlign;            // 32000 B/s

    // ---------- 录音上限：5 分钟 ----------
    private const int MaxRecordSeconds = 300;

    // ---------- 采集缓冲池：30ms × 34 = 1.02 秒排队（至少 1 秒，总时长不变） ----------
    private const int BufferMillis = 30;
    private const int MinQueuedMillis = 1000;
    private const int BufferCount = (MinQueuedMillis + BufferMillis - 1) / BufferMillis; // 34
    private const int DriverWaitMs = 500;
    private static readonly WAVEFORMATEX[] CaptureFormats =
    {
        CreateWaveFormat(16000, 1), CreateWaveFormat(48000, 1),
        CreateWaveFormat(48000, 2), CreateWaveFormat(44100, 1),
        CreateWaveFormat(44100, 2), CreateWaveFormat(16000, 2),
        CreateWaveFormat(8000, 1)
    };

    // ---------- WinMM 常量 ----------
    private const int MmsyserrNoerror = 0;          // MMSYSERR_NOERROR
    private const int WaverrStillplaying = 33;      // WAVERR_STILLPLAYING
    private const int WaveerrBadformat = 32;        // WAVERR_BADFORMAT（合成 open 拦截的失败码）
    private const int WaveFormatPcm = 1;            // WAVE_FORMAT_PCM
    private const int WaveMapperDeviceId = -1;      // WAVE_MAPPER
    private const uint CallbackEvent = 0x00050000;  // CALLBACK_EVENT
    private const uint WhdrDone = 0x00000001;       // WHDR_DONE

    // ---------- 生命周期状态 ----------
    private const int StateIdle = 0;                // 未在录音
    private const int StateRecording = 1;           // 录音中
    private const int StateDisposed = 2;            // 已释放

    // ---------- 电平新鲜度 ----------
    private const int LevelStaleMillis = 300;      // 超过此时长未取回新 PCM，Level 读 0

    // ---------- 节奏 / 重音分析（Rhythm / Accent，0..1） ----------
    //  数据源：每块 PCM16 无分配单遍算出的 RMS 与峰值；RMS 对慢速包络（上
    //  升快跟、下降慢落）的陡升判定“音节起音”，由相邻起音间隔的语速带与
    //  规律度更新节奏，由起音对包络的能量对比更新重音；无声块按时间常数
    //  指数衰减（静音衰减），停顿超限则节奏链重置。全部为标量常量与字段
    //  运算，逐块零分配。
    private const float RmsGate = 0.002f;            // RMS 噪声门 ≈ -54dBFS：门下视为静音
    private const double EnvUpTauMs = 90.0;         // 包络上升时间常数（毫秒）：快跟
    private const double EnvDnTauMs = 350.0;        // 包络下降时间常数（毫秒）：慢落
    private const float OnsetRatio = 1.35f;         // 起音判定：块 RMS 须达包络的 1.35 倍
    private const int OnsetMinGapMs = 110;          // 起音最小间隔（毫秒）：拒爆破音双触发
    private const int OnsetMaxGapMs = 900;          // 起音间隔上限（毫秒）：超过视为停顿，节奏链重置
    private const float TempoFullMs = 180f;         // 起音间隔满分上界（毫秒）：110–180ms 记满分
    private const float TempoZeroMs = 750f;         // 起音间隔零分点（毫秒）：180–750ms 线性下降
    private const float OnsetMeanAlpha = 0.35f;     // 起音间隔均值 EWMA 系数
    private const float OnsetDevFull = 0.5f;        // 间隔相对偏差 ≥ 50% 视为完全无规律
    private const float OnsetConfident = 4f;        // 连续第 4 个间隔起节奏满置信
    private const double RhythmVoicedTauMs = 500.0; // 有声无起音：节奏衰减时间常数（毫秒）
    private const double RhythmSilentTauMs = 350.0; // 静音：节奏衰减时间常数（毫秒）
    private const double AccentVoicedTauMs = 200.0; // 有声无起音：重音衰减时间常数（毫秒）
    private const double AccentSilentTauMs = 140.0; // 静音：重音衰减时间常数（毫秒）
    private const float AccentContrastFloor = 1.2f; // 起音对比（RMS/包络）低于此无重音
    private const float AccentContrastSpan = 1.8f;   // 对比达到 floor+span 时重音满值
    private const float DecayEpsilon = 0.004f;       // 衰减尾归零阈值：静音精确 0，免 HUD 残影

    // ---------- 语音存在性检测（HasSpeech：提交前过滤静音 / 弱噪 / 单击） ----------
    //  20ms 一帧，帧内去直流（方差 = 平方均值 - 均值平方）算 RMS。带保持门
    //  的滞回判定：起始帧须过 SpeechRmsGate 起段，段内后续帧只要不低于更低
    //  的 SpeechHoldGate 即不断链，连续 SpeechMinFrames 帧且其中至少
    //  SpeechStrongFrames 帧达起始门槛才判有声——静音/弱噪止于门槛之下，
    //  单击等瞬态撑不满连续段，短促轻声的帧间强弱起伏不至断链丢失。
    private const int SpeechFrameMs = 20;                                       // 分析帧长（毫秒）
    private const int SpeechFrameSamples = SampleRate * SpeechFrameMs / 1000;  // 320 样本
    private const int SpeechFrameBytes = SpeechFrameSamples * BlockAlign;      // 640 字节
    private const float SpeechRmsGate = 0.0035f;   // 起始门槛约 -49 dBFS
    private const float SpeechHoldGate = 0.0016f; // 保持门 ≈ -56dBFS：起段后弱帧续段不断链（滞回）
    private const int SpeechMinFrames = 4;         // 连续 4 帧（80ms）成段才判语音：单击瞬态不足
    private const int SpeechStrongFrames = 3;      // 段内至少 3 帧达起始门槛：防纯保持门弱能量成段

    private static readonly uint HeaderSize = (uint)Marshal.SizeOf(typeof(WAVEHDR));
    private static readonly int HeaderBytesRecordedOffset = Marshal.OffsetOf(typeof(WAVEHDR), "dwBytesRecorded").ToInt32();
    private static readonly int HeaderFlagsOffset = Marshal.OffsetOf(typeof(WAVEHDR), "dwFlags").ToInt32();

    private readonly object _lifecycleLock = new object();   // 串行化 Start/Stop/Dispose
    private readonly object _sync = new object();            // 保护数据与缓冲状态

    private readonly IntPtr[] _headers = new IntPtr[BufferCount];   // WAVEHDR 非托管内存
    private readonly IntPtr[] _buffers = new IntPtr[BufferCount];   // PCM 非托管内存
    private readonly bool[] _prepared = new bool[BufferCount];      // 已 prepare 且未 unprepare
    private readonly bool[] _inDriver = new bool[BufferCount];      // 仍在设备队列中流转
    private byte[] _copyScratch;
    private int _actualSampleRate;
    private int _actualChannels;
    private int _blockAlign;
    private int _bytesPerSecond;
    private int _bufferSize;
    private long _maxDataBytes;

    private volatile int _state;
    private volatile bool _capturing;      // 是否继续向设备投递缓冲
    private IntPtr _handle;                // HWAVEIN
    private EventWaitHandle _doneEvent;    // winmm 缓冲完成通知（自动复位）
    private ManualResetEvent _stopEvent;   // 通知内部线程退出
    private Thread _worker;
    private Task<byte[]> _cleanup;         // 结束前独占本轮录音资源
    private bool _doneEventRetained;      // 驱动持有事件期间保留底层句柄
    private MemoryStream _data;            // 已采集 PCM 数据
    private long _totalBytes;              // 已采集字节数（不超过 _maxDataBytes）
    private int _drainCursor;              // FIFO 游标：最旧的尚未收回槽位（含已退出流通的孔洞）
    private volatile float _level;         // 最近一块 PCM16 的线性峰值（0..1）
    private volatile int _levelTick;       // 最近一次更新 _level 的时刻（Environment.TickCount）
    private volatile float _rhythm;        // 节奏估计（0..1）：起音间隔的语速带 × 规律度
    private volatile int _rhythmTick;      // 最近一次更新 _rhythm 的时刻
    private volatile float _accent;        // 重音估计（0..1）：起音对包络的能量对比
    private volatile int _accentTick;      // 最近一次更新 _accent 的时刻
    private float _envRms;                 // 慢速 RMS 包络（仅 _sync 内触碰）
    private int _lastOnsetMs;              // 最近起音的块起点（毫秒），-1 = 尚无
    private float _onsetMeanMs;            // 起音间隔均值（EWMA，毫秒）
    private int _onsetChain;               // 节奏链内连续起音计数（置信度爬升）
    private volatile Action<byte[]> _sink; // 流式接收方（采集泵读、外部线程写）
    private long _streamInFrames;          // 流式累计输入帧数（仅 _sync 内）
    private long _streamOutFrames;         // 流式累计输出帧数（仅 _sync 内）
    private int _streamLastSample;          // 上一块末帧单声道样本（跨块插值）
    private MemoryStream _streamBuf;        // 流式输出复用缓冲（仅 _sync 内）

    /// <summary>
    /// 最近一次取回的 PCM16 数据块的线性峰值（0..1，1 对应 16-bit 满量程）。
    /// 由 CopyRecorded 更新并 volatile 发布；距上次更新超过 300ms（数据停更）
    /// 时返回 0，避免电平卡在旧值；Start / Stop 时重置为 0。
    /// </summary>
    public float Level
    {
        get
        {
            if (_state != StateRecording) { return 0f; }
            int age = unchecked(Environment.TickCount - _levelTick);
            if (age < 0 || age > LevelStaleMillis) { return 0f; }   // 停更 / 未初始化 / 回绕异常
            return _level;
        }
    }

    /// <summary>
    /// 最近一块分析出的节奏估计（0..1）：音节起音间隔落在自然语速带且间隔
    /// 规律时升高，无声块按时间常数衰减（静音衰减）；与 Level 相同，距上
    /// 次取回数据超过 300ms（设备停更或已达上限）时读 0，Start / Stop 时
    /// 重置为 0。
    /// </summary>
    public float Rhythm
    {
        get
        {
            if (_state != StateRecording) { return 0f; }
            int age = unchecked(Environment.TickCount - _rhythmTick);
            if (age < 0 || age > LevelStaleMillis) { return 0f; }
            return _rhythm;
        }
    }

    /// <summary>
    /// 最近一块分析出的重音估计（0..1）：音节起音对慢速包络的能量对比越强
    /// （咬字越重）越高，无声块按时间常数衰减（静音衰减）；与 Level 相同，
    /// 距上次取回数据超过 300ms（设备停更或已达上限）时读 0，Start / Stop
    /// 时重置为 0。
    /// </summary>
    public float Accent
    {
        get
        {
            if (_state != StateRecording) { return 0f; }
            int age = unchecked(Environment.TickCount - _accentTick);
            if (age < 0 || age > LevelStaleMillis) { return 0f; }
            return _accent;
        }
    }

    // ==================================================================
    //  设备按名持久选择（供托盘调用；合成接缝见 UseSyntheticDevicesForTests）
    // ==================================================================

    /// <summary>winmm 设备名缓冲上限（MAXPNAMELEN）：存储超出视为损坏。</summary>
    private const int MaxDeviceNameChars = 32;

    /// <summary>
    /// 设备名持久化文件：LocalAppData\inkvoice\mic-choice.txt（一行 Trim 后
    /// 的设备名，空 = 系统默认）。与 theme.txt / ink-mode.txt 同目录同口径。
    /// </summary>
    private static readonly string PreferredDeviceFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "inkvoice", "mic-choice.txt");

    // 合成测试接缝（null = 真实 winmm / 真实磁盘）；仅测试进程内经
    // UseSyntheticDevicesForTests 设置，生产路径恒为 null。
    private static Func<MicDevice[]> _enumerateDevicesForTests;
    private static Func<int, IntPtr> _openDeviceForTests;
    private static Func<string> _loadPreferredForTests;
    private static Func<string, bool> _savePreferredForTests;
    private static string _storePathForTests;

    /// <summary>
    /// 注入合成设备源（仅合成测试使用，主会话/托盘永不调用）：
    /// enumerate 替换设备枚举；open 拦截 waveInOpen（入参为请求的设备号，
    /// 返回 IntPtr.Zero = 模拟打开失败——真实 winmm 一次都不会被调用）；
    /// load / save 替换持久化读写；storePath 把真实文件读写定向到临时路径。
    /// 全部传 null 即恢复真实行为。任何组合都不会开启真实设备或开始录音。
    /// </summary>
    internal static void UseSyntheticDevicesForTests(
        Func<MicDevice[]> enumerateDevices,
        Func<int, IntPtr> openDevice,
        Func<string> loadPreferred,
        Func<string, bool> savePreferred,
        string storePath)
    {
        _enumerateDevicesForTests = enumerateDevices;
        _openDeviceForTests = openDevice;
        _loadPreferredForTests = loadPreferred;
        _savePreferredForTests = savePreferred;
        _storePathForTests = storePath;
    }

    /// <summary>
    /// 列举当前可用录音设备（waveIn 设备号升序）。任何失败都不抛异常，
    /// 返回已收集到的部分（可能为空数组）。托盘菜单据此生成候选项；
    /// 系统默认设备不在此列表中（以 GetPreferredDevice()=="" 表示）。
    /// </summary>
    public static MicDevice[] ListDevices()
    {
        return EnumerateCaptureDevices();
    }

    /// <summary>
    /// 当前持久选择的设备名（Trim 后；"" = 跟随系统默认设备）。读取失败或
    /// 存储损坏（超长 / 含控制字符）一律按 "" 处理，绝不抛异常。
    /// </summary>
    public static string GetPreferredDevice()
    {
        return LoadPreferredDeviceName();
    }

    /// <summary>
    /// 按名持久选择录音设备。name 为 null / 空白 = 清除选择、回到系统默认。
    /// 非空时按当前设备表校验：名字必须恰好唯一存在（未知或重名返回 false
    /// 且不落盘，避免保存一个永远无法解析的选择）；超长名同样拒绝。
    /// 校验通过并成功落盘返回 true（写盘 IO 失败返回 false）。
    /// </summary>
    public static bool SetPreferredDevice(string name)
    {
        string trimmed = name == null ? "" : name.Trim();
        if (trimmed.Length > MaxDeviceNameChars) { return false; }
        if (trimmed.Length > 0)
        {
            if (CountExactName(trimmed, EnumerateCaptureDevices()) != 1) { return false; }
        }
        return SavePreferredDeviceName(trimmed);
    }

    /// <summary>
    /// 解析当前持久选择到 waveIn 设备号（Start 的拒录判定入口）：
    /// "" → -1（WAVE_MAPPER，系统默认）；唯一命中 → 该设备号；0 命中（失联）
    /// 或 ≥2 命中（重名）→ 抛 InvalidOperationException（Data["MicRefusal"]
    /// ="lost"/"ambiguous"、Data["MicDevice"]=设备名），绝不静默回退。
    /// </summary>
    internal static int ResolvePreferredCaptureDevice()
    {
        string name;
        return ResolvePreferredCaptureDevice(out name);
    }

    private static int ResolvePreferredCaptureDevice(out string name)
    {
        name = LoadPreferredDeviceName();
        return name.Length == 0 ? WaveMapperDeviceId : ResolvePreferredDevice(name, EnumerateCaptureDevices());
    }

    // 纯解析（合成测试直接覆盖）：preferredName 空白 → 系统默认（-1）；
    // 设备名严格 Ordinal 全等比对（枚举侧已 Trim）。
    internal static int ResolvePreferredDevice(string preferredName, MicDevice[] devices)
    {
        string name = preferredName == null ? "" : preferredName.Trim();
        if (name.Length == 0) { return WaveMapperDeviceId; }

        int found = -1;
        int hits = 0;
        if (devices != null)
        {
            for (int i = 0; i < devices.Length; i++)
            {
                if (devices[i] == null) { continue; }
                if (string.Equals(devices[i].Name, name, StringComparison.Ordinal))
                {
                    hits++;
                    found = devices[i].Id;
                }
            }
        }
        if (hits == 0)
        {
            throw MicRefusal("lost", name,
                "已拒录：所选麦克风「" + name + "」当前不在系统中（可能已拔出或被禁用）。"
                + "请在托盘重新选择设备，或改回系统默认。");
        }
        if (hits > 1)
        {
            throw MicRefusal("ambiguous", name,
                "已拒录：检测到 " + hits + " 台名为「" + name + "」的麦克风，按名称无法区分。"
                + "请改回系统默认设备，或在系统设置中重命名设备。");
        }
        return found;
    }

    private static int CountExactName(string name, MicDevice[] devices)
    {
        int hits = 0;
        if (devices == null) { return 0; }
        for (int i = 0; i < devices.Length; i++)
        {
            if (devices[i] != null
                && string.Equals(devices[i].Name, name, StringComparison.Ordinal))
            {
                hits++;
            }
        }
        return hits;
    }

    private static InvalidOperationException MicRefusal(
        string refusal, string deviceName, string message)
    {
        InvalidOperationException error = new InvalidOperationException(message);
        error.Data["MicRefusal"] = refusal;
        error.Data["MicDevice"] = deviceName;
        return error;
    }

    // 枚举当前设备（真实 winmm 或测试注入）：异常一律吞掉，尽量返回已收集项。
    private static MicDevice[] EnumerateCaptureDevices()
    {
        Func<MicDevice[]> fake = _enumerateDevicesForTests;
        if (fake != null)
        {
            try { return fake() ?? new MicDevice[0]; }
            catch { return new MicDevice[0]; }
        }
        try
        {
            int count = (int)waveInGetNumDevs();
            if (count <= 0) { return new MicDevice[0]; }
            List<MicDevice> devices = new List<MicDevice>(count);
            int size = Marshal.SizeOf(typeof(WAVEINCAPS));
            for (int id = 0; id < count; id++)
            {
                WAVEINCAPS caps = new WAVEINCAPS();
                if (waveInGetDevCaps(id, ref caps, size) != MmsyserrNoerror)
                {
                    continue;   // 枚举间隙被拔出：跳过该槽位
                }
                devices.Add(new MicDevice(id, caps.szPname));
            }
            return devices.ToArray();
        }
        catch
        {
            return new MicDevice[0];
        }
    }

    // 读取持久选择（真实文件或测试注入）：消毒后绝不抛异常。
    private static string LoadPreferredDeviceName()
    {
        string raw = null;
        Func<string> fake = _loadPreferredForTests;
        if (fake != null)
        {
            try { raw = fake(); }
            catch { raw = null; }
        }
        else
        {
            try { raw = File.ReadAllText(StorePath()); }
            catch { raw = null; }   // 文件不存在 / IO 失败：按系统默认
        }
        return SanitizePreferredName(raw);
    }

    // 落盘持久选择（真实文件或测试注入）：返回是否成功。
    private static bool SavePreferredDeviceName(string name)
    {
        Func<string, bool> fake = _savePreferredForTests;
        if (fake != null)
        {
            try { return fake(name); }
            catch { return false; }
        }
        try
        {
            string path = StorePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, name);
            return true;
        }
        catch
        {
            return false;   // 与 Visuals 同口径：IO 失败吞掉，选择未持久化
        }
    }

    private static string StorePath()
    {
        return _storePathForTests != null ? _storePathForTests : PreferredDeviceFile;
    }

    // 存储消毒：Trim；空 / 超过 MAXPNAMELEN / 含控制字符 → ""（系统默认）。
    private static string SanitizePreferredName(string raw)
    {
        string name = raw == null ? "" : raw.Trim();
        if (name.Length == 0 || name.Length > MaxDeviceNameChars) { return ""; }
        for (int i = 0; i < name.Length; i++)
        {
            if (char.IsControl(name[i])) { return ""; }
        }
        return name;
    }

    /// <summary>开始录音。重复调用或已释放时抛出异常。</summary>
    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_state == StateDisposed) { throw new ObjectDisposedException("Microphone"); }
            if (_state == StateRecording) { throw new InvalidOperationException("已在录音中，请先调用 Stop()。"); }

            if (_cleanup != null)
            {
                if (!_cleanup.IsCompleted) { throw new InvalidOperationException("上一次录音设备仍在关闭，请稍后再试。"); }
                _cleanup = null;
            }
            if (_handle != IntPtr.Zero) { StopCore(false); }

            // 首选设备解析先于一切资源分配：失联 / 重名在此拒录（不建事件、
            // 不分配缓冲、不触碰 winmm），对象保持未开启状态；空选择 →
            // WAVE_MAPPER（系统默认）。绝不静默改用其他设备。
            string name;
            int deviceId = ResolvePreferredCaptureDevice(out name);
            string deviceLabel = name.Length == 0 ? "" : "「" + name + "」";

            _totalBytes = 0;
            _drainCursor = 0;
            _level = 0f;
            _levelTick = 0;
            _rhythm = 0f;
            _rhythmTick = 0;
            _accent = 0f;
            _accentTick = 0;
            _envRms = 0f;
            _lastOnsetMs = -1;
            _onsetMeanMs = 0f;
            _onsetChain = 0;
            _streamInFrames = 0;
            _streamOutFrames = 0;
            _streamLastSample = 0;
            _capturing = true;

            try
            {
                _doneEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
                _doneEvent.SafeWaitHandle.DangerousAddRef(ref _doneEventRetained);
                _stopEvent = new ManualResetEvent(false);
                _data = new MemoryStream();
                OpenDevice(deviceId, deviceLabel);
                int rc;

                for (int i = 0; i < BufferCount; i++)
                {
                    _prepared[i] = false;
                    _inDriver[i] = false;
                    _headers[i] = Marshal.AllocHGlobal((int)HeaderSize);
                    _buffers[i] = Marshal.AllocHGlobal(_bufferSize);

                    // AllocHGlobal 内存不清零，用全零结构体整体写入，保证
                    // dwFlags / lpNext / reserved 等字段从 0 开始。
                    WAVEHDR header = new WAVEHDR();
                    header.lpData = _buffers[i];
                    header.dwBufferLength = (uint)_bufferSize;
                    Marshal.StructureToPtr(header, _headers[i], false);

                    rc = waveInPrepareHeader(_handle, _headers[i], HeaderSize);
                    if (rc != MmsyserrNoerror)
                    {
                        throw new InvalidOperationException(string.Format("waveInPrepareHeader 失败（MMRESULT={0}）。", rc));
                    }
                    _prepared[i] = true;

                    rc = waveInAddBuffer(_handle, _headers[i], HeaderSize);
                    if (rc != MmsyserrNoerror)
                    {
                        throw new InvalidOperationException(string.Format("waveInAddBuffer 失败（MMRESULT={0}）。", rc));
                    }
                    _inDriver[i] = true;
                }

                rc = waveInStart(_handle);
                if (rc != MmsyserrNoerror)
                {
                    throw new InvalidOperationException(string.Format("waveInStart 失败（MMRESULT={0}）。", rc));
                }

                _worker = new Thread(new ThreadStart(PumpLoop));
                _worker.IsBackground = true;
                _worker.Name = "Microphone.WinMmPump";
                _worker.Start();

                _state = StateRecording;
            }
            catch
            {
                _capturing = false;
                try { StopCore(false); }
                catch { }   // 保留开启设备的原始失败原因
                throw;
            }
        }
    }

    private void OpenDevice(int deviceId, string deviceLabel)
    {
        int rc = MmsyserrNoerror;
        int deviceError = 0;
        Func<int, IntPtr> fakeOpen = _openDeviceForTests;
        foreach (WAVEFORMATEX candidate in CaptureFormats)
        {
            WAVEFORMATEX format = candidate;
            IntPtr handle;
            if (fakeOpen != null)
            {
                // 合成测试：拦截 waveInOpen，只记录请求的设备号；Zero = 打开
                // 失败（映射 WAVERR_BADFORMAT）。真实 winmm 一次都不会被调用。
                handle = fakeOpen(deviceId);
                rc = handle == IntPtr.Zero ? WaveerrBadformat : MmsyserrNoerror;
            }
            else
            {
                rc = waveInOpen(out handle, deviceId, ref format,
                    _doneEvent.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CallbackEvent);
            }
            if (rc == MmsyserrNoerror)
            {
                _handle = handle;
                _actualSampleRate = (int)candidate.nSamplesPerSec;
                _actualChannels = candidate.nChannels;
                _blockAlign = candidate.nBlockAlign;
                _bytesPerSecond = (int)candidate.nAvgBytesPerSec;
                _bufferSize = (_actualSampleRate * BufferMillis / 1000) * _blockAlign;
                _maxDataBytes = (long)_bytesPerSecond * MaxRecordSeconds;
                if (_copyScratch == null || _copyScratch.Length != _bufferSize) { _copyScratch = new byte[_bufferSize]; }
                return;
            }
            if (rc == 9 || rc == 32) { deviceError = rc; }
        }
        if (deviceError != 0)
        {
            throw WaveError("打开录音设备" + deviceLabel + "失败，请检查 Windows 麦克风隐私权限或当前录音设备", deviceError);
        }
        throw WaveError("打开录音设备" + deviceLabel + "失败，请确认该设备可用且支持 PCM16", rc);
    }

    private static InvalidOperationException WaveError(string message, int code)
    {
        InvalidOperationException error = new InvalidOperationException(message + "（MMRESULT=" + code + "）。");
        error.Data["MMRESULT"] = code;
        return error;
    }

    /// <summary>
    /// 停止录音并返回 WAV 文件字节（44 字节头 + 16kHz/单声道/16-bit PCM 数据）。
    /// 未在录音或已释放时抛出异常。
    /// </summary>
    public byte[] Stop()
    {
        lock (_lifecycleLock)
        {
            if (_state == StateDisposed) { throw new ObjectDisposedException("Microphone"); }
            if (_state != StateRecording) { throw new InvalidOperationException("当前未在录音，请先调用 Start()。"); }

            byte[] wav = null;
            try
            {
                wav = StopCore(true);
            }
            finally
            {
                _state = StateIdle;   // 无论成败，本轮录音会话结束
            }
            return wav;
        }
    }

    /// <summary>
    /// 设置/解除流式接收方：录音期间每采得一块即增量转为 16kHz/单声道/
    /// 16-bit PCM 后回调（采集泵线程、内部锁内执行；入参为新分配数组，
    /// 接收方可直接持有）。null 解除挂接。Start 前挂接、Stop 返回后解除
    /// 即不重不漏；重复设置以最后一次为准。
    /// </summary>
    public void SetStreamSink(Action<byte[]> sink)
    {
        _sink = sink;
    }

    /// <summary>释放资源。录音中调用将直接停止采集并丢弃数据。</summary>
    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_state == StateDisposed) { return; }
            try
            {
                if (_cleanup == null || _cleanup.IsCompleted)
                {
                    _cleanup = null;
                    StopCore(false);
                }
            }
            finally
            {
                _state = StateDisposed;
            }
        }
        GC.SuppressFinalize(this);
    }

    // ------------------------------------------------------------------
    //  内部线程：等待“缓冲完成”事件或 200ms 超时，扫描并取回已完成缓冲。
    // ------------------------------------------------------------------
    private void PumpLoop()
    {
        WaitHandle[] wakeups = new WaitHandle[] { _doneEvent, _stopEvent };
        while (true)
        {
            try
            {
                // 事件信号与超时统一处理：醒来后整体扫描一次。
                WaitHandle.WaitAny(wakeups, 200);
                lock (_sync) { DrainLocked(); }
                if (_stopEvent.WaitOne(0)) { return; }
            }
            catch
            {
                return;   // 意外异常：退出线程，剩余清理由 StopCore / Dispose 完成。
            }
        }
    }

    // ------------------------------------------------------------------
    //  停止采集并安全释放。调用方必须持有 _lifecycleLock。
    //  wantData=true 时返回 WAV 字节；false 时丢弃数据（Dispose / 回滚路径）。
    // ------------------------------------------------------------------
    private byte[] StopCore(bool wantData)
    {
        _capturing = false;
        if (_stopEvent != null) { _stopEvent.Set(); }
        Thread worker = _worker;
        _worker = null;
        bool joined = worker == null || !worker.IsAlive || worker.Join(1500);
        if (_handle == IntPtr.Zero)
        {
            FreeAll();
            DisposeHelpers();
            return null;
        }

        // 同步驱动调用可能阻塞。后台任务完成前，Start 不会复用本轮资源。
        _cleanup = Task.Run(() =>
        {
            if (!joined) { worker.Join(); }
            return FinishCapture(joined && wantData);
        });
        _cleanup.ContinueWith(task => task.Exception.Handle(error =>
        {
            Trace.TraceError("麦克风后台清理失败：{0}", error);
            return true;
        }),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        if (!joined) { throw new TimeoutException("等待麦克风采集线程停止超时。"); }
        if (Task.WaitAny(new Task[] { _cleanup }, 2 * DriverWaitMs + 500) < 0)
        {
            throw new TimeoutException("等待麦克风驱动关闭超时。");
        }
        Task<byte[]> cleanup = _cleanup;
        _cleanup = null;
        return cleanup.GetAwaiter().GetResult();
    }

    private byte[] FinishCapture(bool wantData)
    {
        try
        {
            waveInReset(_handle);
            WaitForAllBuffersDone();
            try
            {
                if (wantData) { lock (_sync) { DrainLocked(); } }
            }
            finally
            {
                UnprepareAll();
                int rc = waveInClose(_handle);
                if (rc != MmsyserrNoerror) { throw WaveError("关闭录音设备失败", rc); }
                _handle = IntPtr.Zero;
                Array.Clear(_prepared, 0, _prepared.Length);
            }
            return wantData && _data != null
                ? BuildCaptureWav(_data.GetBuffer(), (int)_totalBytes, _actualSampleRate, _actualChannels)
                : null;
        }
        finally
        {
            FreeAll();
            DisposeHelpers();
        }
    }

    // 注意：调用方必须已持有 _sync。
    private void DrainLocked()
    {
        if (_handle == IntPtr.Zero) { return; }

        if (DrainPassLocked())
        {
            // 已达 5 分钟上限：停止投递，Reset 令剩余在队缓冲立即标记完成，
            // 再按提交顺序收尾一遍。以迭代代替递归，杜绝重入：第二遍中
            // _capturing 已为 false，不会再置上限标志，必然终止。
            _capturing = false;
            waveInReset(_handle);
            DrainPassLocked();
        }
    }

    // 从 FIFO 游标起按提交顺序收回已完成缓冲；返回本遍是否触达 5 分钟上限。
    // 注意：调用方必须已持有 _sync。
    private bool DrainPassLocked()
    {
        bool reachedCap = false;

        // 游标始终指向最旧的尚未收回槽位。waveIn 严格按提交顺序完成缓冲，
        // 因此从游标出发、遇到第一个未完成的在队缓冲即可停止；已退出流通的
        // 槽位（如投递失败被回收）是孔洞，越过即可，不参与收回顺序。
        int examined = 0;
        while (examined < BufferCount)
        {
            examined++;
            int i = _drainCursor;

            if (!_inDriver[i])
            {
                _drainCursor = (i + 1) % BufferCount;   // 越过孔洞
                continue;
            }

            if (!IsBufferDone(i)) { break; }   // FIFO：后面的尚未完成

            CopyRecorded((WAVEHDR)Marshal.PtrToStructure(_headers[i], typeof(WAVEHDR)));
            _inDriver[i] = false;

            if (_capturing)
            {
                if (_totalBytes < _maxDataBytes)
                {
                    // 投递失败：该槽位就此退出流通（成为孔洞），本次录音内不再
                    // 重试；游标照常前进，既不倒序也不会反复失败。
                    if (Requeue(i)) { _inDriver[i] = true; }
                }
                else
                {
                    reachedCap = true;   // 已达 5 分钟上限
                }
            }

            _drainCursor = (i + 1) % BufferCount;
        }

        return reachedCap;
    }

    // 注意：调用方必须已持有 _sync。
    private void CopyRecorded(WAVEHDR header)
    {
        long remaining = _maxDataBytes - _totalBytes;
        if (remaining <= 0) { return; }

        int recorded = (int)header.dwBytesRecorded;
        if (recorded <= 0) { return; }
        if (recorded > _bufferSize) { recorded = _bufferSize; }           // 防御驱动异常
        if ((long)recorded > remaining) { recorded = (int)remaining; }  // 截断到 5 分钟

        recorded -= recorded % _blockAlign;
        if (recorded == 0) { return; }
        Marshal.Copy(header.lpData, _copyScratch, 0, recorded);

        // 本块 PCM16（小端有符号）无分配单遍分析：绝对值峰值与平方和同扫；
        // -32768 归一化后峰值恰好为 1.0。分析只读样本，写入的音频内容不变。
        long squares = 0;
        int peak = 0;
        int frames = recorded / _blockAlign;
        for (int i = 0; i < recorded; i += _blockAlign)
        {
            int sample = ReadMonoSample(_copyScratch, i, _actualChannels);
            int magnitude = sample < 0 ? -(int)sample : (int)sample;
            squares += (long)magnitude * (long)magnitude;
            if (magnitude > peak) { peak = magnitude; }
        }

        _data.Write(_copyScratch, 0, recorded);
        long blockStart = _totalBytes;   // 本块首字节位置（起音时间轴基准）
        _totalBytes += recorded;

        _level = peak / 32768f;
        // 先写峰值再写时间戳（均为 volatile）：Level 读到新时间戳即读到对应峰值。
        _levelTick = Environment.TickCount;

        // RMS（0..1）及按实际字节率计算的块时间轴。
        float rms = (float)Math.Sqrt((double)squares / frames) / 32768f;
        int blockStartMs = (int)(blockStart * 1000 / _bytesPerSecond);
        int blockMillis = (int)(_totalBytes * 1000 / _bytesPerSecond) - blockStartMs;

        AnalyzeBlock(rms, blockStartMs, blockMillis);

        // Live 直发：本块增量转 16k 单声道后交接收方（_sync 内、落盘后）。
        StreamChunkLocked(recorded);
    }

    // ------------------------------------------------------------------
    //  流式直发（_sync 内）：本块设备 PCM 增量转 16kHz/单声道 PCM 交接收方。
    //  整数相位与 BuildCaptureWav 同式：输出 j 的输入位置 t = j*rate/16000，
    //  线性插值、逐块推进无漂移；右邻帧未到的输出留待下一块补齐，整段流
    //  与 Stop() 返回的 WAV 数据一致（仅末尾不足一块的 ceil 尾样未发）。
    //  跨块插值：本块首样可能引用上一块末帧（_streamLastSample 保存值）。
    // ------------------------------------------------------------------
    private void StreamChunkLocked(int recorded)
    {
        Action<byte[]> sink = _sink;
        if (sink == null) { return; }
        int frames = recorded / _blockAlign;
        if (frames <= 0) { return; }

        long chunkStart = _streamInFrames;
        long chunkEnd = chunkStart + frames;
        if (_streamBuf == null) { _streamBuf = new MemoryStream(); }
        _streamBuf.SetLength(0);

        long rate = (long)_actualSampleRate;
        long j = _streamOutFrames;
        while (true)
        {
            long phase = j * rate;                 // t = phase / 16000
            long left = phase / SampleRate;        // 输出样本对应的输入帧号
            if (left + 1 >= chunkEnd) { break; }   // 右邻帧未到：留待下一块
            long right = left + 1;
            int leftVal = left < chunkStart
                ? _streamLastSample
                : ReadMonoSample(_copyScratch,
                    (int)((left - chunkStart) * _blockAlign), _actualChannels);
            int rightVal = ReadMonoSample(_copyScratch,
                (int)((right - chunkStart) * _blockAlign), _actualChannels);
            int fraction = (int)(phase % SampleRate);
            int sample = (leftVal * (SampleRate - fraction)
                + rightVal * fraction) / SampleRate;
            _streamBuf.WriteByte((byte)sample);
            _streamBuf.WriteByte((byte)(sample >> 8));
            j++;
        }
        _streamOutFrames = j;

        // 本块末帧单声道样本：供下一块首样的跨块插值。
        _streamLastSample = ReadMonoSample(_copyScratch,
            (frames - 1) * _blockAlign, _actualChannels);
        _streamInFrames = chunkEnd;

        if (_streamBuf.Length == 0) { return; }
        byte[] chunk = _streamBuf.ToArray();
        try { sink(chunk); }
        catch { }   // 接收方异常不阻断采集
    }

    // ------------------------------------------------------------------
    //  节奏 / 重音分析（_sync 内逐块调用，纯标量运算零分配）：
    //    * RMS 对慢速包络（上升快跟、下降慢落）的陡升判定“音节起音”；
    //    * 相邻起音间隔估计节奏：语速评分（110–180ms 满分、越慢线性越低）
    //      × 间隔规律度 × 链置信度，停顿超限则节奏链重置；
    //    * 起音对包络的能量对比估计重音（咬字轻重）；
    //    * 无声块按时间常数指数衰减（静音衰减），衰减尾归零。
    // ------------------------------------------------------------------
    private void AnalyzeBlock(float rms, int blockStartMs, int blockMillis)
    {
        if (blockMillis < 1) { blockMillis = 1; }

        // 静音衰减：有声无起音缓慢回落，静音加速回落（停声即趋平）。
        bool voiced = rms >= RmsGate;
        _rhythm *= (float)Math.Exp(-(double)blockMillis
            / (voiced ? RhythmVoicedTauMs : RhythmSilentTauMs));
        _accent *= (float)Math.Exp(-(double)blockMillis
            / (voiced ? AccentVoicedTauMs : AccentSilentTauMs));
        if (_rhythm < DecayEpsilon) { _rhythm = 0f; }
        if (_accent < DecayEpsilon) { _accent = 0f; }

        // 起音判定（用包络更新前的旧值，让能量陡升自己说话）：
        // 有声 + 包络过门 + 达包络倍率 + 距上次起音足拍。
        float env = _envRms;
        if (voiced && env >= RmsGate && rms >= env * OnsetRatio
            && (_lastOnsetMs < 0 || blockStartMs - _lastOnsetMs >= OnsetMinGapMs))
        {
            if (_lastOnsetMs < 0)
            {
                _onsetChain = 1;   // 首个起音：无间隔可评，仅作链头
            }
            else
            {
                int interval = blockStartMs - _lastOnsetMs;
                if (interval < OnsetMinGapMs) { interval = OnsetMinGapMs; }   // 防御
                if (interval > OnsetMaxGapMs)
                {
                    _onsetMeanMs = 0f;   // 停顿后重新起句：节奏链重置
                    _onsetChain = 1;
                }
                else
                {
                    // 间隔规律度：本次间隔对均值（更新前）的相对偏差。
                    float mean = _onsetMeanMs > 0f ? _onsetMeanMs : (float)interval;
                    float deviation = Math.Abs((float)interval - mean) / Math.Max(1f, mean);
                    _onsetMeanMs = mean + OnsetMeanAlpha * ((float)interval - mean);

                    // 节奏 = 语速评分 × 间隔规律度 × 链置信度；起音即时抬升。
                    float target = TempoScore((float)interval)
                        * Clamp01(1f - deviation / OnsetDevFull)
                        * Math.Min(1f, (float)_onsetChain / OnsetConfident);
                    if (target > _rhythm) { _rhythm = target; }
                    _onsetChain++;
                }
            }

            // 重音：起音 RMS 对包络的能量对比（1.2 → 0，3.0 → 满值），即时抬升。
            float accentTarget = Clamp01((rms / env - AccentContrastFloor) / AccentContrastSpan);
            if (accentTarget > _accent) { _accent = accentTarget; }
            _lastOnsetMs = blockStartMs;
        }

        // 慢速包络更新：上升快跟、下降慢落（对齐人耳对音节能量的适应）。
        double alpha = 1.0 - Math.Exp(-(double)blockMillis
            / (rms > _envRms ? EnvUpTauMs : EnvDnTauMs));
        _envRms = _envRms + (rms - _envRms) * (float)alpha;

        // 先写值再写时间戳（均为 volatile）：读到新时间戳即读到对应值。
        int now = Environment.TickCount;
        _rhythmTick = now;
        _accentTick = now;
    }

    // 语速评分：起音间隔 110–180ms（约 5.5–9 音节/秒的快语速）记满分 1，
    // 180–750ms 线性降至 0（越慢越低；<110ms 由 OnsetMinGapMs 在上游挡住）。
    private static float TempoScore(float intervalMs)
    {
        if (intervalMs <= TempoFullMs) { return 1f; }
        if (intervalMs >= TempoZeroMs) { return 0f; }
        return (TempoZeroMs - intervalMs) / (TempoZeroMs - TempoFullMs);
    }

    private static float Clamp01(float value)
    {
        if (value < 0f) { return 0f; }
        if (value > 1f) { return 1f; }
        return value;
    }

    // ------------------------------------------------------------------
    //  语音存在性检测（HasSpeech）：对 Stop() 返回的 WAV 做静音/弱噪/单击
    //  过滤，DoFinish 在提交识别前调用，无声不上传。逐帧单遍标量运算、
    //  无分配，对任何输入不抛异常。
    // ------------------------------------------------------------------

    /// <summary>
    /// 判断一段 WAV（BuildWav 布局：44 字节头 + 16kHz/单声道/16-bit PCM）
    /// 中是否含有语音能量：20ms 一帧，帧内去直流后算 RMS；起始帧达到
    /// SpeechRmsGate 起段，段内后续帧只要不低于更低的 SpeechHoldGate 即
    /// 不断链（滞回），连续 SpeechMinFrames 帧且其中至少 SpeechStrongFrames
    /// 帧达到起始门槛才返回 true。静音与弱噪止步于门槛之下，单击等瞬态撑
    /// 不满连续段；短促轻声的帧间强弱起伏由保持门兜住、不至断链丢失。
    /// wav 为 null、过短或非 WAV 布局时返回 false。
    /// </summary>
    internal static bool HasSpeech(byte[] wav)
    {
        int pcmStart;
        int pcmLength;
        if (!TryLocatePcm(wav, out pcmStart, out pcmLength)) { return false; }

        int frames = pcmLength / SpeechFrameBytes;   // 尾部不足 20ms 的残帧丢弃
        int run = 0;      // 当前连续段长：段首过起始门，后续帧过保持门
        int strong = 0, recent = 0;   // 仅统计最近 80ms，避免把零散响声累加起来
        const int mask = (1 << SpeechMinFrames) - 1;
        for (int frame = 0; frame < frames; frame++)
        {
            int offset = pcmStart + frame * SpeechFrameBytes;

            // 单遍累积样本和与平方和：方差 = 平方均值 - 均值平方，恰为去直
            // 流后的均方值（消掉廉价声卡的直流偏置），开方即 RMS。
            long sum = 0;
            long squares = 0;
            for (int i = 0; i < SpeechFrameBytes; i += 2)
            {
                int sample = (short)(wav[offset + i] | (wav[offset + i + 1] << 8));
                sum += sample;
                squares += (long)sample * (long)sample;
            }
            double mean = (double)sum / SpeechFrameSamples;
            double variance = (double)squares / SpeechFrameSamples - mean * mean;
            if (variance < 0.0) { variance = 0.0; }   // 舍入防御
            float rms = (float)(Math.Sqrt(variance) / 32768.0);

            if (rms < SpeechHoldGate || (run == 0 && rms < SpeechRmsGate))
            {
                run = strong = recent = 0;
                continue;
            }
            int hot = rms >= SpeechRmsGate ? 1 : 0;
            strong += hot - (recent >> (SpeechMinFrames - 1));
            recent = ((recent << 1) | hot) & mask;
            run++;
            if (run >= SpeechMinFrames && strong >= SpeechStrongFrames) { return true; }
        }
        return false;
    }

    // 定位 WAV 的 "data" 块：校验 RIFF/WAVE 头后按块扫描（BuildWav 的固定
    // 44 字节头是本扫描的特例），长度夹取到数组边界并按偶数字节截断。
    // 返回 false = null / 过短 / 非 WAV 布局 / 无数据。
    private static bool TryLocatePcm(byte[] wav, out int start, out int length)
    {
        start = 0;
        length = 0;
        if (wav == null || wav.Length < 44) { return false; }
        if (!MatchAscii(wav, 0, "RIFF") || !MatchAscii(wav, 8, "WAVE")) { return false; }

        int position = 12;   // RIFF 头之后逐块扫描
        while (position >= 0 && position + 8 <= wav.Length)
        {
            int size = wav[position + 4] | (wav[position + 5] << 8)
                | (wav[position + 6] << 16) | (wav[position + 7] << 24);
            if (MatchAscii(wav, position, "data"))
            {
                start = position + 8;
                int available = wav.Length - start;
                if (size < 0 || size > available) { size = available; }   // 异常长度夹取
                length = size & ~1;                                       // PCM16 按偶数字节
                return length > 0;
            }
            if (size < 0) { return false; }                    // 负长度：损坏布局
            int next = position + 8 + size + (size & 1);       // 块按 2 字节对齐推进
            if (next <= position) { return false; }            // 溢出 / 无推进防御
            position = next;
        }
        return false;
    }

    // WriteAscii 的读取对应：offset 起逐字节比对 ASCII 标记（越界即失配）。
    private static bool MatchAscii(byte[] bytes, int offset, string word)
    {
        for (int i = 0; i < word.Length; i++)
        {
            if (offset + i >= bytes.Length || bytes[offset + i] != (byte)word[i])
            {
                return false;
            }
        }
        return true;
    }

    // 注意：调用方必须已持有 _sync。
    private bool Requeue(int index)
    {
        // 在交给驱动前清除 WHDR_DONE 与 dwBytesRecorded；一旦调用 waveInAddBuffer，
        // 该 WAVEHDR 所有权即归音频驱动，绝不可再写回（否则会与驱动异步置位
        // WHDR_DONE 竞争，抹掉完成标志导致 FIFO 队列永久卡死、后续语音流丢失）。
        IntPtr header = _headers[index];
        int flags = Marshal.ReadInt32(header, HeaderFlagsOffset) & ~(int)WhdrDone;
        Marshal.WriteInt32(header, HeaderFlagsOffset, flags);
        Marshal.WriteInt32(header, HeaderBytesRecordedOffset, 0);
        return waveInAddBuffer(_handle, header, HeaderSize) == MmsyserrNoerror;
    }

    private bool IsBufferDone(int index)
    {
        return (Marshal.ReadInt32(_headers[index], HeaderFlagsOffset) & (int)WhdrDone) != 0;
    }

    // waveInReset 后最多等待 500ms，回收驱动已返回的尾部缓冲。
    private void WaitForAllBuffersDone()
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < DriverWaitMs)
        {
            bool allDone = true;
            for (int i = 0; i < BufferCount; i++)
            {
                if (_inDriver[i] && !IsBufferDone(i))
                {
                    allDone = false;
                    break;
                }
            }
            if (allDone) { return; }
            SleepForDriver(clock);
        }
    }

    // 所有缓冲共享 500ms，任何一项 STILLPLAYING 都不会逐项累加等待。
    private void UnprepareAll()
    {
        Stopwatch clock = Stopwatch.StartNew();
        bool[] retry = (bool[])_prepared.Clone();
        bool stillPlaying;
        do
        {
            stillPlaying = false;
            for (int i = 0; i < BufferCount && clock.ElapsedMilliseconds < DriverWaitMs; i++)
            {
                if (!retry[i]) { continue; }
                int rc = waveInUnprepareHeader(_handle, _headers[i], HeaderSize);
                if (rc == MmsyserrNoerror) { _prepared[i] = false; }
                retry[i] = rc == WaverrStillplaying;
                stillPlaying |= retry[i];
            }
            if (stillPlaying) { SleepForDriver(clock); }
        }
        while (stillPlaying && clock.ElapsedMilliseconds < DriverWaitMs);
    }

    private static void SleepForDriver(Stopwatch clock)
    {
        int left = DriverWaitMs - (int)clock.ElapsedMilliseconds;
        if (left > 0) { Thread.Sleep(Math.Min(10, left)); }
    }

    // 仅释放已成功 unprepare（或从未 prepare）的非托管块；unprepare 失败的块宁可泄漏。
    private void FreeAll()
    {
        lock (_sync)
        {
            for (int i = 0; i < BufferCount; i++)
            {
                if (_prepared[i]) { continue; }
                if (_headers[i] != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(_headers[i]);
                    _headers[i] = IntPtr.Zero;
                }
                if (_buffers[i] != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(_buffers[i]);
                    _buffers[i] = IntPtr.Zero;
                }
                _inDriver[i] = false;
            }
        }
    }

    private void DisposeHelpers()
    {
        if (_data != null) { _data.Dispose(); _data = null; }
        if (_stopEvent != null) { _stopEvent.Close(); _stopEvent = null; }
        if (_handle == IntPtr.Zero && _doneEvent != null)
        {
            if (_doneEventRetained)
            {
                _doneEvent.SafeWaitHandle.DangerousRelease();
                _doneEventRetained = false;
            }
            _doneEvent.Close();
            _doneEvent = null;
        }
        _worker = null;
        _capturing = false;
    }

    // ------------------------------------------------------------------
    //  WAV 封装：44 字节标准头 + PCM 数据（RIFF 小端）。
    // ------------------------------------------------------------------
    private static byte[] BuildWav(byte[] pcm)
    {
        return BuildCaptureWav(pcm, pcm.Length, SampleRate, ChannelCount);
    }

    private static byte[] BuildCaptureWav(byte[] pcm, int pcmBytes, int rate, int channels)
    {
        bool native = rate == SampleRate && channels == ChannelCount;
        int frameSize = channels * (BitsPerSample / 8);
        int frames = pcmBytes == 0 ? 0 : pcmBytes / frameSize;
        int outputFrames = frames == 0 ? 0 : (int)(((long)frames * SampleRate + rate - 1) / rate);
        int dataLength = native ? pcmBytes : outputFrames * BlockAlign;
        byte[] wav = new byte[44 + dataLength];

        WriteAscii(wav, 0, "RIFF");
        WriteInt32(wav, 4, 36 + dataLength);
        WriteAscii(wav, 8, "WAVE");
        WriteAscii(wav, 12, "fmt ");
        WriteInt32(wav, 16, 16);
        WriteInt16(wav, 20, WaveFormatPcm);
        WriteInt16(wav, 22, ChannelCount);
        WriteInt32(wav, 24, SampleRate);
        WriteInt32(wav, 28, BytesPerSecond);
        WriteInt16(wav, 32, BlockAlign);
        WriteInt16(wav, 34, BitsPerSample);
        WriteAscii(wav, 36, "data");
        WriteInt32(wav, 40, dataLength);
        if (dataLength == 0) { return wav; }

        if (native)
        {
            Buffer.BlockCopy(pcm, 0, wav, 44, dataLength);
            return wav;
        }

        // 相位用整数累加，避免长录音浮点漂移；末帧延拓以保留输入时长。
        long phase = 0;
        for (int i = 0; i < outputFrames; i++)
        {
            int left = (int)(phase / SampleRate);
            int right = Math.Min(left + 1, frames - 1);
            int fraction = (int)(phase % SampleRate);
            int a = ReadMonoSample(pcm, left * frameSize, channels);
            int b = ReadMonoSample(pcm, right * frameSize, channels);
            int sample = (a * (SampleRate - fraction) + b * fraction) / SampleRate;
            int offset = 44 + i * BlockAlign;
            wav[offset] = (byte)sample;
            wav[offset + 1] = (byte)(sample >> 8);
            phase += rate;
        }
        return wav;
    }

    private static int ReadMonoSample(byte[] pcm, int offset, int channels)
    {
        int left = (short)(pcm[offset] | (pcm[offset + 1] << 8));
        if (channels == 1) { return left; }
        int right = (short)(pcm[offset + 2] | (pcm[offset + 3] << 8));
        return (left + right) / 2;
    }

    private static WAVEFORMATEX CreateWaveFormat(int rate, int channels)
    {
        WAVEFORMATEX format = new WAVEFORMATEX();
        format.wFormatTag = WaveFormatPcm;
        format.nChannels = (ushort)channels;
        format.nSamplesPerSec = (uint)rate;
        format.wBitsPerSample = BitsPerSample;
        format.nBlockAlign = (ushort)(channels * (BitsPerSample / 8));
        format.nAvgBytesPerSec = format.nSamplesPerSec * format.nBlockAlign;
        return format;
    }

    private static void WriteAscii(byte[] target, int offset, string value)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(value);
        for (int i = 0; i < bytes.Length; i++) { target[offset + i] = bytes[i]; }
    }

    private static void WriteInt16(byte[] target, int offset, int value)
    {
        byte[] bytes = BitConverter.GetBytes((short)value);
        Buffer.BlockCopy(bytes, 0, target, offset, 2);
    }

    private static void WriteInt32(byte[] target, int offset, int value)
    {
        byte[] bytes = BitConverter.GetBytes(value);
        Buffer.BlockCopy(bytes, 0, target, offset, 4);
    }

    // ------------------------------------------------------------------
    //  WinMM 互操作（winmm.dll，stdcall；MMRESULT 返回值 0 表示成功）。
    // ------------------------------------------------------------------
    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll")]
    private static extern int waveInOpen(out IntPtr phwi, int uDeviceId, ref WAVEFORMATEX pwfx,
                                         IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern int waveInPrepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveInUnprepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveInAddBuffer(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveInStart(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern int waveInReset(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern int waveInClose(IntPtr hwi);

    // 设备枚举：waveInGetNumDevs 返回当前可用输入设备数；waveInGetDevCapsW
    // 取各设备名（szPname，MAXPNAMELEN 宽字符）。仅 ListDevices / 拒录解析
    // 调用，不开启设备。
    [DllImport("winmm.dll")]
    private static extern uint waveInGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern int waveInGetDevCaps(int uDeviceId, ref WAVEINCAPS pwic, int cbwic);

    // WAVEINCAPS（Unicode）：2+2+4+64（MAXPNAMELEN 宽字符）+4+2+2 = 80 字节，
    // 默认对齐与 Pack=1 布局一致，Marshal.SizeOf 可直接作 cbwic。
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WAVEINCAPS
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = MaxDeviceNameChars)]
        public string szPname;
        public uint dwFormats;
        public ushort wChannels;
        public ushort wReserved1;
    }
}

/// <summary>
/// 一台当前可用的录音设备：waveIn 设备号（Id，0 起升序）与设备名（Name，
/// 构造时 Trim）。系统默认设备不在此类型中表示——它不是某台具体设备，
/// 选择层以空名（Microphone.GetPreferredDevice()==""）表示跟随系统默认。
/// </summary>
public sealed class MicDevice
{
    /// <summary>waveIn 设备号（waveInGetDevCaps 的 uDeviceId；WAVE_MAPPER 由 Microphone 内部使用）。</summary>
    public readonly int Id;

    /// <summary>设备名（Trim 后；winmm 上限 32 字符）。</summary>
    public readonly string Name;

    public MicDevice(int id, string name)
    {
        Id = id;
        Name = name == null ? "" : name.Trim();
    }
}
