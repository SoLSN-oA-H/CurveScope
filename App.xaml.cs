using System.IO;
using System.Text;
using System.Windows;
using CurveScope.Engine;
using CurveScope.Model;
using static CurveScope.L10n;

namespace CurveScope;

public partial class App : Application
{
    static Mutex _single;
    public const string HandoffName = @"Global\CurveScope.Handoff";

    /// <summary>Give up the single-instance lock (the new version starts while this one closes)</summary>
    public static void ReleaseSingle()
    {
        try { _single?.ReleaseMutex(); } catch { }
        try { _single?.Dispose(); } catch { }
        _single = null;
    }

    /// <summary>A background run is going (it owns the handoff event): ask it to stop and wait until it has closed</summary>
    static bool TakeOverFromBackground()
    {
        if (_single == null) return false;
        try { using var ev = EventWaitHandle.OpenExisting(HandoffName); ev.Set(); }
        catch { return false; }   // no background run: an ordinary window is already open
        try { return _single.WaitOne(TimeSpan.FromSeconds(120)); }
        catch (AbandonedMutexException) { return true; }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // Language first (the data folder can be redirected by the test switches below, so read it after them)
        string dataArg = e.Args.Length >= 3 && e.Args[0] is "--ui-snapshot" or "--settings-snapshot" or "--demo-snapshot" or "--load-test" or "--logic-test" or "--induce-test" or "--autotune-test" or "--verify-test" ? e.Args[2] : null;
        if (dataArg != null) Environment.SetEnvironmentVariable("CURVESCOPE_DATA", dataArg);
        var store = Store.Load();
        string lang = Environment.GetEnvironmentVariable("CURVESCOPE_LANG") ?? store.Settings.Language;
        L10n.Init(lang);
        Resources["AppFont"] = new System.Windows.Media.FontFamily(L10n.FontFamily);
        Theme.Apply(Resources);   // light or dark like Windows apps, before any window opens
        CurveScope.MainWindow.PreloadedStore = store;

        // the screen check runs from a script while the user may be using the PC: never put an error box on their screen
        bool quietErrors = e.Args.Length >= 1 && e.Args[0] is "--settings-snapshot" or "--demo-snapshot";
        DispatcherUnhandledException += (_, a) =>
        {
            CurveScope.MainWindow.FileLog("UI error: " + a.Exception);
            if (quietErrors) { a.Handled = true; Environment.Exit(3); }
            MessageBox.Show(a.Exception.ToString(), "CurveScope error", MessageBoxButton.OK, MessageBoxImage.Error);
            a.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, a) => CurveScope.MainWindow.FileLog("Fatal error: " + a.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, a) => { CurveScope.MainWindow.FileLog("Background error: " + a.Exception); a.SetObserved(); };

        // Started from inside another app's container (for example a packaged app's terminal): AppData is redirected to a private copy,
        // so the record would be an old copy. Never run like that (it once restarted tests from a stale record).
        bool testSwitch = e.Args.Length >= 1 && e.Args[0].StartsWith("--") && e.Args[0] is not "--minimized" and not "--background";
        if (e.Args.Length >= 2 && e.Args[0] == "--container-check")
        {
            File.WriteAllText(e.Args[1], "redirected by: " + (Containment.RedirectedBy() ?? "none") + "\n");
            Shutdown(); return;
        }
        if (!testSwitch && Containment.RedirectedBy() is string host)
        {
            if (e.Args.Length == 0) MessageBox.Show(T("CurveScope was started from inside another app ({0}). Windows gives programs started there their own copy of the files in AppData, so CurveScope would read an old copy of its record and could start tests by mistake.\n\nStart CurveScope from its shortcut or the Start menu.", host), "CurveScope", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(); return;
        }
        bool background = e.Args.Length >= 1 && e.Args[0] == "--background";

        // 同時に1つだけ (2つ動くと記録が消えたり、COの書き換えがぶつかったりする)
        // Started by hand from another folder: bring the installed copy (shortcuts, sign-in start) up to this version first
        bool updatedInstall = false;
        if (e.Args.Length == 0) CurveScope.MainWindow.StartupNote = Launcher.UpdateInstalled(out updatedInstall);
        // the logic test and the screenshot change no hardware value; without administrator rights they cannot even open the driver,
        // so they run next to the app and never touch its single-instance lock (taking it would lock the real app out)
        bool logicOnly = e.Args.Length >= 3 && e.Args[0] is "--logic-test" or "--ui-snapshot" or "--settings-snapshot" or "--demo-snapshot" && !CurveScope.Sensors.CpuSensors.IsAdmin;
        bool first = true;
        if (!logicOnly)
        {
            // The lock may belong to a CurveScope under another account or with other rights (the background run before sign-in,
            // an elevated window): opening it is then refused. That still means "already running", never a crash.
            try { _single = new Mutex(true, @"Global\CurveScope.SingleInstance", out first); }
            catch (UnauthorizedAccessException)
            {
                _single = null;
                first = false;
            }
        }
        // Signing in while a run continues in the background (at the lock screen): the background run stops at once and this window takes it over
        if (!first && !logicOnly && !background && (e.Args.Length == 0 || e.Args[0] == "--minimized") && TakeOverFromBackground())
        {
            first = true;
            CurveScope.MainWindow.PreloadedStore = Store.Load();   // saved by the background run when it stopped
        }
        if (!first && !logicOnly)
        {
            if (background) { Shutdown(); return; }   // the window is already running
            if (e.Args.Length >= 1 && e.Args[0] == "--minimized") { }   // サインイン時の見守り: すでに起動していれば何もしない
            else if (e.Args.Length >= 2 && e.Args[0].StartsWith("--"))
                File.WriteAllText(e.Args[1] + (e.Args[0] is "--autotune-test" or "--verify-test" ? ".log.txt" : ""), "SKIPPED: CurveScope is already running\n");
            else
                MessageBox.Show(updatedInstall ? T("CurveScope is already running (an older version). The installed copy was updated to this version: close the CurveScope window and start it again.")
                                : T("CurveScope is already running.") + (CurveScope.MainWindow.StartupNote is string note ? "\n\n" + note : ""), "CurveScope", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        // 動作確認用: CO の読み取りだけ / 安全な方向(浅い値)への書き換えと元に戻す確認
        //   --co-read <出力>        --co-writetest <出力> <コア> <値>
        if (e.Args.Length >= 2 && (e.Args[0] == "--co-read" || e.Args[0] == "--co-writetest"))
        {
            var sb = new StringBuilder();
            try
            {
                using var co = new CoController();
                var cores = Topology.GetCores();
                var apic = CpuFeatures.ApicIds(Environment.ProcessorCount);
                co.Open(cores, apic);
                int n = cores.Count;
                sb.AppendLine($"status: {co.Status}  generation: {CpuFeatures.Generation}  family: {CpuFeatures.Family:X}h  floor: {co.MinCo}  ycAvx512: {CpuFeatures.YcAvx512}");
                sb.AppendLine("apic: " + string.Join(", ", apic.OrderBy(kv => kv.Key).Select(kv => $"LP{kv.Key}={kv.Value}")));
                // mask used now vs. the version-4 formula ((core % 8) << 20 | (core / 8) << 28)
                sb.AppendLine("masks: " + string.Join(", ", co.Masks.Select((m, i) => $"C{i}=0x{m:X8}{(m == (uint)(((i % 8) << 20) | ((i / 8) << 28)) ? "" : " (differs from v4)")}")));
                var before = co.GetAll(n);
                sb.AppendLine("read: " + string.Join(", ", before.Select((v, i) => $"C{i}={(v?.ToString() ?? "null")}")));
                if (e.Args[0] == "--co-writetest" && e.Args.Length >= 4 && co.Available)
                {
                    int core = int.Parse(e.Args[2]), val = int.Parse(e.Args[3]);
                    int? orig = before[core];
                    if (orig == null) sb.AppendLine("original value unreadable; not writing");
                    else if (val <= orig) sb.AppendLine($"for safety only values shallower than {orig} are tried");
                    else
                    {
                        bool ok = co.Set(core, val, out var rb);
                        sb.AppendLine($"set C{core} {orig} -> {val}: ok={ok} readback={rb}");
                        Thread.Sleep(2000);
                        bool ok2 = co.Set(core, orig.Value, out var rb2);
                        sb.AppendLine($"restore C{core} -> {orig}: ok={ok2} readback={rb2}");
                        sb.AppendLine("after: " + string.Join(", ", co.GetAll(n).Select((v, i) => $"C{i}={v}")));
                    }
                }
            }
            catch (Exception ex) { sb.AppendLine("EXCEPTION " + ex); }
            File.WriteAllText(e.Args[1], sb.ToString());
            Shutdown();
            return;
        }

        if (e.Args.Length >= 1 && e.Args[0] == "--minimized") CurveScope.MainWindow.StartMinimized = true;
        if (background)
        {
            // started at boot: only to continue a run that a crash interrupted; nobody can see a window here, so no dialogs
            var st = CurveScope.MainWindow.PreloadedStore;
            if (st?.Pending == null && st?.ResumeOnStart != true) { Shutdown(); return; }
            CurveScope.MainWindow.Background = true;
            CurveScope.MainWindow.NoDialogs = true;
            CurveScope.MainWindow.StartMinimized = true;
        }
        // 動作確認用: --settings-snapshot <画像> <データフォルダ>  (設定画面を画面の外に開いて画像にするだけ。何も変更しない)
        if (e.Args.Length >= 3 && e.Args[0] == "--settings-snapshot")
        {
            var sw = new SettingsWindow(store.Settings) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000, ShowActivated = false, Height = 1500 };
            try
            {
                sw.Show();
                CurveScope.MainWindow.SnapshotOf(sw, e.Args[1]);
                sw.Close();
            }
            catch (Exception ex) { File.WriteAllText(e.Args[1] + ".error.txt", ex.ToString()); Environment.Exit(3); }
            Shutdown(); return;
        }
        // README 用: --demo-snapshot <画像の名前の頭> <データフォルダ>  (作り物の値でメイン画面と設定画面を画面の外に描く。この PC の値は写さない)
        if (e.Args.Length >= 3 && e.Args[0] == "--demo-snapshot")
        {
            CurveScope.MainWindow.DemoOut = e.Args[1];
            CurveScope.MainWindow.NoDialogs = true;
        }
        // 動作確認用: --ui-snapshot <画像> <データフォルダ>  (記録を読み込んだ画面を画像にする。テストは実行しない)
        if (e.Args.Length >= 3 && e.Args[0] == "--ui-snapshot")
        {
            Environment.SetEnvironmentVariable("CURVESCOPE_DATA", e.Args[2]);
            CurveScope.MainWindow.UiSnapshotOut = e.Args[1];
            CurveScope.MainWindow.NoDialogs = true;
        }
        // 動作確認用: --load-test <出力> <データフォルダ>  (全コア同時の負荷・性能の測定・負荷の見張りを短く実行。CO は変更しない)
        if (e.Args.Length >= 3 && e.Args[0] == "--load-test")
        {
            Environment.SetEnvironmentVariable("CURVESCOPE_DATA", e.Args[2]);
            CurveScope.MainWindow.LoadTestOut = e.Args[1];
            CurveScope.MainWindow.LoadTestMeterOnly = e.Args.Length >= 4 && e.Args[3] == "meter";   // load meter and pause gate only
            // --load-test <out> <data> co=<value|bios> [seconds per test]: the tuning step's all-core tests with every core at <value>
            // (needs administrator rights; the BIOS values are written back afterwards, and a reboot restores them anyway)
            if (e.Args.Length >= 4 && e.Args[3].StartsWith("co="))
            {
                CurveScope.MainWindow.LoadTestCo = e.Args[3] == "co=bios" ? int.MinValue : int.Parse(e.Args[3].Substring(3));
                if (e.Args.Length >= 5 && int.TryParse(e.Args[4], out int lts)) CurveScope.MainWindow.LoadTestSeconds = lts;
            }
            CurveScope.MainWindow.NoDialogs = true;
        }
        // 動作確認用: --logic-test <出力> <データフォルダ>  (判定ロジックと、前回の記録の「落ちた」処理だけ。負荷はかけない)
        if (e.Args.Length >= 3 && e.Args[0] == "--logic-test")
        {
            Environment.SetEnvironmentVariable("CURVESCOPE_DATA", e.Args[2]);
            CurveScope.MainWindow.LogicTestOut = e.Args[1];
            CurveScope.MainWindow.NoDialogs = true;
        }
        // 動作確認用: --induce-test <出力> <データフォルダ> <コア> <値> <1回の秒数> <全体の秒数>
        //   わざと深い値を1コアだけにかけて (ほかは0)、エラーを検知して0方向へ戻せるかを確かめる
        if (e.Args.Length >= 7 && e.Args[0] == "--induce-test")
        {
            Environment.SetEnvironmentVariable("CURVESCOPE_DATA", e.Args[2]);
            CurveScope.MainWindow.AutoTestSnapshot = e.Args[1];
            CurveScope.MainWindow.InduceCore = int.Parse(e.Args[3]);
            CurveScope.MainWindow.InduceValue = int.Parse(e.Args[4]);
            CurveScope.MainWindow.AutoTestSecondsPerCore = int.Parse(e.Args[5]);
            CurveScope.MainWindow.AutoTestTotalSeconds = int.Parse(e.Args[6]);
            CurveScope.MainWindow.NoDialogs = true;
        }
        // 動作確認用: --autotune-test <画像> <データフォルダ>  (本来の記録には書かない)
        if (e.Args.Length >= 3 && (e.Args[0] == "--autotune-test" || e.Args[0] == "--verify-test"))
        {
            CurveScope.MainWindow.AutoTestVerify = e.Args[0] == "--verify-test";
            Environment.SetEnvironmentVariable("CURVESCOPE_DATA", e.Args[2]);
            CurveScope.MainWindow.AutoTestSnapshot = e.Args[1];
            if (e.Args.Length >= 4 && int.TryParse(e.Args[3], out int pos)) CurveScope.MainWindow.AutoTestPos = pos;
            // 5番目: crash = 25秒後にアプリを異常終了させる (外部テストが一緒に止まるか・次の起動で記録されるかの確認)
            //        数字 = 1コアあたりの秒数 (長時間の確認用。6番目 = 止めるまでの秒数)
            if (e.Args.Length >= 5 && e.Args[4] == "crash") CurveScope.MainWindow.AutoTestCrash = true;
            else if (e.Args.Length >= 5 && int.TryParse(e.Args[4], out int spc)) CurveScope.MainWindow.AutoTestSecondsPerCore = spc;
            if (e.Args.Length >= 6 && int.TryParse(e.Args[5], out int tot)) CurveScope.MainWindow.AutoTestTotalSeconds = tot;
            // start=<value>: begin the tuning self-test with every core at this value instead of the BIOS values (for example start=0)
            foreach (var a in e.Args) if (a.StartsWith("start=") && int.TryParse(a.Substring(6), out int sv)) CurveScope.MainWindow.AutoTestStart = sv;
        }
        base.OnStartup(e);
    }
}
