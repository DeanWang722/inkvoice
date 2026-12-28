// ============================================================================
//  Timing.cs —— 听写计时统计（全局静态类，无命名空间）
//
//  目标环境：C# 5 / .NET Framework 4.x / Windows，x64。
//  类型为全局类型（无命名空间）：public static class Timing。
//
//  用法：
//      Timing.Record("success", totalMs, releaseMs);   // 每次听写结束记一次，绝不抛异常
//      string text = Timing.Summary();                 // 近一小时的中文统计
//
//  实现要点：
//    * 独立限量日志：%LOCALAPPDATA%\inkvoice\timing.log（与 Python 端
//      日志互不影响）。每行仅 4 个字段“unix秒;状态;总毫秒;松键毫秒”，只保留
//      最近一小时、至多 MaxEntries 条，文件尺寸自然封顶（百 KB 级）；随写随压
//      缩，任何文件错误只把本进程降级为纯内存统计，不外抛。
//    * 不存文本与密钥：status 归一化为至多 16 字符的小写 [a-z0-9_-] 短标记，
//      中文与其他符号一律丢弃，空值记 "unknown"；识别文本、请求内容、密钥等
//      永不落盘。
//    * 两个公开入口全部 catch-all，任何内部异常都不外抛。
//    * 线程安全：单一锁保护全部可变状态，文件操作全部持锁串行。
// ============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

/// <summary>
/// 听写计时统计：Record() 记录一次听写耗时，Summary() 返回近一小时的中文
/// 统计。数据只存本机 LocalAppData 的独立限量日志，不保存任何识别文本或
/// 密钥；两个方法在任何内部错误下都绝不抛出异常。
/// </summary>
public static class Timing
{
    // ---------- 限额常量 ----------
    private const long HourSeconds = 3600L;                  // 统计窗口：近一小时
    private const int MaxEntries = 4096;                    // 内存/文件最多保留条数
    private const int CompactEvery = 256;                   // 每写 256 条压缩重写一次文件
    private const int MaxStatusLength = 16;                  // 状态短标记最大长度
    private const int MaxStatusShown = 6;                   // Summary 最多列出的状态种数
    private const long MaxMs = 86400000L;                   // 单值毫秒上限（24 小时，防御异常入参）
    private const long MaxFileBytes = 2L * 1024L * 1024L;   // 超过视为异常文件，不再加载
    private const long MaxUnixSeconds = 4102444800L;        // 2100-01-01，解析合法区间

    private const string AppDirName = "inkvoice";
    private const string LogFileName = "timing.log";
    private const string UnknownStatus = "unknown";

    // ---------- 可变状态（仅持 Sync 访问） ----------
    private static readonly object Sync = new object();
    private static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
    private static readonly List<Entry> Entries = new List<Entry>();

    private sealed class Entry
    {
        public long Sec;        // unix 秒
        public string Status;   // 归一化短标记
        public long TotalMs;    // 总耗时（从按下算起）
        public long ReleaseMs;  // 松键后耗时
    }

    private static bool _loaded;          // 是否已尝试加载文件（只尝试一次）
    private static bool _fileOk = true;  // 文件通道可用；失败即降级纯内存
    private static string _path;         // 日志完整路径
    private static int _sinceCompact;   // 距上次压缩重写的写入条数

    /// <summary>
    /// 记录一次听写耗时：totalMs 从按下按键算起（含说话），releaseMs 从松开
    /// 按键算到处理结束。status 仅作归一化短标记参与统计，不保存原文本。
    /// 任何内部错误均静默忽略，绝不抛异常。
    /// </summary>
    public static void Record(string status, long totalMs, long releaseMs)
    {
        try
        {
            Entry e = new Entry();
            e.Sec = UnixSeconds();
            e.Status = SanitizeStatus(status);
            e.TotalMs = ClampMs(totalMs);
            e.ReleaseMs = ClampMs(releaseMs);

            lock (Sync)
            {
                EnsureLoaded();
                Entries.Add(e);
                TrimLocked(e.Sec);

                if (_fileOk)
                {
                    AppendFileLocked(e);
                    _sinceCompact++;
                    if (_sinceCompact >= CompactEvery)
                    {
                        RewriteFileLocked();
                        _sinceCompact = 0;
                    }
                }
            }
        }
        catch (Exception)
        {
            // 静默：计时统计绝不影响主流程。
        }
    }

