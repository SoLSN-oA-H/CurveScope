using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using CurveScope.Engine;
using CurveScope.Model;
using CurveScope.Sensors;
using static CurveScope.L10n;

namespace CurveScope;

/// <summary>Self-tests (only when started with a command-line switch). Output is English on purpose: it is for developers.</summary>
public partial class MainWindow
{
    public static string AutoTestSnapshot;
    public static bool AutoTestVerify;
    public static int AutoTestPos = 6;
    public static bool AutoTestCrash;
    public static int InduceCore = -1, InduceValue;
    public static int? AutoTestStart;
    public static int AutoTestSecondsPerCore = 100, AutoTestTotalSeconds = 108;
    public static string LoadTestOut, LogicTestOut, UiSnapshotOut;
    public static bool LoadTestMeterOnly;
    public static int? LoadTestCo;          // --load-test … co=<value>: every core at this value (int.MinValue = leave the BIOS values)
    public static int LoadTestSeconds = 40;

    /// <summary>--induce-test / --autotune-test / --verify-test: a short real run (writes CO values)</summary>
    async Task SelfTestRun()
    {
        await Task.Delay(1500);
        var bios = _co.GetAll(_cores.Count);
        var st = new AutoState { Schema = 5, Mode = AutoTestVerify ? "Verify" : "Tune", BiosValues = bios.Select(v => v ?? 0).ToArray(), Started = DateTime.Now,
            SecondsPerCore = AutoTestVerify ? AutoTestSecondsPerCore : 15, Floor = _co.MinCo, BaseSet = true,
            Pos = AutoTestVerify ? AutoTestPos : 0,
            Cores = Enumerable.Range(0, _cores.Count).Select(i => new AutoCore { Core = i, Value = bios[i] ?? 0 }).ToList() };
        if (InduceCore >= 0)
        {
            st.SecondsPerCore = AutoTestSecondsPerCore;
            st.Pos = InduceCore;
            foreach (var c in st.Cores) c.Stopped = c.Core != InduceCore;
            st.Cores[InduceCore].Value = InduceValue;
            Log($"Self-test: Core {InduceCore} at {InduceValue}; checking that the error is detected (others at 0)");
        }
        if (AutoTestStart is int sv && !AutoTestVerify) foreach (var c in st.Cores) c.Value = sv;
        lock (_storeLock) _store.Auto = st;
        var run = Run(st);
        if (AutoTestCrash)
        {
            await Task.Delay(25000);
            FileLog("Self-test: crashing on purpose");
            Environment.FailFast("CurveScope crash simulation (self-test)");
        }
        await Task.Delay(AutoTestVerify || InduceCore >= 0 || AutoTestStart != null ? AutoTestTotalSeconds * 1000 : 70000);
        Snapshot(AutoTestSnapshot);
        _userStop = true;
        _cts?.Cancel();
        await run;
        Log("Values after stop = [" + string.Join(", ", _co.GetAll(_cores.Count)) + "]");
        await Task.Delay(500);
        System.IO.File.WriteAllText(AutoTestSnapshot + ".log.txt", string.Join("\n", _logLines));
        Application.Current.Shutdown();
    }

    void Snapshot(string path) => SnapshotOf(this, path);

