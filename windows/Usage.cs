// ============================================================================
//  Usage.cs —— 今日用量统计（每平台每个 Key 分开，只存不可逆标识与计数）
//
//  目标环境：C# 5 / .NET Framework 4.x / Windows，x64。
//  类型为全局类型（无命名空间）：public static class Usage。
//  与本目录 build.cmd 一同编译（仅用 mscorlib 内建类型，无额外引用）。
//
//  用法：
//      Usage.Record(key, "bailian", audioSeconds);  // Recognition 在请求实际
//                                            // 派发前一刻调用；平台取渠道
//                                            // Id："siliconflow"/"bailian"/
//                                            // "deepseek"/"openai"/"groq"/
//                                            // "custom"（前三家另认短码
//                                            // "sf"/"bl"/"ds"）
//      long[] today = Usage.Today(key, "siliconflow");  // 今日该平台该 Key 的
//                                            // long[2]{实际发送请求数, 音频秒数}
//      // 旧接口（Dashboard 过渡期）：Today/Record(key, bool deep)，
//      // deep=false 硅基流动 / true DeepSeek，语义不变。
//
//  统计口径：
//    * 每平台分开：硅基流动 / 百炼 / DeepSeek 各自独立计数；同平台换 Key
//      即换桶，每个 Key 从自己的桶从零起算（每平台每个 Key 分开）。
//    * 今日：按本地日期（yyyymmdd 整数）划分；日期变化整桶清零重来。
//    * 实际发送：调用方在请求真正派发前一刻 Record —— 429、超时、连接
//      失败都视为已发送（服务端可能已收到并计费）；双路竞速的两条腿
//      各自经过各自的 Record，双发都算。
//    * 音频秒数：由调用方按整段 WAV 时长折算后传入（向上取整，服务端
//      按秒计费口径），本模块只累加，不解析音频格式。
//
//  文件格式（usage.v3.bin）：v3 魔数 "sfpt-usage/3"，平台字节 0=硅基流动、
//  1=DeepSeek、2=百炼、3=openai、4=groq、5=custom（桶前缀 's'/'d'/'b'/
//  'o'/'g'/'c'）。v3 为本版独立文件、唯一写入目标；首次运行若它尚不存
//  在，兼容读取旧共享文件 usage.bin（v1/v2 魔数）播下今日计数，此后只
//  认 v3 —— 旧文件永不写回，旧程序（只认 v2、平台域 0-2）继续写回
//  usage.bin 也抹不掉本版新增平台（3-5）的计数，两文件互不覆盖。
//
//  隐私与健壮性：
//    * 本地文件 %LOCALAPPDATA%\inkvoice\usage.v3.bin（旧版
//      usage.bin 仅首次兼容读取、从不写回）只保存密钥的
//      SHA-256 十六进制标识（不可逆，无法还原密钥）与计数；绝不保存
//      密钥明文、识别文本、音频或请求内容。
//    * 公开入口全部 catch-all：任何内部错误 Today 返回 {0,0}、Record
//      静默忽略，绝不外抛、绝不影响识别主流程。
//    * 损坏/异常文件按无数据处理（下次成功写入整体重写即修复）；写入
//      先落 .tmp 再原子替换，一次写失败即降级纯内存；单锁保护全部
//      可变状态，可与识别并发调用。
// ============================================================================

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// 今日 API 用量统计：按平台（"siliconflow"/"bailian"/"deepseek" 及
/// 兼容转写渠道 "openai"/"groq"/"custom"，前三家另认短码
/// "sf"/"bl"/"ds"；旧接口 deep=false/true=硅基流动/DeepSeek）与密钥的
/// 不可逆 SHA-256 标识分开累计「实际发送请求数 / 音频秒数」。
/// Today(key, provider) 查询，Record(key, provider, seconds) 由识别模块在
/// 请求实际派发前一刻记账。本地只存标识与计数；任何内部错误都不外抛。
/// </summary>
public static class Usage
{
    // ---------- 常量 ----------
    private const string AppDirName = "inkvoice";
    private const string StoreFileName = "usage.v3.bin";     // 本版独立文件，唯一写入目标
    private const string LegacyStoreFileName = "usage.bin"; // 旧共享文件：仅首次兼容读取，永不写回
    private const string Magic = "sfpt-usage/3";       // 本版版本标识（平台域 0-5）
    private const string V2Magic = "sfpt-usage/2";     // 旧版魔数（旧程序写回用它，平台域 0-2）
    private const string V1Magic = "sfpt-usage/1";     // 更旧魔数（平台域仅 0/1）
    private const int HashLength = 64;                 // SHA-256 十六进制长度
    private const int MaxRecords = 4096;               // 单文件条数上限（防御异常文件）
    private const long MaxFileBytes = 1024L * 1024L;   // 超过视为异常文件，不加载
    private const long MaxSeconds = 24L * 3600L;       // 单次入账秒数上限（防御异常入参）
    private const long MaxCount = 1000000L;            // 单桶次数上限（防御异常文件）

