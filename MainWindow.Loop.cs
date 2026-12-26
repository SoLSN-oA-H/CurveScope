using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using CurveScope.Engine;
using CurveScope.Model;
using CurveScope.Sensors;
using static CurveScope.L10n;

namespace CurveScope;

public partial class MainWindow
{
    // ================================================================== Tests
    /// <summary>Where a test runs: One = 1 thread on one logical CPU / Two = 2 threads (both SMT siblings) / Float = 1 thread allowed on both siblings</summary>
    enum Lp { One, Two, Float }

    /// <summary>
    /// One test. Stage: 'S' = screening (far from the limit, short) / 'H' = heavy load / 'L' = light load and load transitions.
    /// Seconds 0 = the screening time from Settings.
    /// </summary>
    sealed record Load(string Id, string Name, char Stage, int Seconds, Lp Where, Func<int[], int, CancellationToken, Action<int>, PauseGate, TestRun> Run);

    sealed record TestRun(long Errors, bool Exited, bool Started, string Note, long Passes, double Paused);

    /// <summary>A test in a given round. The confirmation sequence is heavy ×2 then light ×N, so the same test appears once per round.</summary>
    sealed record Item(Load L, int Round)
    {
        public string Key => $"{L.Id}#{Round}";
    }

    /// <summary>All-core test (final validation). One process per core, so a computation error points to its core.</summary>
    sealed record AllLoad(string Id, string Name, int Seconds, bool Two, Func<int[], string, int, CancellationToken, EngineResult> Run);

    const string YcAll = "BKT BBP SFTv4 SNT SVT FFTv4 N63 VT3";   // y-cruncher's default 8 tests (same as CoreCycler)

    static string Min(int m) => T("{0} min", m);
    static string Threads(Lp w) => w switch { Lp.Two => T("2 threads"), Lp.Float => T("floating thread"), _ => T("1 thread") };

    /// <summary>
    /// The test list. Why this set and order (see Help and the research notes):
    /// - Screening: heavy tests only, 1 thread and 2 threads. Errors near the limit come mostly from AVX2/AVX-512 loads,
    ///   so screening with heavy loads finds the region of the limit fastest.
    ///   CPUs without AVX-512 (Zen 3) also screen with SSE, because SSE-sensitive cores are reported there.
    /// - Confirmation: heavy ×2 first, then light ×N. Failures come early (fail fast) and the light tests only run on a value that
    ///   already survived the heavy rounds. Nothing is skipped: the confirmed value still passes every test the required number of times.
    /// - 2-thread versions of every heavy test: on the reference PC the two 2-thread tests found 8 errors right after the
    ///   1-thread versions passed at the same value.
    /// - Tests that failed on a core before run first on that core.
    /// </summary>
    List<Load> Loads()
    {
        var l = new List<Load>();
        bool p95 = ExternalEngines.HasPrime95, avx2 = CpuFeatures.HasAvx2Fma, smt = _smt;
        string y5 = CpuFeatures.YcAvx512 is string b5 && ExternalEngines.FindYcBinary(b5) != null ? b5 : null;
        bool p512 = p95 && CpuFeatures.HasAvx512;
        bool y2 = avx2 && ExternalEngines.FindYcBinary(CpuFeatures.YcAvx2) != null, y0 = ExternalEngines.FindYcBinary(CpuFeatures.YcSse) != null;
        string P5 = "Prime95 AVX-512 Small FFT", P2 = "Prime95 AVX2 Small FFT", PS = "Prime95 SSE Small FFT";
        string Y5 = $"y-cruncher {y5} (AVX-512)", Y2 = $"y-cruncher {CpuFeatures.YcAvx2} (AVX2)", Y0 = $"y-cruncher {CpuFeatures.YcSse} (SSE)";

        void P(char st, string id, string eng, string isa, int min, int max, int secs, Lp w = Lp.One, int susp = 10, bool iter = false, string extra = null)
        {
            string name = eng + " · " + Threads(w) + (extra != null ? " · " + extra : "") + (secs > 0 && !iter ? " · " + Min(secs / 60) : "");
            l.Add(new(id, name, st, secs, w, (lp, s, ct, t, g) => P95(lp, isa, min, max, s, ct, t, susp, w == Lp.Float ? 1 : 0, iter, g)));
        }
        void Y(char st, string id, string eng, string bin, int secs, Lp w = Lp.One, int susp = 10, string extra = null)
        {
            string name = eng + " · " + Threads(w) + (extra != null ? " · " + extra : "") + (secs > 0 ? " · " + Min(secs / 60) : "");
            l.Add(new(id, name, st, secs, w, (lp, s, ct, t, g) => Yc(lp, bin, s, ct, t, susp, g)));
        }

        // S: screening (short; each about every 10 s briefly suspended to add idle ↔ load transitions)
        if (y5 != null || p512)
        {
            if (p512) P('S', "s-p95-avx512", P5, "AVX512", 36, 248, 0);
            if (y5 != null) Y('S', "s-yc-avx512-1t", Y5, y5, 0);
            if (y5 != null && smt) Y('S', "s-yc-avx512-2t", Y5, y5, 0, Lp.Two);
            if (p95 && avx2) P('S', "s-p95-avx2", P2, "AVX2", 36, 248, 0);
            if (y2) Y('S', smt ? "s-yc-avx2-2t" : "s-yc-avx2-1t", Y2, CpuFeatures.YcAvx2, 0, smt ? Lp.Two : Lp.One);
        }
        else
        {
            if (p95 && avx2) P('S', "s-p95-avx2", P2, "AVX2", 36, 248, 0);
            if (y2) Y('S', "s-yc-avx2-1t", Y2, CpuFeatures.YcAvx2, 0);
            if (y2 && smt) Y('S', "s-yc-avx2-2t", Y2, CpuFeatures.YcAvx2, 0, Lp.Two);
            if (p95) P('S', "s-p95-sse", PS, "SSE", 36, 248, 0);
            if (y0) Y('S', "s-yc-sse", Y0, CpuFeatures.YcSse, 0);
        }

        // H: heavy loads (AVX-512 → AVX2), 1 and 2 threads
        if (p512) P('H', "h-p95-avx512-1t", P5, "AVX512", 36, 248, 360);
        if (y5 != null && smt) Y('H', "h-yc-avx512-2t", Y5, y5, 480, Lp.Two);
        if (y5 != null) Y('H', "h-yc-avx512-1t", Y5, y5, 480);
        if (p512 && smt) P('H', "h-p95-avx512-2t", P5, "AVX512", 36, 248, 360, Lp.Two);
        if (y2 && smt) Y('H', "h-yc-avx2-2t", Y2, CpuFeatures.YcAvx2, 480, Lp.Two);
        if (p95 && avx2) P('H', "h-p95-avx2-1t", P2, "AVX2", 36, 248, 360);
        if (p95 && avx2 && smt) P('H', "h-p95-avx2-2t", P2, "AVX2", 36, 248, 360, Lp.Two);
        if (y2) Y('H', "h-yc-avx2-1t", Y2, CpuFeatures.YcAvx2, 480);
        if (y2) Y('H', "h-yc-avx2-1t-nopause", Y2, CpuFeatures.YcAvx2, 480, susp: 0, extra: T("no pauses"));

        // L: light loads (highest boost clock) and load transitions
        if (p95) P('L', "l-p95-sse-small", PS, "SSE", 36, 248, 360);
        if (p95) P('L', "l-p95-sse-small-nopause", PS, "SSE", 36, 248, 360, susp: 0, extra: T("no pauses"));
        if (y0) Y('L', "l-yc-sse", Y0, CpuFeatures.YcSse, 480);
        if (p95) P('L', "l-p95-huge-cycle", "Prime95 SSE Huge FFT", "SSE", 8960, 32768, 2400, iter: true, extra: T("1 full cycle"));
        if (p95) P('L', "l-p95-large-cycle", "Prime95 SSE Large FFT", "SSE", 426, 8192, 3600, iter: true, extra: T("1 full cycle"));
        if (p95 && smt) P('L', "l-p95-float", PS, "SSE", 36, 248, 600, Lp.Float, susp: 0);
        if (p95) P('L', "l-p95-huge-pause", "Prime95 SSE Huge FFT", "SSE", 8960, 32768, 600, susp: 3, extra: T("frequent pauses"));
        return l;
    }

    /// <summary>
    /// All cores at once, one process per core (so a computation error still points to its core).
    /// "Bursty" loads are suspended and resumed at random on every core: the number of busy cores and the current change all the time,
    /// like a compiler or a game. That is the kind of load that crashed the reference PC within minutes at values which had passed
    /// every single-core test.
    /// search = the short set that every tuning step must pass; otherwise the long set of final validation.
    /// </summary>
    List<AllLoad> AllCoreLoads(bool search)
    {
        var l = new List<AllLoad>();
        bool p95 = ExternalEngines.HasPrime95, avx2 = CpuFeatures.HasAvx2Fma;
        string y5 = CpuFeatures.YcAvx512 is string b5 && ExternalEngines.FindYcBinary(b5) != null ? b5 : null;
        bool y2 = avx2 && ExternalEngines.FindYcBinary(CpuFeatures.YcAvx2) != null, y0 = ExternalEngines.FindYcBinary(CpuFeatures.YcSse) != null;
        int n = _cores?.Count ?? 0;
        string Cores(bool two) => T("{0} cores × {1}", n, two ? T("2 threads") : T("1 thread"));
        string Name(string eng, bool two, bool burst, int secs) => $"{eng} · {Cores(two)}{(burst ? " · " + T("bursty") : "")} · {Min(secs / 60)}";
        void P(string id, string eng, string isa, int secs, bool two = false, bool burst = false) =>
            l.Add(new(id, Name(eng, two, burst, secs), secs, two, (lp, dir, s, ct) => ExternalEngines.RunPrime95(lp, isa, s, ct, null, 36, 248, 0, lp.Length, false, dir, null, burst)));
        void Y(string id, string eng, string bin, int secs, bool two, bool burst = false) =>
            l.Add(new(id, Name(eng, two, burst, secs), secs, two, (lp, dir, s, ct) => ExternalEngines.RunYCruncher(lp, s, ct, null, bin, YcAll.Split(' '), 0, null, burst)));
        string E5 = $"y-cruncher {y5} (AVX-512)", E2 = $"y-cruncher {CpuFeatures.YcAvx2} (AVX2)", E0 = $"y-cruncher {CpuFeatures.YcSse} (SSE)";
        const string PS = "Prime95 SSE Small FFT";
        if (search)
        {
            // Order = fastest to fail first. Reference PC: all cores at -26 crashed in the bursty AVX2 load within 30 s
            // after passing the bursty SSE load for 3 min; at -30 the bursty SSE load crashed within 40 s; at 0 all three passed.
            if (y2) Y("t-burst-avx2", E2, CpuFeatures.YcAvx2, 180, _smt, true);
            if (p95) P("t-burst-sse", PS, "SSE", 180, _smt, true);
            if (y5 != null) Y("t-heavy-avx512", E5, y5, 180, _smt);
            else if (y2) Y("t-heavy-avx2", E2, CpuFeatures.YcAvx2, 180, _smt);
            return l;
        }
        if (y5 != null) Y("a-yc-avx512-2t", E5, y5, 480, _smt);
        if (p95) P("a-burst-sse", PS, "SSE", 600, _smt, true);
        if (y2) Y("a-burst-avx2", E2, CpuFeatures.YcAvx2, 480, _smt, true);
        if (p95 && CpuFeatures.HasAvx512) P("a-p95-avx512", "Prime95 AVX-512 Small FFT", "AVX512", 600);
        if (p95 && avx2) P("a-p95-avx2", "Prime95 AVX2 Small FFT", "AVX2", 600);
        if (y2) Y("a-yc-avx2", E2, CpuFeatures.YcAvx2, 480, false);
        if (p95) P("a-p95-sse", PS, "SSE", 600);
        if (y0) Y("a-yc-sse", E0, CpuFeatures.YcSse, 480, false);
        return l;
    }

    string NameOf(string id) => _loads.FirstOrDefault(x => x.Id == id)?.Name ?? _allLoads.FirstOrDefault(x => x.Id == id)?.Name ?? _searchAll.FirstOrDefault(x => x.Id == id)?.Name ?? (id switch
    {
        "idle" => T("Idle check"), "perf" => T("Performance check"), _ => id
    });

    static TestRun P95(int[] lps, string isa, int min, int max, int s, CancellationToken ct, Action<int> t, int susp, int threads, bool iter, PauseGate g)
    {
        var r = ExternalEngines.RunPrime95(lps, isa, s, ct, t, min, max, susp, threads, iter, null, g);
        string note = r.StartError ?? (r.Stalled ? T("the computation stopped (no CPU use)") : string.Join(" / ", r.Lines.Where(x => x.Contains("ERROR") || x.Contains("ailure")).Take(2)));
        if (iter && r.HardErrors == 0 && !r.ExitedEarly && !r.Stalled && !ct.IsCancellationRequested)
            note = r.IterationDone ? T("all {0} FFT sizes passed once", r.FftSizesPassed) : T("did not finish one cycle in the time limit ({0} FFT sizes passed)", r.FftSizesPassed);
        return new(r.HardErrors, (r.ExitedEarly || r.Stalled) && r.HardErrors == 0, r.Started, note, r.Passes, r.PausedSeconds);
    }

    static TestRun Yc(int[] lps, string bin, int s, CancellationToken ct, Action<int> t, int susp, PauseGate g)
    {
        var r = ExternalEngines.RunYCruncher(lps, s, ct, t, bin, YcAll.Split(' '), susp, g);
        return new(r.HardErrors, (r.ExitedEarly || r.Stalled) && r.HardErrors == 0, r.Started,
            r.StartError ?? (r.Stalled ? T("the computation stopped (no CPU use)") : string.Join(" / ", r.Lines.Where(x => x.StartsWith("Running") && !x.Contains("Passed")).Take(2))),
            r.Passes, r.PausedSeconds);
    }

    /// <summary>Logical CPUs for a test. Core 0 is tested on its second logical CPU, because Windows and most programs prefer the first (as CoreCycler does).</summary>
    int[] LpsFor(int core, Lp where)
    {
        var lps = _cores[core].LogicalProcessors;
        if (where != Lp.One && lps.Length > 1) return lps;
        return new[] { core == 0 && lps.Length > 1 ? lps[1] : lps[0] };
    }

    // ================================================================== Running
    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
    const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x00000001;

    volatile bool _sleepHappened;
    volatile CancellationTokenSource _testCts;
    double _baseline;   // CPU use of other apps before the run (in logical CPUs)
    // Pause rule (a judgment call): ordinary browser / background use (0.1–1 CPU) does not pause; a game, render or build
    // that keeps 2+ logical CPUs busy for 30 s does. Why: other cores under load at CO 0 raise the shared voltage and hide instability
    // on the tested core; brief activity barely matters. Paused tests are frozen and continue afterwards, so a pause costs little.
    const int LoadAvgSeconds = 30, LoadGraceSeconds = 15;
    double LoadFloor => Math.Max(_baseline, 0.5);
    double StopAt => LoadFloor + 1.5;
    double ResumeBelow => LoadFloor + 0.75;

    [DllImport("kernel32.dll")] static extern bool GetProcessAffinityMask(IntPtr process, out UIntPtr processMask, out UIntPtr systemMask);