    /// <summary>
    /// 近一小时的中文统计：总次数、各状态分布（按次数降序）、松键后耗时
    /// p50/p95/最大、总耗时平均/最大。任何内部错误均降级为提示文本，
    /// 绝不抛异常。
    /// </summary>
    public static string Summary()
    {
        try
        {
            long now = UnixSeconds();
            long cutoff = now - HourSeconds;
            int count = 0;
            long totalSum = 0L;
            long totalMax = 0L;
            Dictionary<string, int> byStatus = new Dictionary<string, int>();
            List<long> releaseValues = new List<long>();

            lock (Sync)
            {
                EnsureLoaded();
                TrimLocked(now);
                for (int i = 0; i < Entries.Count; i++)
                {
                    Entry e = Entries[i];
                    if (e.Sec < cutoff) { continue; }
                    count++;
                    totalSum += e.TotalMs;
                    if (e.TotalMs > totalMax) { totalMax = e.TotalMs; }
                    releaseValues.Add(e.ReleaseMs);
                    int c;
                    if (!byStatus.TryGetValue(e.Status, out c)) { c = 0; }
                    byStatus[e.Status] = c + 1;
                }
            }

            if (count == 0)
            {
                return "近一小时暂无听写记录。";
            }

            long releaseMax = 0L;
            for (int i = 0; i < releaseValues.Count; i++)
            {
                if (releaseValues[i] > releaseMax) { releaseMax = releaseValues[i]; }
            }
            long releaseP50 = Percentile(releaseValues, 0.50);
            long releaseP95 = Percentile(releaseValues, 0.95);

            StringBuilder sb = new StringBuilder();
            sb.Append("近一小时共 ").Append(Num(count)).Append(" 次听写");
            string statusPart = FormatStatusCounts(byStatus);
            if (statusPart.Length > 0)
            {
                sb.Append("：").Append(statusPart);
            }
            sb.Append("；松键后耗时 p50 ").Append(Num(releaseP50))
              .Append("ms、p95 ").Append(Num(releaseP95))
              .Append("ms、最大 ").Append(Num(releaseMax)).Append("ms");
            sb.Append("；总耗时平均 ").Append(Avg(totalSum, count))
              .Append("ms、最大 ").Append(Num(totalMax)).Append("ms。");
            return sb.ToString();
        }
        catch (Exception)
        {
            return "计时统计暂不可用。";
        }
    }

    // ------------------------------------------------------------------
    //  归一化 / 数值工具
    // ------------------------------------------------------------------
    private static long UnixSeconds()
    {
        return (long)(DateTime.UtcNow - UnixEpoch).TotalSeconds;
    }

    private static long ClampMs(long v)
    {
        if (v < 0L) { return 0L; }
        if (v > MaxMs) { return MaxMs; }
        return v;
    }

    // status -> 至多 16 字符小写 [a-z0-9_-] 短标记；中文等其余字符一律丢弃，
    // 丢弃殆尽则记 "unknown"。不保留任何原文本，杜绝内容/密钥落盘。
    private static string SanitizeStatus(string status)
    {
        if (status == null) { return UnknownStatus; }
        StringBuilder b = new StringBuilder(MaxStatusLength);
        for (int i = 0; i < status.Length; i++)
        {
            char c = status[i];
            if (c >= 'A' && c <= 'Z') { c = (char)(c - 'A' + 'a'); }
            bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_';
            if (!ok) { continue; }
            b.Append(c);
            if (b.Length >= MaxStatusLength) { break; }
        }
        if (b.Length == 0) { return UnknownStatus; }
        return b.ToString();
    }

    private static string Num(long v)
    {
        return v.ToString(CultureInfo.InvariantCulture);
    }

    private static string Avg(long sum, int count)
    {
        if (count <= 0) { return "0"; }
        long avg = (long)Math.Round((double)sum / (double)count);
        return avg.ToString(CultureInfo.InvariantCulture);
    }

    // 就近取位（nearest-rank）：p∈(0,1]，取升序第 ceil(p*n) 个值；入参就地排序。
    private static long Percentile(List<long> values, double p)
    {
        if (values == null || values.Count == 0) { return 0L; }
        values.Sort();
        double rank = Math.Ceiling(p * (double)values.Count);
        int idx = (int)rank - 1;
        if (idx < 0) { idx = 0; }
        if (idx >= values.Count) { idx = values.Count - 1; }
        return values[idx];
    }

    private static string FormatStatusCounts(Dictionary<string, int> byStatus)
    {
        List<KeyValuePair<string, int>> list = new List<KeyValuePair<string, int>>(byStatus);
        list.Sort(CompareStatusCount);
        StringBuilder sb = new StringBuilder();
        int shown = 0;
        for (int i = 0; i < list.Count && shown < MaxStatusShown; i++)
        {
            if (shown > 0) { sb.Append("、"); }
            sb.Append(list[i].Key).Append(' ').Append(Num(list[i].Value)).Append(" 次");
            shown++;
        }
        if (list.Count > shown)
        {
            if (shown > 0) { sb.Append("、"); }
            sb.Append("其余 ").Append(Num(list.Count - shown)).Append(" 种状态");
        }
        return sb.ToString();
    }