    // ---------- 可变状态（仅持 Sync 访问） ----------
    private static readonly object Sync = new object();
    private static readonly Dictionary<string, long[]> Buckets = new Dictionary<string, long[]>();

    private static bool _loaded;        // 是否已尝试加载（只尝试一次）
    private static bool _fileOk = true; // 文件通道可用；一次写失败即降级纯内存
    private static string _path;        // 存储文件完整路径；null 表示本进程禁用文件通道
    private static int _day;            // 当前统计日（yyyymmdd；0 表示尚未定基线）

    /// <summary>
    /// 今日该平台该 Key 的用量。provider 取 "siliconflow" / "bailian" /
    /// "deepseek" / "openai" / "groq" / "custom"（前三家兼容短码
    /// "sf"/"bl"/"ds"，大小写与首尾空白不敏感）。
    /// 返回 long[2]{实际发送请求数, 音频秒数}；key 为空、平台未知或任何
    /// 内部错误都返回 {0, 0}，绝不抛异常。
    /// </summary>
    public static long[] Today(string key, string provider)
    {
        int code;
        if (!TryPlatformCode(provider, out code)) { return new long[] { 0L, 0L }; }
        return TodayCore(key, code);
    }

    /// <summary>
    /// 旧接口（兼容）：deep=false 硅基流动，true DeepSeek；等价于
    /// Today(key, "siliconflow"/"deepseek")。供未迁移的调用方过渡使用。
    /// 返回 long[2]{实际发送请求数, 音频秒数}；任何内部错误返回 {0, 0}。
    /// </summary>
    public static long[] Today(string key, bool deep)
    {
        return TodayCore(key, deep ? 1 : 0);
    }

    /// <summary>
    /// 记一次实际发送的请求：key 为该平台 API 密钥，provider 取值同
    /// Today(key, provider)；audioSeconds 为本次上传音频的秒数。由
    /// Recognition 在请求实际派发前一刻调用；双路竞速两条腿各自入账
    /// （双发都算）。平台未知或任何内部错误静默忽略，绝不抛异常。
    /// </summary>
    public static void Record(string key, string provider, long audioSeconds)
    {
        int code;
        if (!TryPlatformCode(provider, out code)) { return; }
        RecordCore(key, code, audioSeconds);
    }

    /// <summary>
    /// 旧接口（兼容）：deep=false 硅基流动，true DeepSeek。供未迁移的
    /// 调用方过渡使用。任何内部错误静默忽略，绝不抛异常。
    /// </summary>
    public static void Record(string key, bool deep, long audioSeconds)
    {
        RecordCore(key, deep ? 1 : 0, audioSeconds);
    }

    // ---------- 查询/入账核心（平台字节码 0/1/2） ----------

    private static long[] TodayCore(string key, int code)
    {
        try
        {
            if (string.IsNullOrEmpty(key)) { return new long[] { 0L, 0L }; }
            string id = BucketId(key, code);
            lock (Sync)
            {
                EnsureLoadedLocked();
                RollDayLocked();
                long[] bucket;
                if (Buckets.TryGetValue(id, out bucket))
                {
                    return new long[] { bucket[0], bucket[1] };
                }
            }
        }
        catch (Exception)
        {
            // 静默：查询绝不外抛。
        }
        return new long[] { 0L, 0L };
    }

    private static void RecordCore(string key, int code, long audioSeconds)
    {
        try
        {
            if (string.IsNullOrEmpty(key)) { return; }
            string id = BucketId(key, code);
            lock (Sync)
            {
                EnsureLoadedLocked();
                RollDayLocked();
                long[] bucket;
                if (!Buckets.TryGetValue(id, out bucket))
                {
                    bucket = new long[] { 0L, 0L };
                    Buckets.Add(id, bucket);
                }
                bucket[0] += 1L;
                bucket[1] += ClampSeconds(audioSeconds);
                SaveLocked();
            }
        }
        catch (Exception)
        {
            // 静默：用量统计绝不影响识别主流程。
        }
    }