    /// <summary>
    /// Another app limits which logical CPUs programs may use (an affinity tool applies its mask to every process, the test
    /// processes too, and puts it back within seconds when CurveScope pins a test to one core). Then a test meant for one core
    /// runs on others and an error is blamed on the wrong core, so no test runs. null = nothing is limited.
    /// </summary>
    static (int Allowed, int Total)? CpuLimit()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            if (!GetProcessAffinityMask(self.Handle, out var pm, out var sm)) return null;
            ulong p = (ulong)pm, s = (ulong)sm;
            return (p & s) == s ? null : (System.Numerics.BitOperations.PopCount(p & s), System.Numerics.BitOperations.PopCount(s));
        }
        catch { return null; }
    }

    /// <summary>CurveScope's own affinity back to every logical CPU (it narrows itself during single-core tests)</summary>
    static void WidenSelf()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            if (GetProcessAffinityMask(self.Handle, out _, out var sm)) self.ProcessorAffinity = (IntPtr)(long)(ulong)sm;
        }
        catch { }
    }

    /// <summary>Before a test: false (and logged) when another app limits the logical CPUs</summary>
    bool CpusFree()
    {
        if (CpuLimit() is not var (allowed, total)) return true;
        Log(T("✖ Another app now limits which logical CPUs programs may use ({0} of {1} allowed). Stopping: the test cannot load each core as intended.", allowed, total));
        return false;
    }

    async Task Run(AutoState st)
    {
        WidenSelf();
        if (CpuLimit() is var (allowed, total))
        {
            string msg = T("Another app limits which logical CPUs programs may use ({0} of {1} allowed). CurveScope cannot load each core as intended, so the test does not start. Close that app (for example a tool that sets core affinity or parks cores), then start or resume again.", allowed, total);
            Log("✖ " + msg);
            ShowBanner(msg);
            Notify(T("The test did not start"), msg, true);
            return;
        }
        _cts = new CancellationTokenSource();
        _userStop = false;
        var ct = _cts.Token;
        SetRunning(true);
        Log(st.Mode switch
        {
            "Verify" => T("■ Final validation started. Values [{0}] on all cores. BIOS values [{1}]", string.Join(", ", st.Cores.Select(c => c.Value)), string.Join(", ", st.BiosValues)),
            "Hunt" => T("■ Unstable-core scan started with the current values [{0}]", string.Join(", ", st.BiosValues)),
            _ => T("■ Auto tune started. BIOS values [{0}] · {1} s per single-core test · margin +{2}", string.Join(", ", st.BiosValues), st.SecondsPerCore, st.Margin)
        });
        if (st.Mode == "Verify" && st.VerifyStage == "AllCore")
        {
            var first = VerifyOrder().Where(l => !st.AllCorePassed.Contains(l.Id) && AllFails(l.Id) > 0).Select(l => l.Name).ToList();
            if (first.Count > 0) Log(T("Tests that failed on this PC before run first: {0}", string.Join(" / ", first)));
        }
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High; } catch { }
        bool finished = false;
        try
        {
            finished = await Task.Run(() =>
            {
                SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED);   // no automatic sleep during a run (manual sleep is detected and not counted)
                try
                {
                    _baseline = MeasureBaseline();
                    Log(T("Other apps use {0:0.00} logical CPUs now. A test pauses if other apps average more than {1:0.00} over {2} s.", _baseline, StopAt, LoadAvgSeconds));
                    return Loop(st, ct);
                }
                finally { SetThreadExecutionState(ES_CONTINUOUS); }
            });
        }
        catch (Exception ex) { Log(T("An error occurred: {0}", ex.Message)); FileLog(ex.ToString()); }
        finally
        {
            RestoreBios(st);
            WidenSelf();   // a single-core test that ended by an exception left CurveScope off its core
            _testingCore = -1;
            lock (_storeLock) { _store.Pending = null; _store.WatchSince = DateTime.Now; }   // WHEA during the run was handled by the run
            SaveStore();
            try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.Normal; } catch { }
            _cts = null;
            SetRunning(false);
            RefreshCards();
            StatusText.Text = T("Stopped. Curve Optimizer is back at the BIOS values.");
            Log(T("■ Stopped. Curve Optimizer restored to the BIOS values [{0}].", string.Join(", ", st.BiosValues)));
        }
        if (!finished || _userStop) return;

        if (st.Mode == "Tune" && st.TuneDone)
        {
            var rec = st.Cores.Select(c => st.Recommended(c)?.ToString() ?? "—");
            string recText = st.Uniform && st.Recommended(st.Cores[0]) is int one ? T("Recommended All Cores value: {0}", one) : T("Recommended values [{0}]", string.Join(", ", rec));
            Log(st.Uniform ? "● " + recText : T("● Every core's limit is found. Recommended values [{0}].", string.Join(", ", rec)));
            Notify(T("Auto tune finished"), recText + "\n" + (S.AutoVerify ? T("Final validation starts now.") : T("Continue with step 2, Final validation.")));
            if (S.AutoVerify && st.Cores.All(c => st.Recommended(c) != null))
            {
                var values = st.Cores.Select(c => st.Recommended(c).Value).ToArray();
                ParkActive();
                var v = NewVerify(st.BiosValues, values, "Tune", st);
                lock (_storeLock) { _store.Auto = v; _store.LastVerify = null; }
                SaveStore();
                ModeVerify.IsChecked = true;
                await Run(v);
            }
        }
        else if (st.Mode == "Verify" && st.VerifyStage == "Done")
        {
            string vals = string.Join(", ", st.Cores.Select(c => c.Value));
            Notify(T("Final validation finished"), (st.Uniform && st.Cores.Select(c => c.Value).Distinct().Count() == 1 ? T("Enter {0} under All Cores in the BIOS", st.Cores[0].Value) : T("Values to enter in the BIOS: [{0}]", vals)) + (st.VerifyCrashes > 0 ? "\n" + T("⚠ {0} problem(s) with an unknown core.", st.VerifyCrashes) : ""), st.VerifyCrashes > 0);
        }
        else if (st.Mode == "Hunt" && st.HuntNotFound)
            Notify(T("Unstable-core scan finished"), T("Every core passed once. No errors were found."));
    }

    /// <summary>
    /// Final validation of a set of values. All cores together first (fastest way to find a problem), then each core alone.
    /// A core whose value already passed the full single-core sequence at this or a deeper value (old records) skips the single-core stage.
    /// </summary>
    AutoState NewVerify(int[] bios, int[] values, string source, AutoState tune = null) => new()
    {
        Schema = 5, Mode = "Verify", BiosValues = bios, Started = DateTime.Now, VerifySource = source, VerifyStage = "AllCore",
        RequiredRounds = S.Depth == "Standard" ? 1 : 2, LightRounds = S.Depth == "Standard" ? 1 : 2,
        SecondsPerCore = S.SearchSeconds, Margin = S.Margin, Floor = _co.MinCo, Uniform = source == "Tune" && tune?.Uniform == true,
        Cores = Enumerable.Range(0, _cores.Count).Select(i => new AutoCore { Core = i, Value = values[i],
            Confirmed = tune?.Cores.FirstOrDefault(c => c.Core == i)?.Confirmed }).ToList()
    };

    static bool SoloConfirmed(AutoCore c) => c.Confirmed is int g && g <= c.Value;

    double MeasureBaseline()
    {
        var pl = new ProcLoad();
        pl.Sample();
        var list = new List<double>();
        for (int i = 0; i < 5; i++) { Thread.Sleep(1000); list.Add(pl.Sample().Total); }
        list.Sort();
        return Math.Min(2.0, list[list.Count / 2]);   // median, capped so a busy moment at start cannot raise the limit much
    }

    /// <summary>
    /// The value every core gets while "ac" is tested.
    /// Validation: every core at its value. Tuning: the tested core at its candidate, the others at their known-good values
    /// (the real combination). Unstable-core scan: the tested core at its value, the others at 0.
    /// </summary>
    int Expected(AutoState st, AutoCore ac, int i) => st.Mode switch
    {
        "Verify" => st.Cores[i].Value,
        "Tune" => ac != null && i == ac.Core ? ac.Value : st.Cores[i].Good ?? st.Cores[i].Value,
        _ => ac != null && i == ac.Core ? ac.Value : 0
    };

    /// <summary>Write every core and read it back</summary>
    bool Apply(Func<int, int> want)
    {
        lock (_storeLock)
        {
            if (_store.AppliedAt == null)
            {
                _store.AppliedAt = DateTime.Now;   // persist the recovery marker before the first write
                if (!SaveStore(beforeTest: true))
                {
                    _store.AppliedAt = null;
                    _store.Pending = null;
                    return false;
                }
            }
        }
        for (int i = 0; i < _cores.Count; i++)
        {
            int w = want(i);
            if (!_co.Set(i, w, out var rb)) { int ci = i; Log(T("✖ Could not set Core {0} to {1} (read back {2}). Stopping for safety.", ci, w, rb)); return false; }
        }
        var applied = _co.GetAll(_cores.Count);
        _applied = applied;
        Ui(() => FillSummary(_store?.Auto));
        if (applied.Select((v, i) => v == want(i)).Any(ok => !ok))
        {
            Log(T("✖ The applied values differ from the expected ones [{0}]. Stopping for safety.", string.Join(", ", applied)));
            return false;
        }
        return true;
    }

    bool StillApplied(Func<int, int> want)
    {
        var after = _co.GetAll(_cores.Count);
        _applied = after;
        return !after.Select((v, i) => v == want(i)).Any(ok => !ok);
    }

    /// <summary>Main loop. true = reached an end (tuning confirmed, validation done, scan result), false = stopped</summary>
    bool Loop(AutoState st, CancellationToken ct)
    {
        if (st.Mode == "Tune") return TuneLoop(st, ct);
        var loads = _loads;
        int guard = 0;
        while (!ct.IsCancellationRequested)
        {
            if (loads.Count == 0) { Log(T("✖ No usable tests.")); return false; }
            // A core with errors even at 0 cannot pass validation. Without this stop, an all-core test kept failing on it forever,
            // and the single-core stage skipped it, so validation could end as "passed" with that core at 0.
            if (st.Mode == "Verify" && st.Cores.FirstOrDefault(c => c.Stopped) is AutoCore dead)
            {
                string msg = T("Core {0} has errors even at 0, so final validation cannot pass. Curve Optimizer is not the cause: check the memory settings, cooling and the power supply.", dead.Core);
                Log("✖ " + msg); Notice(msg);
                return false;
            }
            if (st.Mode == "Verify" && st.VerifyStage != "PerCore")
            {
                if (st.VerifyStage == "Done") return true;
                if (!VerifyStep(st, ct)) return false;
                continue;
            }
            var ac = NextCore(st);
            if (ac == null)
            {
                if (st.Mode == "Hunt") { st.HuntNotFound = true; SaveStore(); Log(T("● Every core passed once and no errors were found (this does not prove stability).")); return true; }
                st.VerifyStage = "Idle"; SaveStore();
                Log(T("● Single-core checks finished. Next: idle for {0} min.", S.IdleMinutes));
                Ui(RefreshCards);
                continue;
            }
            var required = Required(st, ac, loads);
            var item = NextItem(required, ac);
            var oc = RunOne(st, ac, item, required, ct);
            if (oc == Outcome.Abort) return false;
            if (st.HuntFoundCore != null) return true;
            if (oc == Outcome.Skip && ++guard > loads.Count * _cores.Count) { Log(T("✖ Tests keep failing to start. Stopping.")); return false; }
        }
        return false;
    }

    enum Outcome { Pass, Fail, Retry, Skip, Paused, Abort }

    /// <summary>Next core. Tuning skips finished cores and stays on a core near its limit until its sequence is complete.</summary>
    AutoCore NextCore(AutoState st)
    {
        bool Candidate(AutoCore c) => !c.Stopped && st.Mode switch
        {
            "Tune" => !st.CoreDone(c),
            "Verify" => c.CleanPasses < 1 && !SoloConfirmed(c),
            _ => st.HuntForever || c.CleanPasses < 1
        };
        if (!st.Cores.Any(Candidate)) return null;
        for (int k = 0; k <= st.Cores.Count; k++)
        {
            if (st.Pos >= st.Cores.Count) { st.Pos = 0; st.Iteration++; }
            var c = st.Cores[st.Pos];
            if (Candidate(c)) return c;
            st.Pos++;
        }
        return null;
    }

    void Advance(AutoState st) { st.Pos++; if (st.Pos >= st.Cores.Count) { st.Pos = 0; st.Iteration++; } }

    Outcome RunOne(AutoState st, AutoCore ac, Item item, List<Item> required, CancellationToken ct)
    {
        var load = item.L;
        int secs = load.Seconds > 0 ? load.Seconds : st.SecondsPerCore;
        var lps = LpsFor(ac.Core, load.Where);
        int Want(int i) => Expected(st, ac, i);
        if (!CpusFree() || !Apply(Want)) return Outcome.Abort;
        Ui(() => Log("  " + (st.Mode == "Verify" ? T("Applied [{0}] (validation values on all cores, load on Core {1})", string.Join(", ", _applied), ac.Core)
                                                 : st.Mode == "Tune" ? T("Applied [{0}] (Core {1} at {2}, others at their known-good values)", string.Join(", ", _applied), ac.Core, ac.Value)
                                                 : T("Applied [{0}] (Core {1} at {2}, others at 0)", string.Join(", ", _applied), ac.Core, ac.Value))));
        lock (_storeLock)
        {
            _store.Pending = new Pending { Core = ac.Core, Value = ac.Value, Load = load.Id, Started = DateTime.Now };
            if (!SaveStore(beforeTest: true)) { _store.Pending = null; return Outcome.Abort; }
        }
        _testingCore = ac.Core;
        string label = ItemLabel(st, item);
        Ui(() =>
        {
            StatusText.Text = T("Core {0} at {1}  ·  {2}  ·  {3}", ac.Core, ac.Value, label, load.Name);
            RefreshCards();
        });

        // Keep CurveScope itself off the tested core (so a CurveScope crash is never blamed on that core)
        var self = Process.GetCurrentProcess();
        IntPtr allMask = self.ProcessorAffinity;
        long m = (long)allMask;
        foreach (var lp in _cores[ac.Core].LogicalProcessors) m &= ~(1L << lp);
        try { if (m != 0) self.ProcessorAffinity = (IntPtr)m; } catch { }

        using var testCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _testCts = testCts;
        _sleepHappened = false;
        var gate = new PauseGate();
        var watch = StartLoadWatch(st, ac, load, Want, gate, testCts);
        var started = DateTime.Now;
        var sw = Stopwatch.StartNew();
        TestRun res;
        try
        {
            res = load.Run(lps, secs, testCts.Token, sec => Ui(() =>
            {
                Progress.Value = Math.Min(1, (sec + 1.0) / secs);
                _cards[ac.Core].RunText = $"▶ {load.Name}  {(sec + 1) / 60}:{(sec + 1) % 60:00} / {secs / 60}:{secs % 60:00}  (" + T("logical CPU {0}", string.Join("·", lps)) + ")";
            }), gate);
        }
        catch (Exception ex)
        {
            // e.g. the engine's config file could not be written: not a result for this value, handled like a test that did not start
            ExternalEngines.KillAll();
            res = new TestRun(0, false, false, ex.Message, 0, 0);
        }
        watch.Finish();
        double ran = Math.Max(0, sw.Elapsed.TotalSeconds - res.Paused);
        _testCts = null;
        try { self.ProcessorAffinity = allMask; } catch { }
        _testingCore = -1;
        lock (_storeLock) _store.Pending = null;
        bool slept = _sleepHappened;
        if (watch.Error is Exception watchError)
        {
            ShowBanner(null);
            Log(T("✖ The CPU load monitor failed. Stopping the test: {0}", watchError.Message));
            return Outcome.Abort;
        }
        if (watch.ApplyFailed) return Outcome.Abort;

        // WHEA: events with a known core go to that core, unknown ones to the tested core. Events while paused (BIOS values) are ignored.
        var wheaAll = Whea.Since(started).Where(w => !watch.Ranges.Any(r => w.Time >= r.From && w.Time <= r.To)).ToList();
        var whea = wheaAll.Where(w => Whea.CoreOf(w, _smt) is not int c || c == ac.Core).ToList();
        var wheaOther = wheaAll.Where(w => Whea.CoreOf(w, _smt) is int c && c != ac.Core).GroupBy(w => Whea.CoreOf(w, _smt).Value).ToList();
        bool realError = res.Errors > 0 || whea.Count > 0;

        if (!StillApplied(Want))
        {
            if (slept || watch.EndedPaused)
            {
                Log(T("△ Core {0} ({1}): the values were reset by sleep or a pause, so {2} is not counted and runs again.", ac.Core, ac.Value, load.Name));
                Thread.Sleep(3000);
                return Outcome.Paused;
            }
            Log(T("✖ The values changed during the test [{0}]. The result is invalid; stopping for safety.", string.Join(", ", _applied)));
            return Outcome.Abort;
        }
        if (!res.Started) { Log(T("Could not start {0} ({1}). Skipping it.", load.Name, res.Note)); if (st.Mode != "Tune") Advance(st); SaveStore(); return Outcome.Skip; }

        if (!realError)
        {
            if (ct.IsCancellationRequested) return Outcome.Abort;   // stopped by the user: only real errors count
            if (slept) { Log(T("△ Core {0} ({1}): the PC slept during {2}. Not counted; the test runs again.", ac.Core, ac.Value, load.Name)); Thread.Sleep(3000); return Outcome.Paused; }
        }

        // In validation, one failure can move every core before the rest of this result is handled.
        var testedValues = st.Mode == "Verify" && wheaOther.Count > 0 ? st.Cores.Select(c => c.Value).ToArray() : null;
        foreach (var g in wheaOther)
        {
            var oc = st.Cores.FirstOrDefault(c => c.Core == g.Key);
            if (oc == null) continue;
            if (st.Mode == "Verify") Fail(st, oc, T("WHEA ×{0} on Core {1} while testing Core {2}", g.Count(), g.Key, ac.Core), null, testedValues[oc.Core]);
            else if (st.Mode == "Tune") Demote(st, oc, T("WHEA ×{0} on Core {1} while testing Core {2}", g.Count(), g.Key, ac.Core));
            else Log(T("⚠ WHEA ×{0} on Core {1} (at value 0). That core may be unstable even at 0.", g.Count(), g.Key));
        }

        string why = res.Errors > 0 ? T("{0}: {1} computation error(s)", load.Name, res.Errors) + (res.Note.Length > 0 ? $" ({res.Note})" : "")
                   : whea.Count > 0 ? T("WHEA ×{0} during {1}", whea.Count, load.Name)
                   : null;
        if (why == null && testedValues != null && ac.Value != testedValues[ac.Core])
        {
            // an error on another core moved this core: nothing here (not a pass, not an early end) belongs to its new value
            Log(T("△ Core {0} moved from {1} to {2} after an error on another core. {3} is not counted and runs again.", ac.Core, testedValues[ac.Core], ac.Value, load.Name));
            ac.Doubt = null;
            SaveStore();
            return Outcome.Retry;
        }
        if (why == null && res.Exited)
        {
            if (ac.Doubt == load.Id) { why = T("{0}: ended early or stalled twice in a row", load.Name); ac.Doubt = null; }
            else
            {
                ac.Doubt = load.Id;
                Log(T("△ Core {0} ({1}): {2} ended early or stalled without a computation error ({3}). Re-checking with the same test.", ac.Core, ac.Value, load.Name, res.Note));
                SaveStore();
                return Outcome.Retry;
            }
        }
        if (why == null && res.Passes == 0)
        {
            Log(T("△ Core {0} ({1}): no pass was recorded for {2}. Not counted; moving on.", ac.Core, ac.Value, load.Name));
            if (st.Mode != "Tune") Advance(st);
            SaveStore();
            return Outcome.Skip;
        }

        st.TotalSeconds += ran;
        Outcome result;
        if (why != null) { Fail(st, ac, why, load.Id, testedValues?[ac.Core]); result = Outcome.Fail; }
        else
        {
            Pass(st, ac, item, ran, res.Passes, required, res.Note + (watch.Pauses > 0 ? (res.Note.Length > 0 ? ", " : "") + T("paused {0}× and continued", watch.Pauses) : ""));
            lock (_storeLock) _store.LoadSeconds[load.Id] = _store.LoadSeconds.TryGetValue(load.Id, out var old) ? old * 0.7 + ran * 0.3 : ran;
            result = Outcome.Pass;
        }
        // Stay on this core while its sequence is in progress (tuning moves between cores itself)
        if (st.Mode != "Tune" && !(result == Outcome.Pass && ac.PassedLoads.Count > 0)) Advance(st);
        SaveStore();
        Ui(RefreshCards);
        return result;
    }

    string ItemLabel(AutoState st, Item it) => it.L.Stage switch
    {
        'S' => T("Core alone"),
        'H' => T("Heavy load {0}/{1}", it.Round, st.Mode == "Verify" ? Math.Max(1, st.RequiredRounds) : 1),
        _ => T("Light load {0}/{1}", it.Round, st.Mode == "Verify" ? Math.Max(1, st.LightRounds) : 1)
    };

    // ---- Other apps' load: freeze the test, restore BIOS values, continue when it is quiet again
    sealed class LoadWatch
    {
        public volatile bool Stop, ApplyFailed, EndedPaused;
        public volatile Exception Error;
        public int Pauses;
        public readonly List<(DateTime From, DateTime To)> Ranges = new();
        public Thread Thread;
        public void Finish() { Stop = true; try { Thread?.Join(20000); } catch { } }
    }

    LoadWatch StartLoadWatch(AutoState st, AutoCore ac, Load load, Func<int, int> want, PauseGate gate, CancellationTokenSource cts)
    {
        var w = new LoadWatch();
        if (!S.PauseOnOtherLoad) return w;
        bool Wait(int seconds)
        {
            for (int k = 0; k < seconds * 10; k++) { if (w.Stop || cts.IsCancellationRequested) return false; Thread.Sleep(100); }
            return true;
        }
        void Watch()
        {
            while (!w.Stop && !cts.IsCancellationRequested)
            {
                if (!Wait(LoadGraceSeconds)) return;   // skip the start-up of the test itself
                var m = new LoadMeter(LoadAvgSeconds);
                double avg = 0;
                while (true)
                {
                    if (w.Stop || cts.IsCancellationRequested) return;
                    if (m.Next() is double a && a > StopAt) { avg = a; break; }
                }
                string who = T("{0:0.00} CPUs in total ({1})", avg, m.Breakdown());
                gate.Requested = true;
                for (int k = 0; k < 50 && !gate.Holding && !w.Stop && !cts.IsCancellationRequested; k++) Thread.Sleep(100);
                if (!gate.Holding) { gate.Requested = false; return; }   // the test ended meanwhile
                w.Pauses++;
                var from = DateTime.Now;
                RestoreBios(st);
                Log(T("⏸ Core {0} ({1}): other apps averaged {2} over {3} s (limit {4:0.00}). {5} is frozen, not discarded. Curve Optimizer is at the BIOS values until it is quiet again.",
                    ac.Core, ac.Value, who, LoadAvgSeconds, StopAt, load.Name));
                string head = T("⏸ Paused — other apps are using the CPU ({0}). The test is frozen and keeps its progress; Curve Optimizer is at the BIOS values.", who);
                ShowBanner(head);
                Notify(T("Test paused"), T("Other apps are using the CPU ({0}). The test continues automatically when it is quiet.", who), false, true);
                Ui(() => StatusText.Text = T("Paused (other apps are using the CPU)"));
                var calm = new LoadMeter(LoadAvgSeconds);
                while (!cts.IsCancellationRequested)
                {
                    var a = calm.Next();
                    if (a == null) { ShowBanner(head + " " + T("Measuring…")); continue; }
                    if (a < ResumeBelow) break;
                    ShowBanner(head + " " + T("Now: {0:0.00} CPUs ({1}). Continues below {2:0.00}.", a, calm.Breakdown(), ResumeBelow));
                }
                // stopped (or slept) while paused: the BIOS values are on the CPU on purpose, not changed by something else
                if (cts.IsCancellationRequested) { w.EndedPaused = true; gate.Requested = false; ShowBanner(null); return; }
                if (!Apply(want)) { w.ApplyFailed = true; gate.Requested = false; try { cts.Cancel(); } catch { } ShowBanner(null); return; }
                lock (w.Ranges) w.Ranges.Add((from, DateTime.Now));
                gate.Requested = false;
                ShowBanner(null);
                Log(T("▶ Quiet again. {0} continues where it stopped (paused {1}).", load.Name, FormatHours((DateTime.Now - from).TotalSeconds)));
                Notify(T("Test continued"), T("Other apps are quiet again. The test continues where it stopped."), false, true);
            }
        }
        w.Thread = new Thread(() =>
        {
            try { Watch(); }
            catch (Exception ex)
            {
                w.Error = ex;
                try { cts.Cancel(); } catch { }
                gate.Requested = false;
            }
        }) { IsBackground = true, Name = "LoadWatch" };
        w.Thread.Start();
        return w;
    }

    /// <summary>Pause for idle check / restart style: restore BIOS values and wait until other apps are quiet. false = stopped by the user</summary>
    bool PauseForLoad(AutoState st, CancellationToken ct, string who)
    {
        RestoreBios(st);
        string head = T("⏸ Paused — other apps are using the CPU ({0}). Curve Optimizer is at the BIOS values.", who ?? T("unknown"));
        ShowBanner(head);
        Notify(T("Test paused"), T("Other apps are using the CPU ({0}). The test continues automatically when it is quiet.", who ?? T("unknown")), false, true);
        Ui(() => StatusText.Text = T("Paused (other apps are using the CPU)"));
        var m = new LoadMeter(LoadAvgSeconds);
        while (!ct.IsCancellationRequested)
        {
            var avg = m.Next();
            if (avg == null) { ShowBanner(head + " " + T("Measuring…")); continue; }
            if (avg < ResumeBelow) break;
            ShowBanner(head + " " + T("Now: {0:0.00} CPUs ({1}). Continues below {2:0.00}.", avg, m.Breakdown(), ResumeBelow));
        }
        ShowBanner(null);
        if (ct.IsCancellationRequested) return false;
        Log(T("▶ Quiet again. Continuing."));
        Notify(T("Test continued"), T("Other apps are quiet again. The test continues."), false, true);
        return true;
    }

    // ================================================================== Final validation stages (all cores, idle, performance)

    /// <summary>The validation test a tuning all-core test matches (same engine and instruction set); validation ids map to themselves</summary>
    static string AllKey(string id) => id switch
    {
        "t-burst-avx2" => "a-burst-avx2",
        "t-burst-sse" => "a-burst-sse",
        "t-heavy-avx512" => "a-yc-avx512-2t",
        "t-heavy-avx2" => "a-yc-avx2",
        _ => id != null && id.StartsWith("a-") ? id : null
    };

    int AllFails(string id) { lock (_storeLock) return _store.AllCoreFails.TryGetValue(id, out var n) ? n : 0; }

    /// <summary>An all-core test failed (error, WHEA or PC crash): counted for its validation test</summary>
    void NoteAllFail(string loadId)
    {
        if (AllKey(loadId) is not string k) return;
        lock (_storeLock) _store.AllCoreFails[k] = (_store.AllCoreFails.TryGetValue(k, out var n) ? n : 0) + 1;
    }

    /// <summary>Validation all-core tests, the ones that failed most often on this PC first (ties keep the usual order). Every test
    /// still has to pass, so the order changes only how soon a problem shows up, not what is tested.</summary>
    List<AllLoad> VerifyOrder() => _allLoads.OrderByDescending(l => AllFails(l.Id)).ToList();
    List<string> _instDirs;
    int _allRetry;

    bool VerifyStep(AutoState st, CancellationToken ct)
    {
        if (st.VerifyStage == "AllCore")
        {
            var next = VerifyOrder().FirstOrDefault(l => !st.AllCorePassed.Contains(l.Id));
            if (next != null) return VerifyAllCore(st, next, ct);
            int solo = st.Cores.Count(c => !c.Stopped && c.CleanPasses < 1 && !SoloConfirmed(c));
            st.VerifyStage = solo > 0 ? "PerCore" : "Idle";
            SaveStore();
            Log(solo > 0 ? T("● All all-core tests passed. Next: {0} core(s) alone, one at a time.", solo) : T("● All all-core tests passed. Next: idle for {0} min.", S.IdleMinutes));
            Ui(RefreshCards);
            return true;
        }
        if (st.VerifyStage == "Idle") return RunIdle(st, ct);
        if (st.VerifyStage == "Perf") return RunPerf(st, ct);
        return true;
    }

    /// <summary>A value changed (or everything moved): validation continues where it was from all cores together</summary>
    /// <summary>
    /// After a failure moved one or all cores toward 0. Nothing that passed is thrown away: a value closer to 0 only gives that core
    /// more voltage, and on the shared rail no other core gets less, so every test that passed still holds (standard CO practice:
    /// an unstable core is moved toward 0). The failed test has not passed, so it runs again. This saves up to the whole
    /// all-core stage (about 1.2 h) per failure compared with starting over.
    /// </summary>
    void ResetVerifyStages(AutoState st) { }

    /// <summary>
    /// A problem during validation that cannot be pinned on a core (crash, WHEA without a core): every core moves UnknownStep
    /// toward 0 and validation continues where it was. Guessing a core would be wrong; doing nothing would leave an unstable combination.
    /// </summary>
    void Unattributed(AutoState st, string what)
    {
        st.VerifyCrashes++;
        st.SuspectCore = null;
        foreach (var c in st.Cores)
        {
            c.Value = Math.Min(c.Value + UnknownStep, st.MaxValue);
            c.CleanPasses = 0; c.PassedLoads.Clear(); c.Doubt = null;
        }
        ResetVerifyStages(st);
        Log(T("⚠ {0}. The core is unknown, so every core was moved {1} toward 0: [{2}]. Validation continues where it was.", what, UnknownStep, string.Join(", ", st.Cores.Select(c => c.Value))));
        Notify(T("A problem with an unknown core"), what + "\n" + T("Every core was moved {0} toward 0 and validation continues where it was.", UnknownStep), true);
    }

    /// <summary>
    /// The all-core test that one core had just failed with a computation error crashed the PC on its next run, and nothing else
    /// changed in between: that core is the likely cause, so only it moves UnknownStep toward 0 (once). Moving every core would
    /// throw away the others' values for a crash they most likely did not cause.
    /// </summary>
    bool SuspectCrash(AutoState st, Pending p, string name)
    {
        if (st.Uniform || p.Core >= 0 || st.SuspectCore is not int sc || st.SuspectCrashed || st.SuspectLoad != p.Load) return false;
        var ac = st.Cores.FirstOrDefault(c => c.Core == sc);
        if (ac == null || ac.Value != st.SuspectValue || ac.Value >= st.MaxValue) return false;
        st.VerifyCrashes++;
        st.SuspectCrashed = true;
        int old = ac.Value;
        string why = T("PC crashed during {0}", name);
        ac.Failures++;
        ac.Events.Add($"{DateTime.Now:MM/dd HH:mm}  " + T("error at {0}: {1}", old, why));
        ac.FailedAt = ac.FailedAt == null ? old : Math.Max(ac.FailedAt.Value, old);
        if (ac.Confirmed is int cf && cf <= old) ac.Confirmed = null;
        ac.CleanPasses = 0; ac.PassedLoads.Clear(); ac.Doubt = null;
        ac.Value = Math.Min(old + UnknownStep, st.MaxValue);
        ac.SecondsAtValue = 0;
        st.SuspectValue = ac.Value;
        ResetVerifyStages(st);
        Log(T("⚠ The PC crashed during final validation ({0}). Core {1} had an error in this test just before, so only Core {1} was moved {2} toward 0 ({3} → {4}). If the PC crashes again in this test, every core will be moved. Validation continues where it was.", name, sc, UnknownStep, old, ac.Value));
        return true;
    }

    sealed class AllRun
    {
        public bool Abort, Retry;
        public readonly Dictionary<int, string> Failed = new();   // core → computation error or WHEA on that core
        public int UnknownWhea;                                    // WHEA events without a core
        public readonly List<int> Bad = new();                     // cores whose test ended early, stalled or recorded no pass (without an error)
        public readonly Dictionary<int, string> BadWhy = new();    // core → what exactly happened (exit code, stall, no pass)
        public long[] Passes = Array.Empty<long>();
        public double Seconds;
        public string Telemetry = "";                              // average clock, peak package power and temperature during the test
    }

    /// <summary>Run one all-core load with the given values and report what happened. The caller decides what it means.</summary>
    AllRun RunAllLoad(AllLoad load, Func<int, int> want, Pending pending, string stage, CancellationToken ct)
    {
        var run = new AllRun();
        if (!CpusFree() || !Apply(want)) { run.Abort = true; return run; }
        _instDirs ??= ExternalEngines.PrepareInstances(_cores.Count);
        lock (_storeLock)
        {
            _store.Pending = pending;
            if (!SaveStore(beforeTest: true)) { _store.Pending = null; run.Abort = true; return run; }
        }
        _testingCore = -2;
        Ui(() => { StatusText.Text = $"{stage}  ·  {load.Name}"; RefreshCards(); });
        using var testCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _testCts = testCts; _sleepHappened = false;
        var started = DateTime.Now;
        var results = new EngineResult[_cores.Count];
        var threads = new List<Thread>();
        int failedWorker = -1;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < _cores.Count && !testCts.IsCancellationRequested; i++)
        {
            int ci = i;
            var lps = load.Two ? _cores[ci].LogicalProcessors : LpsFor(ci, Lp.One);
            var t = new Thread(() =>
            {
                if (testCts.IsCancellationRequested) return;
                try { results[ci] = load.Run(lps, _instDirs[ci], load.Seconds, testCts.Token); }
                catch (Exception ex)
                {
                    results[ci] = new EngineResult { StartError = ex.Message };
                    Interlocked.CompareExchange(ref failedWorker, ci, -1);
                    try { testCts.Cancel(); } catch { }
                }
            }) { IsBackground = true };
            threads.Add(t); t.Start();
            Thread.Sleep(150);
        }
        double mhzSum = 0, mhzPeak = 0, wMax = 0, tMax = 0; int samples = 0;
        double cutAt = -1;
        while (threads.Any(t => t.IsAlive))
        {
            Thread.Sleep(1000);
            double el = sw.Elapsed.TotalSeconds;
            // A core's test ends at its first computation error (CurveScope stops Prime95 and y-cruncher as soon as their output shows one).
            // The test has failed then, so it stops on every core now: the core goes back at once instead of waiting at the failed
            // value until the others finish, and the test runs again sooner. The other cores are tested again in that run anyway.
            if (cutAt < 0 && results.Any(r => r != null && r.HardErrors > 0)) { cutAt = el; try { testCts.Cancel(); } catch { } }
            var sn = Environment.TickCount64 - Interlocked.Read(ref _snapAt) < 4000 ? _snap : null;
            var clocks = sn?.EffMHz ?? sn?.ReqMHz;
            if (clocks != null && clocks.Any(x => x > 0) && el > 5)   // which part of the V/F curve this test really ran at (a power limit lowers it)
            {
                mhzSum += clocks.Where(x => x > 0).Average(); samples++;
                mhzPeak = Math.Max(mhzPeak, Math.Max(clocks.Max(), sn.ReqMHz?.Max() ?? 0));   // shows a boost override (for example +200 MHz)
                if (!double.IsNaN(sn.PackageW)) wMax = Math.Max(wMax, sn.PackageW);
                if (!double.IsNaN(sn.Tctl)) tMax = Math.Max(tMax, sn.Tctl);
            }
            Ui(() =>
            {
                Progress.Value = Math.Min(1, el / load.Seconds);
                foreach (var c in _cards) c.RunText = $"▶ {load.Name}  {(int)el / 60}:{(int)el % 60:00} / {load.Seconds / 60}:00";
            });
        }
        _testCts = null; _testingCore = -1;
        lock (_storeLock) _store.Pending = null;
        bool slept = _sleepHappened;
        run.Seconds = sw.Elapsed.TotalSeconds;
        int worker = Volatile.Read(ref failedWorker);
        if (worker >= 0)
        {
            ExternalEngines.KillAll();   // a worker might have thrown after starting its process
            run.Bad.Add(worker);
            run.BadWhy[worker] = T("did not start") + $" ({results[worker].StartError})";
            Log(T("✖ {0}: {1}. Stopping for safety.", load.Name, BadText(run)));
            run.Abort = true;   // repeated Bad would otherwise be treated as a CO failure
            return run;
        }
        if (cutAt >= 0) Log(T("△ {0}: a computation error appeared after {1}:{2:00}, so the test was stopped on every core right there.", load.Name, (int)cutAt / 60, (int)cutAt % 60));
        run.Passes = results.Select(r => r?.Passes ?? 0).ToArray();
        if (samples > 0) run.Telemetry = $" · {mhzSum / samples:0} MHz (peak {mhzPeak:0})" + (wMax > 0 ? $" · {wMax:0} W" : "") + (tMax > 0 ? $" · {tMax:0} °C" : "");
        if (!StillApplied(want))
        {
            if (slept) { Log(T("△ Sleep reset the values; running {0} again.", load.Name)); Thread.Sleep(5000); run.Retry = true; return run; }
            Log(T("✖ The values changed during the test [{0}]. Stopping for safety.", string.Join(", ", _applied)));
            run.Abort = true; return run;
        }
        var wheaAll = Whea.Since(started);
        for (int i = 0; i < _cores.Count; i++)
        {
            var r = results[i];
            if (r == null) continue;
            int w = wheaAll.Count(x => Whea.CoreOf(x, _smt) == i);
            if (r.HardErrors > 0 || w > 0)
            {
                string note = string.Join(" / ", r.Lines.Where(x => x.Contains("ERROR") || x.Contains("ailure") || (x.StartsWith("Running") && !x.Contains("Passed"))).Take(2));
                run.Failed[i] = r.HardErrors > 0 ? T("{0}: {1} computation error(s) on Core {2} ({3})", load.Name, r.HardErrors, i, note) : T("{0}: WHEA ×{1} on Core {2}", load.Name, w, i);
            }
        }
        run.UnknownWhea = wheaAll.Count(x => Whea.CoreOf(x, _smt) == null);
        if (run.Failed.Count > 0 || run.UnknownWhea > 0) { NoteAllFail(load.Id); return run; }
        if (ct.IsCancellationRequested) { run.Abort = true; return run; }   // stopped before its end: it passed nothing
        if (_store.Auto != null) { _store.Auto.CrashStreak = 0; _store.Auto.HoldReason = null; }   // a test ran to its end
        if (slept) { Log(T("△ The PC slept during the test; running {0} again.", load.Name)); Thread.Sleep(5000); run.Retry = true; return run; }
        for (int i = 0; i < _cores.Count; i++)
        {
            var r = results[i];
            if (r == null || !r.Started || r.ExitedEarly || r.Stalled || r.Passes == 0)
            {
                run.Bad.Add(i);
                run.BadWhy[i] = r == null || !r.Started ? T("did not start")
                    : r.ExitedEarly ? T("the process ended by itself after {0} s (exit code 0x{1:X8})", r.Seconds, r.ExitCode)
                    : r.Stalled ? T("stopped computing after {0} s (no CPU use)", r.Seconds)
                    : T("no pass recorded in {0} s", r.Seconds);
            }
        }
        return run;
    }

    string BadText(AllRun r) => string.Join(" · ", r.Bad.Select(i => T("Core {0}: {1}", i, r.BadWhy.TryGetValue(i, out var w) ? w : "?")));

    bool VerifyAllCore(AutoState st, AllLoad load, CancellationToken ct, Func<AllLoad, Func<int, int>, Pending, string, AllRun> runAll = null)
    {
        runAll ??= (l, want, pending, stage) => RunAllLoad(l, want, pending, stage, ct);
        var r = runAll(load, i => st.Cores[i].Value, new Pending { Core = -1, Value = 0, Load = load.Id, Started = DateTime.Now }, T("Final validation"));
        if (r.Abort) return false;
        if (r.Retry) return true;
        if (r.Failed.Count > 0)
        {
            var testedValues = st.Cores.Select(c => c.Value).ToArray();
            foreach (var (i, why) in r.Failed) Fail(st, st.Cores[i], why, null, testedValues[i]);
            // one core alone had the error: if this test then crashes the PC, that core is the likely cause
            var only = r.Failed.Count == 1 ? st.Cores[r.Failed.Keys.First()] : null;
            st.SuspectCore = only?.Core; st.SuspectValue = only?.Value ?? 0; st.SuspectLoad = only == null ? null : load.Id; st.SuspectCrashed = false;
            ResetVerifyStages(st); SaveStore(); Ui(RefreshCards); return true;
        }
        if (r.UnknownWhea > 0) { Unattributed(st, T("WHEA ×{0} with an unknown core during {1}", r.UnknownWhea, load.Name)); SaveStore(); Ui(RefreshCards); return true; }
        if (r.Bad.Count > 0)
        {
            if (++_allRetry >= 2)
            {
                _allRetry = 0;
                var testedValues = st.Cores.Select(c => c.Value).ToArray();
                foreach (int i in r.Bad) Fail(st, st.Cores[i], T("{0}: the test on Core {1} ended early or stalled twice in a row", load.Name, i) + $" ({(r.BadWhy.TryGetValue(i, out var bw) ? bw : "?")})", null, testedValues[i]);
                ResetVerifyStages(st); SaveStore(); Ui(RefreshCards); return true;
            }
            Log(T("△ {0}: {1}. Running it again.", load.Name, BadText(r)));
            return true;
        }
        _allRetry = 0;
        st.AllCorePassed.Add(load.Id);
        st.SuspectCore = null;
        st.TotalSeconds += r.Seconds;
        Log(T("◯ {0} — no errors on any core (passes {1}). {2} / {3} done", load.Name, string.Join("·", r.Passes), st.AllCorePassed.Count, _allLoads.Count) + r.Telemetry);
        SaveStore(); Ui(RefreshCards);
        return true;
    }

    /// <summary>Idle check: candidate values on all cores, no load, watch for WHEA and crashes. Rare problems are left to everyday monitoring.</summary>
    bool RunIdle(AutoState st, CancellationToken ct)
    {
        int Want(int i) => st.Cores[i].Value;
        if (!Apply(Want)) return false;
        lock (_storeLock)
        {
            _store.Pending = new Pending { Core = -1, Value = 0, Load = "idle", Started = DateTime.Now };
            if (!SaveStore(beforeTest: true)) { _store.Pending = null; return false; }
        }
        Log(T("Idle check started (validation values on all cores, no load, {0} min).", S.IdleMinutes));
        var meter = new ProcLoad(); meter.Sample();
        var recent = new Queue<ProcLoad.Reading>();
        var lastCheck = DateTime.Now;
        _sleepHappened = false;
        double total = S.IdleMinutes * 60.0;
        while (st.IdleSeconds < total)
        {
            if (ct.IsCancellationRequested) { lock (_storeLock) _store.Pending = null; return false; }
            Thread.Sleep(1000);
            if (_sleepHappened) { _sleepHappened = false; Log(T("△ The PC slept during the idle check. Values re-applied; sleep time is not counted.")); if (!Apply(Want)) return false; continue; }
            recent.Enqueue(meter.Sample());
            while (recent.Count > LoadAvgSeconds) recent.Dequeue();
            if (recent.Count == LoadAvgSeconds && recent.Average(r => r.Total) is double ia && ia > StopAt)
            {
                string who = T("{0:0.00} CPUs in total ({1})", ia, string.Join(", ", recent.SelectMany(r => r.Top).GroupBy(x => x.Name)
                    .Select(g => (g.Key, v: g.Sum(x => x.Lp) / recent.Count)).OrderByDescending(x => x.v).Take(3).Select(x => $"{x.Key}.exe {x.v:0.00}")));
                lock (_storeLock) _store.Pending = null;
                Log(T("⏸ Other apps kept the CPU busy during the idle check ({0}, limit {1:0.00}). Pausing; the time so far is kept.", who, StopAt));
                if (!PauseForLoad(st, ct, who)) return false;
                return true;   // re-enter from the caller (re-applies the values)
            }
            st.IdleSeconds++;
            double left = total - st.IdleSeconds;
            Ui(() => { Progress.Value = st.IdleSeconds / total; StatusText.Text = T("Final validation  ·  idle check  ·  {0} left", FormatHours(left)); });
            if ((DateTime.Now - lastCheck).TotalSeconds >= 10)
            {
                var wh = Whea.Since(lastCheck.AddSeconds(-1));
                lastCheck = DateTime.Now;
                if (wh.Count > 0)
                {
                    lock (_storeLock) _store.Pending = null;
                    var known = wh.Select(w => Whea.CoreOf(w, _smt)).Where(c => c != null).Distinct().ToList();
                    if (known.Count > 0)
                    {
                        var testedValues = st.Cores.Select(c => c.Value).ToArray();
                        foreach (int c in known) Fail(st, st.Cores[c], T("WHEA ×{0} during the idle check", wh.Count(w => Whea.CoreOf(w, _smt) == c)), null, testedValues[c]);
                    }
                    int unknown = wh.Count(w => Whea.CoreOf(w, _smt) == null);
                    if (unknown > 0) Unattributed(st, T("WHEA ×{0} with an unknown core during the idle check", unknown));
                    if (known.Count > 0 || unknown > 0) { ResetVerifyStages(st); SaveStore(); Ui(RefreshCards); return true; }
                }
                if (!StillApplied(Want)) { Log(T("✖ The values changed during the idle check. Stopping for safety.")); return false; }
                SaveStore();
            }
        }
        lock (_storeLock) _store.Pending = null;
        st.TotalSeconds += total;
        st.VerifyStage = "Perf";
        Log(T("● No problems in {0} min of idle. Next: the performance check.", S.IdleMinutes));
        SaveStore(); Ui(RefreshCards);
        return true;
    }

    /// <summary>
    /// Performance check: too deep a value can make work slower without any error (clock stretching).
    /// Per core, the same y-cruncher tests run alternately at 0 and at the candidate value, twice each, and the speeds are compared.
    /// </summary>
    bool RunPerf(AutoState st, CancellationToken ct)
    {
        string bin = CpuFeatures.YcAvx512 is string b5 && ExternalEngines.FindYcBinary(b5) != null ? b5
                   : CpuFeatures.HasAvx2Fma && ExternalEngines.FindYcBinary(CpuFeatures.YcAvx2) != null ? CpuFeatures.YcAvx2 : CpuFeatures.YcSse;
        var tests = new[] { "BBP", "SFTv4" };
        for (int i = 0; i < st.Cores.Count; i++)
        {
            if (st.PerfNotes.Any(n => n.StartsWith($"C{i} "))) continue;
            var ac = st.Cores[i];
            var lps = LpsFor(i, Lp.One);
            var zero = new List<double>(); var cand = new List<double>();
            for (int k = 0; k < 4; k++)
            {
                if (ct.IsCancellationRequested) return false;
                bool atZero = k % 2 == 0;
                int Want(int j) => j == i && atZero ? 0 : st.Cores[j].Value;
                if (!Apply(Want)) return false;
                _testingCore = i;
                Ui(() => { StatusText.Text = T("Final validation  ·  performance check  ·  Core {0} ({1})", i, atZero ? "0" : ac.Value.ToString()); RefreshCards(); });
                var r = ExternalEngines.RunYCruncher(lps, 20, ct, null, bin, tests, 0);
                _testingCore = -1;
                if (ct.IsCancellationRequested) return false;
                if (r.HardErrors > 0)
                {
                    if (atZero) Log(T("⚠ Performance check: Core {0} had a computation error at 0. It may be unstable even at 0.", i));
                    else { Fail(st, ac, T("computation error during the performance check ({0})", string.Join(" / ", r.Lines.Where(x => x.StartsWith("Running") && !x.Contains("Passed")).Take(2))), null); ResetVerifyStages(st); SaveStore(); return true; }
                }
                foreach (var (_, v) in r.Speeds) (atZero ? zero : cand).Add(v);
            }
            string note;
            if (zero.Count == 0 || cand.Count == 0) note = $"C{i} " + T("not measured");
            else
            {
                double diff = (cand.Average() / zero.Average() - 1) * 100;
                note = $"C{i} {diff:+0.0;-0.0}%";
                if (diff < -2) { note += " ⚠"; Log(T("⚠ Performance check: Core {0} is {1:0.0}% slower at {2} than at 0. The value may be too deep (clock stretching); consider moving it toward 0.", i, -diff, ac.Value)); }
                else Log(T("◯ Performance check: Core {0} speed at {1} vs 0: {2:+0.0;-0.0}% (within ±2% is measurement noise).", i, ac.Value, diff));
            }
            st.PerfNotes.Add(note);
            SaveStore(); Ui(RefreshCards);
        }
        st.VerifyStage = "Done";
        Log(T("● Final validation finished. Values to enter in the BIOS [{0}]", string.Join(", ", st.Cores.Select(c => c.Value))) +
            (st.VerifyCrashes > 0 ? " " + T("(⚠ {0} problem(s) with an unknown core)", st.VerifyCrashes) : ""));
        SaveStore(); Ui(RefreshCards);
        return true;
    }

    // ================================================================== Decisions
    /// <summary>Screening test ↔ the confirmation test that stresses the same thing (for "failed tests first")</summary>
    static string FamilyOf(string id) => id switch
    {
        "s-p95-avx512" or "h-p95-avx512-1t" => "p95-avx512-1t",
        "s-yc-avx512-1t" or "h-yc-avx512-1t" => "yc-avx512-1t",
        "s-yc-avx512-2t" or "h-yc-avx512-2t" => "yc-avx512-2t",
        "s-p95-avx2" or "h-p95-avx2-1t" => "p95-avx2-1t",
        "s-yc-avx2-1t" or "h-yc-avx2-1t" => "yc-avx2-1t",
        "s-yc-avx2-2t" or "h-yc-avx2-2t" => "yc-avx2-2t",
        "s-p95-sse" or "l-p95-sse-small" => "p95-sse",
        "s-yc-sse" or "l-yc-sse" => "yc-sse",
        _ => id
    };

    /// <summary>Tests that failed on this core come first (most recent failure first); the rest keep the catalog order</summary>
    static IEnumerable<Load> FailedFirst(AutoCore ac, IEnumerable<Load> loads)
    {
        int Rank(Load l)
        {
            string f = FamilyOf(l.Id);
            int i = ac.FailedTests.FindIndex(x => FamilyOf(x) == f);
            return i < 0 ? int.MaxValue : i;
        }
        return loads.Select((l, i) => (l, i)).OrderBy(x => Rank(x.l)).ThenBy(x => x.i).Select(x => x.l);
    }

    /// <summary>
    /// What a core must pass alone at its current value.
    /// Tuning: the short heavy tests once (every step also has to pass the all-core tests; see TuneLoop).
    /// Validation: heavy ×RequiredRounds, then light ×LightRounds. Unstable-core scan: heavy and light once.
    /// </summary>
    static List<Item> Required(AutoState st, AutoCore ac, List<Load> loads)
    {
        var items = new List<Item>();
        if (st.Mode == "Tune")
        {
            foreach (var l in FailedFirst(ac, loads.Where(l => l.Stage == 'S'))) items.Add(new(l, 1));
            return items;
        }
        int hr = st.Mode == "Verify" ? Math.Max(1, st.RequiredRounds) : 1, lr = st.Mode == "Verify" ? Math.Max(1, st.LightRounds) : 1;
        var heavy = FailedFirst(ac, loads.Where(l => l.Stage == 'H')).ToList();
        var light = FailedFirst(ac, loads.Where(l => l.Stage == 'L')).ToList();
        for (int r = 1; r <= hr; r++) foreach (var l in heavy) items.Add(new(l, r));
        for (int r = 1; r <= lr; r++) foreach (var l in light) items.Add(new(l, r));
        return items;
    }

    static Item NextItem(List<Item> required, AutoCore ac) => required.FirstOrDefault(i => !ac.PassedLoads.Contains(i.Key)) ?? required[0];

    void Pass(AutoState st, AutoCore ac, Item it, double ran, long passes, List<Item> required, string note = "")
    {
        ac.SecondsAtValue += ran;
        ac.Doubt = null;
        if (!ac.PassedLoads.Contains(it.Key)) ac.PassedLoads.Add(it.Key);
        int done = required.Count(n => ac.PassedLoads.Contains(n.Key));
        int tested = ac.Value; double total = ac.SecondsAtValue;
        Log(T("○ Core {0} ({1}): {2} · {3} · {4:0.0} min — no errors", ac.Core, tested, ItemLabel(st, it), it.L.Name, ran / 60) +
            (passes > 0 ? " " + T("({0} passes)", passes) : "") + (note?.Length > 0 ? $", {note}" : "") +
            ". " + T("{0} / {1} at this value, {2} in total", done, required.Count, FormatHours(total)));
        st.CrashStreak = 0; st.HoldReason = null;   // a test ran to its end (as in RunAllLoad): a crash after this may continue by itself again
        if (st.Mode == "Tune") return;       // a tuning step is accepted by TuneLoop, after the all-core tests passed too
        if (done < required.Count) return;   // a value counts only when everything it needs has passed

        ac.PassedLoads.Clear();
        ac.CleanPasses++;
        Log(T("◯ Core {0} ({1}): no errors in all {2} tests.", ac.Core, tested, required.Count));
    }

    /// <summary>The tested core failed (a computation error belongs to it; a crash is most likely it)</summary>
    void Fail(AutoState st, AutoCore ac, string why, string testId, int? at = null)
    {
        if (st.Mode == "Tune") { Reject(st, ac, why, testId); return; }
        int old = at ?? ac.Value;
        ac.Failures++;
        ac.Events.Add($"{DateTime.Now:MM/dd HH:mm}  " + T("error at {0}: {1}", old, why));
        if (testId != null) { ac.FailedTests.Remove(testId); ac.FailedTests.Insert(0, testId); }
        ac.CleanPasses = 0;
        ac.PassedLoads.Clear();
        ac.Doubt = null;
        if (st.Mode == "Hunt")
        {
            st.HuntFoundCore = ac.Core;
            st.HuntFoundWhy = why;
            Log(T("★ Unstable core found: Core {0} is not stable at {1} ({2})", ac.Core, ac.Value, why));
            Notify(T("Unstable core found"), T("Core {0} is not stable at {1}. Set it to {2} or higher (toward 0) in the BIOS.", ac.Core, ac.Value, ac.Value + 1), true);
            Notice(T("Unstable core found.\n\nCore {0} is not stable at {1}.\nDetected: {2}\n\n", ac.Core, ac.Value, why) +
                (testId == null ? T("All other cores were at 0 during the test, so this core is the most likely cause (not certain).\n")
                                : T("The computation error happened on this core.\n")) +
                T("Set Core {0} to {1} or higher (toward 0) in the BIOS. Other cores may still have problems.", ac.Core, ac.Value + 1),
                T("Unstable core found"));
            return;
        }
        // Validation: one step toward 0, then validation continues where it was
        ac.FailedAt = ac.FailedAt == null ? old : Math.Max(ac.FailedAt.Value, old);
        if (ac.Confirmed is int cf && cf <= old) ac.Confirmed = null;   // a later failure withdraws an earlier single-core confirmation
        if (old >= st.MaxValue) { ac.Stopped = true; Log(T("✖ Core {0}: error at {1} ({2}). It fails even at 0, so tuning stops for this core.", ac.Core, old, why)); return; }
        ac.Value = Math.Min(Math.Max(ac.Value, old + 1), st.MaxValue);
        ac.SecondsAtValue = 0;
        Log(T("✖ Core {0}: error at {1} ({2}). Back to {3}; {1} and deeper will not be tried again.", ac.Core, old, why, ac.Value));
        if (st.Uniform) Equalize(st);
        ResetVerifyStages(st);
    }

    // ================================================================== Auto tune: search in the real combination
    //
    // Why: a limit found with one core at a negative value and all others at 0 says nothing about all cores running together.
    // On the reference PC every core passed long single-core tests at values where an ordinary multi-core job crashed the PC
    // within minutes. So nothing is confirmed alone first and checked together last:
    //  1. Base: the starting values (BIOS) must survive all cores loaded together. An error on a core moves that core toward 0.
    //     A crash cannot be pinned on a core, so all cores move toward 0 together.
    //  2. All: all cores go deeper together, one all-core test set per step (how SkatterBencher tunes Zen 5: the cores share one
    //     voltage, so the all-core limit follows the worst core). An error on a core stops that core; a crash stops the phase.
    //  3. Core: one core at a time goes deeper. Every step is tested with that core alone (short heavy tests, the others idle at
    //     their known-good values) and with all cores together (bursty and steady). Only one value changed since the last
    //     combination that passed, so a failure — even a crash — belongs to that core: it goes back, and its limit is known.
    // The long tests run afterwards (final validation) on the recommended values, all cores first.
    // Evidence and its limits: reports/CO調整の手順と実負荷での検出力.md
    const int TuneStep = 4, BaseStep = 2, UnknownStep = 2;
    // Single-core tests are not repeated at every step. On CPUs whose clock is the same with one core or all cores busy
    // (such as the X3D models; CoreCycler's author expects few or no single-core errors there) they almost never fail, and they would
    // cost a third of every step. A core is tested alone whenever it has gone SoloGap deeper than its last single-core pass,
    // and at its final value. A core that ever fails alone (high single-core boost is its limit, as on a Ryzen 9 5900X) is
    // tested alone at every step from then on. Nothing is accepted without a single-core pass at that value or a deeper one.
    const int SoloGap = 4;

    static string GoodList(AutoState st) => string.Join(", ", st.Cores.Select(c => c.Good ?? c.Value));

    /// <summary>Next core to step: the one with a step in progress, otherwise round-robin over cores whose limit is not found yet</summary>
    static AutoCore NextTuneCore(AutoState st)
    {
        var busy = st.Cores.FirstOrDefault(c => !c.Stopped && c.Good is int g && c.Value != g);
        if (busy != null) return busy;
        for (int k = 0; k < st.Cores.Count; k++)
        {
            if (st.Pos >= st.Cores.Count) { st.Pos = 0; st.Iteration++; }
            var c = st.Cores[st.Pos];
            if (!st.CoreDone(c)) return c;
            st.Pos++;
        }
        return null;
    }

    /// <summary>
    /// The next value to try for a core in the one-at-a-time phase, chosen to make the expected remaining time as small as possible.
    ///
    /// The core's limit L lies between the deepest value that may still work (one above the failure, or the floor) and its
    /// known-good value G. Trying a value c costs PassSeconds when it passes (all the all-core tests run) and CrashSeconds when it
    /// fails (time to the failure, restart, sign-in, continue). The search ends when the limit is pinned to one value.
    ///   E(G, lo) = 0                                           when lo == G
    ///   E(G, lo) = min over c in [lo, G-1] of  p(c)·(PassSeconds + E(c, lo)) + (1 − p(c))·(CrashSeconds + E(G, c + 1))
    /// p(c) = probability that L ≤ c (c passes), from a geometric prior: each step deeper is q times as likely as the one before.
    /// q is learned from the cores on this CPU whose limit is already known (PriorRatio).
    /// When failures are cheap (someone at the PC restarts it within minutes) this takes bigger steps; when the PC would stay
    /// frozen until someone comes back, a failure costs far more than a pass and it moves 1 step at a time (one failure per core).
    /// null = nothing left to try (the limit is pinned, or the floor is reached).
    /// </summary>
    static int? NextCandidate(AutoState st, AutoCore ac)
    {
        int good = ac.Good ?? ac.Value;
        int lo = Math.Max(st.Floor, (ac.FailedAt ?? st.Floor - 1) + 1);
        if (lo >= good) return null;
        // Fewest crashes: every failure here freezes the PC until someone restarts it, so one step at a time.
        // A core's limit needs at least one failure one step below it, and this takes exactly that one.
        // (BestProbe below is the time-optimal search; it is kept for the record and its tests, not used.)
        return good - 1;
    }

    // costs and presence, set by the run (tests replace them)
    internal static double PassSeconds = 570;
    internal static Func<bool> UserPresent = () => IdleSeconds() < 600;
    internal const double AwaySeconds = 3600;   // assumed wait for someone to restart a frozen PC when nobody is at it

    static double CrashSeconds(AutoState st) => st.CrashCostSeconds + (UserPresent() ? 0 : AwaySeconds);

    /// <summary>q of the geometric prior, from the cores whose limit is pinned: limit k steps below where the core started → q = Σk / (Σk + n),
    /// with one made-up core 2 steps below its start so that q is sensible before any core is finished (≈ 0.67)</summary>
    internal static double PriorRatio(AutoState st)
    {
        double sumK = 2, n = 1;
        foreach (var c in st.Cores)
            if (c.Good is int g && c.FailedAt is int f && f == g - 1 && c.SoloRef is int r) { sumK += Math.Max(0, r - g); n++; }
        return Math.Clamp(sumK / (sumK + n), 0.3, 0.9);
    }

    internal static int? BestProbe(int good, int lo, double q, double pass, double crash)
    {
        if (lo >= good) return null;
        int n = good - lo + 1;                               // index i = good - value, 0 .. n-1
        var w = new double[n + 1];                           // prefix sums of the prior weights, counted from the deep end
        for (int i = 0; i < n; i++) w[i + 1] = w[i] + Math.Pow(q, n - 1 - i);   // w over values lo .. good
        double Mass(int a, int b) => w[b - lo + 1] - w[a - lo];                  // weight of values a..b (a ≤ b)
        var memo = new Dictionary<(int, int), (double E, int C)>();
        (double E, int C) Solve(int g, int l)
        {
            if (l >= g) return (0, int.MinValue);
            if (memo.TryGetValue((g, l), out var m)) return m;
            double tot = Mass(l, g), best = double.MaxValue; int bc = g - 1;
            for (int c = g - 1; c >= l; c--)
            {
                double p = Mass(l, c) / tot;
                double e = p * (pass + Solve(c, l).E) + (1 - p) * (crash + Solve(g, c + 1).E);
                if (e < best - 1e-9) { best = e; bc = c; }
            }
            return memo[(g, l)] = (best, bc);
        }
        return Solve(good, lo).C;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct LastInput { public uint Size; public uint Time; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput li);
    /// <summary>Seconds since the last keyboard or mouse input (someone is at the PC when this is small)</summary>
    static double IdleSeconds()
    {
        var li = new LastInput { Size = 8 };
        try { return GetLastInputInfo(ref li) ? (uint)Environment.TickCount - li.Time : 0; } catch { return 0; }
    }

    /// <summary>All-core tests, the ones that failed most often on this CPU first: with equal durations, trying the likeliest failure
    /// first makes the expected time of a failing step the smallest (the order does not change the time of a passing step)</summary>
    static List<AllLoad> FailFirst(AutoState st, List<AllLoad> all) =>
        all.OrderByDescending(l => st.Cores.Count(c => c.FailedTests.Contains(l.Id))).ToList();

    void Accept(AutoState st, AutoCore ac)
    {
        int from = ac.Good ?? ac.Value;
        ac.Good = ac.Value;
        ac.LastGood = ac.Value;
        if (ac.SoloEvery) { ac.SoloOk = ac.Value; ac.UpStep = 0; }   // the step included the single-core tests
        ac.PassedLoads.Clear(); ac.CleanPasses++; ac.SecondsAtValue = 0; ac.Doubt = null; ac.Flaky = 0; ac.Blamed = 0;
        ac.Events.Add($"{DateTime.Now:MM/dd HH:mm}  " + T("{0} → {1}", from, ac.Value));
        Log(ac.SoloEvery
            ? T("◎ Core {0}: {1} passed alone and with all cores together. Known-good combination [{2}]", ac.Core, ac.Value, GoodList(st))
            : T("◎ Core {0}: {1} passed with all cores together (the single-core tests run later, at its final value). Known-good combination [{2}]", ac.Core, ac.Value, GoodList(st)));
        if (NextCandidate(st, ac) == null) Cap(st, ac);
        Advance(st);
    }

    /// <summary>The candidate failed. It was the only value that changed, so the failure belongs to this core.</summary>
    void Reject(AutoState st, AutoCore ac, string why, string testId)
    {
        if (ac.Good is int g0 && ac.Value == g0) { SoloShallower(st, ac, why, testId); return; }
        int old = ac.Value, good = ac.Good ?? ac.Value;
        ac.Failures++;
        ac.Events.Add($"{DateTime.Now:MM/dd HH:mm}  " + T("error at {0}: {1}", old, why));
        if (testId != null) { ac.FailedTests.Remove(testId); ac.FailedTests.Insert(0, testId); }
        // The failure belongs to this combination. If one of the other cores turns out to be unstable at the value it had here,
        // this record is no longer evidence against this core, and the value is tried again (see Demote).
        ac.CapPrev = ac.FailedAt;
        ac.CapWith = st.Cores.Select(c => c == ac ? old : c.Good ?? c.Value).ToArray();
        ac.Blamed = 0;
        ac.FailedAt = ac.FailedAt == null ? old : Math.Max(ac.FailedAt.Value, old);
        ac.Value = good;
        ac.PassedLoads.Clear(); ac.SecondsAtValue = 0; ac.Doubt = null;
        Log(T("✖ Core {0}: error at {1} ({2}). Back to {3}; {1} and deeper will not be tried again.", ac.Core, old, why, good));
        // Values between the known-good one and the failure are still tried (NextCandidate picks which); when none is left the core is finished
        if (NextCandidate(st, ac) == null) Cap(st, ac);
        Advance(st);
    }

    /// <summary>
    /// The core failed alone at its known-good value. That value was only proven with all cores loaded (the all-together phase
    /// does not run single-core tests), so the core moves toward 0 — 2, then 4, 8… — until it passes alone.
    /// The normal search then closes in between that value and the failure.
    /// </summary>
    void SoloShallower(AutoState st, AutoCore ac, string why, string testId)
    {
        int old = ac.Good ?? ac.Value;
        ac.Failures++;
        ac.Events.Add($"{DateTime.Now:MM/dd HH:mm}  " + T("error at {0}: {1}", old, why));
        if (testId != null) { ac.FailedTests.Remove(testId); ac.FailedTests.Insert(0, testId); }
        ac.FailedAt = ac.FailedAt == null ? old : Math.Max(ac.FailedAt.Value, old);
        ac.PassedLoads.Clear(); ac.SecondsAtValue = 0; ac.Doubt = null; ac.SoloOk = null;
        ac.Capped = false; ac.SoloEvery = true; ac.SoloRef = null;   // from now on this core is tested alone at every step
        if (old >= st.MaxValue) { ac.Stopped = true; Log(T("✖ Core {0}: error at {1} ({2}). It fails even at 0, so tuning stops for this core.", ac.Core, old, why)); Advance(st); return; }
        ac.UpStep = ac.UpStep <= 0 ? BaseStep : ac.UpStep * 2;
        ac.Good = ac.Value = Math.Min(old + ac.UpStep, st.MaxValue);
        Log(T("✖ Core {0}: error alone at {1} ({2}). It moves to {3}.", ac.Core, old, why, ac.Value));
    }

    /// <summary>The core's limit with all cores loaded is found. It is finished once that value has also passed with the core alone.</summary>
    void Cap(AutoState st, AutoCore ac)
    {
        if (ac.Capped) return;
        ac.Capped = true;
        if (st.CoreDone(ac)) Finished(st, ac);
    }

    void Finished(AutoState st, AutoCore ac)
    {
        int g = ac.Good ?? ac.Value;
        string msg = ac.FailedAt is int f && f == g - 1 ? T("The limit is {0} (error at {1})", g, f) : g <= st.Floor ? T("Passed down to the floor {0}", st.Floor) : T("The limit is {0}", g);
        Log(T("● Core {0} is finished. {1}. Recommended {2}.", ac.Core, msg, st.Recommended(ac)));
        Notify(T("Core {0}: limit found", ac.Core), T("{0}. Recommended {1}. {2} / {3} cores finished", msg, st.Recommended(ac), st.Cores.Count(c => st.CoreDone(c)), st.Cores.Count));
    }

    /// <summary>A core failed at its known-good value while other values were changing: it goes 1 toward 0 and never back to that value</summary>
    void Demote(AutoState st, AutoCore c, string why)
    {
        int old = c.Good ?? c.Value;
        c.Failures++;
        c.Events.Add($"{DateTime.Now:MM/dd HH:mm}  " + T("error at {0}: {1}", old, why));
        c.FailedAt = c.FailedAt == null ? old : Math.Max(c.FailedAt.Value, old);
        c.PassedLoads.Clear(); c.Flaky = 0;
        // Other cores' limits are kept. Re-opening them (on the theory that this core caused their failures) re-ran every one of
        // them and froze the PC again each time on the reference PC (2026-11-29), while their own failures had repeated before.
        if (old >= st.MaxValue) { c.Stopped = true; Log(T("✖ Core {0}: error at {1} ({2}). It fails even at 0, so tuning stops for this core.", c.Core, old, why)); return; }
        c.Good = old + 1; c.Value = old + 1; c.UniformDone = true;
        Log(T("✖ Core {0}: error at its known-good value {1} ({2}). It moves to {3}.", c.Core, old, why, old + 1));
    }

    /// <summary>Base phase: a core had an error with all cores together → only that core moves toward 0. false = it was at 0 already</summary>
    bool BaseShallower(AutoState st, AutoCore c, string why)
    {
        int old = c.Value;
        c.Failures++;
        c.Events.Add($"{DateTime.Now:MM/dd HH:mm}  " + T("error at {0}: {1}", old, why));
        c.FailedAt = c.FailedAt == null ? old : Math.Max(c.FailedAt.Value, old);
        if (old >= st.MaxValue) { c.Stopped = true; return false; }
        c.Value = Math.Min(old + BaseStep, st.MaxValue);
        Log(T("✖ Core {0}: error at {1} with all cores together ({2}). Its starting value moves to {3}.", c.Core, old, why, c.Value));
        return true;
    }

    /// <summary>
    /// Base phase: a problem that cannot be pinned on a core → every core moves toward 0. false = every core is at 0 already.
    /// halve = after a PC crash: go halfway to 0 instead of a fixed step. Every crash is a reset of the PC (and a risk for Windows),
    /// so the search comes back from the safe side quickly and then goes deeper again in small steps.
    /// </summary>
    bool BaseBackoff(AutoState st, string why, int step = BaseStep, bool halve = false)
    {
        st.AllCorePassed.Clear();
        var movable = st.Cores.Where(c => !c.Stopped && c.Value < st.MaxValue).ToList();
        if (movable.Count == 0)
        {
            foreach (var c in st.Cores) c.Stopped = true;
            Log(T("✖ {0}, even with every core at 0. Curve Optimizer is not the cause: check the memory settings, cooling and the power supply.", why));
            return false;
        }
        foreach (var c in movable) c.Value = halve ? c.Value / 2 : Math.Min(c.Value + step, st.MaxValue);
        Log(halve ? T("✖ {0} with all cores together. The core is unknown, so every core moves halfway toward 0: [{1}]", why, string.Join(", ", st.Cores.Select(c => c.Value)))
                  : T("✖ {0} with all cores together. The core is unknown, so every core moves {1} toward 0: [{2}]", why, step, string.Join(", ", st.Cores.Select(c => c.Value))));
        return true;
    }

    /// <summary>All-together phase: the next value for a core, or null when it cannot go deeper together (floor, or a known failure in the way)</summary>
    static int? NextUniform(AutoState st, AutoCore c)
    {
        int good = c.Good ?? c.Value;
        int cand = Math.Max(good - TuneStep, st.Floor);
        // One value for all cores: this phase is the whole search, so near a known failure it goes on one step at a time
        // (the limit then needs exactly one failure one step below it, as for a single core)
        if (st.Uniform && c.FailedAt is int f0 && cand <= f0) cand = good - 1;
        if (cand >= good || cand < st.Floor || (c.FailedAt is int f && cand <= f)) return null;
        return cand;
    }

    /// <summary>One value for all cores: the values the cores hold now failed (whichever core showed it) → never tried again</summary>
    static void UniformMark(AutoState st)
    {
        foreach (var c in st.Cores) c.FailedAt = c.FailedAt == null ? c.Value : Math.Max(c.FailedAt.Value, c.Value);
    }

    /// <summary>
    /// One value for all cores, all-together phase: the value just tried failed (on any core, or with no core known).
    /// Every core goes back to the last value that passed. If the value that passed before fails, every core moves 1 toward 0.
    /// </summary>
    void UniformFail(AutoState st, string why, string testId)
    {
        st.AllCorePassed.Clear();
        int tried = st.Cores.Min(c => c.Value), good = st.Cores.Max(c => c.Good ?? c.Value);
        UniformMark(st);
        foreach (var c in st.Cores)
        {
            c.Failures++;
            c.Events.Add($"{DateTime.Now:MM/dd HH:mm}  " + T("error at {0}: {1}", tried, why));
            if (testId != null) { c.FailedTests.Remove(testId); c.FailedTests.Insert(0, testId); }
            c.PassedLoads.Clear();
        }
        if (tried < good)
        {
            foreach (var c in st.Cores) c.Value = good;
            Log(T("✖ All cores at {0}: {1}. Back to {2}; {0} and deeper will not be tried again.", tried, why, good));
            return;
        }
        if (good >= st.MaxValue)
        {
            foreach (var c in st.Cores) c.Stopped = true;
            Log(T("✖ {0}, even with every core at 0. Curve Optimizer is not the cause: check the memory settings, cooling and the power supply.", why));
            return;
        }
        foreach (var c in st.Cores) c.Good = c.Value = Math.Min(good + 1, st.MaxValue);
        Log(T("✖ All cores at {0}: {1}. That value had passed before, so every core moves to {2}.", tried, why, good + 1));
    }

    /// <summary>One value for all cores, validation: a core moved toward 0, so every core takes that value</summary>
    void Equalize(AutoState st)
    {
        int v = st.Cores.Where(c => !c.Stopped).Select(c => c.Value).DefaultIfEmpty(st.MaxValue).Max();
        if (!st.Cores.Any(c => !c.Stopped && c.Value < v)) return;
        foreach (var c in st.Cores.Where(c => !c.Stopped)) c.Value = v;
        Log(T("All Cores: every core moves to {0}.", v));
    }

    /// <summary>All-together phase: this core's candidate had an error → it goes back and continues alone later</summary>
    void UniformReject(AutoState st, AutoCore c, string why)
    {
        int old = c.Value, good = c.Good ?? c.Value;
        c.Failures++;
        c.Events.Add($"{DateTime.Now:MM/dd HH:mm}  " + T("error at {0}: {1}", old, why));
        c.FailedAt = c.FailedAt == null ? old : Math.Max(c.FailedAt.Value, old);
        c.Value = good; c.UniformDone = true; c.PassedLoads.Clear();
        Log(T("✖ Core {0}: error at {1} ({2}). Back to {3}; {1} and deeper will not be tried again.", c.Core, old, why, good));
    }

    /// <summary>All-together phase ends on a problem without a known core: every core goes back to the known-good combination</summary>
    void EndUniform(AutoState st, string why)
    {
        foreach (var c in st.Cores) { if (c.Good is int g) c.Value = g; c.UniformDone = true; c.PassedLoads.Clear(); }
        st.AllCorePassed.Clear(); st.TunePhase = "Core"; st.Pos = 0;
        Log(T("✖ {0} while all cores went deeper together. The core is unknown, so all cores go back to [{1}] and continue one at a time.", why, GoodList(st)));
    }

    /// <summary>
    /// The tuning search. The two ways of running a test can be replaced (the logic test injects simulated hardware),
    /// so the decisions are tested exactly as they run.
    /// </summary>
    bool TuneLoop(AutoState st, CancellationToken ct,
                  Func<AllLoad, Func<int, int>, Pending, string, AllRun> runAll = null,
                  Func<AutoCore, Item, List<Item>, Outcome> runSolo = null,
                  List<AllLoad> all = null, List<Load> loads = null)
    {
        runAll ??= (l, want, pending, stage) => RunAllLoad(l, want, pending, stage, ct);
        runSolo ??= (core, it, req) => RunOne(st, core, it, req, ct);
        all ??= _searchAll;
        loads ??= _loads;
        PassSeconds = all.Sum(l => l.Seconds + 10.0);
        int skips = 0;
        // Records from before the value in between was tried: a core that stopped at its first failure two steps down tries it now
        if (st.TunePhase == "Core")
            foreach (var c in st.Cores)
                if (c.Capped && !c.Stopped && c.Good is int g && c.Value == g && NextCandidate(st, c) is int mid)
                {
                    c.Capped = false;
                    Log(T("↺ Core {0}: {1} is tried too (between the known-good {2} and the error at {3}).", c.Core, mid, g, c.FailedAt));
                }
        while (!ct.IsCancellationRequested)
        {
            if (all.Count == 0 || !loads.Any(l => l.Stage == 'S')) { Log(T("✖ No usable tests.")); return false; }
            if (st.TunePhase == "Base" && st.Cores.Any(c => c.Stopped))
            {
                Log(T("✖ A core has errors even at 0 with all cores together. Curve Optimizer is not the cause: check the memory settings, cooling and the power supply."));
                return false;
            }

            if (st.TunePhase == "Base")
            {
                var next = FailFirst(st, all).FirstOrDefault(l => !st.AllCorePassed.Contains(l.Id));
                if (next == null)
                {
                    foreach (var c in st.Cores) { c.Good = c.Value; c.PassedLoads.Clear(); }
                    st.TunePhase = "All"; st.AllCorePassed.Clear(); st.Pos = 0;
                    Log(T("● The starting combination [{0}] passed with all cores together. Now all cores go deeper together.", GoodList(st)));
                    SaveStore(); Ui(RefreshCards);
                    continue;
                }
                var b = runAll(next, i => st.Cores[i].Value, new Pending { Core = -1, Value = 0, Load = next.Id, Started = DateTime.Now }, T("Starting combination"));
                if (b.Abort) return false;
                if (b.Retry) continue;
                if (b.Failed.Count > 0)
                {
                    _allRetry = 0; st.AllCorePassed.Clear();
                    bool atZero = false;
                    if (st.Uniform)
                    {
                        // one value for all cores: the shared value failed, whichever core showed it
                        UniformMark(st);
                        atZero = !BaseBackoff(st, string.Join(" · ", b.Failed.Select(f => T("Core {0}: {1}", f.Key, f.Value))));
                    }
                    else foreach (var (i, why) in b.Failed) if (!BaseShallower(st, st.Cores[i], why)) atZero = true;
                    SaveStore(); Ui(RefreshCards);
                    if (atZero)
                    {
                        Log(T("✖ A core has errors even at 0 with all cores together. Curve Optimizer is not the cause: check the memory settings, cooling and the power supply."));
                        Notice(T("A core has errors even at 0 with all cores together. Curve Optimizer is not the cause: check the memory settings, cooling and the power supply."));
                        return false;
                    }
                    continue;
                }
                if (b.UnknownWhea > 0 || (b.Bad.Count > 0 && ++_allRetry >= 2))
                {
                    _allRetry = 0;
                    string why = b.UnknownWhea > 0 ? T("WHEA ×{0} with an unknown core during {1}", b.UnknownWhea, next.Name) : T("{0}: tests ended early or stalled twice in a row", next.Name) + $" ({BadText(b)})";
                    if (st.Uniform) UniformMark(st);
                    bool moved = BaseBackoff(st, why);
                    SaveStore(); Ui(RefreshCards);
                    if (!moved) return false;
                    continue;
                }
                if (b.Bad.Count > 0) { Log(T("△ {0}: {1}. Running it again.", next.Name, BadText(b))); continue; }
                _allRetry = 0;
                st.AllCorePassed.Add(next.Id);
                st.TotalSeconds += b.Seconds;
                Log(T("◯ {0} — no errors on any core (passes {1}). {2} / {3} done", next.Name, string.Join("·", b.Passes), st.AllCorePassed.Count, all.Count) + b.Telemetry);
                SaveStore(); Ui(RefreshCards);
                continue;
            }

            if (st.TunePhase == "All")
            {
                if (st.Uniform && st.Cores.All(c => c.Stopped)) return false;   // UniformFail: errors even at 0 (already logged)
                var stepping = st.Cores.Where(c => !c.Stopped && !c.Capped && c.Good is int g && c.Value != g).ToList();
                if (stepping.Count == 0)
                {
                    foreach (var c in st.Cores.Where(c => !c.Stopped && !c.Capped && !c.UniformDone))
                    {
                        if (NextUniform(st, c) is int cand) { c.Value = cand; c.PassedLoads.Clear(); stepping.Add(c); }
                        else c.UniformDone = true;
                    }
                    st.AllCorePassed.Clear();
                    if (stepping.Count == 0)
                    {
                        st.TunePhase = "Core"; st.Pos = 0;
                        Log(T("● Going deeper together is finished. Known-good combination [{0}]. Now one core at a time goes deeper.", GoodList(st)));
                        SaveStore(); Ui(RefreshCards);
                        continue;
                    }
                    Log(T("↓ All cores together: trying [{0}] (known-good [{1}])", string.Join(", ", st.Cores.Select(c => c.Value)), GoodList(st)));
                    SaveStore();
                }
                var nextU = FailFirst(st, all).FirstOrDefault(l => !st.AllCorePassed.Contains(l.Id));
                if (nextU == null)
                {
                    foreach (var c in stepping) { c.Good = c.Value; c.LastGood = c.Value; c.PassedLoads.Clear(); }
                    st.AllCorePassed.Clear();
                    Log(T("◎ All cores together passed at [{0}].", GoodList(st)));
                    SaveStore(); Ui(RefreshCards);
                    continue;
                }
                var u = runAll(nextU, i => st.Cores[i].Value, new Pending { Core = -2, Value = 0, Load = nextU.Id, Started = DateTime.Now }, T("All cores going deeper together"));
                if (u.Abort) return false;
                if (u.Retry) continue;
                if (st.Uniform && (u.Failed.Count > 0 || u.UnknownWhea > 0 || (u.Bad.Count > 0 && _allRetry + 1 >= 2)))
                {
                    // one value for all cores: any failure is the shared value's failure, no core needs to be known
                    _allRetry = 0;
                    UniformFail(st, u.Failed.Count > 0 ? string.Join(" · ", u.Failed.Select(f => T("Core {0}: {1}", f.Key, f.Value)))
                                  : u.UnknownWhea > 0 ? T("WHEA ×{0} with an unknown core during {1}", u.UnknownWhea, nextU.Name)
                                  : T("{0}: tests ended early or stalled twice in a row", nextU.Name) + $" ({BadText(u)})", nextU.Id);
                    SaveStore(); Ui(RefreshCards);
                    continue;
                }
                if (u.Failed.Count > 0)
                {
                    _allRetry = 0; st.AllCorePassed.Clear();
                    foreach (var (j, why) in u.Failed)
                    {
                        var c = st.Cores[j];
                        if (c.Good is int g && c.Value != g) UniformReject(st, c, why);   // its candidate failed
                        else Demote(st, c, why);                                          // it failed at its known-good value
                    }
                    SaveStore(); Ui(RefreshCards);
                    continue;   // the remaining cores repeat the step
                }
                if (u.UnknownWhea > 0 || (u.Bad.Count > 0 && ++_allRetry >= 2))
                {
                    _allRetry = 0;
                    EndUniform(st, u.UnknownWhea > 0 ? T("WHEA ×{0} with an unknown core during {1}", u.UnknownWhea, nextU.Name) : T("{0}: tests ended early or stalled twice in a row", nextU.Name) + $" ({BadText(u)})");
                    SaveStore(); Ui(RefreshCards);
                    continue;
                }
                if (u.Bad.Count > 0) { Log(T("△ {0}: {1}. Running it again.", nextU.Name, BadText(u))); continue; }
                _allRetry = 0;
                st.AllCorePassed.Add(nextU.Id);
                st.TotalSeconds += u.Seconds;
                Log(T("◯ {0} — no errors on any core (passes {1}). {2} / {3} done", nextU.Name, string.Join("·", u.Passes), st.AllCorePassed.Count, all.Count) + u.Telemetry);
                SaveStore(); Ui(RefreshCards);
                continue;
            }

            // Core phase
            var ac = NextTuneCore(st);
            if (ac == null) { st.TuneDone = true; SaveStore(); return true; }
            bool atGood = ac.Value == ac.Good;
            if (atGood && !ac.Capped && NextCandidate(st, ac) == null)
            {
                Cap(st, ac);   // nothing deeper to try: this is the core's limit with all cores loaded
                SaveStore(); Ui(RefreshCards);
                continue;
            }
            // Test the core alone at its known-good value: after it has gone SoloGap deeper, and at its final value.
            // Not before the first step: the value it starts from just passed with all cores loaded, and repeating a test at the
            // same value for every core would cost 5 minutes per core for a failure that is rare on most CPUs.
            ac.SoloRef ??= ac.Good;
            bool soloStale = ac.SoloOk == null || ac.SoloOk > ac.Good;
            bool soloCheck = atGood && soloStale && (ac.Capped || (ac.SoloOk ?? ac.SoloRef) - ac.Good >= SoloGap);
            if (atGood && !soloCheck)
            {
                int cand = NextCandidate(st, ac).Value;
                ac.Value = cand; ac.PassedLoads.Clear(); ac.SecondsAtValue = 0;
                Log(T("↓ Core {0}: trying {1} (known-good {2})", ac.Core, cand, ac.Good));
                SaveStore();
            }
            var solo = soloCheck || ac.SoloEvery ? Required(st, ac, loads) : new List<Item>();
            var item = solo.FirstOrDefault(i => !ac.PassedLoads.Contains(i.Key));
            if (item != null)
            {
                var oc = runSolo(ac, item, solo);
                if (oc == Outcome.Abort) return false;
                if (oc == Outcome.Skip && ++skips > 20) { Log(T("✖ Tests keep failing to start. Stopping.")); return false; }
                continue;   // skipped tests stay pending; a failure already moved the core (Reject)
            }
            if (soloCheck)
            {
                ac.SoloOk = ac.Good; ac.UpStep = 0; ac.PassedLoads.Clear();
                Log(T("○ Core {0}: {1} also passes alone.", ac.Core, ac.Good));
                if (ac.Capped) { Finished(st, ac); Advance(st); }
                SaveStore(); Ui(RefreshCards);
                continue;
            }
            var t = FailFirst(st, all).FirstOrDefault(l => !ac.PassedLoads.Contains(l.Id + "#1"));
            if (t == null) { Accept(st, ac); SaveStore(); Ui(RefreshCards); continue; }
            var r = runAll(t, i => Expected(st, ac, i), new Pending { Core = ac.Core, Value = ac.Value, Load = t.Id, Started = DateTime.Now },
                           T("Core {0} at {1}  ·  all cores together", ac.Core, ac.Value));
            if (r.Abort) return false;
            if (r.Retry) continue;
            if (r.Failed.Count > 0 || r.UnknownWhea > 0)
            {
                _allRetry = 0;
                bool mineFailed = r.Failed.ContainsKey(ac.Core);
                if (!mineFailed && r.UnknownWhea == 0 && ac.Blamed == 0)
                {
                    // The errors are on other cores, at values that passed before. The evidence points at them, not at the core that
                    // changed: they move toward 0 and this value is tried again. Once per value, so one core cannot push the rest to 0.
                    ac.Blamed++;
                    foreach (var (j, why) in r.Failed) Demote(st, st.Cores[j], why);
                    Log(T("△ Core {0} ({1}): the errors were on other cores ({2}), which moved toward 0. Trying {1} again.", ac.Core, ac.Value, string.Join(", ", r.Failed.Keys)));
                    SaveStore(); Ui(RefreshCards);
                    continue;
                }
                foreach (var (j, why) in r.Failed) if (j != ac.Core) Demote(st, st.Cores[j], why);
                Reject(st, ac, r.Failed.TryGetValue(ac.Core, out var mine) ? mine
                             : r.Failed.Count > 0 ? T("{0}: errors on other cores after this core changed", t.Name)
                             : T("WHEA ×{0} with an unknown core during {1}", r.UnknownWhea, t.Name), t.Id);
                SaveStore(); Ui(RefreshCards);
                continue;
            }
            if (r.Bad.Count > 0)
            {
                // A test that ends early on another core, twice at the same known-good value, is that core's failure
                var shaky = new List<AutoCore>();
                if (!r.Bad.Contains(ac.Core))
                    foreach (int j in r.Bad) if (++st.Cores[j].Flaky >= 2) shaky.Add(st.Cores[j]);
                if (shaky.Count > 0)
                {
                    _allRetry = 0;
                    foreach (var c in shaky) Demote(st, c, T("{0}: the test on this core ended early twice while other cores were being tried", t.Name) + $" ({r.BadWhy.GetValueOrDefault(c.Core, "?")})");
                    Log(T("△ Core {0} ({1}): the errors were on other cores ({2}), which moved toward 0. Trying {1} again.", ac.Core, ac.Value, string.Join(", ", shaky.Select(c => c.Core))));
                    SaveStore(); Ui(RefreshCards);
                    continue;
                }
                if (++_allRetry >= 2) { _allRetry = 0; Reject(st, ac, T("{0}: tests ended early or stalled twice in a row", t.Name) + $" ({BadText(r)})", t.Id); SaveStore(); Ui(RefreshCards); }
                else { Log(T("△ {0}: {1}. Running it again.", t.Name, BadText(r))); SaveStore(); }
                continue;
            }
            _allRetry = 0;
            ac.PassedLoads.Add(t.Id + "#1");
            ac.SecondsAtValue += r.Seconds; st.TotalSeconds += r.Seconds;
            Log(T("○ Core {0} ({1}): {2} — no errors on any core (passes {3})", ac.Core, ac.Value, t.Name, string.Join("·", r.Passes)) + r.Telemetry);
            SaveStore(); Ui(RefreshCards);
        }
        return false;
    }

    /// <summary>
    /// Write the BIOS values back — only if CurveScope itself changed something since the last boot.
    /// (Writing the recorded values unconditionally would overwrite BIOS values the user changed in the meantime.)
    /// </summary>
    void RestoreBios(AutoState st)
    {
        if (!_co.Available || st?.BiosValues == null) return;
        if (_store.AppliedAt is not DateTime at) return;                                          // nothing of ours is applied
        if (Whea.BootTime() > at) { lock (_storeLock) _store.AppliedAt = null; SaveStore(); return; }   // a reboot already restored the BIOS values
        bool ok = true;
        for (int i = 0; i < st.BiosValues.Length && i < _cores.Count; i++)
            if (!_co.Set(i, st.BiosValues[i], out _)) { ok = false; Log(T("Could not restore Core {0} to its BIOS value. A reboot restores the BIOS values.", i)); }
        _applied = _co.GetAll(_cores.Count);
        if (ok) { lock (_storeLock) _store.AppliedAt = null; SaveStore(); }
    }

    /// <summary>
    /// At start-up: make sure the CPU holds the BIOS values, then read them live and update every record.
    /// The BIOS values are read from the CPU only when nothing of CurveScope's is applied.
    /// </summary>
    void SyncBios()
    {
        if (!_co.Available) return;
        if (_store.AppliedAt is DateTime at && Whea.BootTime() < at)
        {
            Log(T("Test values from the last session were still applied (CurveScope did not close normally). Restoring the BIOS values."));
            RestoreBios(_store.Auto ?? _store.LastTune ?? _store.LastVerify);
            if (_store.AppliedAt != null) return;
        }
        else if (_store.AppliedAt != null) { _store.AppliedAt = null; SaveStore(); }
        var live = _co.GetAll(_cores.Count);
        if (live.Any(v => v == null)) return;
        var bios = live.Select(v => v.Value).ToArray();
        foreach (var st in new[] { _store.Auto, _store.LastTune, _store.LastVerify })
            if (st?.BiosValues != null && !st.BiosValues.SequenceEqual(bios))
            {
                Log(T("The BIOS values changed ([{0}] → [{1}]). The record is kept; only the values restored on stop are updated.", string.Join(", ", st.BiosValues), string.Join(", ", bios)));
                st.BiosValues = bios;
            }
        SaveStore();
    }

    // ================================================================== Time estimate (uses measured durations)
    double EstSeconds(Load l, AutoState st) =>
        _store.LoadSeconds.TryGetValue(l.Id, out var s) ? s : (l.Seconds > 0 ? (l.Id.EndsWith("-cycle") ? l.Seconds / 4.0 : l.Seconds) : st?.SecondsPerCore ?? 60) + 5;

    /// <summary>One core alone in validation: heavy and light rounds</summary>
    double SequenceSeconds(AutoState st) =>
        _loads.Where(l => l.Stage == 'H').Sum(l => EstSeconds(l, st)) * Math.Max(1, st?.RequiredRounds ?? 2) +
        _loads.Where(l => l.Stage == 'L').Sum(l => EstSeconds(l, st)) * Math.Max(1, st?.LightRounds ?? 2);

    /// <summary>One tuning step: the core alone, then all cores together</summary>
    double StepSeconds(AutoState st) => _loads.Where(l => l.Stage == 'S').Sum(l => EstSeconds(l, st)) + _searchAll.Sum(l => l.Seconds + 10.0);

    /// <summary>
    /// Most PC crashes still to come in tuning: every core whose limit is not pinned yet needs one failure just below its limit
    /// (a core with a known failure two or more steps down may pass the value in between and finish without one), plus one while
    /// all cores still go deeper together. Validation uses the limits moved toward 0, so no crash is expected there.
    /// </summary>
    int MaxCrashesLeft(AutoState st)
    {
        if (st?.Mode != "Tune") return 0;
        if (st.Uniform)
        {
            // one shared value: one failure 4 steps down (if none is known yet), then one just below the limit
            if (st.TunePhase == "Core") return 0;
            var c0 = st.Cores[0];
            int good0 = c0.Good ?? c0.Value;
            if (good0 <= st.Floor || (c0.FailedAt is int f0 && f0 >= good0 - 1)) return 0;
            return c0.FailedAt == null ? 2 : 1;
        }
        int open =st.Cores.Count(c => !c.Stopped && !(c.Good is int g && c.FailedAt is int f && f == g - 1) && (c.Good ?? c.Value) > st.Floor);
        return open + (st.TunePhase is "Base" or "All" ? 1 : 0);
    }

    /// <summary>
    /// Expected remaining time, split into tuning and the validation that follows it (when it starts by itself).
    /// Tuning, per core still searching: the expected passing steps before its failure (geometric, q learned from the finished cores,
    /// capped by a known failure), one failing step (the crash and getting back) and its single-core check at the end.
    /// </summary>
    (double Tune, double Verify) ExpectedSeconds(AutoState st)
    {
        if (st == null || _loads.Count == 0) return (0, 0);
        double pass = _searchAll.Sum(l => l.Seconds + 10.0), solo = _loads.Where(l => l.Stage == 'S').Sum(l => EstSeconds(l, st));
        double crash = 60 + st.CrashCostSeconds;   // the test runs about a minute before it freezes, then restart and continue
        double q = PriorRatio(st), geo = q / (1 - q);
        double tune = 0;
        if (st.Mode == "Tune" && st.Uniform)
        {
            // one shared value: the all-core steps until the limit is pinned, then every core once alone
            if (st.TunePhase is "Base" or "All")
            {
                tune += st.TunePhase == "Base" ? _searchAll.Where(l => !st.AllCorePassed.Contains(l.Id)).Sum(l => l.Seconds + 10.0) : 0;
                var c0 = st.Cores[0];
                int good0 = c0.Good ?? c0.Value;
                if (good0 > st.Floor && !(c0.FailedAt is int f0 && f0 >= good0 - 1))
                {
                    double steps = c0.FailedAt is int f1 ? Math.Min(geo, good0 - f1 - 1) : geo / TuneStep + 2;
                    tune += steps * pass + MaxCrashesLeft(st) * crash;
                }
            }
            tune += st.Cores.Count(c => !st.CoreDone(c)) * solo;
        }
        else if (st.Mode == "Tune")
        {
            if (st.TunePhase is "Base" or "All") tune +=_searchAll.Where(l => !st.AllCorePassed.Contains(l.Id)).Sum(l => l.Seconds + 10.0) + pass + crash;
            foreach (var c in st.Cores)
            {
                if (st.CoreDone(c) || c.Stopped) continue;
                int good = c.Good ?? c.Value;
                bool pinned = c.FailedAt is int f && f == good - 1;
                if (!pinned)
                {
                    double steps = c.FailedAt is int f2 ? Math.Min(geo, good - f2 - 1) : geo;
                    tune += steps * pass + crash;
                }
                tune += solo;
            }
        }
        double verify = 0;
        if (st.Mode == "Verify") verify = RemainingSeconds(st);
        else if (st.Mode == "Tune" && S.AutoVerify)
            verify = _allLoads.Sum(l => l.Seconds + 10.0) + st.Cores.Count * SequenceSeconds(new AutoState { RequiredRounds = S.Depth == "Standard" ? 1 : 2, LightRounds = S.Depth == "Standard" ? 1 : 2 })
                     + S.IdleMinutes * 60 + st.Cores.Count * 110;
        return (tune, verify);
    }

    /// <summary>Shortest remaining time (no more failures). Tuning: at least one more step for every core whose limit is not found.</summary>
    double RemainingSeconds(AutoState st)
    {
        if (st == null || _loads.Count == 0) return 0;
        if (st.Mode == "Tune")
            return (st.TunePhase == "Base" ? _searchAll.Where(l => !st.AllCorePassed.Contains(l.Id)).Sum(l => l.Seconds + 10.0) : 0) +
                   st.Cores.Count(c => !st.CoreDone(c)) * StepSeconds(st);
        double sum = 0;
        foreach (var ac in st.Cores)
        {
            if (ac.Stopped || ac.CleanPasses >= 1) continue;
            if (st.Mode == "Verify" && (SoloConfirmed(ac) || st.VerifyStage is "Idle" or "Perf" or "Done")) continue;
            sum += Required(st, ac, _loads).Where(i => !ac.PassedLoads.Contains(i.Key)).Sum(i => EstSeconds(i.L, st));
        }
        if (st.Mode == "Verify")
        {
            if (st.VerifyStage == "AllCore") sum += _allLoads.Where(l => !st.AllCorePassed.Contains(l.Id)).Sum(l => l.Seconds + 10.0);
            if (st.VerifyStage is "AllCore" or "PerCore" or "Idle") sum += Math.Max(0, S.IdleMinutes * 60 - st.IdleSeconds);
            if (st.VerifyStage != "Done") sum += (st.Cores.Count - st.PerfNotes.Count) * 110;
        }
        return sum;
    }

    // ================================================================== After a crash
    /// <summary>If a test was running when the PC or the app died, record it. true = a marker was found</summary>
    CrashKind _lastCrash = CrashKind.None;
    string _lastGpu;   // the graphics driver errors / display changes behind the last GpuCrash
    static readonly TimeSpan DisplayHangLead = TimeSpan.FromMinutes(3);   // seen: a display change, then a driver hang 2-2.5 min later
    static readonly TimeSpan DisplayBootSettle = TimeSpan.FromMinutes(1); // monitors re-found after a start show up as removals (seen up to 6 s)
    bool _lastDisplayChange;   // the last GpuCrash came after a display change (outside the CPU's reach, so excused up to twice)
    const int MaxDisplayExcuses = 2;   // crashes not counted at one test and values when a display changed before them
    bool CheckCrash()
    {
        var p = _store.Pending;
        var st = _store.Auto;
        if (p == null || st == null) { _store.Pending = null; return false; }
        var boot = Whea.BootTime();
        bool rebooted = boot > p.Started;
        var kind = CrashLogic.Classify(rebooted,
            rebooted && Whea.UnexpectedReboots(p.Started).Count > 0,
            rebooted && Whea.CleanShutdowns(p.Started, boot),
            !rebooted && Whea.AppCrashes(p.Started).Count > 0);
        // a graphics driver error between the start of the test and the restart: the GPU may have taken the PC down.
        // A display that dropped off or changed mode counts too: the driver can hang minutes later without logging an error
        // first, so the window starts a few minutes before the test, but not in the first minute after the previous Windows
        // start (monitors are found again then, which Windows logs as removals).
        var gpu = new List<(DateTime Time, string Text)>();
        _lastDisplayChange = false;
        if (rebooted && kind is CrashKind.PcCrash or CrashKind.PcCrashNoLog)
        {
            var from = p.Started - DisplayHangLead;
            if (Whea.StartBefore(p.Started) is DateTime prev && prev + DisplayBootSettle > from) from = prev + DisplayBootSettle;
            var display = Whea.DisplayChanges(from, boot);
            _lastDisplayChange = display.Count > 0;
            gpu.AddRange(Whea.GpuDriverErrors(p.Started, boot));
            gpu.AddRange(display);
            gpu.Sort((a, b) => a.Time.CompareTo(b.Time));
        }
        _lastGpu = gpu.Count > 0 ? string.Join(" / ", gpu.Take(2).Select(g => $"{g.Time:HH:mm:ss} {g.Text}")) + (gpu.Count > 2 ? $" (+{gpu.Count - 2})" : "") : null;
        kind = _lastCrash = CrashLogic.WithGpu(kind, gpu.Count > 0);
        HandleCrash(kind, p, st);
        _store.Pending = null;
        SaveStore();
        return true;
    }

    void HandleCrash(CrashKind kind, Pending p, AutoState st)
    {
        if (kind == CrashKind.None) return;
        string name = NameOf(p.Load);
        string where = p.Core >= 0 ? T("Core {0} ({1}) · ", p.Core, p.Value) : "";
        if (kind == CrashKind.CleanRestart)
        {
            Log(T("Last time, the PC was shut down or restarted normally during {0}{1} (Windows recorded a clean shutdown). Not counted as an error.", where, name));
            return;
        }
        string evidence = kind == CrashKind.PcCrashNoLog
            ? "\n" + T("(Windows has no record of an abnormal shutdown, but none of a clean one either, so it is treated as a crash to be safe.)")
            : "";
        var ac = st.Cores.FirstOrDefault(c => c.Core == p.Core);
        if (kind == CrashKind.AppCrash)
        {
            // The load runs in another process and CurveScope was kept off the tested core → not the core's failure
            Log(T("Last time, CurveScope itself crashed during {0}. It was not running on the tested core, so this is not counted; the test runs again.", name));
            return;
        }
        st.Crashes++; st.CrashStreak++;
        st.PrevCrashAt = st.LastCrashAt; st.LastCrashAt = DateTime.Now;
        // with all cores loaded (Core < 0) the values are the whole combination: a crash after every core moved is not the same point
        string vals = p.Core >= 0 ? p.Value.ToString() : string.Join(",", st.Cores.Select(c => c.Value));
        string crashKey = $"{st.Mode}|{st.TunePhase}|{st.VerifyStage}|{p.Core}|{vals}|{p.Load}";
        if (crashKey == st.LastCrashKey && kind != CrashKind.GpuCrash) st.HoldReason = T("The PC crashed twice in a row at the same test with the same values ({0}). That should not happen (the first crash moves the core back), so CurveScope waits for you. Check the log; press Resume to go on.", $"{(p.Core >= 0 ? $"Core {p.Core} {p.Value}" : $"[{vals}]")} · {name}");
        st.LastCrashKey = crashKey;
        double lost = (DateTime.Now - p.Started).TotalSeconds + AutoResumeDelay;
        if (lost > 0 && lost < 1200) st.CrashCostSeconds = st.CrashCostSeconds * 0.5 + lost * 0.5;
        if (st.Crashes % 5 == 0)
            Notice(T("The PC has crashed {0} times during this run. Repeated crashes can damage Windows or open files. Consider creating a restore point or a backup before you continue.", st.Crashes));
        if (kind == CrashKind.GpuCrash)
        {
            // Not ignored, only re-tested: an unstable CPU can also take the graphics driver down, and then the same test
            // at the same values crashes again and is counted. A one-off graphics driver failure does not cost a core its value.
            // A display that was switched off, unplugged or changed mode is outside the CPU's reach, so after one it may be
            // excused once more. Not more: displays drop off often (monitor sleep, the app's own mode queries), and a CPU crash
            // can reset the display on its way down, so a crash that keeps coming back at the same point is counted.
            string key = crashKey;
            string gpu = _lastGpu ?? "?";
            int excused = st.GpuExcused.Count(k => k == key);
            if (excused == 0 || _lastDisplayChange && excused < MaxDisplayExcuses)
            {
                st.GpuExcused.Add(key);
                Log(T("Last time, the PC crashed during {0}{1} right after a graphics driver error or a display change ({2}). Not counted: the same test runs again with the same values.", where, name, gpu));
                Notice(T("Last time, the PC froze or crashed during {0}, right after a graphics driver error or a display change ({1}).\n\nThat is often the graphics card or its driver, not Curve Optimizer, so this crash is not counted: the same test runs again with the same values. If the PC keeps crashing at the same point, it is counted as an error.\n\nDo not switch displays on or off or change display settings while a test runs.\n\nPress Resume to continue.", name, gpu) + evidence);
                return;
            }
            Log(T("The PC crashed again at the same point; there was a graphics driver error before it too ({0}). This time it is counted as an error.", gpu));
            kind = CrashKind.PcCrash;
        }
        bool counted = true;   // false when the crash cannot be matched to the values being tested
        if (st.Mode == "Tune")
        {
            if (st.TunePhase == "All" && st.Uniform)
            {
                UniformFail(st, T("PC crashed during {0}", name), p.Load);
                Notice(T("Last time, the PC crashed while all cores were going deeper together ({0}).", name) + evidence + "\n\n" +
                    T("All cores share one value, so the crash is recorded as that value's error and every core went back to the last value that passed.\n\nPress Resume to continue."));
            }
            else if (st.TunePhase == "All")
            {
                EndUniform(st, T("The PC crashed during {0}", name));
                Notice(T("Last time, the PC crashed while all cores were going deeper together ({0}).", name) + evidence + "\n\n" +
                    T("A crash cannot be pinned on one core, so every core went back to the last combination that passed. From here one core at a time goes deeper.\n\nPress Resume to continue."));
            }
            else if (st.TunePhase == "Base" || p.Core < 0 || ac == null)
            {
                if (st.Uniform && st.TunePhase == "Base") UniformMark(st);
                bool moved = BaseBackoff(st, T("The PC crashed during {0}", name), halve: true);
                Notice(T("Last time, the PC crashed while the starting values were tested with all cores together ({0}).", name) + evidence + "\n\n" +
                    (moved ? T("A crash cannot be pinned on one core, so every core was moved halfway toward 0. From there the cores go deeper again in small steps.\n\nPress Resume to continue.")
                           : T("Every core is already at 0, so Curve Optimizer is not the cause. Check the memory settings, cooling and the power supply.")));
            }
            else if (ac.Value == p.Value && ac.Good is int g0 && ac.Value == g0 && st.TunePhase == "Core")
            {
                Reject(st, ac, T("PC crashed during {0}", name), p.Load);   // alone at its known-good value → it moves toward 0
                Notice(T("Last time, the PC crashed while Core {0} was tested alone at {1}.", p.Core, p.Value) + evidence + "\n\n" +
                    T("Only this core was loaded, so the crash is recorded as its error and the core moves toward 0.\n\nPress Resume to continue."));
            }
            else if (ac.Value == p.Value && ac.Good is int g && ac.Value != g)
            {
                Reject(st, ac, T("PC crashed during {0}", name), p.Load);
                Log(T("Last time, the PC crashed while Core {0} was tried at {1} ({2}). Only this value had changed, so it is recorded as this core's error.", p.Core, p.Value, name));
                Notice(T("Last time, the PC crashed while Core {0} was tried at {1}.", p.Core, p.Value) + evidence + "\n\n" +
                    T("Only this core's value had changed since the last combination that passed, so the crash is recorded as its error and the core goes back.\n\nPress Resume to continue."));
            }
            else { counted = false; Log(T("The PC crashed during the last test, but the recorded value does not match, so it is not counted (Core {0} = {1}).", p.Core, p.Value)); st.HoldReason = T("The last crash could not be matched to the values being tested, so it was not counted. CurveScope waits for you instead of continuing by itself."); }
            if (counted) NoteAllFail(p.Load);
            return;
        }
        if (st.Mode == "Verify")
        {
            if (p.Core >= 0 && ac != null && ac.Value == p.Value)
            {
                // single-core stage: only this core was loaded
                st.VerifyCrashes++;
                Fail(st, ac, T("PC crashed during {0}", name), p.Load);
                Log(T("⚠ The PC crashed during final validation while Core {0} was tested alone at {1} ({2}). The core moved 1 toward 0 and validation continues where it was.", p.Core, p.Value, name));
                Notice(T("The PC crashed during final validation while Core {0} was tested alone at {1}.", p.Core, p.Value) + evidence + "\n\n" +
                    T("Only this core was loaded, so it is the most likely cause. It was moved 1 toward 0 and validation continues where it was.\n\nPress Resume validation to continue."));
            }
            else if (SuspectCrash(st, p, name))
            {
                Notice(T("The PC crashed during final validation ({0}).", name) + evidence + "\n\n" +
                    T("Core {0} had an error in this same test just before the crash, so it is the most likely cause. Only Core {0} was moved {1} toward 0 and validation continues where it was. If the PC crashes again in this test, every core will be moved.\n\nPress Resume validation to continue.", st.SuspectCore, UnknownStep));
            }
            else
            {
                Unattributed(st, T("The PC crashed during final validation ({0})", name));
                Notice(T("The PC crashed during final validation ({0}).", name) + evidence + "\n\n" +
                    T("All cores had their values, so the crash cannot be pinned on one core. Every core was moved {0} toward 0 and validation continues where it was.\n\nPress Resume validation to continue.", UnknownStep));
            }
        }
        else if (ac != null && ac.Value == p.Value)
        {
            Fail(st, ac, T("PC crashed during {0}", name), p.Load);
            st.Pos++;
            Log(T("Last time, the PC crashed while testing Core {0} at {1} ({2}). Recorded as an error of this core.", p.Core, p.Value, name));
        }
        else { counted = false; Log(T("The PC crashed during the last test, but the recorded value does not match, so it is not counted (Core {0} = {1}).", p.Core, p.Value)); st.HoldReason = T("The last crash could not be matched to the values being tested, so it was not counted. CurveScope waits for you instead of continuing by itself."); }
        if (counted) NoteAllFail(p.Load);
    }
}
