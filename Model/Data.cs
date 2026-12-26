using System.IO;
using System.Text.Json;

namespace CurveScope.Model;

/// <summary>"A test is running" marker. If the PC dies, the next start knows which core / value / test was running.</summary>
public sealed class Pending
{
    public int Core { get; set; }
    public int Value { get; set; }
    public string Load { get; set; }               // test id
    public DateTime Started { get; set; }
}

/// <summary>State of one core</summary>
public sealed class AutoCore
{
    public int Core { get; set; }
    public int Value { get; set; }                 // value being tested now (tuning: the candidate; equal to Good between steps)
    public int? Good { get; set; }                 // tuning: this core's value in the current known-good combination of all cores
    public bool Capped { get; set; }               // tuning: the limit in the real combination was found (one deeper failed, or the floor)
    public bool UniformDone { get; set; }          // tuning: this core no longer takes part in "all cores go deeper together"
    public int? SoloOk { get; set; }               // tuning: deepest value at which this core passed the single-core tests in the combination
    public int? SoloRef { get; set; }              // tuning: the known-good value when the one-at-a-time phase reached this core (depth is counted from here until the first single-core pass)
    public int UpStep { get; set; }                // tuning: how far the core moved toward 0 the last time it failed alone at its known-good value
    public int Flaky { get; set; }                 // tuning: times this core's test ended early at its known-good value while another core was the one being tried
    public int Blamed { get; set; }                // tuning: times other cores took the blame while this core was tried at the current value
    public int[] CapWith { get; set; }             // tuning: every core's value when this core's limit was recorded (if one of them fails later, the limit is tried again)
    public int? CapPrev { get; set; }              // tuning: FailedAt before the limit was recorded
    public bool SoloEvery { get; set; }            // tuning: this core has failed alone, so every step tests it alone too (single-core boost is its limit)
    public double SecondsAtValue { get; set; }     // clean test time at this value
    public int CleanPasses { get; set; }           // complete passes of the required sequence at this value
    public List<string> PassedLoads { get; set; } = new();   // items passed at this value: "<test id>#<round>"
    public int? Confirmed { get; set; }            // deepest value that passed the full single-core sequence (heavy and light rounds). Validation skips the single-core stage for values no deeper than this
    public int Failures { get; set; }
    public int? FailedAt { get; set; }             // shallowest value that ever failed. Never go to or below it again
    public int? LastGood { get; set; }             // deepest value that passed what it needed
    public bool Stopped { get; set; }              // failed even at 0 → give up on this core
    public string Doubt { get; set; }              // test id that ended early without a computation error (being re-checked)
    public List<string> FailedTests { get; set; } = new();   // test ids that failed on this core, most recent first (run these first)
    public List<string> Events { get; set; } = new();
}

/// <summary>Auto tune / final validation / unstable-core scan. Saved so the run resumes after a crash.</summary>
public sealed class AutoState
{
    public int Schema { get; set; }                // 5 = current (tuning searches in the real combination). 3 and 4 are migrated on load
    public string Mode { get; set; } = "Tune";     // Tune / Verify / Hunt
    public int VerifyCrashes { get; set; }         // crashes / unattributed WHEA during validation (all cores at candidate values → cause unknown)
    public int[] BiosValues { get; set; }          // values to restore when stopping
    public List<AutoCore> Cores { get; set; } = new();
    public int Iteration { get; set; }
    public int Pos { get; set; }
    public int SecondsPerCore { get; set; } = 60;  // screening seconds per test
    public int Margin { get; set; } = 0;           // recommended = limit + Margin (toward 0). 0: the long final validation is the buffer
    public int RequiredRounds { get; set; } = 2;   // heavy-load rounds needed for confirmation
    public int LightRounds { get; set; } = 2;      // light-load rounds needed for confirmation (Thorough 2 / Standard 1)
    public int CoarseStep { get; set; } = 2;       // step while far from the limit
    public int FineStep { get; set; } = 1;         // step near the limit
    public int Floor { get; set; } = -50;          // deepest value this CPU accepts
    public int MaxValue { get; set; } = 0;
    public DateTime Started { get; set; }
    public double TotalSeconds { get; set; }
    public double CrashCostSeconds { get; set; } = 270;   // measured time a crash costs when someone restarts the PC (failure → running again)
    public int? HuntFoundCore { get; set; }
    public string HuntFoundWhy { get; set; }
    public bool HuntForever { get; set; }
    public bool HuntNotFound { get; set; }
    public bool TuneDone { get; set; }
    // Tuning: Base = the starting values (BIOS) must survive all cores loaded together
    //         All  = all cores go deeper together (fast) until something fails
    //         Core = one core at a time goes deeper; every step is tested with that core alone and with all cores together
    public string TunePhase { get; set; } = "Base";
    public int Crashes { get; set; }               // PC crashes during this run (repeated crashes are a risk for Windows itself)
    public List<string> GpuExcused { get; set; } = new();   // crash keys not counted after a graphics driver error or a display change (once per test and values; twice after a display change)
    public string LastCrashKey { get; set; }       // the test and values of the last crash (the same point twice in a row holds the automatic continue)
    public string HoldReason { get; set; }         // why the automatic continue waits for the user (null = it may continue)
    public DateTime? LastCrashAt { get; set; }     // when the last PC crash of this run was recorded
    public DateTime? PrevCrashAt { get; set; }     // the one before it (two crashes close together stop the automatic continue)
    public int CrashStreak { get; set; }           // PC crashes in a row without a passed test in between (stops the automatic continue)
    public bool Uniform { get; set; }              // one value for all cores (the BIOS "All Cores" setting): the cores always share one value
    public bool BaseSet { get; set; }              // the starting values were taken from the BIOS values (done once, when the run first starts)