    // ------------------------------------------------------------------
    //  标识与内存维护（以下方法调用方必须已持有 Sync 或为纯函数）
    // ------------------------------------------------------------------

    // 平台名 → 字节码：siliconflow/sf→0，deepseek/ds→1，bailian/bl→2，
    // openai→3，groq→4，custom→5。大小写与首尾空白不敏感；未知平台返回 false。
    private static bool TryPlatformCode(string provider, out int code)
    {
        code = -1;
        if (string.IsNullOrEmpty(provider)) { return false; }
        string name = provider.Trim().ToLowerInvariant();
        if (name == "siliconflow" || name == "sf") { code = 0; return true; }
        if (name == "deepseek" || name == "ds") { code = 1; return true; }
        if (name == "bailian" || name == "bl") { code = 2; return true; }
        if (name == "openai") { code = 3; return true; }
        if (name == "groq") { code = 4; return true; }
        if (name == "custom") { code = 5; return true; }
        return false;
    }

    // 字节码 → 桶前缀字符：0→'s'，1→'d'，2→'b'，3→'o'，4→'g'，5→'c'。
    private static char PlatformPrefix(int code)
    {
        if (code == 0) { return 's'; }
        if (code == 1) { return 'd'; }
        if (code == 2) { return 'b'; }
        if (code == 3) { return 'o'; }
        if (code == 4) { return 'g'; }
        return 'c';
    }

    // 桶前缀字符 → 字节码；未知前缀返回 -1（写入时跳过该条）。
    private static int PrefixCode(char prefix)
    {
        if (prefix == 's') { return 0; }
        if (prefix == 'd') { return 1; }
        if (prefix == 'b') { return 2; }
        if (prefix == 'o') { return 3; }
        if (prefix == 'g') { return 4; }
        if (prefix == 'c') { return 5; }
        return -1;
    }

    // 桶标识：平台前缀（'s'/'d'/'b'/'o'/'g'/'c'）+ 密钥 SHA-256 十六进制。
    // 明文密钥只在内存中经手这一趟哈希；标识与计数才是全部落盘内容。
    private static string BucketId(string key, int code)
    {
        return PlatformPrefix(code) + HashKey(key);
    }

    private static string HashKey(string key)
    {
        using (SHA256 sha = SHA256.Create())
        {
            byte[] digest = sha.ComputeHash(Encoding.UTF8.GetBytes(key));
            StringBuilder hex = new StringBuilder(digest.Length * 2);
            for (int i = 0; i < digest.Length; i++)
            {
                hex.Append(HexDigit(digest[i] >> 4)).Append(HexDigit(digest[i] & 0x0F));
            }
            return hex.ToString();
        }
    }

    private static char HexDigit(int value)
    {
        return value < 10 ? (char)('0' + value) : (char)('a' + value - 10);
    }

    // 日期变化（含跨零点）：整桶清零，今天从零起算。今日按本地日计。
    // 旧日数据只在内存丢弃；文件由下次成功写入整体重写覆盖。
    private static void RollDayLocked()
    {
        int today = DayKey();
        if (today == _day) { return; }
        _day = today;
        Buckets.Clear();
    }

    private static int DayKey()
    {
        DateTime now = DateTime.Now;
        return now.Year * 10000 + now.Month * 100 + now.Day;
    }