    internal static void SnapshotOf(Window w, string path)
    {
        w.UpdateLayout();
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)w.ActualWidth, (int)w.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        // the window's own background is not part of its content: paint it first, or the image is transparent there
        var bg = new DrawingVisual();
        using (var dc = bg.RenderOpen()) dc.DrawRectangle(w.Background, null, new Rect(0, 0, w.ActualWidth, w.ActualHeight));
        bmp.Render(bg);
        bmp.Render((Visual)w.Content);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var fs = System.IO.File.Create(path);
        enc.Save(fs);
    }

    /// <summary>--ui-snapshot: images of the window with the record loaded (no tests run)</summary>
    async Task UiSnapshot()
    {
        await Task.Delay(2500);
        Snapshot(UiSnapshotOut);
        ModeVerify.IsChecked = true;
        await Task.Delay(500);
        Snapshot(UiSnapshotOut.Replace(".png", "_verify.png"));
        ModeTune.IsChecked = true;
        Tabs.SelectedIndex = 3;   // Help
        await Task.Delay(500);
        Snapshot(UiSnapshotOut.Replace(".png", "_help.png"));
        var sw = new SettingsWindow(S) { Owner = this };
        sw.Show();
        await Task.Delay(800);
        SnapshotOf(sw, UiSnapshotOut.Replace(".png", "_settings.png"));
        sw.Close();
        System.IO.File.WriteAllText(UiSnapshotOut + ".log.txt", string.Join("\n", _logLines));
        Application.Current.Shutdown();
    }

    /// <summary>
    /// --demo-snapshot: the screens for the README, with made-up values (an auto tune halfway through).
    /// Nothing from this PC is shown: no CPU name, no sensor values, no event log, no folder path.
    /// </summary>
    public static string DemoOut;
    async Task DemoSnapshot()
    {
        await Task.Delay(1500);
        int n = _cards.Count, k = n / 2;
        int[] limit = { -27, -22, -30, -25, -19, -24, -28, -21, -26, -23, -29, -20, -25, -22, -27, -24 };
        var light = _loads.First(l => l.Stage == 'S');
        string When(double hoursAgo) => DateTime.Now.AddHours(-hoursAgo).ToString("MM/dd HH:mm") + "  ";
        var st = new AutoState { Schema = 5, Mode = "Tune", TunePhase = "Core", BaseSet = true, BiosValues = Enumerable.Repeat(-10, n).ToArray(),
                                 Started = DateTime.Now.AddHours(-9.4), TotalSeconds = 9.4 * 3600, Crashes = k + 1 };
        for (int i = 0; i < n; i++)
        {
            var c = new AutoCore { Core = i, Value = -16, Good = -16, UniformDone = true };
            c.Events.Add(When(9) + T("{0} → {1}", -10, -16));
            if (i < k)
            {
                int g = limit[i % limit.Length];
                c.Value = g; c.Good = c.SoloOk = c.LastGood = g; c.Capped = true; c.FailedAt = g - 1; c.Failures = 1;
                c.Events.Add(When(8 - i * 1.8) + T("error at {0}: {1}", g - 1, T("PC crashed during {0}", light.Name)));
            }
            st.Cores.Add(c);
        }
        var t = st.Cores[k];
        t.Good = -20; t.Value = -21;
        t.Events.Add(When(0.2) + T("{0} → {1}", -20, -21));
        var req = Required(st, t, _loads);
        t.PassedLoads.AddRange(req.Take(3).Select(i => i.Key));
        var item = req[3];

        _store.Auto = st;
        _cts = new CancellationTokenSource();   // shown as running; nothing runs
        _testingCore = k;
        _applied = st.Cores.Select(c => (int?)c.Value).ToArray();
        SetRunning(true);
        RefreshCards();
        CpuChip.Text = "AMD Ryzen  ·  " + T("{0} cores", n);
        VersionText.Text = "";   // the build time of this sample would only confuse
        TempChip.Text = "Tctl 84 °C  ·  121 W";
        CoChip.Text = T("Curve Optimizer connected");
        CoDot.Fill = Palette.Good;
        foreach (var c in _cards)
        {
            c.CoText = $"CO {_applied[c.Index]}";
            c.LiveText = c.Index == k ? " 5450 MHz  11.3 W" : $"{3000 + c.Index * 37 % 400,5} MHz   0.{3 + c.Index % 5} W";
        }
        _cards[k].RunText = $"▶ {item.L.Name}  0:42 / 1:00  (" + T("logical CPU {0}", string.Join("·", LpsFor(k, item.L.Where))) + ")";
        StatusText.Text = T("Core {0} at {1}  ·  {2}  ·  {3}", k, t.Value, ItemLabel(st, item), item.L.Name);
        Progress.Value = 0.7;
        await Task.Delay(600);
        Snapshot(DemoOut + "_home.png");

        var sw = new SettingsWindow(S) { Owner = this, WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000, ShowActivated = false, SizeToContent = SizeToContent.Height };
        sw.DataPath.Text = @"%LOCALAPPDATA%\CurveScope";
        sw.Show();
        await Task.Delay(800);
        SnapshotOf(sw, DemoOut + "_settings.png");
        sw.Close();

        // before a run: the starting values entered per core
        _cts = null; _testingCore = -1; _applied = null;
        _store.Auto = null;
        S.StartFrom = "PerCore"; S.StartCores = st.Cores.Select(c => -20 - c.Core % 3).ToArray();
        FillStart();
        SetRunning(false);
        RefreshCards();
        foreach (var c in _cards) { c.CoText = ""; c.LiveText = ""; c.RunText = ""; }
        StatusText.Text = T("Not running"); Progress.Value = 0;
        await Task.Delay(600);
        Snapshot(DemoOut + "_start.png");
        Environment.Exit(0);   // nothing to restore: no value was written
    }

    /// <summary>--load-test: all-core loads, the performance measurement and the load watch on real hardware (CO not changed)</summary>
    async Task LoadTest()
    {
        var sb = new System.Text.StringBuilder();
        if (LoadTestCo != null) { await CoLoadTest(); Application.Current.Shutdown(); return; }
        await Task.Run(() =>
        {
            double b = MeasureBaseline();
            sb.AppendLine($"Other apps at idle: {b:0.00} logical CPUs");
            if (!LoadTestMeterOnly)
            {
                var dirs = ExternalEngines.PrepareInstances(_cores.Count);
                foreach (var l in _searchAll.Concat(_allLoads.Where(x => x.Id.StartsWith("a-burst"))))   // the step tests and the long bursty tests, 40 s each
                {
                    var res = new EngineResult[_cores.Count];
                    var ths = new List<Thread>();
                    var sw = Stopwatch.StartNew();
                    for (int i = 0; i < _cores.Count; i++)
                    {
                        int ci = i;
                        var lps = l.Two ? _cores[ci].LogicalProcessors : LpsFor(ci, Lp.One);
                        var t = new Thread(() => res[ci] = l.Run(lps, dirs[ci], 40, CancellationToken.None)) { IsBackground = true };
                        ths.Add(t); t.Start(); Thread.Sleep(150);
                    }
                    foreach (var t in ths) t.Join();
                    sb.AppendLine($"{l.Id}: sec={sw.Elapsed.TotalSeconds:0}");
                    for (int i = 0; i < _cores.Count; i++)
                        sb.AppendLine($"   Core {i}: started={res[i]?.Started} errors={res[i]?.HardErrors} passes={res[i]?.Passes} exited={res[i]?.ExitedEarly} stalled={res[i]?.Stalled} err={res[i]?.StartError}");
                }
            }
            // The pause gate: a frozen test must keep its progress and not count the frozen time
            {
                var gate = new PauseGate();
                var lps = LpsFor(1, Lp.One);
                var th = new Thread(() => { Thread.Sleep(12000); gate.Requested = true; Thread.Sleep(15000); gate.Requested = false; }) { IsBackground = true };
                th.Start();
                var sw = Stopwatch.StartNew();
                var r = ExternalEngines.RunPrime95(lps, "SSE", 30, CancellationToken.None, null, 36, 248, 0, 1, false, null, gate);
                sb.AppendLine($"Pause gate (Prime95 30 s, frozen 15 s at 12 s): wall={sw.Elapsed.TotalSeconds:0} s counted={r.Seconds} s paused={r.PausedSeconds:0} s passes={r.Passes} errors={r.HardErrors} exited={r.ExitedEarly} stalled={r.Stalled}");
                var gate2 = new PauseGate();
                var th2 = new Thread(() => { Thread.Sleep(10000); gate2.Requested = true; Thread.Sleep(20000); gate2.Requested = false; }) { IsBackground = true };
                th2.Start();
                sw.Restart();
                string bin = CpuFeatures.YcAvx512 ?? CpuFeatures.YcAvx2;
                var y = ExternalEngines.RunYCruncher(lps, 40, CancellationToken.None, null, bin, new[] { "BBP", "SFTv4" }, 0, gate2);
                sb.AppendLine($"Pause gate (y-cruncher 40 s, frozen 20 s at 10 s): wall={sw.Elapsed.TotalSeconds:0} s counted={y.Seconds} s paused={y.PausedSeconds:0} s passes={y.Passes} errors={y.HardErrors} exited={y.ExitedEarly} stalled={y.Stalled} makeup={y.Lines.Any(x => x.StartsWith("(make-up"))}");
            }
            // The load meter: other processes using the CPU must show up, CurveScope itself must not
            var meter = new LoadMeter(10);
            double? idle = null; for (int k = 0; k < 5; k++) idle = meter.Next();
            sb.AppendLine($"Load meter idle: 10 s average {idle:0.00} ({meter.Breakdown(3)})");
            var burners = Enumerable.Range(0, 3).Select(_ => Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -Command \"$e=(Get-Date).AddSeconds(14); while((Get-Date) -lt $e){}\"") { CreateNoWindow = true, UseShellExecute = false })).ToList();
            double? busy = null; for (int k = 0; k < 6; k++) busy = meter.Next();
            foreach (var p in burners) { try { p.Kill(); } catch { } p.Dispose(); }
            sb.AppendLine($"Load meter with 3 busy processes: {busy:0.00} (pause limit {Math.Max(b, 0.5) + 1.5:0.00}) ({meter.Breakdown(3)})");
        });
        System.IO.File.WriteAllText(LoadTestOut, sb.ToString());
        Application.Current.Shutdown();
    }

    /// <summary>
    /// --load-test … co=<value>: the tuning step's all-core tests with every core at one Curve Optimizer value, for the full test time.
    /// Every line is written to the output file at once, so a crash leaves a record of what was running.
    /// </summary>
    async Task CoLoadTest()
    {
        void Out(string line) { try { System.IO.File.AppendAllText(LoadTestOut, $"[{DateTime.Now:HH:mm:ss}] {line}\r\n"); } catch { } }
        await Task.Run(() =>
        {
            int n = _cores.Count;
            var bios = _co.GetAll(n);
            Out($"CO {_co.Status} · BIOS values [{string.Join(", ", bios)}]");
            bool change = LoadTestCo != int.MinValue;
            if (change && (!_co.Available || bios.Any(v => v == null))) { Out("ABORT: Curve Optimizer cannot be read or written (run as administrator)"); return; }
            try
            {
                if (change)
                {
                    for (int i = 0; i < n; i++) if (!_co.Set(i, LoadTestCo.Value, out var rb)) { Out($"ABORT: could not set Core {i} to {LoadTestCo} (read back {rb})"); return; }
                    Out($"Applied [{string.Join(", ", _co.GetAll(n))}]");
                }
                var dirs = ExternalEngines.PrepareInstances(n);
                foreach (var l in _searchAll)
                {
                    Out($"START {l.Id} ({l.Name}) for {LoadTestSeconds} s");
                    var started = DateTime.Now;
                    var res = new EngineResult[n];
                    var ths = new List<Thread>();
                    for (int i = 0; i < n; i++)
                    {
                        int ci = i;
                        var lps = l.Two ? _cores[ci].LogicalProcessors : LpsFor(ci, Lp.One);
                        var t = new Thread(() => res[ci] = l.Run(lps, dirs[ci], LoadTestSeconds, CancellationToken.None)) { IsBackground = true };
                        ths.Add(t); t.Start(); Thread.Sleep(150);
                    }
                    double mhz = 0, wMax = 0, tMax = 0; int samples = 0, sec = 0;
                    while (ths.Any(t => t.IsAlive))
                    {
                        Thread.Sleep(1000); sec++;
                        var sn = Environment.TickCount64 - Interlocked.Read(ref _snapAt) < 4000 ? _snap : null;
                        var clocks = sn?.EffMHz ?? sn?.ReqMHz;
                        if (clocks != null && clocks.Any(x => x > 0) && sec > 5)
                        {
                            mhz += clocks.Where(x => x > 0).Average(); samples++;
                            if (!double.IsNaN(sn.PackageW)) wMax = Math.Max(wMax, sn.PackageW);
                            if (!double.IsNaN(sn.Tctl)) tMax = Math.Max(tMax, sn.Tctl);
                        }
                        if (sec % 30 == 0) Out($"  … {sec} s running" + (samples > 0 ? $" · {mhz / samples:0} MHz · peak {wMax:0} W · {tMax:0} °C" : ""));
                    }
                    var whea = Whea.Since(started);
                    Out($"DONE {l.Id}: errors [{string.Join(",", res.Select(r => r?.HardErrors))}] passes [{string.Join(",", res.Select(r => r?.Passes))}] exited [{string.Join(",", res.Select(r => r?.ExitedEarly == true ? 1 : 0))}] WHEA {whea.Count}" +
                        (samples > 0 ? $" · {mhz / samples:0} MHz · peak {wMax:0} W · {tMax:0} °C" : ""));
                    foreach (var (r, i) in res.Select((r, i) => (r, i)).Where(x => x.r != null && x.r.HardErrors > 0))
                        Out($"   Core {i}: " + string.Join(" / ", r.Lines.Where(x => x.Contains("ERROR") || x.Contains("ailure") || (x.StartsWith("Running") && !x.Contains("Passed"))).Take(2)));
                }
                Out("ALL TESTS FINISHED");
            }
            finally
            {
                ExternalEngines.KillAll();
                if (change)
                {
                    for (int i = 0; i < n; i++) if (bios[i] is int v) _co.Set(i, v, out _);
                    Out($"Restored [{string.Join(", ", _co.GetAll(n))}]");
                }
            }
        });
    }

    // ================================================================== --logic-test: decision logic (no hardware values change)
    void LogicTest()
    {
        var sb = new System.Text.StringBuilder();
        void W(string s) { sb.AppendLine(s); }
        int bad = 0;
        void Check(bool okc, string what) { if (!okc) bad++; W((okc ? "OK   " : "NG   ") + what); }

        W($"CPU: {Topology.CpuName()} · {CpuFeatures.Generation} · family {CpuFeatures.Family:X}h · CO {_co.Status} · floor {_co.MinCo} · y-cruncher AVX-512 {CpuFeatures.YcAvx512 ?? "-"}");
        W("Step tests alone: " + string.Join(" | ", _loads.Where(l => l.Stage == 'S').Select(l => l.Id)));
        W("Step tests all-core: " + string.Join(" | ", _searchAll.Select(l => l.Id)));
        W("Validation all-core: " + string.Join(" | ", _allLoads.Select(l => l.Id)));
        W("Validation alone: " + string.Join(" | ", _loads.Where(l => l.Stage != 'S').Select(l => $"{l.Stage}:{l.Id}")));

        // 0) The real record (copied into the data folder) after migration: bounds kept, search restarts from the BIOS values
        var real = _store.Auto?.Mode == "Tune" ? _store.Auto : _store.LastTune;
        if (real != null)
        {
            Check(real.Schema == 5 && (real.TunePhase != "Base" || real.Cores.All(c => c.Good == null && !c.Capped)),
                $"Record loaded: schema {real.Schema} · phase {real.TunePhase} · known-good [{GoodList(real)}] · bounds: " +
                string.Join("  ", real.Cores.Select(c => $"C{c.Core} failedAt={c.FailedAt?.ToString() ?? "-"} soloOK={c.Confirmed?.ToString() ?? "-"}")));
        }

        UserPresent = () => true;   // the simulated user restarts the PC at once
        // 1) Crash classification, every combination
        foreach (bool rb in new[] { false, true })
        foreach (bool un in new[] { false, true })
        foreach (bool cl in new[] { false, true })
        foreach (bool ap in new[] { false, true })
        {
            var k = CrashLogic.Classify(rb, un, cl, ap);
            var exp = rb ? (un ? CrashKind.PcCrash : cl ? CrashKind.CleanRestart : CrashKind.PcCrashNoLog) : ap ? CrashKind.AppCrash : CrashKind.None;
            Check(k == exp, $"Classify(rebooted={rb}, abnormal log={un}, clean log={cl}, app crash={ap}) = {k}");
        }

        // 2) The tuning search, run through the real TuneLoop with simulated hardware.
        //    solo[i]  = the deepest value core i survives alone
        //    tog      = decides which cores fail with all cores loaded, for a given combination
        //    crash    = all-core failures are PC crashes (no core known) instead of computation errors
        var simSolo = new List<Load> { new("S-1", "S-1", 'S', 0, Lp.One, null), new("S-2", "S-2", 'S', 0, Lp.One, null) };
        var simAll = new List<AllLoad> { new("T-1", "T-1", 60, false, null), new("T-2", "T-2", 60, false, null) };

        (AutoState st, bool finished, int crashes, int steps) Sim(int[] start, int[] solo, Func<int[], List<int>> tog, bool crash, int floor = -50, bool uniform = false, Func<int[], List<int>> early = null)
        {
            var st = new AutoState { Schema = 5, Mode = "Tune", BiosValues = start, Floor = floor, BaseSet = true, Started = DateTime.Now, Uniform = uniform,
                Cores = start.Select((v, i) => new AutoCore { Core = i, Value = uniform ? start.Max() : v }).ToList() };
            int steps = 0, crashes = 0;
            using var cts = new CancellationTokenSource();
            AllRun RunAll(AllLoad l, Func<int, int> want, Pending p, string stage)
            {
                if (++steps > 4000) { cts.Cancel(); return new AllRun { Abort = true }; }
                var v = Enumerable.Range(0, st.Cores.Count).Select(want).ToArray();
                var failing = tog(v);
                var run = new AllRun { Passes = v.Select(_ => 1L).ToArray(), Seconds = 60 };
                if (failing.Count == 0) { if (early != null) run.Bad.AddRange(early(v)); return run; }
                if (crash) { crashes++; HandleCrash(CrashKind.PcCrash, p, st); run.Retry = true; return run; }
                foreach (int i in failing) run.Failed[i] = "sim error";
                return run;
            }
            Outcome RunSolo(AutoCore ac, Item it, List<Item> req)
            {
                if (++steps > 4000) { cts.Cancel(); return Outcome.Abort; }
                if (ac.Value < solo[ac.Core]) { Fail(st, ac, "sim solo error", it.L.Id); return Outcome.Fail; }
                Pass(st, ac, it, 60, 1, req);
                return Outcome.Pass;
            }
            bool fin = TuneLoop(st, cts.Token, RunAll, RunSolo, simAll, simSolo);
            return (st, fin, crashes, steps);
        }

        {
            var core = new AutoCore { Core = 0, Value = -30, Good = -30, Capped = true };
            var st = new AutoState { Schema = 5, Mode = "Tune", TunePhase = "Core", Floor = -30, Cores = new() { core } };
            int tries = 0;
            bool finished = TuneLoop(st, CancellationToken.None, (_, _, _, _) => new AllRun { Abort = true },
                (_, _, _) => { tries++; return Outcome.Skip; }, simAll, simSolo);
            Check(!finished && tries == 21 && core.SoloOk == null && core.PassedLoads.Count == 0,
                "A skipped single-core test never sets SoloOk and stops after 21 attempts");
        }

        // 2a) Each core has its own limit alone and its own limit with all cores loaded: the result must be the shallower of the two
        foreach (bool crash in new[] { false, true })
        foreach (var (start, solo, tg) in new[] {
            (new[] { -30, -30, -30, -30 }, new[] { -99, -99, -99, -99 }, new[] { -40, -38, -42, -36 }),   // all-core is the limit
            (new[] { -30, -30, -30, -30 }, new[] { -33, -45, -31, -50 }, new[] { -45, -45, -45, -45 }),   // some cores limited alone (5900X-like)
            (new[] { -45, -45, -45, -45 }, new[] { -99, -99, -99, -99 }, new[] { -40, -38, -42, -36 }),   // BIOS values start too deep
            (new[] { 0, 0, 0, 0 },         new[] { -20, -99, -99, -7 },  new[] { -18, -25, -3, -30 }),    // start from 0
            (new[] { -30, -30, -30, -30 }, new[] { -99, -99, -99, -99 }, new[] { -99, -99, -99, -99 }),   // nothing fails: floor
            (new[] { -10, -20, -30, -40 }, new[] { -10, -20, -30, -40 }, new[] { -10, -20, -30, -40 }) }) // already at the limit
        {
            var r = Sim(start, solo, v => Enumerable.Range(0, v.Length).Where(i => v[i] < tg[i]).ToList(), crash);
            var exp = Enumerable.Range(0, start.Length).Select(i => Math.Max(Math.Max(solo[i], tg[i]), -50)).ToArray();
            var got = r.st.Cores.Select(c => c.Good ?? 99).ToArray();
            bool neverDeeperAfterFail = r.st.Cores.All(c => c.FailedAt == null || c.Good > c.FailedAt);
            // the result must never be deeper than the true limit, and at most 1 step shallower (the search stops at a core's first failure)
            bool within = Enumerable.Range(0, exp.Length).All(i => got[i] >= exp[i] && got[i] <= exp[i] + 1);
            bool soloProven = r.st.Cores.All(c => c.SoloOk is int so && so <= c.Good && so >= solo[c.Core]);
            Check(r.finished && r.st.TuneDone && within && r.st.Cores.All(c => c.Capped) && neverDeeperAfterFail && soloProven,
                $"Search ({(crash ? "crashes" : "errors")}) start [{string.Join(",", start)}] alone [{string.Join(",", solo)}] together [{string.Join(",", tg)}] → [{string.Join(",", got)}] (true limits [{string.Join(",", exp)}]) · {r.steps} tests · {r.crashes} crashes");
        }

        // 2a') One value for all cores: every core ends at the same value = the shallowest true limit (alone or together),
        //      the search never tries a value at or below a known failure, and it costs at most 2 failures before the single-core checks
        foreach (bool crash in new[] { false, true })
        foreach (var (start, solo, tg) in new[] {
            (new[] { -30, -30, -30, -30 }, new[] { -99, -99, -99, -99 }, new[] { -40, -38, -42, -36 }),   // all-core limit -36
            (new[] { -30, -30, -30, -30 }, new[] { -33, -45, -31, -50 }, new[] { -45, -45, -45, -45 }),   // a core limited alone: -31
            (new[] { -45, -40, -45, -45 }, new[] { -99, -99, -99, -99 }, new[] { -40, -38, -42, -36 }),   // BIOS values too deep and uneven
            (new[] { 0, 0, 0, 0 },         new[] { -20, -99, -99, -7 },  new[] { -18, -25, -3, -30 }),    // start from 0
            (new[] { -30, -30, -30, -30 }, new[] { -99, -99, -99, -99 }, new[] { -99, -99, -99, -99 }) }) // nothing fails: floor
        {
            var r = Sim(start, solo, v => Enumerable.Range(0, v.Length).Where(i => v[i] < tg[i]).ToList(), crash, uniform: true);
            int exp = Enumerable.Range(0, start.Length).Max(i => Math.Max(Math.Max(solo[i], tg[i]), -50));
            int? rec = r.st.Recommended(r.st.Cores[0]);
            bool same = r.st.Cores.All(c => r.st.Recommended(c) == rec);
            bool neverDeeperAfterFail = r.st.Cores.All(c => c.FailedAt == null || c.Good > c.FailedAt);
            Check(r.finished && r.st.TuneDone && rec == exp && same && neverDeeperAfterFail && r.st.Cores.All(c => c.SoloOk is int so && so <= c.Good),
                $"One value ({(crash ? "crashes" : "errors")}) start [{string.Join(",", start)}] alone [{string.Join(",", solo)}] together [{string.Join(",", tg)}] → {rec?.ToString() ?? "-"} for all (true limit {exp}) · {r.steps} tests · {r.crashes} crashes");
        }
        {
            // all-core failures as crashes, limit 2 below the start: one failure 4 down, one just below the limit = 2 crashes
            var r = Sim(new[] { -30, -30 }, new[] { -99, -99 }, v => v.Any(x => x < -32) ? new List<int> { 0 } : new List<int>(), true, uniform: true);
            Check(r.finished && r.st.Recommended(r.st.Cores[0]) == -32 && r.crashes == 2, $"One value: limit -32 from -30 → {r.st.Recommended(r.st.Cores[0])} with {r.crashes} crashes (expected -32 with 2)");
        }
        {
            // validation, one value for all cores: a core that fails alone moves 1 toward 0 and every core follows
            var v = new AutoState { Schema = 5, Mode = "Verify", Uniform = true, VerifyStage = "PerCore",
                Cores = Enumerable.Range(0, 3).Select(i => new AutoCore { Core = i, Value = -30 }).ToList() };
            Fail(v, v.Cores[1], "sim error", "S-1");
            Check(v.Cores.All(c => c.Value == -29), $"One value, validation: Core 1 fails at -30 → [{string.Join(",", v.Cores.Select(c => c.Value))}] (expected all -29)");
        }

        // 2b) Shared budget: all cores together survive only while the sum of the values stays above a limit (a crash, no core known).
        //     There is no single right answer; the result must pass together, and no core may be able to go 1 deeper.
        foreach (int budget in new[] { -150, -121, -90 })
        {
            var r = Sim(new[] { -20, -20, -20, -20 }, new[] { -99, -99, -99, -99 }, v => v.Sum() < budget ? new List<int> { 0 } : new List<int>(), true);
            var got = r.st.Cores.Select(c => c.Good ?? 99).ToArray();
            bool passes = got.Sum() >= budget;
            bool tight = got.Sum() - 2 * got.Length <= budget || got.All(g => g <= -50);
            Check(r.finished && passes && tight, $"Shared budget {budget}: [{string.Join(",", got)}] sum {got.Sum()} · passes together={passes} · close to the limit={tight} · {r.crashes} crashes");
        }

        // 2c) Unstable even at 0 → the search stops and says so (not a Curve Optimizer problem)
        foreach (bool crash in new[] { false, true })
        {
            var r = Sim(new[] { -4, -4 }, new[] { -99, -99 }, v => new List<int> { 1 }, crash);
            Check(!r.finished && !r.st.TuneDone && r.st.Cores.All(c => c.Good == null), $"Fails even at 0 ({(crash ? "crashes" : "errors")}): search stopped, no recommendation · values [{string.Join(",", r.st.Cores.Select(c => c.Value))}]");
        }

        // 2d) While one core is stepped, another core errors at its known-good value: that core goes 1 toward 0 and is finished there
        {
            var st = new AutoState { Schema = 5, Mode = "Tune", BiosValues = new[] { -30, -30 }, BaseSet = true, TunePhase = "Core",
                Cores = new() { new AutoCore { Core = 0, Value = -34, Good = -30, SoloOk = -30, UniformDone = true }, new AutoCore { Core = 1, Value = -30, Good = -30, SoloOk = -30, UniformDone = true } } };
            Demote(st, st.Cores[1], "sim error at known-good value");
            Reject(st, st.Cores[0], "sim: errors on other cores", "T-1");
            Check(st.Cores[1].Good == -29 && st.Cores[1].FailedAt == -30 && NextCandidate(st, st.Cores[1]) == null && st.Cores[0].Value == -30 && st.Cores[0].FailedAt == -34 && !st.Cores[0].Capped && NextCandidate(st, st.Cores[0]) is int nx && nx < -30 && nx > -34,
                $"Error at a known-good value: that core → {st.Cores[1].Good}, never back to {st.Cores[1].FailedAt}; the stepped core back to {st.Cores[0].Value}, failedAt {st.Cores[0].FailedAt}");
        }

        // 2f) A core that passed its own step becomes unreliable later: its test ends early while ANOTHER core is tried.
        //     The unreliable core must take the blame; the core being tried must still reach its own limit.
        {
            var r = Sim(new[] { -24, -24, -24, -24 }, new[] { -99, -99, -99, -99 }, v => Enumerable.Range(0, v.Length).Where(i => v[i] < -26).ToList(), false,
                        early: v => v[2] <= -26 && v[3] <= -26 ? new List<int> { 2 } : new List<int>());
            var got = r.st.Cores.Select(c => c.Good ?? 0).ToArray();
            Check(r.finished && got.SequenceEqual(new[] { -26, -26, -25, -26 }), $"Test ends early on another core: that core takes the blame → [{string.Join(",", got)}] (expected [-26,-26,-25,-26])");
        }
        //     A limit recorded while that core sat at the bad value (for example after a PC crash) is tried again
        {
            var st = new AutoState { Schema = 5, Mode = "Tune", BiosValues = new[] { -24, -24, -24 }, BaseSet = true, TunePhase = "Core",
                Cores = new() { new AutoCore { Core = 0, Value = -24, Good = -24, SoloOk = -24, UniformDone = true }, new AutoCore { Core = 1, Value = -26, Good = -26, SoloOk = -26, UniformDone = true },
                                new AutoCore { Core = 2, Value = -26, Good = -24, SoloOk = -24, UniformDone = true } } };
            st.Cores[0].Good = st.Cores[0].Value = -24; st.Cores[0].Capped = true; st.Cores[0].FailedAt = -26; st.Cores[0].CapWith = new[] { -26, -24, -24 }; st.Cores[0].CapPrev = null;
            HandleCrash(CrashKind.PcCrash, new Pending { Core = 2, Value = -26, Load = "T-1", Started = DateTime.Now }, st);
            bool capped = st.Cores[2].FailedAt == -26 && NextCandidate(st, st.Cores[2]) == -25;   // the value in between comes next
            Demote(st, st.Cores[1], "sim: ended early twice");
            Check(capped && st.Cores[2].FailedAt == -26 && st.Cores[0].Capped && st.Cores[0].FailedAt == -26 && st.Cores[1].Good == -25,
                $"A core that fails later does not cancel other limits: Core 2 keeps failedAt {st.Cores[2].FailedAt}, Core 0 keeps {st.Cores[0].FailedAt}; Core 1 → {st.Cores[1].Good}");
        }

        // 2h) Expected-cost search: same answers as the reference model (Python, floor -50, pass 9.6 min, crash 4.5 min / +60 min away)
        foreach (var (g, lo, q, pass, crash, exp) in new[] { (-24, -50, 0.5, 9.6, 4.5, -26), (-24, -50, 0.75, 9.6, 4.5, -28), (-24, -25, 0.5, 9.6, 4.5, -25),
                                                             (-24, -27, 0.75, 9.6, 4.5, -26), (-24, -50, 0.75, 9.6, 64.5, -25), (-26, -27, 0.5, 9.6, 64.5, -27) })
            Check(BestProbe(g, lo, q, pass, crash) == exp, $"Best probe from {g} (could still pass down to {lo}, q {q}, pass {pass} / crash {crash} min) = {BestProbe(g, lo, q, pass, crash)} (expected {exp})");

        // 2g) A crash right after a graphics driver error: re-tested once, counted the second time
        foreach (var (k0, gpuErr, expK) in new[] { (CrashKind.PcCrash, true, CrashKind.GpuCrash), (CrashKind.PcCrashNoLog, true, CrashKind.GpuCrash), (CrashKind.CleanRestart, true, CrashKind.CleanRestart),
                                                    (CrashKind.AppCrash, true, CrashKind.AppCrash), (CrashKind.PcCrash, false, CrashKind.PcCrash) })
            Check(CrashLogic.WithGpu(k0, gpuErr) == expK, $"WithGpu({k0}, graphics error={gpuErr}) = {CrashLogic.WithGpu(k0, gpuErr)}");
        {
            AutoState MkG(string phase) => new() { Schema = 5, Mode = "Tune", BiosValues = new[] { -30, -30 }, BaseSet = true, TunePhase = phase,
                Cores = new() { new AutoCore { Core = 0, Value = -30, Good = -30, UniformDone = true }, new AutoCore { Core = 1, Value = -34, Good = -30, UniformDone = true } } };
            var c = MkG("Core");
            var pc = new Pending { Core = 1, Value = -34, Load = "T-1", Started = DateTime.Now };
            HandleCrash(CrashKind.GpuCrash, pc, c);
            bool first = c.Cores[1].Value == -34 && c.Cores[1].FailedAt == null && c.GpuExcused.Count == 1 && c.Crashes == 1;
            HandleCrash(CrashKind.GpuCrash, pc, c);
            bool second = c.Cores[1].Value == -30 && c.Cores[1].FailedAt == -34;
            var a = MkG("All"); a.Cores[0].Value = -34;
            HandleCrash(CrashKind.GpuCrash, new Pending { Core = -2, Load = "T-1", Started = DateTime.Now }, a);
            Check(first && second && a.TunePhase == "All" && a.Cores[0].Value == -34,
                $"Graphics driver crash: 1st not counted (Core 1 stays {(first ? -34 : c.Cores[1].Value)}), 2nd at the same point counted (→ {c.Cores[1].Value}, failedAt {c.Cores[1].FailedAt}); all-together phase kept ({a.TunePhase})");
            // a display change before the crash: not counted twice at the same point, the third time counted
            var d = MkG("Core");
            bool kept;
            try
            {
                _lastDisplayChange = true;
                HandleCrash(CrashKind.GpuCrash, pc, d);
                HandleCrash(CrashKind.GpuCrash, pc, d);
                kept = d.Cores[1].Value == -34 && d.Cores[1].FailedAt == null && d.GpuExcused.Count == 2;
                HandleCrash(CrashKind.GpuCrash, pc, d);
            }
            finally { _lastDisplayChange = false; }
            Check(kept && d.Cores[1].Value == -30 && d.Cores[1].FailedAt == -34,
                $"Display change crash: twice not counted (Core 1 {(kept ? -34 : d.Cores[1].Value)}), the third time at the same point counted (→ {d.Cores[1].Value})");
        }

        // 2e) A crash after a restart is attributed by phase: base → all cores back off; all-together → back to the last good combination; one core → that core
        {
            AutoState Mk(string phase) => new() { Schema = 5, Mode = "Tune", BiosValues = new[] { -30, -30 }, BaseSet = true, TunePhase = phase,
                Cores = new() { new AutoCore { Core = 0, Value = -30, Good = phase == "Base" ? null : -30 }, new AutoCore { Core = 1, Value = -30, Good = phase == "Base" ? null : -30 } } };
            var b = Mk("Base"); HandleCrash(CrashKind.PcCrash, new Pending { Core = -1, Load = "T-1", Started = DateTime.Now }, b);
            var a = Mk("All"); a.Cores[0].Value = -34; a.Cores[1].Value = -34; HandleCrash(CrashKind.PcCrash, new Pending { Core = -2, Load = "T-1", Started = DateTime.Now }, a);
            var c = Mk("Core"); c.Cores[1].Value = -34; HandleCrash(CrashKind.PcCrashNoLog, new Pending { Core = 1, Value = -34, Load = "T-1", Started = DateTime.Now }, c);
            Check(b.Cores.All(x => x.Value == -15) && a.TunePhase == "Core" && a.Cores.All(x => x.Value == -30 && x.FailedAt == null)
                  && c.Cores[1].Value == -30 && c.Cores[1].FailedAt == -34 && c.Cores[0].FailedAt == null,
                $"Crash attribution: base → [{string.Join(",", b.Cores.Select(x => x.Value))}]; all-together → phase {a.TunePhase} [{string.Join(",", a.Cores.Select(x => x.Value))}]; one core → C1 back to {c.Cores[1].Value}, failedAt {c.Cores[1].FailedAt}");
        }

        // 3) Final validation: all cores first; cores already confirmed alone at this or a deeper value skip the single-core stage;
        //    an error moves one core, a crash with all cores loaded moves every core
        {
            var tune = new AutoState { Schema = 5, Mode = "Tune", Cores = Enumerable.Range(0, _cores.Count).Select(i => new AutoCore { Core = i, Confirmed = i == 0 ? -40 : i == 1 ? -30 : null }).ToList() };
            var v = NewVerify(Enumerable.Repeat(-30, _cores.Count).ToArray(), Enumerable.Repeat(-35, _cores.Count).ToArray(), "Tune", tune);
            bool skip0 = SoloConfirmed(v.Cores[0]), skip1 = SoloConfirmed(v.Cores[1]);
            v.VerifyStage = "PerCore";
            var first = NextCore(v);
            Unattributed(v, "sim crash");
            bool moved = v.Cores.All(c => c.Value == -33) && v.VerifyStage == "PerCore" && v.VerifyCrashes == 1;   // continues where it was
            v.VerifyStage = "Idle";
            Fail(v, v.Cores[2], "sim error", null);
            Check(v.Schema == 5 && skip0 && !skip1 && first?.Core == 1 && moved && v.Cores[2].Value == -32 && v.VerifyStage == "Idle",
                $"Validation: starts at all-core; C0 (alone OK at -40) skips single-core={skip0}, C1 (alone OK only at -30) skips={skip1}, first single-core test → Core {first?.Core}; unknown-core crash → every core +2, continuing={moved}; error on C2 → {v.Cores[2].Value}, stage {v.VerifyStage}");
            var req = Required(v, v.Cores[1], _loads);
            int heavy = _loads.Count(l => l.Stage == 'H'), light = _loads.Count(l => l.Stage == 'L');
            Check(req.Count == heavy * v.RequiredRounds + light * v.LightRounds && req.FindIndex(i => i.L.Stage == 'L') > req.FindLastIndex(i => i.L.Stage == 'H'),
                $"Validation alone: heavy {heavy}×{v.RequiredRounds} then light {light}×{v.LightRounds} = {req.Count} items");
        }

        {
            var v = new AutoState { Schema = 5, Mode = "Verify", Uniform = true, VerifyStage = "AllCore",
                Cores = Enumerable.Range(0, 2).Select(i => new AutoCore { Core = i, Value = -1, Confirmed = -1 }).ToList() };
            var run = new AllRun();
            run.Failed[0] = run.Failed[1] = "sim error";
            bool continued = VerifyAllCore(v, simAll[0], CancellationToken.None, (_, _, _, _) => run);
            Check(continued && v.AllCorePassed.Count == 0 && v.Cores.All(c => c.FailedAt == -1 && c.Value == 0 && c.Confirmed == null && !c.Stopped),
                "Two simultaneous uniform validation failures at -1 are both recorded at -1 and move all cores to 0 without stopping");
        }

        // 3b) Validation: a crash in the all-core test that one core had just failed with an error moves only that core (once);
        //     a second crash there, or a crash with no such core, moves every core
        {
            var load = new AllLoad("T-1", "T-1", 60, false, null);
            int n = _cores.Count;
            int[] start = Enumerable.Range(0, n).Select(i => i == 0 ? -26 : -24).ToArray();
            int[] Plus(int[] a, int core, int d) => a.Select((x, i) => core < 0 || i == core ? x + d : x).ToArray();
            var v = NewVerify(start, start, "Bios");
            using var cts = new CancellationTokenSource();
            int run = 0;
            AllRun SimV(AllLoad l, Func<int, int> want, Pending p, string stage)
            {
                var r = new AllRun { Passes = Enumerable.Repeat(1L, n).ToArray(), Seconds = 60 };
                run++;
                if (run == 1) r.Failed[2] = "sim error";                                          // Core 2: computation error
                else if (run is 2 or 3) { HandleCrash(CrashKind.PcCrash, p, v); r.Retry = true; }   // then the PC crashes twice
                return r;
            }
            VerifyAllCore(v, load, cts.Token, SimV);
            bool err = v.Cores[2].Value == -23 && v.SuspectCore == 2 && v.SuspectLoad == "T-1";
            VerifyAllCore(v, load, cts.Token, SimV);
            bool one = v.Cores.Select(c => c.Value).SequenceEqual(Plus(start, 2, 3)) && v.VerifyCrashes == 1 && v.Cores[2].FailedAt == -23 && v.HoldReason == null;
            VerifyAllCore(v, load, cts.Token, SimV);
            bool all = v.Cores.Select(c => c.Value).SequenceEqual(Plus(Plus(start, 2, 3), -1, 2)) && v.VerifyCrashes == 2 && v.SuspectCore == null && v.HoldReason == null;
            VerifyAllCore(v, load, cts.Token, SimV);
            bool pass = v.AllCorePassed.Contains("T-1") && v.SuspectCore == null;
            // a crash in a different test than the one with the error: every core
            var w = NewVerify(start, start, "Bios");
            w.SuspectCore = 1; w.SuspectValue = -24; w.SuspectLoad = "T-1";
            HandleCrash(CrashKind.PcCrash, new Pending { Core = -1, Load = "T-2", Started = DateTime.Now }, w);
            bool other = w.Cores.Select(c => c.Value).SequenceEqual(Plus(start, -1, 2));
            // one value for all cores: every core moves anyway, so the crash is not blamed on one core
            var u = NewVerify(Enumerable.Repeat(-24, n).ToArray(), Enumerable.Repeat(-24, n).ToArray(), "Bios");
            u.Uniform = true; u.SuspectCore = 1; u.SuspectValue = -24; u.SuspectLoad = "T-1";
            HandleCrash(CrashKind.PcCrash, new Pending { Core = -1, Load = "T-1", Started = DateTime.Now }, u);
            other &= u.Cores.All(c => c.Value == -22) && u.Cores[1].FailedAt == null && !u.SuspectCrashed;
            Check(err && one && all && pass && other,
                $"Validation crash after an error: error → C2 -23 suspect={err}; crash → only C2 +2={one}; 2nd crash → every core +2 (no hold)={all}; pass clears={pass}; crash in another test or with one value for all cores → every core={other} [{string.Join(",", v.Cores.Select(c => c.Value))}]");
        }

        // 3c) Validation all-core order: the tests that failed most often on this PC first (tuning failures count for the matching
        //     validation test; single-core and unknown tests do not count); ties keep the usual order
        {
            Dictionary<string, int> saved;
            lock (_storeLock) { saved = new(_store.AllCoreFails); _store.AllCoreFails.Clear(); }
            var def = VerifyOrder().Select(l => l.Id).ToList();
            NoteAllFail("t-burst-avx2"); NoteAllFail("a-burst-avx2"); NoteAllFail("T-1"); NoteAllFail("h-p95-avx512-1t");
            var w = NewVerify(Enumerable.Repeat(-20, _cores.Count).ToArray(), Enumerable.Repeat(-20, _cores.Count).ToArray(), "Bios");
            HandleCrash(CrashKind.PcCrash, new Pending { Core = -1, Load = "a-yc-sse", Started = DateTime.Now }, w);
            int Want(string id) => id == "a-burst-avx2" ? 2 : id == "a-yc-sse" ? 1 : 0;
            var ord = VerifyOrder().Select(l => l.Id).ToList();
            int kinds; lock (_storeLock) kinds = _store.AllCoreFails.Count;
            bool counts = AllFails("a-burst-avx2") == 2 && AllFails("a-yc-sse") == 1 && kinds == 2;
            bool order = ord.SequenceEqual(def.OrderByDescending(Want));
            lock (_storeLock) _store.AllCoreFails = saved;
            Check(counts && order, $"Validation order, failed first: counts ok={counts} · {string.Join(" ", ord)} (usual: {string.Join(" ", def)})");
        }

        // 4) Tests that failed on a core run first on that core
        {
            var ac = new AutoCore { Core = 0, Value = -30, FailedTests = new() { "h-yc-avx2-2t" } };
            var st = new AutoState { Schema = 5, Mode = "Tune", Cores = new() { ac } };
            var req = Required(st, ac, _loads);
            Check(req.Count == 0 || req[0].L.Id == "s-yc-avx2-2t" || !_loads.Any(l => l.Id == "s-yc-avx2-2t"), $"Failed-first order alone: {string.Join(" ", req.Select(i => i.L.Id))}");
        }

        // 5) Logical CPUs: Core 0 uses its second logical CPU; 2 threads / floating use both
        if (_smt)
        {
            var c0 = LpsFor(0, Lp.One); var c1 = LpsFor(1, Lp.One); var c0b = LpsFor(0, Lp.Two); var c1f = LpsFor(1, Lp.Float);
            Check(c0.SequenceEqual(new[] { _cores[0].LogicalProcessors[1] }) && c1.SequenceEqual(new[] { _cores[1].LogicalProcessors[0] })
                  && c0b.SequenceEqual(_cores[0].LogicalProcessors) && c1f.SequenceEqual(_cores[1].LogicalProcessors),
                $"Logical CPUs: Core0 1T=[{string.Join(",", c0)}] Core1 1T=[{string.Join(",", c1)}] Core0 2T=[{string.Join(",", c0b)}] Core1 float=[{string.Join(",", c1f)}]");
        }

        // 6c) One crash leaves Kernel-Power 41 and EventLog 6008 seconds apart: counted once; two crashes stay two
        {
            var d = new DateTime(2026, 1, 1, 1, 16, 35);
            var m = Whea.MergeBoots(new List<DateTime> { d.AddSeconds(15), d, d.AddMinutes(10), d.AddMinutes(10).AddSeconds(20) });
            Check(m.Count == 2 && m[0] == d && m[1] == d.AddMinutes(10), $"Abnormal restarts merged: {m.Count} (expected 2)");
        }

        // 6b) y-cruncher: an error in the output so far stops the run at once (same rule as the final count)
        {
            bool pass = ExternalEngines.YcErrorIn("Running BBP:  Passed  Test Speed: 30.1%\r\nRunning SFT:  Passed\r\n");
            bool fail = ExternalEngines.YcErrorIn("Running BBP:  Passed\r\n\x1b[01;31mRunning FFT:  Failed  Binary Mismatch\r\n");
            bool crash = ExternalEngines.YcErrorIn("Oops... y-cruncher has crashed.\r\n");
            bool console = ExternalEngines.YcErrorIn("Running from console...\r\n");
            Check(!pass && fail && crash && !console, $"y-cruncher error in the output so far: passed={pass} failed={fail} crashed={crash} other text={console}");
        }

        // 6) Prime95 error counting (consecutive lines = 1 error)
        {
            var one = new[] { "[Worker #1] Test 1, 3000 Lucas-Lehmer iterations of M...",
                "FATAL ERROR: Rounding was 0.4634203885, expected less than 0.4", "Hardware failure detected running 84K FFT size, consult stress.txt file." };
            var two = one.Concat(new[] { "Self-test 96K passed!", "FATAL ERROR: Rounding was 0.49, expected less than 0.4", "Hardware failure detected running 36K FFT size, consult stress.txt file." });
            long a = ExternalEngines.CountP95Errors(one), b = ExternalEngines.CountP95Errors(two);
            Check(a == 1 && b == 2, $"Prime95 errors: 2 lines → {a} (expected 1), with a pass between → {b} (expected 2)");
        }

        // 7) WHEA core from the raw data and the measured APIC map (reference PC, 11/19: 19:09:50 = APIC 0 = Core 0, 21:19:44 = APIC 10 = Core 5)
        {
            var wh = Whea.Since(new DateTime(2026, 11, 19, 19, 0, 0)).Where(w => w.Time < new DateTime(2026, 11, 19, 22, 0, 0)).ToList();
            var s = string.Join(", ", wh.Select(w => $"{w.Time:HH:mm:ss} id={w.Id} APIC={w.ApicId?.ToString() ?? "?"} → Core {Whea.CoreOf(w, _smt)?.ToString() ?? "?"}"));
            bool ok = wh.Count == 0 || (wh.Any(w => w.Time.Hour == 19 && Whea.CoreOf(w, _smt) == 0) && wh.Any(w => w.Time.Hour == 21 && Whea.CoreOf(w, _smt) == 5));
            Check(ok && Whea.ApicToCore.Count >= _cores.Count, $"WHEA core: {s} · APIC map {Whea.ApicToCore.Count} entries");
        }

        // 8) Records survive mode switches and BIOS changes; a migrated record starts from the BIOS values but never at a value known to fail
        {
            var saved = (_store.Auto, _store.LastTune, _store.LastVerify);
            int n = _cores.Count;
            var tune = new AutoState { Schema = 5, Mode = "Tune", BiosValues = Enumerable.Repeat(-35, n).ToArray(), Started = DateTime.Now, TunePhase = "Base",
                Cores = Enumerable.Range(0, n).Select(i => new AutoCore { Core = i, Value = -46, FailedAt = i == 0 ? -33 : (int?)null, Confirmed = i == 0 ? -32 : (int?)null }).ToList() };
            _store.Auto = tune; _store.LastTune = null; _store.LastVerify = null;
            var bios = Enumerable.Repeat(-35, n).ToArray();
            var h = PrepareState("Hunt", bios);
            bool kept = _store.LastTune == tune && h.Mode == "Hunt";
            var t2 = PrepareState("Tune", bios);
            bool resumed = t2 == tune && _store.Auto == tune && tune.BaseSet && tune.Cores[0].Value == -32 && tune.Cores.Skip(1).All(c => c.Value == -35);
            tune.Cores[1].Value = -31;   // a later back-off must not be overwritten by the BIOS values again
            var bios2 = Enumerable.Repeat(-30, n).ToArray();
            var t3 = PrepareState("Tune", bios2);
            bool biosKept = t3 == tune && tune.BiosValues.SequenceEqual(bios2) && tune.Cores[1].Value == -31 && tune.Cores[0].Confirmed == -32;
            var v = PrepareState("Verify", bios2);
            bool verifyOk = v.Mode == "Verify" && v.VerifySource == "Bios" && v.VerifyStage == "AllCore" && _store.LastTune == tune;
            Check(kept && resumed && biosKept && verifyOk,
                $"Record protection: scan keeps the tune record={kept}; resume starts from the BIOS values but above a known failure (C0 {tune.Cores[0].Value})={resumed}; BIOS change keeps progress={biosKept}; validating BIOS values starts at all-core={verifyOk}");
            (_store.Auto, _store.LastTune, _store.LastVerify) = saved;
        }

        // 8b) A new tuning record starts from the values entered on the Home tab (checked with all cores first); a bad entry starts nothing
        {
            var saved = (_store.Auto, _store.LastTune, _store.LastVerify, S.StartFrom, S.StartAll, S.StartCores, S.Uniform);
            int n = _cores.Count;
            var bios = Enumerable.Repeat(-10, n).ToArray();
            AutoState Fresh(string from, bool uniform)
            {
                _store.Auto = null; _store.LastTune = null; _store.LastVerify = null;
                S.StartFrom = from; S.Uniform = uniform;
                return PrepareState("Tune", bios);
            }
            S.StartAll = -20;
            var a = Fresh("All", false);
            bool all = a != null && a.TunePhase == "Base" && a.BaseSet && a.Cores.All(c => c.Value == -20) && a.BiosValues.SequenceEqual(bios);
            S.StartCores = Enumerable.Range(0, n).Select(i => -20 - i % 3).ToArray();
            var b = Fresh("PerCore", false);
            bool per = b != null && b.Cores.All(c => c.Value == -20 - c.Core % 3) && b.BiosValues.SequenceEqual(bios);
            var u = Fresh("PerCore", true);
            bool uni = u != null && u.Cores.All(c => c.Value == -20);
            var fromBios = Fresh("Bios", false);
            bool keep = fromBios != null && fromBios.Cores.All(c => c.Value == -10);
            S.StartCores[0] = int.MinValue;
            var badStart = Fresh("PerCore", false);
            bool refused = badStart == null && _store.Auto == null;
            S.StartAll = 5;
            var bad2 = Fresh("All", false);
            refused &= bad2 == null && _store.Auto == null;
            Check(all && per && uni && keep && refused,
                $"Start values: one value on every core={all}; a value per core={per}; per-core values with All Cores start at the one closest to 0={uni}; BIOS values by default={keep}; a missing or positive entry starts nothing={refused}");
            (_store.Auto, _store.LastTune, _store.LastVerify, S.StartFrom, S.StartAll, S.StartCores, S.Uniform) = saved;
        }

        // 8c) A "before clear" copy only when a save removes a record that is on the disk (not on every save without a record)
        {
            string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"cs-rec-{Environment.ProcessId}.json");
            System.IO.File.WriteAllText(tmp, "{\"Version\":6,\"Auto\":{\"Schema\":5},\"LastTune\":null}");
            bool with = Store.FileHasRecord(tmp);
            System.IO.File.WriteAllText(tmp, "{\"Version\":6,\"Auto\":null,\"LastTune\":null,\"LastVerify\":null,\"WatchLog\":[\"" + new string('x', 3000) + "\"]}");
            bool without = !Store.FileHasRecord(tmp);
            System.IO.File.WriteAllText(tmp, "{broken");
            bool broken = Store.FileHasRecord(tmp);
            System.IO.File.Delete(tmp);
            Check(with && without && broken, $"Snapshot before clearing: record on disk={with}; no record (large file)={without}; unreadable counts as a record={broken}");
        }

        // 9) Migration of a version-4 record through both steps
        {
            var old = new AutoState { Schema = 3, Mode = "Tune", Floor = -50, Cores = new()
            {
                new AutoCore { Core = 0, Value = -46, FailedAt = -47, CleanPasses = 1, Confirmed = null,
                    PassedLoads = new() { "確認: Prime95 AVX-512 Small FFT 6 分" },
                    Events = new() { "11/22 09:53  -47 でエラー: 確認: y-cruncher 19-ZN2 (AVX2) 2 スレッド 8 分 の実行中に PC が停止" } },
                new AutoCore { Core = 1, Value = -48, FailedAt = -49, Confirmed = -48, CleanPasses = 2 },
            } };
            Migration.FromSchema3(old); Migration.FromSchema4(old);
            var a = old.Cores[0]; var b = old.Cores[1];
            Check(old.Schema == 5 && old.TunePhase == "Base" && a.PassedLoads.Count == 0 && a.FailedAt == -47 && a.FailedTests.FirstOrDefault() == "h-yc-avx2-2t" && b.Confirmed == -48 && b.FailedAt == -49 && b.Good == null,
                $"Migration v4 → v6: schema {old.Schema}, phase {old.TunePhase}; C0 failedAt {a.FailedAt}, failed first {string.Join(",", a.FailedTests)}; C1 alone-confirmed {b.Confirmed}, failedAt {b.FailedAt}");
        }

        // 10) Translations: every language file parses and no translation breaks a placeholder
        foreach (var code in new[] { "ja", "zh", "ko" })
        {
            var map = L10n.LoadMap(code);
            var broken = map.Where(kv => Placeholders(kv.Key) != Placeholders(kv.Value)).Select(kv => kv.Key).Take(3).ToList();
            Check(map.Count > 100 && broken.Count == 0, $"Language {code}: {map.Count} strings, placeholder mismatches: {(broken.Count == 0 ? "none" : string.Join(" | ", broken))}");
        }

        W(bad == 0 ? "ALL OK" : $"NG {bad}");
        lock (_storeLock) System.IO.File.WriteAllText(LogicTestOut, sb.ToString() + "\n---- log\n" + string.Join("\n", _logLines));
        Application.Current.Shutdown();
    }

    static string Placeholders(string s) =>
        string.Join(",", System.Text.RegularExpressions.Regex.Matches(s, @"\{(\d+)[^}]*\}").Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x));
}