    // Validation stages: AllCore → PerCore → Idle → Perf → Done (all cores first: it is the fastest way to find a problem)
    public string VerifyStage { get; set; } = "AllCore";
    public List<string> AllCorePassed { get; set; } = new();
    public double IdleSeconds { get; set; }
    public List<string> PerfNotes { get; set; } = new();
    public string VerifySource { get; set; }       // "Tune" / "Bios"
    // Validation: the one core that had an error (computation error or WHEA) in an all-core test, the value it was moved to, and that test.
    // If the PC crashes while that test runs again with nothing else changed, that core is the likely cause and only it moves
    // (once: a second crash there moves every core). Cleared when the test passes or every core moves.
    public int? SuspectCore { get; set; }
    public int SuspectValue { get; set; }
    public string SuspectLoad { get; set; }
    public bool SuspectCrashed { get; set; }

    /// <summary>Recommended = the limit found in the real combination + margin. null until the core's limit is known.</summary>
    /// One value for all cores: the shallowest core limit, once every core is finished (a core that ended shallower alone sets it).
    public int? Recommended(AutoCore c)
    {
        if (Uniform)
            return Cores.All(x => !x.Stopped && CoreDone(x) && x.Good != null) ? Math.Min(Cores.Max(x => x.Good.Value) + Margin, MaxValue) : null;
        return !c.Stopped && CoreDone(c) && c.Good is int g ? Math.Min(g + Margin, MaxValue) : null;
    }

    /// <summary>Tuning finished for this core: its limit with all cores loaded is found, and that value also passed with the core alone</summary>
    public bool CoreDone(AutoCore c) => c.Stopped || (c.Capped && c.Good is int g && c.SoloOk is int s && s <= g);
}

public sealed class Settings
{
    public int SearchSeconds { get; set; } = 60;
    public int Margin { get; set; } = 0;   // the final validation (hours of tests on these values) is the buffer, not a fixed step back
    public string Depth { get; set; } = "Thorough";     // final validation, each core alone: Thorough = heavy ×2, light ×2 / Standard = ×1 each
    public bool Uniform { get; set; } = false;          // auto tune: one value for all cores instead of a value per core
    public string StartFrom { get; set; } = "Bios";     // where a new auto tune starts: "Bios" / "All" (StartAll on every core) / "PerCore" (StartCores)
    public int? StartAll { get; set; }                  // null = not entered or out of range
    public int[] StartCores { get; set; }               // int.MinValue = not entered or out of range
    public bool AutoVerify { get; set; } = true;
    public bool HuntForever { get; set; } = false;
    public bool Notify { get; set; } = true;
    public bool NotifyOtherLoad { get; set; } = true;
    public bool PauseOnOtherLoad { get; set; } = true;
    public bool TrayOnMinimize { get; set; } = true;
    public bool AutoStartAsked { get; set; }             // the "start CurveScope at sign-in?" question was already asked
    public bool AutoResume { get; set; } = true;        // after a PC crash, continue the run by itself the next time CurveScope starts
    public int IdleMinutes { get; set; } = 30;
    public string Language { get; set; } = "auto";
    public bool ExperimentalAcknowledged { get; set; }  // the "not validated on this CPU generation yet" notice was shown
}