    private static int CompareStatusCount(KeyValuePair<string, int> a, KeyValuePair<string, int> b)
    {
        int d = b.Value - a.Value;
        if (d != 0) { return d; }
        return string.CompareOrdinal(a.Key, b.Key);
    }

    // ------------------------------------------------------------------
    //  内存维护（以下方法调用方必须已持有 Sync）
    // ------------------------------------------------------------------
    // 丢弃一小时前的条目并封顶条数。Entries 基本按时间升序（系统时钟回拨时
    // 个别乱序尾部条目可能暂留，但条数封顶保证内存/文件始终有界）。
    private static void TrimLocked(long now)
    {
        long cutoff = now - HourSeconds;
        int first = 0;
        while (first < Entries.Count && Entries[first].Sec < cutoff) { first++; }
        if (first > 0) { Entries.RemoveRange(0, first); }
        if (Entries.Count > MaxEntries) { Entries.RemoveRange(0, Entries.Count - MaxEntries); }
    }

    private static void EnsureLoaded()
    {
        if (_loaded) { return; }
        _loaded = true;
        try
        {
            string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(baseDir))
            {
                _fileOk = false;
                return;
            }
            _path = Path.Combine(Path.Combine(baseDir, AppDirName), LogFileName);
            if (!File.Exists(_path)) { return; }

            FileInfo info = new FileInfo(_path);
            if (info.Length > MaxFileBytes) { return; }   // 异常超大文件：不加载，压缩时覆盖重写

            string[] lines = File.ReadAllLines(_path, Utf8NoBom);
            int start = 0;
            if (lines.Length > MaxEntries) { start = lines.Length - MaxEntries; }
            for (int i = start; i < lines.Length; i++)
            {
                Entry e = ParseLine(lines[i]);
                if (e != null) { Entries.Add(e); }
            }
            Entries.Sort(CompareEntryTime);

            // 文件中残留过期行（如上次会话遗留）：立即压缩一次，防止只增不减。
            if (Entries.Count > 0 && Entries[0].Sec < UnixSeconds() - HourSeconds)
            {
                RewriteFileLocked();
            }
        }
        catch (Exception)
        {
            _fileOk = false;   // 读失败（占用/损坏等）：本进程降级纯内存
        }
    }

    private static int CompareEntryTime(Entry a, Entry b)
    {
        return a.Sec.CompareTo(b.Sec);
    }

    private static Entry ParseLine(string line)
    {
        if (line == null) { return null; }
        string[] parts = line.Split(';');
        if (parts.Length != 4) { return null; }
        long sec;
        long total;
        long release;
        if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out sec)) { return null; }
        if (!long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out total)) { return null; }
        if (!long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out release)) { return null; }
        if (sec < 0L || sec > MaxUnixSeconds) { return null; }

        Entry e = new Entry();
        e.Sec = sec;
        e.Status = SanitizeStatus(parts[1]);
        e.TotalMs = ClampMs(total);
        e.ReleaseMs = ClampMs(release);
        return e;
    }

    // ------------------------------------------------------------------
    //  文件读写（独立限量日志；任何失败只降级，不外抛）
    // ------------------------------------------------------------------
    private static void AppendFileLocked(Entry e)
    {
        try
        {
            EnsureDirLocked();
            File.AppendAllText(_path, LineOf(e), Utf8NoBom);
        }
        catch (Exception)
        {
            _fileOk = false;   // 一次失败即停写，避免每条记录都付异常成本
        }
    }

    private static void RewriteFileLocked()
    {
        if (!_fileOk || string.IsNullOrEmpty(_path)) { return; }
        string tmp = _path + ".tmp";
        try
        {
            EnsureDirLocked();
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < Entries.Count; i++)
            {
                sb.Append(LineOf(Entries[i]));
            }
            File.WriteAllText(tmp, sb.ToString(), Utf8NoBom);
            File.Copy(tmp, _path, true);
        }
        catch (Exception)
        {
            _fileOk = false;
        }
        finally
        {
            try { if (File.Exists(tmp)) { File.Delete(tmp); } } catch (Exception) { }
        }
    }

    private static void EnsureDirLocked()
    {
        string dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) { Directory.CreateDirectory(dir); }
    }

    private static string LineOf(Entry e)
    {
        return e.Sec.ToString(CultureInfo.InvariantCulture) + ";"
             + e.Status + ";"
             + e.TotalMs.ToString(CultureInfo.InvariantCulture) + ";"
             + e.ReleaseMs.ToString(CultureInfo.InvariantCulture) + "\n";
    }
}
