using System.Diagnostics.Eventing.Reader;
using System.Text.RegularExpressions;

namespace CurveScope.Sensors;

public sealed class WheaEvent
{
    public DateTime Time;
    public int Id;
    public int? ApicId;
    public string Summary;
}

/// <summary>WindowsのシステムログからWHEA(ハードウェアエラー)を読む。</summary>
public static class Whea
{
    static readonly Regex ReApicXml = new(@"<Data Name=['""]ApicId['""]>(\d+)</Data>", RegexOptions.Compiled);
    static readonly Regex ReApicText = new(@"APIC\s*ID\s*[:：]?\s*(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    static readonly Regex ReRaw = new(@"<Data Name=['""]RawData['""]>([0-9A-Fa-f]+)</Data>", RegexOptions.Compiled);
    // プロセッサ汎用エラーセクションの GUID {9876CCAD-47B4-4BDB-B65E-16F193C4F3DB} (UEFI 仕様 N.2.4.1) のバイト列
    static readonly byte[] ProcGeneric = { 0xAD, 0xCC, 0x76, 0x98, 0xB4, 0x47, 0xDB, 0x4B, 0xB6, 0x5E, 0x16, 0xF1, 0x93, 0xC4, 0xF3, 0xDB };

    /// <summary>
    /// CPER (UEFI 仕様 付録 N) から APIC ID を読む。ヘッダー 128 バイト (セクション数 = 10 バイト目)、
    /// セクション記述子 72 バイトずつ (0: 位置, 16: 種類の GUID)。プロセッサ汎用セクションの 152 バイト目が APIC ID (有効ビット 8)。
    /// </summary>
    public static int? ApicFromCper(string hex)
    {
        try
        {
            var b = Convert.FromHexString(hex);
            if (b.Length < 128 || b[0] != (byte)'C' || b[1] != (byte)'P' || b[2] != (byte)'E' || b[3] != (byte)'R') return null;
            int count = BitConverter.ToUInt16(b, 10);
            for (int i = 0; i < count; i++)
            {
                int d = 128 + 72 * i;
                if (d + 72 > b.Length) break;
                if (!b.AsSpan(d + 16, 16).SequenceEqual(ProcGeneric)) continue;
                int off = (int)BitConverter.ToUInt32(b, d);
                if (off + 160 > b.Length) return null;
                ulong valid = BitConverter.ToUInt64(b, off);
                if ((valid & (1UL << 8)) == 0) return null;
                return (int)BitConverter.ToUInt64(b, off + 152);
            }
        }
        catch { }
        return null;
    }

    public static List<WheaEvent> Since(DateTime since)
    {
        var list = new List<WheaEvent>();
        try
        {
            string t = since.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            var q = new EventLogQuery("System", PathType.LogName,
                $"*[System[Provider[@Name='Microsoft-Windows-WHEA-Logger'] and TimeCreated[@SystemTime>='{t}']]]");
            using var reader = new EventLogReader(q);
            for (EventRecord r = reader.ReadEvent(); r != null; r = reader.ReadEvent())
            {
                using (r)
                {
                    var e = new WheaEvent { Time = r.TimeCreated ?? DateTime.Now, Id = r.Id };
                    string xml = null, text = null;
                    try { xml = r.ToXml(); } catch { }
                    var m = xml != null ? ReApicXml.Match(xml) : Match.Empty;
                    if (m.Success) e.ApicId = int.Parse(m.Groups[1].Value);
                    else
                    {
                        try { text = r.FormatDescription(); } catch { }
                        var m2 = text != null ? ReApicText.Match(text) : Match.Empty;
                        if (m2.Success) e.ApicId = int.Parse(m2.Groups[1].Value);
                    }
                    // イベント 47 などは ApicId の項目がない → 生データ (CPER) のプロセッサ汎用セクションから読む
                    if (e.ApicId == null && xml != null)
                    {
                        var raw = ReRaw.Match(xml);
                        if (raw.Success) e.ApicId = ApicFromCper(raw.Groups[1].Value);
                    }
                    if (text == null) { try { text = r.FormatDescription(); } catch { } }
                    e.Summary = (text ?? "").Split('\n').FirstOrDefault()?.Trim();
                    list.Add(e);
                }
            }
        }
        catch { }
        return list;
    }

    /// <summary>APIC ID → core index (Windows order). Set at startup from CPUID on every logical processor.</summary>
    public static Dictionary<int, int> ApicToCore = new();

    /// <summary>Core of a WHEA event: the measured APIC map first, then the usual Zen layout (APIC / 2 with SMT)</summary>
    public static int? CoreOf(WheaEvent e, bool smt) =>
        e.ApicId is not int a ? null : ApicToCore.TryGetValue(a, out int c) ? c : (smt ? a / 2 : a);

    /// <summary>
    /// 予期しない再起動の記録 (Kernel-Power 41 = 正常にシャットダウンせずに再起動した)。
    /// フリーズ→リセットボタン、ブルースクリーン、突然の再起動はここに残る。WHEAが出なくても検出できる。
    /// </summary>
    public static List<DateTime> UnexpectedReboots(DateTime since)
    {
        var list = new List<DateTime>();
        try
        {
            string t = since.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            var q = new EventLogQuery("System", PathType.LogName,
                $"*[System[((Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41) or (Provider[@Name='EventLog'] and EventID=6008)) and TimeCreated[@SystemTime>='{t}']]]");
            using var reader = new EventLogReader(q);
            for (EventRecord r = reader.ReadEvent(); r != null; r = reader.ReadEvent())
                using (r) list.Add(r.TimeCreated ?? DateTime.Now);
        }
        catch { }
        return MergeBoots(list);
    }

    /// <summary>One crash leaves both events at the next start (Kernel-Power 41 and EventLog 6008, seconds apart): times within
    /// 2 minutes of the previous one are the same crash. Two crashes are at least one full restart apart.</summary>
    internal static List<DateTime> MergeBoots(List<DateTime> times)
    {
        var merged = new List<DateTime>();
        foreach (var t in times.OrderBy(x => x))
            if (merged.Count == 0 || (t - merged[^1]).TotalMinutes > 2) merged.Add(t);
        return merged;
    }

    /// <summary>
    /// 正常なシャットダウン・再起動の記録 (User32 1074 = 再起動/シャットダウンの要求、Kernel-General 13 = OSが正常に終了処理をした、EventLog 6006 = 正常に停止した)。
    /// Microsoft の説明では、電源断などでは Kernel-Power 41 が記録されないこともある → 両方なければ呼び出し側で安全側 (落ちた) に倒す。
    /// since 〜 until (今回の起動) の間にあれば true。
    /// </summary>
    public static bool CleanShutdowns(DateTime since, DateTime until)
    {
        try
        {
            string t = since.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), u = until.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            var q = new EventLogQuery("System", PathType.LogName,
                $"*[System[((Provider[@Name='User32'] and EventID=1074) or (Provider[@Name='Microsoft-Windows-Kernel-General'] and EventID=13) or (Provider[@Name='EventLog'] and EventID=6006)) and TimeCreated[@SystemTime>='{t}' and @SystemTime<='{u}']]]");
            using var reader = new EventLogReader(q);
            using var r = reader.ReadEvent();
            return r != null;
        }
        catch { return false; }
    }