public sealed class Store
{
    public int Version { get; set; } = 6;
    public Pending Pending { get; set; }
    public bool ResumeOnStart { get; set; }        // a run was handed over (background → window) and continues when CurveScope opens
    public AutoState Auto { get; set; }
    public AutoState LastTune { get; set; }
    public AutoState LastVerify { get; set; }
    public int SecondsPerCore { get; set; } = 60;  // legacy
    public int Margin { get; set; } = 0;           // legacy
    public Settings Settings { get; set; }
    public DateTime WatchSince { get; set; }
    public List<string> WatchLog { get; set; } = new();
    public Dictionary<string, double> LoadSeconds { get; set; } = new();   // measured duration per test id (for the ETA)
    // failures (computation error, WHEA, PC crash) per all-core validation test on this PC, counting the matching tuning test too.
    // Kept across runs: validation runs the tests that failed most often first, so a problem shows up sooner.
    public Dictionary<string, int> AllCoreFails { get; set; } = new();
    // Set when CurveScope writes test values, cleared when the BIOS values are written back.
    // While set and no reboot happened since, the CPU holds CurveScope's values, not the BIOS values.
    public DateTime? AppliedAt { get; set; }

    static string Dir => Environment.GetEnvironmentVariable("CURVESCOPE_DATA") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CurveScope");
    static string FilePath => Path.Combine(Dir, "data.json");
    static readonly JsonSerializerOptions Opt = new() { WriteIndented = true };

    /// <summary>The record file exists but could not be read: this store must never be saved over it</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool LoadFailed { get; private set; }

    /// <summary>Read the file, retrying while another CurveScope is replacing it</summary>
    static string ReadRecord()
    {
        for (int i = 0; ; i++)
        {
            try { return File.ReadAllText(FilePath); }
            catch (IOException) when (i < 25) { System.Threading.Thread.Sleep(200); }
        }
    }

    public static Store Load()
    {
        Store s = null;
        bool failed = false;
        try
        {
            if (File.Exists(FilePath))
            {
                s = JsonSerializer.Deserialize<Store>(ReadRecord());
                if (s == null || s.Version < 4)
                {
                    File.Copy(FilePath, FilePath + ".old.bak", true);   // too old: keep a backup, start fresh
                    s = null;
                }
                else
                {
                    if (s.Version < 5) { File.Copy(FilePath, FilePath + ".v4.bak", true); Migration.FromV4(s); }
                    if (s.Version < 6) { File.Copy(FilePath, FilePath + ".v5.bak", true); Migration.FromV5(s); }
                }
            }
        }
        catch { try { File.Copy(FilePath, FilePath + $".broken-{DateTime.Now:yyyyMMddHHmmss}", true); } catch { } s = null; failed = File.Exists(FilePath); }
        s ??= new Store();
        s.LoadFailed = failed;
        s.Settings ??= new Settings { SearchSeconds = s.SecondsPerCore, Margin = s.Margin };
        if (s.WatchSince == default) s.WatchSince = DateTime.Now;
        return s;
    }

    /// <summary>Write fully to disk before replacing, so a freeze + hard reset cannot lose the record.</summary>
    public bool Save()
    {
        if (LoadFailed) return false;   // the file on disk could not be read: keep it rather than replace it with this empty record
        Directory.CreateDirectory(Dir);
        Snapshot();
        string tmp = FilePath + ".tmp";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this, Opt);
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(true);
        }
        // MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH: returns only when the rename is on the disk
        if (!MoveFileEx(tmp, FilePath, 0x1 | 0x8)) File.Move(tmp, FilePath, true);
        try
        {
            using var h = File.OpenHandle(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            FlushFileBuffers(h);
        }
        catch { }
        return true;
    }

    /// <summary>
    /// A copy of the record before it is replaced, at most once an hour (the last 48 kept), and always before a save that would
    /// leave no tuning or validation record where there was one. A record is never lost to a single bad save.
    /// </summary>
    void Snapshot()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            string dir = Path.Combine(Dir, "snapshots");
            Directory.CreateDirectory(dir);
            // only a save that removes a record that is on the disk now: with no record on either side, every save (a setting,
            // a typed value) would add a copy and push the real ones (hourly, before-clear) out of the last 48
            bool clearing = Auto == null && LastTune == null && LastVerify == null && FileHasRecord(FilePath);
            string name = clearing ? $"data-{DateTime.Now:yyyyMMdd-HHmmss}-before-clear.json" : $"data-{DateTime.Now:yyyyMMdd-HH}.json";
            string dst = Path.Combine(dir, name);
            if (File.Exists(dst)) return;
            File.Copy(FilePath, dst);
            var old = new DirectoryInfo(dir).GetFiles("data-*.json").OrderByDescending(f => f.LastWriteTimeUtc).Skip(48);
            foreach (var f in old) try { f.Delete(); } catch { }
        }
        catch { }
    }

    /// <summary>The file on the disk holds a tuning or validation record (unreadable counts as yes, so a copy is kept)</summary>
    internal static bool FileHasRecord(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            foreach (var n in new[] { "Auto", "LastTune", "LastVerify" })
                if (doc.RootElement.TryGetProperty(n, out var e) && e.ValueKind == JsonValueKind.Object) return true;
            return false;
        }
        catch { return true; }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool FlushFileBuffers(Microsoft.Win32.SafeHandles.SafeFileHandle h);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    static extern bool MoveFileEx(string from, string to, int flags);

    public static string Folder => Dir;
}