    private static void EnsureLoadedLocked()
    {
        if (_loaded) { return; }
        _loaded = true;
        try
        {
            string baseDir = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(baseDir))
            {
                _path = null;   // 环境异常：本进程降级纯内存
                return;
            }
            string appDir = Path.Combine(baseDir, AppDirName);
            _path = Path.Combine(appDir, StoreFileName);   // 唯一写入目标
            _day = DayKey();
            if (!ReadStore(_path, false))
            {
                // 首次运行（v3 尚未生成/不可用）：兼容读取旧共享文件，把
                // 今日计数播进内存，照常只写 v3；usage.bin 永不写回。
                ReadStore(Path.Combine(appDir, LegacyStoreFileName), true);
            }
        }
        catch (Exception)
        {
            // 环境极端异常：按无数据处理，从零起算。
            Buckets.Clear();
        }
    }

    // 读取一个存储文件播入桶；返回是否成功加载（不存在/魔数不符/非今日/
    // 损坏都算未加载）。legacy=true 仅用于旧共享文件 usage.bin（接受 v1/v2
    // 魔数）；否则只认本版 v3 魔数。半途异常时清空已播条目，从零起算。
    private static bool ReadStore(string path, bool legacy)
    {
        try
        {
            if (!File.Exists(path)) { return false; }
            if (new FileInfo(path).Length > MaxFileBytes) { return false; }   // 异常超大文件：不加载
            using (FileStream stream = new FileStream(path, FileMode.Open,
                FileAccess.Read, FileShare.Read))
            using (BinaryReader reader = new BinaryReader(stream, Encoding.UTF8))
            {
                string magic = reader.ReadString();
                if (magic != Magic
                    && !(legacy && (magic == V2Magic || magic == V1Magic)))
                {
                    return false;   // 版本不符：不加载
                }
                if (reader.ReadInt32() != _day) { return false; }   // 非今日：丢弃，今天从零起算
                int count = reader.ReadInt32();
                if (count < 0 || count > MaxRecords) { return false; }
                for (int i = 0; i < count; i++)
                {
                    byte code = reader.ReadByte();   // 平台字节 0-5（越界条目下方校验跳过）
                    string hash = reader.ReadString();
                    long sends = reader.ReadInt64();
                    long seconds = reader.ReadInt64();
                    if (code > 5 || !IsHex64(hash)) { continue; }
                    if (sends < 0L || sends > MaxCount) { continue; }
                    if (seconds < 0L || seconds > sends * MaxSeconds) { continue; }
                    Buckets[PlatformPrefix(code) + hash] = new long[] { sends, seconds };
                }
            }
            return true;
        }
        catch (Exception)
        {
            // 读失败（占用/损坏/半途截断）：已播条目作废，从零起算；文件
            // 通道保留，下次写入会整体重写、顺带修复文件（仅限 v3）。
            Buckets.Clear();
            return false;
        }
    }

    private static bool IsHex64(string value)
    {
        if (value == null || value.Length != HashLength) { return false; }
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
            if (!ok) { return false; }
        }
        return true;
    }

    // ------------------------------------------------------------------
    //  文件读写：整文件重写（先 .tmp 后原子替换）；任何失败只降级，不外抛
    // ------------------------------------------------------------------
    private static void SaveLocked()
    {
        if (_path == null || !_fileOk) { return; }
        string temporary = _path + ".tmp";
        try
        {
            string directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }
            byte[] plain;
            using (MemoryStream stream = new MemoryStream())
            {
                using (BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8))
                {
                    writer.Write(Magic);
                    writer.Write(_day);
                    // 只写合法平台桶（前缀 's'/'d'/'b'/'o'/'g'/'c' + 64 位
                    // 十六进制）；条数与实写条数一致，防御异常键令文件错位。
                    int valid = 0;
                    foreach (KeyValuePair<string, long[]> pair in Buckets)
                    {
                        if (IsWritableBucket(pair.Key)) { valid++; }
                    }
                    writer.Write(valid);
                    foreach (KeyValuePair<string, long[]> pair in Buckets)
                    {
                        if (!IsWritableBucket(pair.Key)) { continue; }
                        writer.Write((byte)PrefixCode(pair.Key[0]));
                        writer.Write(pair.Key.Substring(1));
                        writer.Write(pair.Value[0]);
                        writer.Write(pair.Value[1]);
                    }
                }
                plain = stream.ToArray();
            }
            File.WriteAllBytes(temporary, plain);
            if (File.Exists(_path))
            {
                File.Replace(temporary, _path, null);
            }
            else
            {
                File.Move(temporary, _path);
            }
        }
        catch (Exception)
        {
            _fileOk = false;   // 一次失败即停写，避免每次入账都付异常成本
        }
        finally
        {
            try { if (File.Exists(temporary)) { File.Delete(temporary); } } catch (Exception) { }
        }
    }

    private static bool IsWritableBucket(string bucketKey)
    {
        return bucketKey != null
            && bucketKey.Length == HashLength + 1
            && PrefixCode(bucketKey[0]) >= 0;
    }

    private static long ClampSeconds(long value)
    {
        if (value < 0L) { return 0L; }
        if (value > MaxSeconds) { return MaxSeconds; }
        return value;
    }
}
