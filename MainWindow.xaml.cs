using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CurveScope.Engine;
using CurveScope.Model;
using CurveScope.Sensors;
using static CurveScope.L10n;

namespace CurveScope;

/// <summary>
/// CurveScope: tunes AMD Curve Optimizer one core at a time.
///  Steps: 1 Auto tune (one core at a time, others at 0) → 2 Final validation (recommended values on all cores) → 3 Apply in the BIOS.
///  "It did not crash" is never evidence: a value is used only after it passed every required test.
///  Stopping or closing always restores the BIOS values (after a crash, the reboot restores them).
/// Main logic: MainWindow.Loop.cs · self-tests: MainWindow.Tests.cs · help text: MainWindow.Guide.cs
/// </summary>
public partial class MainWindow : Window
{
    Store _store;
    List<PhysicalCore> _cores;
    bool _smt;
    readonly CpuSensors _sensors = new();
    readonly CoController _co = new();
    readonly ObservableCollection<CoreVM> _cards = new();
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(1000) };
    readonly object _storeLock = new();
    CancellationTokenSource _cts;
    volatile int _testingCore = -1;
    volatile int?[] _applied;    // values actually applied (last read-back)
    List<Load> _loads = new();
    List<AllLoad> _allLoads = new();     // final validation: long all-core tests
    List<AllLoad> _searchAll = new();    // tuning: short all-core tests every step has to pass
    Notifier _notifier;
    readonly List<string> _logLines = new();
    volatile bool _userStop;
    int _watchTick;
    Settings S => _store.Settings;

    public static bool StartMinimized;
    public static bool Background;   // started at boot to continue a run at the lock screen (no window, no dialogs)
    public static Store PreloadedStore;   // loaded by App before the window (for the language)

    public MainWindow()
    {
        InitializeComponent(); Theme.TitleBar(this);
        if (DemoOut != null) { WindowStartupLocation = WindowStartupLocation.Manual; Left = -30000; Top = -30000; ShowActivated = false; ShowInTaskbar = false; Width = 1300; Height = 1110; }
    }

    // ================================================================== Start-up
    void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _store = PreloadedStore ?? Store.Load();
        FillLanguages();
        RefreshVersion();
        if (_store.LoadFailed) { Log("⚠ " + T("The record (data.json) could not be read, so CurveScope does not save over it. Close CurveScope and open it again. If this keeps happening, the file is kept as it is and a copy is in the same folder (data.json.broken-…).")); ShowBanner(T("The record (data.json) could not be read, so CurveScope does not save over it. Close CurveScope and open it again. If this keeps happening, the file is kept as it is and a copy is in the same folder (data.json.broken-…).")); }
        _cores = Topology.GetCores();
        _smt = _cores.Any(c => c.LogicalProcessors.Length > 1);
        var apic = CpuFeatures.ApicIds(CpuFeatures.LogicalCount);
        var apicToCore = new Dictionary<int, int>();
        foreach (var c in _cores) foreach (var lp in c.LogicalProcessors) if (apic.TryGetValue(lp, out int a)) apicToCore[a] = c.Index;
        // x2APIC IDs that differ only in the SMT bits are threads of one core: a core with one measured thread also gets its others
        // (a thread can be unmeasurable when another app limits the logical CPUs)
        int smtBits = (1 << CpuFeatures.SmtShift()) - 1;
        foreach (var (a, core) in apicToCore.ToList()) for (int t = 0; t <= smtBits; t++) apicToCore.TryAdd((a & ~smtBits) | t, core);
        Whea.ApicToCore = apicToCore;
        if (CpuLimit() is var (cpuOk, cpuAll)) Log(T("⚠ Another app limits which logical CPUs programs may use ({0} of {1} allowed). Tests will not start until it is closed.", cpuOk, cpuAll));
        CpuChip.Text = $"{Topology.CpuName()}  ·  " + T("{0} cores", _cores.Count);
        for (int i = 0; i < _cores.Count; i++) _cards.Add(new CoreVM { Index = i });
        CoreCards.ItemsSource = _cards;
        FillStart();
        GuideText.Text = Guide;
        _loads = Loads();
        _allLoads = AllCoreLoads(false);
        _searchAll = AllCoreLoads(true);

        if (_store.Auto?.Mode == "Hunt") ModeHunt.IsChecked = true;
        else if (_store.Auto?.Mode == "Verify") ModeVerify.IsChecked = true;

        if (!NoDialogs)
        {
            _notifier = new Notifier();
            _notifier.Open += () => Ui(ShowFromTray);
            _notifier.Quit += () => Ui(() => { ShowFromTray(); Close(); });   // Close asks first if a test is running
        }
        Microsoft.Win32.SystemEvents.PowerModeChanged += PowerModeChanged;

        Log(T("Started. {0} ({1}) · data folder: {2}", Topology.CpuName(), CpuFeatures.Generation, Store.Folder) + $" · {Environment.ProcessPath} ({System.IO.File.GetLastWriteTime(Environment.ProcessPath ?? ""):MM/dd HH:mm})");
        if (StartupNote != null) Log(StartupNote);
        _sensors.Open(_cores.Count);
        if (CpuSensors.IsAdmin) _co.Open(_cores, apic);
        else _co.Open(Array.Empty<PhysicalCore>(), apic);
        Log(T("Sensors: {0}  /  Curve Optimizer: {1}", _sensors.Status, _co.Status));
        if (_co.ReadCpuWatchdog() is uint wdt)
            Log((wdt & 1) != 0 ? T("CPU watchdog (MSRC001_0074): {0} (0x{1:X8}). When it is on, a frozen core makes a machine-check error and Windows restarts by itself.", T("on"), wdt) : T("CPU watchdog (MSRC001_0074): off. A freeze then needs the power button. It can be turned on in the BIOS (AMD CBS → CPU Common Options → Core Watchdog)."));
        LogEngines();
        if (!_co.Available && !NoDialogs)
            MessageBox.Show(this, T("Curve Optimizer values cannot be read or written.") + "\n\n" + _co.Status + "\n\n" +
                T("Check that the PawnIO driver is installed and that CurveScope runs as administrator."),
                "CurveScope", MessageBoxButton.OK, MessageBoxImage.Warning);
        else if (_co.Available && !_co.Verified && !NoDialogs && !S.ExperimentalAcknowledged)
        {
            MessageBox.Show(this, T("CurveScope has been validated on Ryzen 9000 (Zen 5). Your CPU ({0}, {1}) works the same way through the SMU, but it has not been validated yet.\n\nEvery value CurveScope writes is read back, and it stops if anything differs. A reboot always restores your BIOS values. Please report results on GitHub.", _co.CodeName, CpuFeatures.Generation),
                "CurveScope", MessageBoxButton.OK, MessageBoxImage.Information);
            S.ExperimentalAcknowledged = true;
        }

        _quietNotices = S.AutoResume && !NoDialogs;   // a crash report must not block the automatic continue with a dialog
        bool crashed = DemoOut == null && CheckCrash();   // the sample screens show nothing read from this PC
        _quietNotices = false;
        if (DemoOut == null) SyncBios();
        if (crashed) _store.WatchSince = Max(_store.WatchSince, Whea.BootTime());
        WatchBox.Text = _store.WatchLog.Count == 0 ? T("Nothing recorded yet.") : string.Join("\n", _store.WatchLog);
        if (DemoOut == null) CheckWatch();
        RefreshCards();

        // Windows shutting down / restarting / signing out: stop, restore BIOS values and clear the marker (so it is not taken for a crash)
        Application.Current.SessionEnding += (_, _) =>
        {
            try
            {
                _userStop = true;
                _cts?.Cancel();
                ExternalEngines.KillAll();
                if (_store?.Auto != null) RestoreBios(_store.Auto);
                lock (_storeLock) _store.Pending = null;
                SaveStore();
                FileLog("Windows is shutting down: tests stopped and Curve Optimizer restored to the BIOS values.");
            }
            catch { }
        };

        if (DemoOut == null)
        {
            new Thread(SensorLoop) { IsBackground = true, Name = "Sensors" }.Start();
            _timer.Tick += (_, _) => Tick();
            _timer.Start();
        }

        if (StartMinimized) WindowState = WindowState.Minimized;
        if (crashed && _lastCrash is CrashKind.PcCrash or CrashKind.PcCrashNoLog or CrashKind.GpuCrash && S.AutoResume && (!NoDialogs || Background)) BeginAutoResume();
        else if (_store.ResumeOnStart && S.AutoResume && (!NoDialogs || Background))
        {
            _store.ResumeOnStart = false; SaveStore();
            BeginAutoResume(handedOver: true);
        }
        if (Background) { Log(T("Running in the background (started at boot, before sign-in) to continue the interrupted run.")); ListenForHandoff(); }
        else if (!NoDialogs && S.AutoResume && CpuSensors.IsAdmin && Launcher.WatchRegistered && !Launcher.BootRegistered)
        {
            try { Launcher.SetWatch(true); Log(T("CurveScope now also continues an interrupted run at the lock screen, before you sign in.")); }
            catch (Exception ex) { Log(T("Could not set up the start before sign-in: {0}", ex.Message)); }
        }
        if (AutoTestSnapshot != null) _ = SelfTestRun();
        if (LogicTestOut != null) LogicTest();
        if (LoadTestOut != null) _ = LoadTest();
        if (UiSnapshotOut != null) _ = UiSnapshot();
        if (DemoOut != null) _ = DemoSnapshot();
    }

    void LogEngines()
    {
        var missing = ExternalEngines.Missing();
        Log(missing.Count == 0
            ? T("Tests: Prime95 and y-cruncher found (tuning step: {0} alone + {1} all-core · validation: {2} all-core, {3} heavy, {4} light)",
                _loads.Count(l => l.Stage == 'S'), _searchAll.Count, _allLoads.Count, _loads.Count(l => l.Stage == 'H'), _loads.Count(l => l.Stage == 'L'))
            : "✖ " + T("Missing tests: {0}", string.Join(" / ", missing)));
    }

    /// <summary>Cards per row: 4 for up to 8 cores, 6 for 12, 8 for 16</summary>
    void CoreGrid_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Primitives.UniformGrid g && _cores != null)
            g.Columns = _cores.Count <= 8 ? 4 : _cores.Count <= 12 ? 6 : 8;
    }

    static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    // ================================================================== Sensors (own thread, so a slow driver never freezes the window)
    volatile CpuSnapshot _snap;
    long _snapAt;
    void SensorLoop()
    {
        while (true)
        {
            var s = _sensors.Read(_cores.Count);
            if (s != null) { _snap = s; Interlocked.Exchange(ref _snapAt, Environment.TickCount64); }
            Thread.Sleep(1000);
        }
    }

    int _verTick;
    void Tick()
    {
        if (++_verTick % 5 == 0) RefreshVersion();
        var s = Environment.TickCount64 - Interlocked.Read(ref _snapAt) < 4000 ? _snap : null;
        TempChip.Text = s != null && s.Tctl > 1 ? $"Tctl {s.Tctl:0} °C" + (double.IsNaN(s.PackageW) ? "" : $"  ·  {s.PackageW:0} W") : T("Temp —");
        CoChip.Text = _co.Available ? T("Curve Optimizer connected") : T("Curve Optimizer not connected");
        CoDot.Fill = _co.Available ? Palette.Good : Palette.Bad;
        var applied = _applied;
        foreach (var c in _cards)
        {
            // the value on the CPU right now, large and next to the BIOS value (that is where people look)
            c.CoText = applied != null && _cts != null && c.Index < applied.Length ? $"CO {applied[c.Index]}" : "";
            c.LiveText = s == null ||c.Index >= s.ReqMHz.Length ? "" : $"{s.ReqMHz[c.Index],5:0} MHz  {s.CorePowerW[c.Index],4:0.0} W";
        }
        // Everyday monitoring: while no test runs, check WHEA and abnormal restarts once a minute
        if (_cts == null && ++_watchTick >= 60) { _watchTick = 0; CheckWatch(); }
    }

    // ================================================================== Modes, start, stop
    void Mode_Checked(object sender, RoutedEventArgs e) { if (_store != null) RefreshCards(); }

    /// <summary>Home tab: auto tune per core, or one value for all cores (saved at once; a record made the other way is replaced at the next start)</summary>
    bool _styleSync;
    void Style_Checked(object sender, RoutedEventArgs e)
    {
        if (_store == null || _styleSync) return;
        bool uniform = StyleUniform.IsChecked == true;
        if (S.Uniform == uniform) return;
        S.Uniform = uniform;
        SaveStore();
        Log(uniform ? T("Auto tune: All Cores.") : T("Auto tune: Per Core."));
        RefreshCards();
    }

    // Home tab: where a new auto tune starts (the BIOS values, or values someone already knows to be stable)
    bool _startSync;
    void FillStart()
    {
        _startSync = true;
        StartBox.SelectedIndex = S.StartFrom == "All" ? 1 : S.StartFrom == "PerCore" ? 2 : 0;
        StartAllBox.Text = S.StartAll?.ToString() ?? "";
        StartCoresPanel.Children.Clear();
        for (int i = 0; i < _cores.Count; i++)
        {
            var tb = new System.Windows.Controls.TextBox { Width = 40, Tag = i, VerticalAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center,
                Text = S.StartCores?.Length == _cores.Count && S.StartCores[i] != int.MinValue ? S.StartCores[i].ToString() : "" };
            tb.TextChanged += StartValue_Changed;
            var row = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 0, 8, 4) };
            row.Children.Add(new System.Windows.Controls.TextBlock { Text = $"C{i}", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
            row.Children.Add(tb);
            StartCoresPanel.Children.Add(row);
        }
        _startSync = false;
        ShowStart();
    }

    void StartBox_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_store == null || _startSync) return;
        S.StartFrom = StartBox.SelectedIndex switch { 1 => "All", 2 => "PerCore", _ => "Bios" };
        // first use: fill in the values on the CPU now, so only the ones to change need typing
        var now = _co.Available ? _co.GetAll(_cores.Count) : null;
        _startSync = true;
        if (S.StartFrom == "All" && S.StartAll == null && now != null && now.All(v => v != null)) { S.StartAll = now.Max(); StartAllBox.Text = S.StartAll.ToString(); }
        if (S.StartFrom == "PerCore" && S.StartCores == null && now != null && now.All(v => v != null))
        {
            S.StartCores = now.Select(v => v.Value).ToArray();
            foreach (var tb in StartBoxes()) tb.Text = S.StartCores[(int)tb.Tag].ToString();
        }
        _startSync = false;
        SaveStore();
        ShowStart();
        RefreshCards();
    }

    IEnumerable<System.Windows.Controls.TextBox> StartBoxes() =>
        StartCoresPanel.Children.OfType<System.Windows.Controls.StackPanel>().SelectMany(p => p.Children.OfType<System.Windows.Controls.TextBox>());

    bool StartOk(int? v) => v is int x && x >= _co.MinCo && x <= 0;

    void StartValue_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_store == null || _startSync || sender is not System.Windows.Controls.TextBox tb) return;
        int? v = int.TryParse(tb.Text.Trim().Replace('−', '-'), out int x) ? x : null;
        bool ok = StartOk(v);
        tb.Foreground = ok || tb.Text.Trim() == "" ? Theme.Text : Palette.Bad;
        if (tb == StartAllBox) S.StartAll = ok ? v : null;
        else
        {
            if (S.StartCores?.Length != _cores.Count) S.StartCores = Enumerable.Repeat(int.MinValue, _cores.Count).ToArray();
            S.StartCores[(int)tb.Tag] = ok ? v.Value : int.MinValue;
        }
        SaveStore();
    }

    /// <summary>The start values only matter when the next start makes a new tuning record</summary>
    void ShowStart()
    {
        if (StartBox == null || _store == null || _cores == null) return;
        var t = TuneState;
        bool newRecord = !Usable(t, _cores.Count) || t.Uniform != S.Uniform || TuneComplete(t);
        StartAllBox.Visibility = StartBox.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        StartCoresPanel.Visibility = StartBox.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        StartPanel.IsEnabled = newRecord;
        StartHint.Text = !newRecord ? T("Used when a new auto tune starts. The current record continues where it stopped.")
                       : StartBox.SelectedIndex == 0 ? ""
                       : T("For values you already know are stable. They are checked once with all cores loaded together, then the search goes deeper from there.");
        StartHint.Visibility = _cts == null && StartHint.Text != "" ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Where a new tuning record starts. null = an entered value is missing or out of range</summary>
    int[] StartValues(int[] bios) => S.StartFrom switch
    {
        "All" => StartOk(S.StartAll) ? Enumerable.Repeat(S.StartAll.Value, bios.Length).ToArray() : null,
        "PerCore" => S.StartCores?.Length == bios.Length && S.StartCores.All(v => StartOk(v)) ? (int[])S.StartCores.Clone() : null,
        _ => bios
    };

    string SelectedMode => ModeHunt.IsChecked == true ? "Hunt" : ModeVerify.IsChecked == true ? "Verify" : "Tune";

    AutoState TuneState => _store.Auto?.Mode == "Tune" ? _store.Auto : _store.LastTune;
    AutoState VerifyState => _store.Auto?.Mode == "Verify" ? _store.Auto : _store.LastVerify;

    static bool Usable(AutoState st, int cores) => st != null && st.Schema >= 5 && st.Cores.Count == cores && st.BiosValues != null;

    bool TuneComplete(AutoState t) => t != null && t.TunePhase == "Core" && t.Cores.All(c => t.CoreDone(c));

    /// <summary>Park the current mode's record before another mode starts (never deleted)</summary>
    void ParkActive()
    {
        var a = _store.Auto;
        if (a == null) return;
        if (a.Mode == "Tune") _store.LastTune = a;
        else if (a.Mode == "Verify") _store.LastVerify = a;
        _store.Auto = null;
    }

    // ---- After a PC crash: continue by itself (the run was started by the user; waiting for them wastes hours)
    /// <summary>Set by App before the window opens (for example: the installed copy was updated)</summary>
    public static string StartupNote;
    DispatcherTimer _autoTimer;
    bool _quietNotices;
    const int AutoResumeDelay = 60;
    // Fully automatic: every crash moves a core back, so the run always makes progress. It only waits for the user when that is not
    // true: the same point crashed twice in a row, a crash could not be matched to the values, or many crashes without any test passing.
    int MaxCrashStreak => Math.Max(6, _cores.Count);

    /// <summary>Background run: when the user signs in, stop at once (values back to the BIOS) and close, so the window can take over</summary>
    void ListenForHandoff()
    {
        var ev = new EventWaitHandle(false, EventResetMode.AutoReset, App.HandoffName);
        new Thread(() =>
        {
            ev.WaitOne();
            Ui(() =>
            {
                Log(T("Signed in: the run that continued at the lock screen stopped and hands over to this window."));
                bool going = _cts != null || _autoTimer != null;
                _autoTimer?.Stop(); _autoTimer = null;
                _store.ResumeOnStart = going || _store.ResumeOnStart;
                _cts?.Cancel();
                var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
                t.Tick += (_, _) => { if (_cts != null) return; t.Stop(); SaveStore(); Application.Current.Shutdown(); };
                t.Start();
            });
        }) { IsBackground = true, Name = "Handoff" }.Start();
    }

    void BeginAutoResume(bool handedOver = false)
    {
        var st = _store.Auto;
        if (st == null || !_co.Available || ExternalEngines.Missing().Count > 0) return;
        if ((st.Mode == "Tune" && TuneComplete(st)) || (st.Mode == "Verify" && st.VerifyStage == "Done") || (st.Mode == "Hunt" && (st.HuntFoundCore != null || st.HuntNotFound))) return;
        if (st.HoldReason != null)
        {
            Log("⚠ " + st.HoldReason); ShowBanner(st.HoldReason); Notify(T("Automatic continue stopped"), st.HoldReason, true);
            return;
        }
        if (st.CrashStreak >= MaxCrashStreak)
        {
            string msg = T("The PC crashed {0} times in a row without a single test passing in between, so CurveScope did not continue by itself. Check the log; press Resume if you want to go on.", st.CrashStreak);
            Log("⚠ " + msg); ShowBanner(msg); Notify(T("Automatic continue stopped"), msg, true);
            return;
        }
        int left = AutoResumeDelay;
        // Resume stays enabled during the countdown (it continues at once); Stop cancels the countdown
        StopBtn.IsEnabled = true;
        RefreshSteps();
        string Banner(int s) => handedOver ? T("Continuing the interrupted run in {0} s. Press Resume to continue now, or Stop to cancel.", s)
                                           : T("The PC crashed during the run. It was recorded; continuing automatically in {0} s. Press Resume to continue now, or Stop to cancel.", s);
        ShowBanner(Banner(left));
        Log(handedOver ? T("Continuing the interrupted run in {0} s. Press Resume to continue now, or Stop to cancel.", left) : T("The PC crashed during the run. Continuing automatically in {0} s (Resume = now, Stop = cancel).", left));
        if (!handedOver) Notify(T("The PC crashed during the run"), T("CurveScope recorded it and continues automatically in {0} s. Open CurveScope and press Stop to cancel.", left), true);
        _autoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _autoTimer.Tick += async (_, _) =>
        {
            if (_cts != null) { _autoTimer?.Stop(); _autoTimer = null; ShowBanner(null); return; }   // the user already pressed Resume
            if (--left > 0) { ShowBanner(Banner(left)); return; }
            _autoTimer.Stop(); _autoTimer = null;
            ShowBanner(null);
            // back to the normal idle state first: if the run cannot start (a dialog, a missing value), the buttons must not stay locked
            StopBtn.IsEnabled = false; RefreshSteps();
            Log(T("▶ Continuing automatically after the crash."));
            _autoResuming = true;
            await StartRun();
        };
        _autoTimer.Start();
    }

    async void Start_Click(object sender, RoutedEventArgs e) { _autoResuming = false; await StartRun(); }
    bool _autoResuming;   // the run is started by the automatic continue after a crash (it never replaces the record)

    /// <summary>A warning: a dialog when someone can see it, otherwise only the log</summary>
    void Say(string text)
    {
        if (NoDialogs) Log("⚠ " + text.Replace("\n\n", " "));
        else MessageBox.Show(this, text, "CurveScope", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>
    /// Continuing by itself after a crash only works if CurveScope starts by itself after the restart.
    /// Asked once, when a run is started by hand; it registers the sign-in task (and the no-prompt start it needs).
    /// </summary>
    void OfferAutoStart()
    {
        if (NoDialogs || !S.AutoResume || S.AutoStartAsked) return;
        bool registered = false;
        try { registered = Launcher.WatchRegistered; } catch { }
        if (registered) return;
        S.AutoStartAsked = true; SaveStore();
        if (MessageBox.Show(this, T("The PC will probably crash a few times during this run. CurveScope can continue by itself after each restart, but only if it starts when you sign in to Windows.\n\nSet that up now? (It copies CurveScope to Program Files and adds a sign-in task; you can undo it in Settings.)"),
                "CurveScope", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try { Launcher.Install(true); Log(T("CurveScope now starts at sign-in and continues by itself after a crash.")); }
        catch (Exception ex) { MessageBox.Show(this, T("Could not install.") + "\n\n" + ex.Message, "CurveScope", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    async Task StartRun()
    {
        if (_cts != null) return;                                   // never two runs at once
        if (_autoTimer != null) { _autoTimer.Stop(); _autoTimer = null; ShowBanner(null); }
        OfferAutoStart();
        if (!_co.Available) { Say(T("Curve Optimizer values cannot be read or written.") + "\n\n" + _co.Status); return; }
        var biosRead = _co.GetAll(_cores.Count);
        if (biosRead.Any(v => v == null)) { Say(T("Some cores' current values cannot be read.")); return; }
        if (_store.AppliedAt != null && Whea.BootTime() < _store.AppliedAt)
        {
            Say(T("CurveScope's test values are still applied and could not be restored, so the BIOS values cannot be read. Restart the PC first."));
            return;
        }
        var bios = biosRead.Select(v => v.Value).ToArray();
        if (ExternalEngines.Missing().Count > 0 && !await DownloadEngines()) return;
        var st = PrepareState(SelectedMode, bios);
        if (st == null) return;
        await Run(st);
    }

    /// <summary>Offer to download the missing test programs from their official sites. true = everything is installed now</summary>
    async Task<bool> DownloadEngines()
    {
        var need = EngineSetup.Needed().ToList();
        if (need.Count == 0) return true;
        string list = string.Join("\n", need.Select(p => $"- {p.Name}  ({p.Home})"));
        if (MessageBox.Show(this, T("CurveScope uses Prime95 and y-cruncher to find instability. These are missing:\n\n{0}\n\nDownload them now from their official sites? Each file is checked against a known SHA-256 before it is used.", list),
                "CurveScope", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return false;
        StartBtn.IsEnabled = false;
        try
        {
            var prog = new Progress<string>(m => StatusText.Text = m);
            foreach (var p in need) { await EngineSetup.Install(p, prog, CancellationToken.None); Log(T("{0} installed.", p.Name)); }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, T("The download failed.\n\n{0}", ex.Message), "CurveScope", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        finally { StartBtn.IsEnabled = true; }
        _loads = Loads();
        _allLoads = AllCoreLoads(false);
        _searchAll = AllCoreLoads(true);
        LogEngines();
        RefreshCards();
        return ExternalEngines.Missing().Count == 0;
    }

    /// <summary>Decide what to run (resumable records resume without asking; only new runs explain themselves)</summary>
    AutoState PrepareState(string mode, int[] bios)
    {
        AutoState st = null;
        if (mode == "Tune")
        {
            var t = TuneState;
            // the record was made the other way (per core / one value): replaced only when someone starts by hand and confirms;
            // an automatic continue after a crash always continues the record as it is
            bool auto = _autoResuming; _autoResuming = false;
            bool otherStyle = Usable(t, _cores.Count) && t.Uniform != S.Uniform && !auto && !NoDialogs;
            int[] from = bios;   // where the search starts: the BIOS values, or for a new record the values from the Home tab
            if (Usable(t, _cores.Count) && !otherStyle)
            {
                if (TuneComplete(t))
                {
                    MessageBox.Show(this, T("Auto tune is finished (every core's limit is found).\n\nSelect step 2, Final validation, and start it."), "CurveScope", MessageBoxButton.OK, MessageBoxImage.Information);
                    return null;
                }
                st = t;
            }
            else
            {
                from = StartValues(bios);
                if (from == null) { Say(T("Enter whole numbers from {0} to 0 as the starting values.", _co.MinCo)); return null; }
                string msg = S.Uniform
                    ? T("Start auto tune with All Cores (one value for all cores)?\n\n1. Every core starts at {0} (the starting value closest to 0) and is tested with all cores loaded together. If that fails, the value moves toward 0 until it passes.\n2. The value goes deeper for all cores at once, 4 at a time, then 1 at a time near the limit. Every step is tested with all cores together (about {1} per step).\n3. Each core is then tested alone at that value.\n\nThe result is one value to enter in the BIOS (Curve Optimizer, All Cores). Expected PC freezes: about 2. You can stop at any time and resume later. The long tests run afterwards, in step 2.\n\nPast the stability limit the PC may freeze or restart. Open CurveScope after the restart: the result is recorded and the run continues. Save your work first.",
                        Math.Clamp(from.Max(), _co.MinCo, 0), FormatHours(_searchAll.Sum(l => l.Seconds + 10.0)))
                    : T("Start auto tune?\n\n1. The starting values [{0}] are tested with all cores loaded together. If that fails, the values move toward 0 until it passes.\n2. All cores go deeper together until something fails.\n3. Then one core at a time goes deeper. Every step is tested with that core alone and with all cores together (about {1} per step). Only one value changes at a time, so the cause is known even if the PC crashes.\n\nYou can stop at any time and resume later. The long tests run afterwards, in step 2.\n\nPast the stability limit the PC may freeze or restart. Open CurveScope after the restart: the result is recorded and the run continues. Save your work first.",
                        string.Join(", ", from), FormatHours(StepSeconds(null)));
                if (otherStyle) msg += "\n\n" + (S.Uniform ? T("The unfinished Per Core tuning record is replaced by this run.") : T("The unfinished All Cores tuning record is replaced by this run."));
                if (!NoDialogs && MessageBox.Show(this, msg, "CurveScope", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return null;
                st = new AutoState { Schema = 5, Mode = "Tune", BiosValues = bios, Started = DateTime.Now, Floor = _co.MinCo, Uniform = S.Uniform,
                    Cores = Enumerable.Range(0, _cores.Count).Select(i => new AutoCore { Core = i, Value = from[i] }).ToList() };
                if (S.StartFrom != "Bios") Log(T("Starting values: [{0}] (entered on the Home tab)", string.Join(", ", from)));
            }
            if (!st.BaseSet)
            {
                // The search starts from the BIOS values (what the PC runs every day), never at or below a value known to fail
                foreach (var c in st.Cores) { c.Value = StartValue(st, c, from[c.Core]); c.Good = null; c.Capped = false; }
                // one value for all cores: every core starts at the value closest to 0
                if (st.Uniform) { int v = st.Cores.Max(c => c.Value); foreach (var c in st.Cores) c.Value = v; }
                st.TunePhase = "Base"; st.BaseSet = true;
            }
            if (_store.Auto != st) { ParkActive(); _store.LastTune = null; }
        }
        else if (mode == "Verify")
        {
            var v = VerifyState;
            if (Usable(v, _cores.Count) && v.VerifyStage != "Done") st = v;
            else
            {
                var t = TuneState;
                int[] values; string source;
                if (Usable(t, _cores.Count) && TuneComplete(t) && t.Cores.All(c => t.Recommended(c) != null))
                {
                    var rec = t.Cores.Select(c => t.Recommended(c).Value).ToArray();
                    if (!rec.SequenceEqual(bios) && !NoDialogs)
                    {
                        var r = MessageBox.Show(this, T("Which values should be validated?\n\nYes: the recommended values from tuning [{0}]\nNo: the current BIOS values [{1}] (routine check)", string.Join(", ", rec), string.Join(", ", bios)),
                            "CurveScope", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                        if (r == MessageBoxResult.Cancel) return null;
                        (values, source) = r == MessageBoxResult.Yes ? (rec, "Tune") : (bios, "Bios");
                    }
                    else (values, source) = (rec, "Tune");
                }
                else
                {
                    if (!NoDialogs && MessageBox.Show(this, T("Auto tune is not finished, so there are no recommended values yet.\n\nValidate the current BIOS values [{0}] instead? (routine check)", string.Join(", ", bios)),
                            "CurveScope", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return null;
                    (values, source) = (bios, "Bios");
                }
                st = NewVerify(bios, values, source, t);
                int soloCores = st.Cores.Count(c => !SoloConfirmed(c));
                string msg = T("Start final validation?\n\nAll cores get [{0}] at the same time, then:\n\n- All cores together: {1} tests (about {2} min)\n- {3} core(s) alone, one at a time: heavy loads ×{4}, light loads ×{5} (about {6} per core)\n- Idle for {7} min\n- Performance check (about 15 min)\n\nA core with an error moves 1 toward 0 and validation continues where it was. If the PC crashes with all cores loaded, every core moves 2 toward 0.",
                    string.Join(", ", values), _allLoads.Count, _allLoads.Sum(l => l.Seconds) / 60, soloCores, st.RequiredRounds, st.LightRounds, FormatHours(SequenceSeconds(st)), S.IdleMinutes);
                if (!NoDialogs && MessageBox.Show(this, msg, "CurveScope", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return null;
            }
            if (_store.Auto != st) { ParkActive(); _store.LastVerify = null; }
        }
        else
        {
            var h = _store.Auto?.Mode == "Hunt" ? _store.Auto : null;
            if (Usable(h, _cores.Count) && h.HuntFoundCore == null && !h.HuntNotFound && h.BiosValues.SequenceEqual(bios)) st = h;
            else
            {
                string msg = T("Start the unstable-core scan?\n\nWith the current values [{0}], each core is tested on its own (the others at 0) with every heavy and light test, to find the core that fails.\n\n", string.Join(", ", bios)) +
                    (S.HuntForever ? T("It keeps going until a core fails (see Settings).") : T("It ends after every core has passed once (see Settings)."));
                if (!NoDialogs && MessageBox.Show(this, msg, "CurveScope", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return null;
                st = new AutoState { Schema = 5, Mode = "Hunt", BiosValues = bios, Started = DateTime.Now, HuntForever = S.HuntForever, Floor = _co.MinCo,
                    Cores = Enumerable.Range(0, _cores.Count).Select(i => new AutoCore { Core = i, Value = bios[i] }).ToList() };
            }
            if (_store.Auto != st) ParkActive();
        }

        // Different BIOS values do not invalidate the record (tuning writes its own values); only the values restored on stop change
        if (st.BiosValues != null && !st.BiosValues.SequenceEqual(bios))
        {
            Log(T("The BIOS values changed ([{0}] → [{1}]). The record is kept; only the values restored on stop are updated.", string.Join(", ", st.BiosValues), string.Join(", ", bios)));
            st.BiosValues = bios;
        }
        st.SecondsPerCore = S.SearchSeconds;
        st.Margin = S.Margin;
        lock (_storeLock) _store.Auto = st;
        SaveStore();
        return st;
    }

    /// <summary>Where a core's search starts: its BIOS value, but never at or below a value that is known to fail</summary>
    static int StartValue(AutoState st, AutoCore c, int bios)
    {
        int v = Math.Clamp(bios, st.Floor, st.MaxValue);
        if (c.FailedAt is int f && v <= f) v = Math.Min(f + 1, st.MaxValue);
        return v;
    }

    void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (_autoTimer != null)
        {
            _autoTimer.Stop(); _autoTimer = null;
            ShowBanner(null); StopBtn.IsEnabled = false;
            Log(T("Automatic continue cancelled."));
            RefreshSteps();
            return;
        }
        _userStop = true; _cts?.Cancel();
    }

    void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null) return;
        if (MessageBox.Show(this, T("Delete every tuning, validation and scan record?\n\n(All results are lost and the next run starts from the beginning.)"), "CurveScope",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        if (MessageBox.Show(this, T("Really delete? This cannot be undone."), "CurveScope",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        lock (_storeLock) { _store.Auto = null; _store.LastTune = null; _store.LastVerify = null; _store.Pending = null; }
        SaveStore();
        RefreshCards();
        Log(T("Records deleted."));
    }

    void Copy_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(SummaryText.Text); StatusText.Text = T("Copied the values to the clipboard."); } catch { }
    }

    void Settings_Click(object sender, RoutedEventArgs e)
    {
        string oldLang = S.Language;
        var w = new SettingsWindow(S) { Owner = this };
        if (w.ShowDialog() != true) return;
        w.Result.ExperimentalAcknowledged = S.ExperimentalAcknowledged;
        w.Result.AutoStartAsked = S.AutoStartAsked;
        w.Result.Uniform = S.Uniform;   // chosen on the Home tab
        // The starting values are chosen on the Home tab too. Without these, saving Settings reset them: the next auto tune started
        // from the BIOS values while the Home tab still showed the entered ones.
        w.Result.StartFrom = S.StartFrom;
        w.Result.StartAll = S.StartAll;
        w.Result.StartCores = S.StartCores;
        _store.Settings = w.Result;
        foreach (var st in new[] { _store.Auto, _store.LastTune })
            if (st != null) { st.Margin = S.Margin; st.SecondsPerCore = S.SearchSeconds; }
        SaveStore();
        RefreshCards();
        Log(T("Settings saved (single-core test {0} min · margin +{1} · validation depth {2} · auto validation {3} · pause {4} · notifications {5}).",
            S.SearchSeconds / 60, S.Margin, S.Depth == "Standard" ? T("Standard") : T("Thorough"), OnOff(S.AutoVerify), OnOff(S.PauseOnOtherLoad), OnOff(S.Notify)));
        if (S.Language != oldLang) ApplyLanguage();
    }

    static string OnOff(bool b) => b ? T("on") : T("off");

    // ================================================================== Update (a new CurveScope.exe → the installed copy → restart)
    static string UpdateFile => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "CurveScope 更新.exe");
    DateTime _updSeen; DateTime? _updStamp;

    /// <summary>Under the buttons: this build, and whether a newer build is waiting on the desktop</summary>
    void RefreshVersion()
    {
        try
        {
            var now = BuildInfo.Current;
            Title = "CurveScope " + BuildInfo.Version + (now is DateTime b ? $"  ({b:yyyy/MM/dd HH:mm})" : "");
            string f = UpdateFile;
            var seen = System.IO.File.Exists(f) ? System.IO.File.GetLastWriteTimeUtc(f) : DateTime.MinValue;
            if (seen != _updSeen) { _updSeen = seen; _updStamp = seen == DateTime.MinValue ? null : BuildInfo.Of(f); }
            bool newer = _updStamp is DateTime u && (now == null || u > now);
            VersionText.Text = newer ? T("A newer version is waiting ({0:MM/dd HH:mm}): press Update", _updStamp) : now is DateTime n ? (_updStamp != null ? T("Newest version ({0:MM/dd HH:mm} build)", n) : T("This version: {0:MM/dd HH:mm} build", n)) : "";
            VersionText.Foreground = newer ? Palette.Warn : Palette.Muted;
            UpdateBtn.FontWeight = newer ? FontWeights.Bold : FontWeights.Normal;
        }
        catch { }
    }

    async void Update_Click(object sender, RoutedEventArgs e)
    {
        string desk = UpdateFile;
        string me = Environment.ProcessPath ?? "";
        string file = System.IO.File.Exists(desk) ? desk : null;
        if (file != null && BuildInfo.Current is DateTime cur && (BuildInfo.Of(file) is not DateTime f0 || f0 <= cur))
        {
            MessageBox.Show(this, T("CurveScope is already the newest version ({0:yyyy/MM/dd HH:mm} build).", cur), "CurveScope", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        while (true)
        {
            if (file == null)
            {
                var dlg = new Microsoft.Win32.OpenFileDialog { Title = T("Choose the new CurveScope.exe"), Filter = "CurveScope (*.exe)|*.exe",
                                                               InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) };
                if (dlg.ShowDialog(this) != true) return;
                file = dlg.FileName;
            }
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(file);
            if (info.ProductName != "CurveScope" && info.FileDescription != "CurveScope" && !string.Equals(info.OriginalFilename, "CurveScope.dll", StringComparison.OrdinalIgnoreCase))
            { MessageBox.Show(this, T("This file is not CurveScope."), "CurveScope", MessageBoxButton.OK, MessageBoxImage.Warning); file = null; continue; }
            var r = MessageBox.Show(this, T("Update CurveScope with this file?\n\n{0}\n(built {1:yyyy/MM/dd HH:mm}; this version: {2:yyyy/MM/dd HH:mm})\n\nCurveScope closes and opens again in the new version. A running test stops and continues by itself after the restart.\n\nYes = update · No = choose another file", file, System.IO.File.GetLastWriteTime(file), System.IO.File.GetLastWriteTime(me)),
                                    "CurveScope", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (r == MessageBoxResult.Cancel) return;
            if (r == MessageBoxResult.No) { file = null; continue; }
            break;
        }
        // stop a running test (values back to the BIOS) and continue after the restart
        if (_cts != null || _autoTimer != null)
        {
            _autoTimer?.Stop(); _autoTimer = null;
            _store.ResumeOnStart = true;
            _cts?.Cancel();
            while (_cts != null) await System.Threading.Tasks.Task.Delay(200);
        }
        Log(T("Updating to {0} (built {1:MM/dd HH:mm}); CurveScope restarts.", file, System.IO.File.GetLastWriteTime(file)));
        string err = Launcher.ReplaceInstalled(file);
        if (err != null)
        {
            MessageBox.Show(this, T("The update failed: {0}", err), "CurveScope", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        SaveStore();
        App.ReleaseSingle();
        bool started = Launcher.StartInstalled();
        if (!started) MessageBox.Show(this, T("Updated. Start CurveScope again from its shortcut."), "CurveScope", MessageBoxButton.OK, MessageBoxImage.Information);
        Application.Current.Shutdown();
    }

    // ================================================================== Language (top right)
    /// <summary>Switch the language now: XAML texts re-read through LiveText, code-made texts redrawn, log lines stay as written</summary>
    void ApplyLanguage()
    {
        L10n.Init(S.Language);
        Application.Current.Resources["AppFont"] = new System.Windows.Media.FontFamily(L10n.FontFamily);
        LiveText.Instance.Changed();
        _langReady = false; FillLanguages();
        GuideText.Text = Guide;
        _notifier?.Relabel();
        RefreshCards();
        RefreshVersion();
    }
    bool _langReady;
    void FillLanguages()
    {
        LangBox.Items.Clear();
        foreach (var (code, name) in L10n.Languages)
            LangBox.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = code == "auto" ? T("System default") : name, Tag = code });
        string cur = S.Language ?? "auto";
        foreach (System.Windows.Controls.ComboBoxItem i in LangBox.Items) if ((string)i.Tag == cur) LangBox.SelectedItem = i;
        if (LangBox.SelectedIndex < 0) LangBox.SelectedIndex = 0;
        _langReady = true;
    }

    void LangBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_langReady || LangBox.SelectedItem is not System.Windows.Controls.ComboBoxItem i || (string)i.Tag == (S.Language ?? "auto")) return;
        S.Language = (string)i.Tag;
        SaveStore();
        ApplyLanguage();
    }

    void LogFilter_Changed(object sender, RoutedEventArgs e)
    {
        bool only = ImportantOnly.IsChecked == true;
        LogBox.Text = string.Join("\n", _logLines.Where(l => !only || IsImportant(l))) + "\n";
        LogBox.ScrollToEnd();
    }

    static bool IsImportant(string line) => line.IndexOfAny(new[] { '✖', '◎', '●', '⚠', '■', '★', '⏸', '▶', '△' }) >= 0;

    // ================================================================== Tray and power
    void Window_StateChanged(object sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && S.TrayOnMinimize && _notifier != null)
        {
            Hide();
            if (!_trayTold) { _trayTold = true; Notify(T("CurveScope is running in the notification area"), T("Tests and monitoring continue. Double-click the icon to open it.")); }
        }
    }
    bool _trayTold;

    void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    void PowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Suspend)
        {
            _sleepHappened = true;
            try { _testCts?.Cancel(); } catch { }
            FileLog($"[{DateTime.Now:HH:mm:ss}] The PC went to sleep.");
        }
        else if (e.Mode == Microsoft.Win32.PowerModes.Resume)
            Log(T("The PC woke from sleep.") + (_cts != null ? " " + T("The test that was running is not counted and runs again.") : ""));
    }

    void Notify(string title, string text, bool warn = false, bool otherLoad = false)
    {
        if (!S.Notify || (otherLoad && !S.NotifyOtherLoad)) return;
        Ui(() => _notifier?.Show(title, text, warn));
    }

    void ShowBanner(string text) => Ui(() => { BannerText.Text = text; Banner.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible; });

    // ================================================================== Everyday monitoring (WHEA, abnormal restarts)
    void CheckWatch()
    {
        try
        {
            var since = _store.WatchSince;
            var now = DateTime.Now;
            var wh = Whea.Since(since);
            var reb = Whea.UnexpectedReboots(since);
            var lines = new List<string>();
            foreach (var w in wh)
            {
                int? core = Whea.CoreOf(w, _smt);
                lines.Add($"{w.Time:MM/dd HH:mm}  WHEA ({T("event {0}", w.Id)})  {(core is int c ? $"Core {c}" : T("core unknown"))}  {w.Summary}");
            }
            foreach (var r in reb) lines.Add($"{r:MM/dd HH:mm}  " + T("Abnormal restart or shutdown (Kernel-Power 41 / 6008)"));
            var gpu = Whea.GpuDriverErrors(since, now);
            foreach (var g in gpu) lines.Add($"{g.Time:MM/dd HH:mm}  " + T("Graphics driver error ({0})", g.Text));
            _store.WatchSince = now;
            if (lines.Count > 0)
            {
                _store.WatchLog.AddRange(lines);
                if (_store.WatchLog.Count > 500) _store.WatchLog.RemoveRange(0, _store.WatchLog.Count - 500);
                WatchBox.Text = string.Join("\n", _store.WatchLog);
                foreach (var l in lines) Log("⚠ " + T("Monitor: {0}", l));
                var cores = wh.Select(w => Whea.CoreOf(w, _smt)).Where(c => c != null).Distinct().ToList();
                Notify(T("A problem was recorded during everyday use"), string.Join("\n", lines.Take(3)) + "\n" +
                    (cores.Count > 0 ? T("Consider moving Core {0} one step toward 0.", string.Join(", ", cores))
                     : wh.Count == 0 && reb.Count == 0 ? T("Graphics driver errors usually come from the graphics card or its driver, not from Curve Optimizer.")
                     : T("The unstable-core scan can find the core.")), true);
            }
            SaveStore();
        }
        catch { }
    }

    // ================================================================== Display
    void RefreshCards()
    {
        if (_store == null) return;
        var st = _store.Auto;
        string mode = SelectedMode;
        var show = _cts != null ? st : mode == "Tune" ? TuneState : mode == "Verify" ? VerifyState : (st?.Mode == "Hunt" ? st : null);
        if (show != null && show.Cores.Count != _cards.Count) show = null;

        ModeTitle.Text = show == null ? T("Cores") : T("Cores — {0}", ModeName(show.Mode));
        foreach (var c in _cards) FillCard(c, show);
        FillSummary(show);
        FillOverall(show);
        RefreshSteps();
    }

    void FillCard(CoreVM c, AutoState st)
    {
        var ac = st?.Cores.FirstOrDefault(x => x.Core == c.Index);
        bool testing = _testingCore == c.Index || (_testingCore == -2 && st != null);
        c.CardBorder = testing ? Palette.Accent : Brushes.Transparent;
        if (!testing) c.RunText = "";
        if (st == null || ac == null)
        {
            int? v = _co.Available ? _co.Get(c.Index) : null;
            c.ValueText = v?.ToString() ?? "—";
            c.BiosText = "BIOS " + (v?.ToString() ?? "—");
            c.RecText = "";
            (c.StateText, c.StateBg, c.StateFg) = (T("Not tested"), Palette.MutedBg, Palette.Muted);
            c.HoursText = ""; c.DetailText = ""; c.ItemProgress = 0;
            return;
        }
        int bios = st.BiosValues[c.Index];
        c.BiosText = $"BIOS {bios}";
        // A tuning record that has not started in the new way yet (migrated) will start from the BIOS values: show those
        c.ValueText = (st.Mode != "Tune" ? ac.Value : !st.BaseSet ? StartValue(st, ac, bios) : ac.Good ?? ac.Value).ToString();
        var req = _loads.Count > 0 ? Required(st, ac, _loads) : new List<Item>();
        int doneHere = req.Count(i => ac.PassedLoads.Contains(i.Key));
        string errs = ac.Failures > 0 ? "  ·  " + T("{0} error(s)", ac.Failures) : "";
        c.DetailText = ac.Events.LastOrDefault() ?? "";

        if (st.Mode == "Tune")
        {
            bool done = st.CoreDone(ac), stepping = ac.Good is int gd && ac.Value != gd;
            int stepTotal = req.Count + _searchAll.Count, stepDone = ac.PassedLoads.Count;
            var rec = st.Recommended(ac);
            c.RecText = T("Rec. {0}", rec is int r ? r.ToString() : "—");
            (c.StateText, c.StateBg, c.StateFg) =
                ac.Stopped ? (T("Stopped"), Palette.BadBg, Palette.Bad) :
                testing ? (T("Testing"), Palette.AccentBg, Palette.Accent2) :
                done ? (T("Limit found"), Palette.GoodBg, Palette.Good) :
                st.TunePhase == "Base" ? (T("Starting value"), Palette.InfoBg, Palette.Info) :
                stepping ? (T("Trying {0}", ac.Value), Palette.WarnBg, Palette.Warn) :
                ac.Capped ? (T("Checking alone"), Palette.InfoBg, Palette.Info) :
                (T("Searching"), Palette.InfoBg, Palette.Info);
            if (ac.Stopped) { c.HoursText = T("Errors even at 0 → stopped"); c.ItemProgress = 0; }
            else if (done)
            {
                c.HoursText = ac.FailedAt is int f && f == ac.Good - 1 ? T("Limit · error at {0}", f) : T("Limit · reached the floor");
                c.ItemProgress = 1;
            }
            else if (st.TunePhase == "Base")
            {
                c.HoursText = T("All cores together {0}/{1}", st.AllCorePassed.Count, _searchAll.Count) + errs;
                c.ItemProgress = _searchAll.Count == 0 ? 0 : st.AllCorePassed.Count / (double)_searchAll.Count;
            }
            else if (stepping)
            {
                if (st.TunePhase == "All") { stepDone = st.AllCorePassed.Count; stepTotal = _searchAll.Count; }
                c.HoursText = T("Trying {0} · {1}/{2}", ac.Value, stepDone, stepTotal) + errs;
                c.ItemProgress = stepTotal == 0 ? 0 : stepDone / (double)stepTotal;
            }
            else { c.HoursText = T("Known-good in this combination") + errs; c.ItemProgress = 0; }
        }
        else if (st.Mode == "Verify")
        {
            c.RecText = T("Value {0}", ac.Value);
            bool perCoreDone = ac.CleanPasses >= 1 || SoloConfirmed(ac) || st.VerifyStage != "PerCore";
            (c.StateText, c.StateBg, c.StateFg) =
                testing ? (T("Testing"), Palette.AccentBg, Palette.Accent2) :
                ac.Stopped ? (T("Stopped"), Palette.BadBg, Palette.Bad) :
                ac.Failures > 0 ? (T("Moved back"), Palette.WarnBg, Palette.Warn) :
                st.VerifyStage == "Done" ? (T("Passed"), Palette.GoodBg, Palette.Good) :
                (T("Validating"), Palette.MutedBg, Palette.Muted);
            c.HoursText = st.VerifyStage == "PerCore" && !perCoreDone ? T("Single-core {0}/{1}", doneHere, req.Count) + errs : StageName(st.VerifyStage) + errs;
            c.ItemProgress = st.VerifyStage == "Done" ? 1 : st.VerifyStage == "PerCore" ? (req.Count == 0 ? 0 : (perCoreDone ? 1 : doneHere / (double)req.Count)) : 1;
        }
        else
        {
            c.RecText = T("Value {0}", ac.Value);
            bool ok = ac.CleanPasses >= 1;
            (c.StateText, c.StateBg, c.StateFg) =
                st.HuntFoundCore == c.Index ? (T("Unstable"), Palette.BadBg, Palette.Bad) :
                testing ? (T("Testing"), Palette.AccentBg, Palette.Accent2) :
                ok ? (T("No errors ({0}×)", ac.CleanPasses), Palette.GoodBg, Palette.Good) :
                (T("Not tested"), Palette.MutedBg, Palette.Muted);
            c.HoursText = T("Checked {0}/{1}", doneHere, req.Count) + errs;
            c.ItemProgress = req.Count == 0 ? 0 : doneHere / (double)req.Count;
        }
    }

    void FillSummary(AutoState st)
    {
        if (st == null)
        {
            SummaryTitle.Text = T("Recommended BIOS values");
            SummaryText.Text = "—";
            SummaryNote.Text = T("Start auto tune and each core's recommended value appears here.");
            return;
        }
        if (st.Mode == "Hunt")
        {
            SummaryTitle.Text = T("Unstable-core scan");
            SummaryText.Text = st.HuntFoundCore is int f ? T("Set Core {0} to {1} or higher (toward 0)", f, st.Cores[f].Value + 1)
                             : st.HuntNotFound ? T("Every core passed once; no errors found") : T("No unstable core found yet");
            SummaryNote.Text = st.HuntNotFound
                ? T("Not finding an error does not prove stability. If problems continue in everyday use, set the scan to keep going until a core fails and run it again.")
                : T("A core without errors is not called stable.");
            return;
        }
        if (st.Mode == "Verify")
        {
            bool done = st.VerifyStage == "Done";
            SummaryTitle.Text = done ? T("Final validation passed — values for the BIOS") : T("Values under validation (stage: {0})", StageName(st.VerifyStage));
            SummaryText.Text = string.Join("   ", st.Cores.Select(c => $"C{c.Core}: {c.Value}"));
            var notes = new List<string>();
            if (st.VerifyCrashes > 0) notes.Add(T("⚠ {0} crash(es) or errors without a known core during validation. Each time the values were moved toward 0.", st.VerifyCrashes));
            if (st.PerfNotes.Count > 0) notes.Add(T("Performance: {0}", string.Join(" / ", st.PerfNotes)));
            notes.Add(done ? T("Enter these values in the BIOS (Curve Optimizer, per core). After the restart, CurveScope checks that they were applied.")
                           : T("All cores run their values at the same time. A core with an error moves one step toward 0 and is checked again."));
            SummaryNote.Text = string.Join(" ", notes);
            return;
        }
        var rec = st.Cores.Select(c => st.Recommended(c)).ToArray();
        var live = _applied;
        string applied = _cts != null && live != null ? T("Applied to the CPU now: [{0}]", string.Join(", ", live.Select(v => v?.ToString() ?? "?"))) + "  ·  " : "";
        if (st.TunePhase == "Base")
        {
            SummaryTitle.Text = T("Starting values (being tested with all cores together)");
            SummaryText.Text = string.Join("   ", st.Cores.Select(c => $"C{c.Core}: {(st.BaseSet ? c.Value : StartValue(st, c, st.BiosValues[c.Core]))}"));
            SummaryNote.Text = applied + T("First the starting values [{0}] must pass with all cores loaded together.", string.Join(", ", st.Cores.Select(c => st.BaseSet ? c.Value : StartValue(st, c, st.BiosValues[c.Core]))));
        }
        else if (!TuneComplete(st))
        {
            // while the search runs, show where every core stands, not an empty list of recommendations
            SummaryTitle.Text = T("Passed so far with all cores together (✓ = limit found)");
            SummaryText.Text = string.Join("   ", st.Cores.Select(c => $"C{c.Core}: {c.Good ?? c.Value}{(st.CoreDone(c) ? " ✓" : "")}"));
            SummaryNote.Text = applied + T("BIOS values [{0}] (restored when you stop). Recommended values appear when every core's limit is found.", string.Join(", ", st.BiosValues));
        }
        else if (st.Uniform)
        {
            SummaryTitle.Text = T("Recommended BIOS value, All Cores (limit + {0})", st.Margin);
            SummaryText.Text = T("All Cores: {0}", rec[0]?.ToString() ?? "—");
            SummaryNote.Text = T("Limit = the deepest value that passed with every core at it, with all cores together and with each core alone. Step 2 runs the long tests on this value.");
        }
        else
        {
            SummaryTitle.Text = T("Recommended BIOS values (limit + {0})", st.Margin);
            SummaryText.Text = string.Join("   ", rec.Select((v, i) => $"C{i}: {v?.ToString() ?? "—"}"));
            SummaryNote.Text = T("Known-good combination [{0}]. Limit = the deepest value that passed with the core alone and with all cores together, the other cores at their values. Step 2 runs the long tests on the recommended values.", GoodList(st));
        }
    }

    void FillOverall(AutoState st)
    {
        if (st == null) { OverallText.Text = ""; OverallBar.Value = 0; return; }
        var (tuneLeft, verifyLeft) = ExpectedSeconds(st);
        double remain = tuneLeft + verifyLeft;
        int crashes = MaxCrashesLeft(st);
        string rem = remain <= 0 ? "" : "  ·  " + (st.Mode == "Tune" && verifyLeft > 0
            ? T("about {0} left (tuning {1} + validation {2})", FormatHours(remain), FormatHours(tuneLeft), FormatHours(verifyLeft))
            : T("about {0} left", FormatHours(remain)));
        rem += "  ·  " + (crashes > 0 ? T("PC crashes expected: up to {0} more", crashes) : T("no PC crash expected"));
        if (st.Mode == "Tune")
        {
            int done = st.Cores.Count(c => st.CoreDone(c));
            OverallText.Text = (st.TunePhase == "Base" ? T("Checking the starting values with all cores together") : st.TunePhase == "All" ? T("All cores going deeper together") : T("{0} / {1} cores at their limit", done, st.Cores.Count)) +
                               rem + "  ·  " + T("{0} so far", FormatHours(st.TotalSeconds)) + "  " + T("(about {0} per step)", FormatHours(StepSeconds(st)));
            OverallBar.Value = st.TunePhase == "Base" ? 0.05 * st.AllCorePassed.Count / Math.Max(1, _searchAll.Count) : st.TunePhase == "All" ? 0.1 : 0.15 + 0.85 * done / st.Cores.Count;
        }
        else if (st.Mode == "Verify")
        {
            OverallText.Text = T("Stage: {0}", StageName(st.VerifyStage)) + rem + "  ·  " + T("{0} so far", FormatHours(st.TotalSeconds));
            OverallBar.Value = st.VerifyStage switch
            {
                "AllCore" => 0.25 * st.AllCorePassed.Count / Math.Max(1, _allLoads.Count),
                "PerCore" => 0.25 + 0.6 * st.Cores.Count(c => c.CleanPasses >= 1 || SoloConfirmed(c)) / st.Cores.Count,
                "Idle" => 0.85 + 0.08 * st.IdleSeconds / (S.IdleMinutes * 60.0),
                "Perf" => 0.93 + 0.07 * st.PerfNotes.Count / st.Cores.Count,
                _ => 1
            };
        }
        else
        {
            OverallText.Text = T("{0} / {1} cores checked", st.Cores.Count(c => c.CleanPasses >= 1), st.Cores.Count) + rem + "  ·  " + T("{0} so far", FormatHours(st.TotalSeconds));
            OverallBar.Value = st.Cores.Count(c => c.CleanPasses >= 1) / (double)st.Cores.Count;
        }
    }

    void RefreshSteps()
    {
        var t = TuneState; var v = VerifyState;
        bool tuneDone = Usable(t, _cores.Count) && TuneComplete(t);
        bool verifyDone = Usable(v, _cores.Count) && v.VerifyStage == "Done";
        int[] verified = verifyDone ? v.Cores.Select(c => c.Value).ToArray() : null;
        int?[] now = _cts == null && _co.Available ? _co.GetAll(_cores.Count) : null;
        bool biosOk = verified != null && now != null && now.Select(x => x ?? int.MinValue).SequenceEqual(verified);

        Step1Badge.Text = tuneDone ? "✓ " + T("Done") : Usable(t, _cores.Count) ? $"{t.Cores.Count(c => t.CoreDone(c))}/{t.Cores.Count}" : "";
        Step1Badge.Foreground = tuneDone ? Palette.Good : Palette.Accent2;
        bool uniform = Usable(t, _cores.Count) ? t.Uniform : S.Uniform;
        Step1Text.Text = !Usable(t, _cores.Count) ? (uniform ? T("Find the All Cores value") : T("Find each core's limit"))
                       : tuneDone ? (uniform ? T("The All Cores value is found") : T("Every core's limit is found"))
                       : T("{0} / {1} cores at their limit", t.Cores.Count(c => t.CoreDone(c)), t.Cores.Count);
        if (StylePerCore != null) { _styleSync = true; StyleUniform.IsChecked = S.Uniform; StylePerCore.IsChecked = !S.Uniform; _styleSync = false; }
        ShowStart();
        Step2Badge.Text = verifyDone ? "✓ " + T("Done") : Usable(v, _cores.Count) ? StageName(v.VerifyStage) : "";
        Step2Badge.Foreground = verifyDone ? Palette.Good : Palette.Accent2;
        Step2Text.Text = verifyDone ? T("Validated [{0}]", string.Join(", ", verified)) : T("Long tests on the final values");
        Step3Badge.Text = biosOk ? "✓ " + T("Applied") : verifyDone ? T("Not applied") : "";
        Step3Badge.Foreground = biosOk ? Palette.Good : Palette.Warn;
        Step3Text.Text = biosOk ? T("The BIOS values match the validated values")
                       : verifyDone ? (v.Uniform && verified.Distinct().Count() == 1 ? T("Enter {0} under All Cores in the BIOS", verified[0]) : T("Enter [{0}] in the BIOS", string.Join(", ", verified)))
                       : T("Enter the validated values");

        string mode = SelectedMode;
        bool running = _cts != null;
        if (running) StartBtn.Content = T("Running…");
        else if (mode == "Tune") StartBtn.Content = !Usable(t, _cores.Count) ? T("Start auto tune") : tuneDone ? T("Auto tune done") : T("Resume");
        else if (mode == "Verify") StartBtn.Content = Usable(v, _cores.Count) && !verifyDone ? T("Resume validation") : T("Start validation");
        else StartBtn.Content = _store.Auto?.Mode == "Hunt" && _store.Auto.HuntFoundCore == null && !_store.Auto.HuntNotFound ? T("Resume scan") : T("Start scan");

        NextText.Text =
            running ? (_store.Auto?.Mode == "Verify" ? T("Final validation is running.") : _store.Auto?.Mode == "Hunt" ? T("Looking for the unstable core.") : T("Auto tune is running.")) +
                      " " + T("You can keep using the PC lightly. Heavy use (games, renders) freezes the test until it is quiet again. Minimize to keep running in the notification area.") :
            mode == "Tune" ? (!Usable(t, _cores.Count) ? T("Press Start auto tune. The starting values are checked with all cores loaded together, then the cores go deeper: first together, then one at a time. About {0} per step.", FormatHours(StepSeconds(null)))
                             : tuneDone ? T("Auto tune is finished. Select step 2, Final validation.")
                             : T("Press Resume to continue where the record stopped. About {0} left; PC crashes expected: up to {1} more.", FormatHours(ExpectedSeconds(t).Tune + ExpectedSeconds(t).Verify), MaxCrashesLeft(t))) :
            mode == "Verify" ? (verifyDone && biosOk ? T("All done. Use your PC as usual. Each time CurveScope opens it checks for WHEA errors and abnormal restarts since last time (Monitor tab).")
                               : verifyDone ? T("Enter [{0}] in the BIOS (Curve Optimizer, per core), restart, and open CurveScope to confirm.", string.Join(", ", verified))
                               : Usable(v, _cores.Count) ? T("Press Resume validation to continue (stage: {0}).", StageName(v.VerifyStage))
                               : tuneDone ? T("Press Start validation to run the long tests on the recommended values.")
                               : T("Auto tune is not finished. You can still validate the current BIOS values (routine check).")) :
            T("Use this when the PC crashes or logs WHEA errors in everyday use. Each core is tested with the current BIOS values to find the one that fails.");
        StartBtn.IsEnabled = !running && !(mode == "Tune" && tuneDone);
        string runMode = _store.Auto?.Mode ?? mode;
        bool resumable = mode == "Tune" ? Usable(t, _cores.Count) && !tuneDone : mode == "Verify" ? Usable(v, _cores.Count) && !verifyDone : false;
        (StatusTitle.Text, StatusTitle.Foreground) =
            running ? (T("Running: {0}", ModeName(runMode)), Palette.Good) :
            mode == "Tune" && tuneDone && !verifyDone ? (T("{0} done", ModeName("Tune")), Palette.Good) :
            mode == "Verify" && verifyDone ? (T("{0} done", ModeName("Verify")), Palette.Good) :
            resumable ? (T("Stopped: {0}", ModeName(mode)), Palette.Warn) :
            (T("Ready"), Theme.Text);
        _notifier?.SetStatus("CurveScope — " + (running ? StatusText.Text : T("Not running")));
    }

    static string StageName(string s) => s switch
    {
        "PerCore" => T("Single-core"), "AllCore" => T("All cores"), "Idle" => T("Idle"), "Perf" => T("Performance"), "Done" => T("Done"), _ => s
    };

    static string ModeName(string mode) => mode switch { "Hunt" => T("Unstable-core scan"), "Verify" => T("Final validation"), _ => T("Auto tune") };

    static string FormatHours(double s) => s < 3600 ? T("{0:0} min", Math.Max(1, s / 60)) : T("{0:0.0} h", s / 3600);

    void SetRunning(bool running)
    {
        StopBtn.IsEnabled = running;
        ResetBtn.IsEnabled = !running;
        ModePanel.IsEnabled = !running;
        if (!running) { Progress.Value = 0; ShowBanner(null); }
        RefreshSteps();
    }

    // ================================================================== Closing
    void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_cts != null && !NoDialogs)
        {
            if (MessageBox.Show(this, T("A test is running. Stop it and quit?\n(Curve Optimizer goes back to the BIOS values.)"), "CurveScope",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) { e.Cancel = true; return; }
        }
        _userStop = true;
        _cts?.Cancel();
        ExternalEngines.KillAll();
        if (_store?.Auto != null) RestoreBios(_store.Auto);   // always leave with the BIOS values
        _co.Dispose();
        if (_store != null) { lock (_storeLock) _store.Pending = null; SaveStore(); }
        _sensors.Dispose();
        _notifier?.Dispose();
        Microsoft.Win32.SystemEvents.PowerModeChanged -= PowerModeChanged;
    }

    // ================================================================== Common
    bool SaveStore(bool beforeTest = false)
    {
        lock (_storeLock)
        {
            try
            {
                if (_store.Save()) return true;
                if (beforeTest) Log(T("✖ The existing record could not be read, so the test stops without overwriting it."));
            }
            catch (Exception ex) { Log((beforeTest ? "✖ " : "") + T("Could not save the record: {0}", ex.Message)); }
            return false;
        }
    }

    void Ui(Action a)
    {
        if (Dispatcher.CheckAccess()) a(); else Dispatcher.BeginInvoke(a);
    }

    /// <summary>Log: written to the file immediately, added to the window in call order (safe from any thread)</summary>
    void Log(string msg)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {msg}";
        FileLog(line);
        Dispatcher.BeginInvoke(() =>
        {
            _logLines.Add(line);
            if (ImportantOnly.IsChecked != true || IsImportant(line))
            {
                LogBox.AppendText(line + "\n");
                LogBox.ScrollToEnd();
            }
        });
    }

    static readonly object FileLock = new();
    public static void FileLog(string line)
    {
        try
        {
            lock (FileLock)
            {
                System.IO.Directory.CreateDirectory(Store.Folder);
                var bytes = System.Text.Encoding.UTF8.GetBytes($"{DateTime.Now:yyyy-MM-dd} {line}\r\n");
                using var fs = new System.IO.FileStream(System.IO.Path.Combine(Store.Folder, "log.txt"), System.IO.FileMode.Append, System.IO.FileAccess.Write,
                                                       System.IO.FileShare.ReadWrite, 4096, System.IO.FileOptions.WriteThrough);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
        }
        catch { }
    }

    public static bool NoDialogs;
    void Notice(string text, string title = "CurveScope")
    {
        if (NoDialogs) { Log($"[dialog] {title}: {text.Replace("\n", " ")}"); return; }
        if (_quietNotices) { Log("⚠ " + text.Replace("\n\n", " ").Replace("\n", " ")); Notify(title, text.Split('\n')[0], true); return; }
        Ui(() => MessageBox.Show(this, text, title, MessageBoxButton.OK, MessageBoxImage.Warning));
    }
}