/// <summary>
/// Converts records written by version 4 (Japanese test names, "2 full rounds of all 14 tests") to version 5
/// (test ids, heavy ×2 then light ×N). Nothing that was passed is thrown away.
/// </summary>
public static class Migration
{
    /// <summary>Old (Japanese) test name → new test id. Tests that no longer exist map to null.</summary>
    public static readonly (string Old, string Id)[] Names =
    {
        // screening
        ("探索: Prime95 AVX-512 Small FFT", "s-p95-avx512"),
        ("探索: y-cruncher 24-ZN5 (AVX-512)", "s-yc-avx512-1t"),
        ("探索: Prime95 AVX2 Small FFT", "s-p95-avx2"),
        ("探索: y-cruncher 19-ZN2 (AVX2)", "s-yc-avx2-1t"),
        ("探索: Prime95 SSE Small FFT", "s-p95-sse"),
        ("探索: y-cruncher 04-P4P (SSE)", "s-yc-sse"),
        ("探索: Prime95 SSE Large FFT", null),
        ("探索: Prime95 SSE Huge FFT", null),
        // heavy (longest names first where one is a prefix of another)
        ("確認: y-cruncher 24-ZN5 (AVX-512) 2 スレッド 8 分", "h-yc-avx512-2t"),
        ("確認: y-cruncher 24-ZN5 (AVX-512) 8 分", "h-yc-avx512-1t"),
        ("確認: Prime95 AVX-512 Small FFT 6 分", "h-p95-avx512-1t"),
        ("確認: y-cruncher 19-ZN2 (AVX2) 一時停止なし 8 分", "h-yc-avx2-1t-nopause"),
        ("確認: y-cruncher 19-ZN2 (AVX2) 2 スレッド 8 分", "h-yc-avx2-2t"),
        ("確認: y-cruncher 19-ZN2 (AVX2) 8 分", "h-yc-avx2-1t"),
        ("確認: Prime95 AVX2 Small FFT 6 分", "h-p95-avx2-1t"),
        // light
        ("確認: Prime95 SSE Small FFT 一時停止なし 6 分", "l-p95-sse-small-nopause"),
        ("確認: Prime95 SSE Small FFT 6 分", "l-p95-sse-small"),
        ("確認: y-cruncher 04-P4P (SSE) 8 分", "l-yc-sse"),
        ("確認: Prime95 SSE Huge FFT (1 周)", "l-p95-huge-cycle"),
        ("確認: Prime95 SSE Large FFT (1 周)", "l-p95-large-cycle"),
        ("切替: Prime95 SSE Small FFT スレッド行き来 10 分", "l-p95-float"),
        ("切替: Prime95 SSE Huge FFT 頻繁な一時停止 10 分", "l-p95-huge-pause"),
        // all-core
        ("全コア: Prime95 AVX-512 Small FFT", "a-p95-avx512"),
        ("全コア: y-cruncher 24-ZN5 (AVX-512)", "a-yc-avx512-2t"),
        ("全コア: Prime95 AVX2 Small FFT", "a-p95-avx2"),
        ("全コア: y-cruncher 19-ZN2 (AVX2)", "a-yc-avx2"),
        ("全コア: Prime95 SSE Small FFT", "a-p95-sse"),
        ("全コア: y-cruncher 04-P4P (SSE)", "a-yc-sse"),
    };

    /// <summary>Id for an old name (exact match first, then the longest old name contained in the text)</summary>
    public static string IdOf(string oldText)
    {
        if (string.IsNullOrEmpty(oldText)) return null;
        foreach (var (o, id) in Names) if (o == oldText) return id;
        foreach (var (o, id) in Names.OrderByDescending(n => n.Old.Length)) if (oldText.Contains(o)) return id;
        return null;
    }