    /// <summary>このアプリが異常終了した記録 (Windowsのアプリケーションログ)。計算が壊れてプロセスごと落ちた場合に残る。</summary>
    public static List<DateTime> AppCrashes(DateTime since)
    {
        var list = new List<DateTime>();
        try
        {
            string t = since.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            var q = new EventLogQuery("Application", PathType.LogName,
                $"*[System[(Provider[@Name='Application Error'] or Provider[@Name='.NET Runtime'] or Provider[@Name='Windows Error Reporting']) and TimeCreated[@SystemTime>='{t}']]]");
            using var reader = new EventLogReader(q);
            for (EventRecord r = reader.ReadEvent(); r != null; r = reader.ReadEvent())
                using (r)
                {
                    string xml = "";
                    try { xml = r.ToXml(); } catch { }
                    if (xml.Contains("CurveScope", StringComparison.OrdinalIgnoreCase)) list.Add(r.TimeCreated ?? DateTime.Now);
                }
        }
        catch { }
        return list;
    }

    /// <summary>
    /// Graphics driver errors between two times: NVIDIA (nvlddmkm), AMD (amdkmdag / amdwddmg), Intel (igfx / igfxn) errors,
    /// and Windows' "display driver stopped responding and has recovered" (Display 4101).
    /// A PC that freezes right after one of these is often a graphics card or driver problem, not a Curve Optimizer one.
    /// </summary>
    public static List<(DateTime Time, string Text)> GpuDriverErrors(DateTime since, DateTime until)
    {
        var list = new List<(DateTime, string)>();
        try
        {
            string t = since.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), u = until.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            var q = new EventLogQuery("System", PathType.LogName,
                "*[System[((Provider[@Name='nvlddmkm'] or Provider[@Name='amdkmdag'] or Provider[@Name='amdwddmg'] or Provider[@Name='igfx'] or Provider[@Name='igfxn']) and (Level=1 or Level=2)" +
                $" or (Provider[@Name='Display'] and EventID=4101)) and TimeCreated[@SystemTime>='{t}' and @SystemTime<='{u}']]]");
            using var reader = new EventLogReader(q);
            for (EventRecord r = reader.ReadEvent(); r != null; r = reader.ReadEvent())
                using (r)
                {
                    string detail = "";
                    try { detail = r.ProviderName == "nvlddmkm" && r.Properties.Count > 1 ? r.Properties[1].Value?.ToString() ?? "" : (r.FormatDescription() ?? ""); } catch { }
                    detail = detail.Replace("\r", " ").Replace("\n", " ").Trim();
                    if (detail.Length > 60) detail = detail[..60] + "…";
                    list.Add((r.TimeCreated ?? DateTime.Now, $"{r.ProviderName} {r.Id}" + (detail.Length > 0 ? $": {detail}" : "")));
                }
        }
        catch { }
        return list;
    }

    /// <summary>
    /// Display changes between two times: a monitor that dropped off the bus (Kernel-PnP 1010 for a DISPLAY\ device: switched off,
    /// unplugged, or lost after a mode it cannot show) and display mode changes (Display 4107). A graphics driver can hang a few
    /// minutes after such a change and take the PC down before it logs any error of its own.
    /// </summary>
    public static List<(DateTime Time, string Text)> DisplayChanges(DateTime since, DateTime until)
    {
        var list = new List<(DateTime, string)>();
        string t = since.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ"), u = until.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        string when = $"TimeCreated[@SystemTime>='{t}' and @SystemTime<='{u}']";
        try
        {
            var q = new EventLogQuery("Microsoft-Windows-Kernel-PnP/Device Management", PathType.LogName, $"*[System[EventID=1010 and {when}]]");
            using var reader = new EventLogReader(q);
            for (EventRecord r = reader.ReadEvent(); r != null; r = reader.ReadEvent())
                using (r)
                {
                    string dev = "";
                    try { dev = r.Properties.Count > 0 ? r.Properties[0].Value?.ToString() ?? "" : ""; } catch { }
                    if (!dev.StartsWith(@"DISPLAY\", StringComparison.OrdinalIgnoreCase)) continue;
                    var parts = dev.Split('\\');
                    list.Add((r.TimeCreated ?? DateTime.Now, L10n.T("display disconnected ({0})", parts.Length > 1 ? parts[1] : dev)));
                }
        }
        catch { }
        try
        {
            var q = new EventLogQuery("System", PathType.LogName, $"*[System[Provider[@Name='Display'] and EventID=4107 and {when}]]");
            using var reader = new EventLogReader(q);
            for (EventRecord r = reader.ReadEvent(); r != null; r = reader.ReadEvent())
                using (r) list.Add((r.TimeCreated ?? DateTime.Now, L10n.T("display mode changed")));
        }
        catch { }
        list.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return list;
    }

    /// <summary>The last Windows start (EventLog 6005) at or before a time, or null</summary>
    public static DateTime? StartBefore(DateTime time)
    {
        try
        {
            string t = time.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            var q = new EventLogQuery("System", PathType.LogName,
                $"*[System[Provider[@Name='EventLog'] and EventID=6005 and TimeCreated[@SystemTime<='{t}']]]") { ReverseDirection = true };
            using var reader = new EventLogReader(q);
            using var r = reader.ReadEvent();
            return r?.TimeCreated;
        }
        catch { return null; }
    }

    public static DateTime BootTime() => DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);
}

public enum CrashKind { None, AppCrash, PcCrash, PcCrashNoLog, CleanRestart, GpuCrash }

public static class CrashLogic
{
    /// <summary>
    /// テスト中の印が残っていたときの判定。
    /// 再起動していて、Kernel-Power 41 / EventLog 6008 (正常に終了しなかった) があれば PCが落ちた。
    /// 正常終了の記録だけがあれば、普通に再起動・シャットダウンされた (失敗に数えない)。
    /// どちらの記録もなければ、分からないので安全側 (失敗として扱う)。
    /// </summary>
    public static CrashKind Classify(bool rebooted, bool unexpectedLog, bool cleanLog, bool appCrash) =>
        rebooted ? (unexpectedLog ? CrashKind.PcCrash : cleanLog ? CrashKind.CleanRestart : CrashKind.PcCrashNoLog)
                 : appCrash ? CrashKind.AppCrash : CrashKind.None;

    /// <summary>A PC crash with a graphics driver error or a display change during the test becomes GpuCrash (re-tested once before it counts)</summary>
    public static CrashKind WithGpu(CrashKind kind, bool gpuError) =>
        gpuError && kind is CrashKind.PcCrash or CrashKind.PcCrashNoLog ? CrashKind.GpuCrash : kind;
}