    public static void FromV4(Store s)
    {
        foreach (var st in new[] { s.Auto, s.LastTune, s.LastVerify }) if (st != null) FromSchema3(st);
        if (s.Pending != null) s.Pending.Load = IdOf(s.Pending.Load) ?? s.Pending.Load;
        var ls = new Dictionary<string, double>();
        foreach (var (k, v) in s.LoadSeconds) if (IdOf(k) is string id) ls[id] = v;
        s.LoadSeconds = ls;
        // Version 4 and earlier were Japanese only: keep the language its users already had
        if (s.Settings != null && (string.IsNullOrEmpty(s.Settings.Language) || s.Settings.Language == "auto")) s.Settings.Language = "ja";
        else if (s.Settings == null) s.Settings = new Settings { SearchSeconds = s.SecondsPerCore, Margin = s.Margin, Language = "ja" };
        s.Version = 5;
    }

    /// <summary>
    /// Version 5 → 6: tuning no longer finds single-core limits (other cores at 0) first. It searches in the real combination.
    /// What the old record learned is kept as bounds: a value that failed alone is never tried again (FailedAt),
    /// and a value that passed the full single-core sequence lets validation skip the single-core stage (Confirmed).
    /// </summary>
    public static void FromV5(Store s)
    {
        foreach (var st in new[] { s.Auto, s.LastTune, s.LastVerify }) if (st != null) FromSchema4(st);
        s.Version = 6;
    }

    public static void FromSchema4(AutoState st)
    {
        if (st.Schema >= 5) return;
        if (st.Mode == "Tune")
        {
            st.TunePhase = "Base"; st.TuneDone = false; st.AllCorePassed.Clear(); st.Pos = 0;
            foreach (var c in st.Cores)
            {
                c.Good = null; c.Capped = false; c.UniformDone = false; c.SoloOk = null; c.SoloRef = null; c.UpStep = 0; c.SoloEvery = false; c.PassedLoads.Clear(); c.CleanPasses = 0; c.SecondsAtValue = 0; c.Doubt = null; c.LastGood = null;
                // c.Value is set from the BIOS values when the run starts
            }
        }
        else if (st.Mode == "Verify" && st.VerifyStage != "Done")
        {
            st.VerifyStage = "AllCore"; st.AllCorePassed.Clear(); st.IdleSeconds = 0; st.PerfNotes.Clear();
        }
        st.Schema = 5;
    }

    public static void FromSchema3(AutoState st)
    {
        if (st.Schema >= 4) return;
        st.LightRounds = 2;                  // version 4 confirmed with 2 rounds of everything = Thorough
        foreach (var c in st.Cores)
        {
            bool near = st.Mode != "Tune" || c.FailedAt != null || c.Value <= st.Floor;
            var oldIds = c.PassedLoads.Select(IdOf).Where(x => x != null).Distinct().ToList();
            var passed = new List<string>();
            if (near && st.Mode == "Tune")
            {
                // v4: CleanPasses = completed rounds of all 14; PassedLoads = the round in progress
                if (c.CleanPasses >= 1)
                {
                    foreach (var (_, id) in Names) if (id != null && (id.StartsWith("h-") || id.StartsWith("l-"))) passed.Add(id + "#1");
                    foreach (var id in oldIds.Where(x => x.StartsWith("h-") || x.StartsWith("l-"))) passed.Add(id + "#2");
                }
                else foreach (var id in oldIds.Where(x => x.StartsWith("h-") || x.StartsWith("l-"))) passed.Add(id + "#1");
                bool done = c.Confirmed is int g && g == c.Value && (c.FailedAt == g - 1 || g <= st.Floor);
                c.CleanPasses = done ? 1 : 0;
                if (done) passed.Clear();
            }
            else foreach (var id in oldIds) passed.Add(id + "#1");
            c.PassedLoads = passed.Distinct().ToList();
            c.Doubt = IdOf(c.Doubt);
            // failed tests, most recent first, from the event history ("... -48 でエラー: 確認: y-cruncher ...")
            c.FailedTests = c.Events.AsEnumerable().Reverse().Where(e => e.Contains("エラー")).Select(IdOf)
                .Where(x => x != null).Distinct().ToList();
        }
        st.AllCorePassed = st.AllCorePassed.Select(IdOf).Where(x => x != null).Distinct().ToList();
        st.Schema = 4;
    }
}
