using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using static CurveScope.L10n;

namespace CurveScope.Engine;

/// <summary>
/// Lets the caller freeze a running test without losing its progress: the engine suspends the process,
/// stops counting test time, and continues when Requested goes back to false.
/// </summary>
public sealed class PauseGate
{
    public volatile bool Requested;      // set by the caller
    public volatile bool Holding;        // the engine has suspended the process
    public double PausedSeconds;         // test time not counted (wall time spent suspended)
}

public sealed class EngineResult
{
    public bool Started;
    public string StartError;
    public long HardErrors;          // 確実にエラーと言える出力
    public long SoftErrors;          // エラーらしいが確実ではない出力 (ログに残すだけ)
    public long Passes;              // 合格の行の数 (Prime95: "Self-test …K passed!" / y-cruncher: "Running …: Passed")
    public bool Finished;            // 最後まで動いた (y-cruncher: "Test Finished" / Prime95: 時間まで動き続けた)
    public bool ExitedEarly;         // 時間前にプロセスが勝手に終わった (落ちた)
    public bool Stalled;             // プロセスはあるのにCPUを使っていない (計算が止まった)
    public bool IterationDone;       // Prime95: 範囲内の FFT サイズを 1 周すべて通過した (untilIteration のとき)
    public int FftSizesPassed;       // Prime95: 通過した FFT サイズの種類数
    public int ExitCode;
    public int Seconds;
    public List<string> Lines = new();
    public List<(string Test, double BitsPerSec)> Speeds = new();   // y-cruncher: テストごとの速度 (性能の確認用)
    public double PausedSeconds;     // time spent suspended by a PauseGate (not counted as test time)
}

/// <summary>
/// 外部の定番ストレステスト (Prime95 / y-cruncher) を、指定した論理CPUだけで動かす。
/// 置き場所: %LOCALAPPDATA%\CurveScope\engines\prime95\prime95.exe, ...\engines\ycruncher\...
/// 出力の読み取りは、実際に動かしたときの出力に合わせてある。
/// </summary>
public static class ExternalEngines
{
    // 履歴の保存先(テスト用に切り替わることがある)とは関係なく、いつも同じ場所
    // 優先: %ProgramData%\CurveScope\engines。
    // %LOCALAPPDATA% はパッケージ版アプリ (MSIX) から書き込むと LocalCache に振り替えられ、
    // 通常起動した CurveScope からは見えないことがあるため、補助扱いにする (この PC で実際に起きた)
    public static string Root
    {
        get
        {
            var shared = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CurveScope", "engines");
            if (Directory.Exists(shared)) return shared;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CurveScope", "engines");
        }
    }
    public static string Prime95Dir => Path.Combine(Root, "prime95");
    public static string Prime95Exe => Path.Combine(Prime95Dir, "prime95.exe");
    public static bool HasPrime95 => File.Exists(Prime95Exe);

    public static string YCruncherExe
    {
        get
        {
            var dir = Path.Combine(Root, "ycruncher");
            if (!Directory.Exists(dir)) return null;
            // Use the binary for this generation directly; otherwise the y-cruncher.exe dispatcher
            string pattern = CpuFeatures.YcAvx512 is string b ? b + "*.exe" : "y-cruncher.exe";
            return Directory.GetFiles(dir, pattern, SearchOption.AllDirectories).FirstOrDefault()
                ?? Directory.GetFiles(dir, "y-cruncher.exe", SearchOption.AllDirectories).FirstOrDefault();
        }
    }
    public static bool HasYCruncher => YCruncherExe != null;

    // Prime95: 実行ファイル内のエラー文言 (実物の文字列を確認済み)
    static readonly Regex P95Error = new(
        @"FATAL ERROR|Hardware failure detected|Possible hardware failure|ILLEGAL SUMOUT|ROUNDOFF > 0\.4|SUM\(INPUTS\) != SUM\(OUTPUTS\)|Rounding was .* expected less than",
        RegexOptions.Compiled);
    static readonly Regex P95Pass = new(@"Self-test (\S+) passed", RegexOptions.Compiled);
    // y-cruncher: 実際の出力は「Running SFTv4: Passed  Test Speed: …」。Passed でない結果の行はエラー
    static readonly Regex YcResult = new(@"^Running (\S+):\s*(.*)$", RegexOptions.Compiled);

    /// <summary>The y-cruncher output lines in this text show an error: a test result other than Passed, or a crash
    /// (the same rule the final count uses)</summary>
    internal static bool YcErrorIn(string text)
    {
        foreach (var raw in Regex.Replace(text, @"\x1b\[[0-9;]*[A-Za-z]", "").Split('\n'))
        {
            var line = raw.Trim();
            var m = YcResult.Match(line);
            if ((m.Success && !m.Groups[2].Value.StartsWith("Passed")) || line.Contains("has crashed")) return true;
        }
        return false;
    }
    static readonly Regex YcSpeed = new(@"Test Speed:\s*([0-9.]+)\s*\*\s*10\^([0-9]+)", RegexOptions.Compiled);
    static readonly Regex YcWords = new(@"\b(error|failed|failure|mismatch|exception)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern bool CreateHardLink(string newFile, string existing, IntPtr sec);

    /// <summary>
    /// 全コア同時用: Prime95 をコアごとに別のフォルダで動かす (設定と結果のファイルが 1 フォルダに 1 つのため)。
    /// 実行ファイルはハードリンク (同じドライブならコピーしない)。どのコアで計算ミスが出たかを、フォルダ = コアで特定できる。
    /// </summary>
    public static List<string> PrepareInstances(int n)
    {
        var dirs = new List<string>();
        foreach (var old in Process.GetProcessesByName("prime95")) { try { old.Kill(true); old.WaitForExit(3000); } catch { } }
        for (int i = 0; i < n; i++)
        {
            string d = Path.Combine(Root, "inst", $"p95_{i}");
            Directory.CreateDirectory(d);
            foreach (var f in Directory.GetFiles(Prime95Dir).Where(f => f.EndsWith(".exe") || f.EndsWith(".dll")))
            {
                string to = Path.Combine(d, Path.GetFileName(f));
                if (File.Exists(to) && new FileInfo(to).Length == new FileInfo(f).Length) continue;
                try { File.Delete(to); } catch { }
                if (!CreateHardLink(to, f, IntPtr.Zero)) File.Copy(f, to, true);
            }
            dirs.Add(d);
        }
        return dirs;
    }

    /// <summary>Prime95 の出力 1 行ずつから、計算ミスの回数を数える (続けて出た複数行は 1 回)。動作確認用</summary>
    public static long CountP95Errors(IEnumerable<string> lines)
    {
        long n = 0; bool last = false;
        foreach (var l in lines) { if (P95Error.IsMatch(l)) { if (!last) n++; last = true; } else last = false; }
        return n;
    }

    static IntPtr Mask(int[] lps) => (IntPtr)lps.Aggregate(0L, (m, lp) => m | (1L << lp));

    /// <summary>必要な外部テストのうち、見つからないもの (空なら全部そろっている)</summary>
    public static List<string> Missing()
    {
        var m = new List<string>();
        if (!HasPrime95) m.Add($"Prime95 ({Prime95Exe})");
        foreach (var b in new[] { CpuFeatures.YcSse }.Concat(CpuFeatures.HasAvx2Fma ? new[] { CpuFeatures.YcAvx2 } : Array.Empty<string>())
                                          .Concat(CpuFeatures.YcAvx512 is string a5 ? new[] { a5 } : Array.Empty<string>()))
            if (FindYcBinary(b) == null) m.Add($"y-cruncher {b} ({Path.Combine(Root, "ycruncher")})");
        return m;
    }

    public static string FindYcBinary(string namePrefix)
    {
        var dir = Path.Combine(Root, "ycruncher");
        if (!Directory.Exists(dir)) return null;
        return Directory.GetFiles(dir, namePrefix + "*.exe", SearchOption.AllDirectories).FirstOrDefault();
    }

    // ---- Job Object: CurveScope が終わったら(落ちた・強制終了された場合も)、起動した外部テストも必ず一緒に終わる
    // (以前は CurveScope が止められると、一時停止中の y-cruncher が残ったままになった)
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern IntPtr CreateJobObject(IntPtr attrs, string name);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JobExtendedLimit info, int size);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct JobBasicLimit
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct IoCounters { public ulong a, b, c, d, e, f; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct JobExtendedLimit
    {
        public JobBasicLimit Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    static readonly Lazy<IntPtr> Job = new(() =>
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        var info = new JobExtendedLimit();
        info.Basic.LimitFlags = 0x2000;   // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        SetInformationJobObject(job, 9, ref info, System.Runtime.InteropServices.Marshal.SizeOf<JobExtendedLimit>());   // 9 = JobObjectExtendedLimitInformation
        return job;   // わざと閉じない: CurveScope のプロセスが終わるとOSが閉じ、そのとき中のプロセスも終わる
    });

    /// <summary>起動した外部テストを、CurveScope と運命共同体にする</summary>
    static void Bind(Process p)
    {
        lock (Mine) Mine.Add(p);
        try { BoundOk = AssignProcessToJobObject(Job.Value, p.Handle); } catch { BoundOk = false; }
    }
    static readonly List<Process> Mine = new();
    public static bool BoundOk { get; private set; }

    /// <summary>このアプリが起動した外部テストをすべて止める (停止・終了・Windowsの終了のとき)</summary>
    public static void KillAll()
    {
        lock (Mine)
        {
            foreach (var p in Mine) { try { if (!p.HasExited) p.Kill(true); } catch { } }
            Mine.Clear();
        }
    }

    /// <summary>
    /// 外部テストが止まっていないかの見張り (CoreCycler も「テストのプロセスがCPUを使っていない」をエラー扱いにしている)。
    /// 一時停止を入れない8秒間 (各10秒の 0〜8秒目) に、CPU時間が1秒も増えなければ「止まっている」。2回続いたら Stalled。
    /// </summary>
    sealed class StallWatch
    {
        TimeSpan _start; bool _armed; int _bad;
        public bool Stalled { get; private set; }
        public void Tick(Process p, int sec)
        {
            try
            {
                if (sec < 20) return;                         // 起動直後は数えない
                if (sec % 10 == 0) { p.Refresh(); _start = p.TotalProcessorTime; _armed = true; }
                else if (sec % 10 == 8 && _armed)
                {
                    p.Refresh();
                    double used = (p.TotalProcessorTime - _start).TotalSeconds;
                    _bad = used < 1.0 ? _bad + 1 : 0;
                    if (_bad >= 2) Stalled = true;
                    _armed = false;
                }
            }
            catch { }
        }
    }

    [System.Runtime.InteropServices.DllImport("ntdll.dll")] static extern int NtSuspendProcess(IntPtr h);
    [System.Runtime.InteropServices.DllImport("ntdll.dll")] static extern int NtResumeProcess(IntPtr h);

    /// <summary>
    /// 負荷を一瞬止めてアイドルとの行き来を作る (CoreCycler の suspendPeriodically と同じ考え)。
    /// アイドル→最高クロックの切り替わりで落ちるコアを拾うため。通常は約10秒ごとに0.5〜1.5秒、頻繁モードは約3秒ごとに0.2〜0.8秒。
    /// </summary>
    static void PauseBriefly(Process p, Random rnd, bool shortPause = false)
    {
        try
        {
            if (p.HasExited) return;
            NtSuspendProcess(p.Handle);
            Thread.Sleep(shortPause ? rnd.Next(200, 800) : rnd.Next(500, 1500));
        }
        catch { }
        finally { try { if (!p.HasExited) NtResumeProcess(p.Handle); } catch { } }
    }

    /// <summary>
    /// Bursty load: suspend and resume the process at random (0.3–2.5 s running, 0.1–1.5 s stopped) until stop() is true.
    /// With one process per core, the number of busy cores and the total current change all the time,
    /// the way a compiler or a game loads the CPU.
    /// </summary>
    static Thread StartBurst(Process p, Func<bool> stop)
    {
        var rnd = new Random(Guid.NewGuid().GetHashCode());   // let initialization errors reach the all-core worker
        var t = new Thread(() =>
        {
            bool Wait(int ms) { for (int k = 0; k < ms / 50; k++) { if (stop()) return false; Thread.Sleep(50); } return !stop(); }
            try
            {
                if (!Wait(3000)) return;                       // let the process start up first
                while (true)
                {
                    if (!Wait(rnd.Next(300, 2500))) return;
                    try { if (p.HasExited) return; NtSuspendProcess(p.Handle); } catch { return; }
                    bool go = Wait(rnd.Next(100, 1500));
                    try { if (!p.HasExited) NtResumeProcess(p.Handle); } catch { }
                    if (!go) return;
                }
            }
            catch { }
        }) { IsBackground = true, Name = "Burst" };
        t.Start();
        return t;
    }

    /// <summary>Suspend the process while the gate is requested. Returns the seconds spent suspended.</summary>
    static double Hold(Process p, PauseGate gate, CancellationToken ct)
    {
        if (gate == null || !gate.Requested) return 0;
        var sw = Stopwatch.StartNew();
        try { if (!p.HasExited) NtSuspendProcess(p.Handle); } catch { }
        gate.Holding = true;
        try { while (gate.Requested && !ct.IsCancellationRequested) Thread.Sleep(200); }
        finally
        {
            try { if (!p.HasExited) NtResumeProcess(p.Handle); } catch { }
            gate.Holding = false;
        }
        double s = sw.Elapsed.TotalSeconds;
        gate.PausedSeconds += s;
        return s;
    }

    /// <summary>
    /// Prime95 のトーチャーテスト (小さいFFT = CPUの中だけで回る = COの不安定が出やすい)。isa: SSE / AVX2 / AVX512。
    /// Prime95 は -W の作業フォルダ指定が効かなかったため、本体と同じフォルダに設定を書く (同時に1つしか動かさない)。
    /// </summary>
    /// threads: 計算スレッド数 (lps に 2 つ渡して threads=1 にすると、1 本のスレッドが 2 つの論理CPUの間を行き来する = CoreCycler の assignBothVirtualCoresForSingleThread)。
    /// suspendEvery: 一時停止の間隔 (秒、0 = 止めない)。untilIteration: 範囲内の FFT サイズを 1 周通過したら終える (seconds は上限)。
    /// dir: Prime95 を動かすフォルダ (null = 本体のフォルダ)。全コア同時のときはコアごとに別のフォルダ (PrepareInstances) で 1 つずつ動かす。
    public static EngineResult RunPrime95(int[] lps, string isa, int seconds, CancellationToken ct, Action<int> onSecond, int minFft = 4, int maxFft = 248,
                                          int suspendEvery = 0, int threads = 0, bool untilIteration = false, string dir = null, PauseGate gate = null,
                                          bool burst = false)
    {
        if (threads <= 0) threads = lps.Length;
        var sizes = new HashSet<string>();
        var r = new EngineResult();
        if (!HasPrime95) { r.StartError = T("Prime95 is not installed"); return r; }
        bool single = dir == null;
        dir ??= Prime95Dir;
        if (single) foreach (var old in Process.GetProcessesByName("prime95")) { try { old.Kill(true); old.WaitForExit(3000); } catch { } }
        string results = Path.Combine(dir, "results.txt");
        try { File.Delete(results); File.Delete(Path.Combine(dir, "prime.log")); } catch { }
        bool avx = isa != "SSE", avx2 = isa is "AVX2" or "AVX512", avx512 = isa == "AVX512";
        // CoreCycler (script-corecycler.ps1) が Prime95 30.10〜30.19 向けに書く設定と同じ内容にする。
        // NumCores = ワーカースレッド数 (書かないとコア数ぶん作る)。TortureHyperthreading は使わない。
        // TortureWeak: 無効にした命令セットのビット (Prime95 cpuid.h: AVX512F 0x100000, FMA3 0x8000, AVX 0x4000) の合計。
        int weak = (avx512 ? 0 : 0x100000) + (avx2 ? 0 : 0x8000) + (avx ? 0 : 0x4000);
        File.WriteAllText(Path.Combine(dir, "prime.txt"), string.Join("\r\n", new[]
        {
            "RollingAverageIsFromV27=1",
            "CpuSupportsSSE=1", "CpuSupportsSSE2=1",
            $"CpuSupportsAVX={(avx ? 1 : 0)}", $"CpuSupportsAVX2={(avx2 ? 1 : 0)}",
            $"CpuSupportsFMA3={(avx2 ? 1 : 0)}", $"CpuSupportsAVX512F={(avx512 ? 1 : 0)}",
            "NumWorkers=1", $"NumCores={threads}", "CoresPerTest=1",
            "TortureHyperthreading=0",
            "TortureMem=0", "TortureTime=1",
            $"MinTortureFFT={minFft}", $"MaxTortureFFT={maxFft}",
            $"TortureWeak={weak}",
            "V24OptionsConverted=1", "V30OptionsConverted=1",
            "ExitOnX=1", "ResultsFileTimestampInterval=0",
            "EnableSetAffinity=0", "EnableSetPriority=0",  // 割り当てと優先度はこちらで決める
            "StressTester=1", "UsePrimenet=0",
            "ErrorCheck=1", "SumInputsErrorCheck=1", ""
        }));

        Process p;
        try
        {
            p = Process.Start(new ProcessStartInfo(Path.Combine(dir, "prime95.exe"), "-t")
            {
                UseShellExecute = false, WorkingDirectory = dir, WindowStyle = ProcessWindowStyle.Minimized
            });
            Bind(p);
            p.ProcessorAffinity = Mask(lps);
            p.PriorityClass = ProcessPriorityClass.High;
            r.Started = true;
        }
        catch (Exception ex) { r.StartError = ex.Message; return r; }
        string aff = "?";
        try { aff = $"self=0x{(long)Process.GetCurrentProcess().ProcessorAffinity:X} prime95=0x{(long)p.ProcessorAffinity:X} job={BoundOk}"; } catch { }

        long readPos = 0;
        bool lastWasError = false;
        void Scan()
        {
            try
            {
                if (!File.Exists(results)) return;
                using var fs = new FileStream(results, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                fs.Seek(readPos, SeekOrigin.Begin);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                string text = sr.ReadToEnd();
                int cut = text.LastIndexOf('\n');            // 書きかけの行は次回に回す
                if (cut < 0) return;
                readPos += Encoding.UTF8.GetByteCount(text.Substring(0, cut + 1));
                foreach (var line in text.Substring(0, cut).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
                {
                    r.Lines.Add(line);
                    Match pm;
                    // 1 回の計算ミスは「FATAL ERROR: Rounding was …」「Hardware failure detected …」のように続けて複数行で出る → 続いた行は 1 回と数える
                    if (P95Error.IsMatch(line)) { if (!lastWasError) r.HardErrors++; lastWasError = true; continue; }
                    lastWasError = false;
                    if ((pm = P95Pass.Match(line)).Success)
                    {
                        r.Passes++;
                        // 同じ FFT サイズがもう一度合格した = 範囲内を 1 周した (Prime95 はサイズを順に回して先頭に戻る)
                        if (!sizes.Add(pm.Groups[1].Value)) r.IterationDone = true;
                        r.FftSizesPassed = sizes.Count;
                    }
                }
            }
            catch { }
        }

        var sw = Stopwatch.StartNew();
        double paused = 0;
        int sec = 0;
        var rnd = new Random();
        var stall = new StallWatch();
        // 計算しているスレッドの数を数える (設定が効かずにワーカーが増えていないかの確認。summary.txt に残す)
        Dictionary<int, TimeSpan> t0 = null; string busy = "?";
        Dictionary<int, TimeSpan> Times() { p.Refresh(); var d = new Dictionary<int, TimeSpan>(); foreach (ProcessThread th in p.Threads) { try { d[th.Id] = th.TotalProcessorTime; } catch { } } return d; }
        using var burstStop = new ManualResetEventSlim(false);
        var burstThread = burst ? StartBurst(p, () => burstStop.IsSet) : null;
        while (sw.Elapsed.TotalSeconds - paused < seconds && !ct.IsCancellationRequested)
        {
            Thread.Sleep(1000);
            if (gate?.Requested == true) { paused += Hold(p, gate, ct); stall = new StallWatch(); if (ct.IsCancellationRequested) break; }
            Scan();
            onSecond?.Invoke(sec++);
            if (p.HasExited) { r.ExitedEarly = true; r.ExitCode = p.ExitCode; break; }
            try
            {
                if (sec == 12) t0 = Times();
                if (sec == 17 && t0 != null)
                {
                    var t1 = Times();
                    busy = t1.Count(kv => t0.TryGetValue(kv.Key, out var a) && (kv.Value - a).TotalSeconds > 1.0).ToString() + "/" + t1.Count;
                }
            }
            catch { }
            if (r.HardErrors > 0) break;   // エラーが出たらそこで止める
            if (!burst) stall.Tick(p, sec);   // a bursty load is suspended on purpose
            if (stall.Stalled) { r.Stalled = true; break; }
            if (untilIteration && r.IterationDone) break;
            if (suspendEvery > 0 && sec % suspendEvery == suspendEvery - 1) PauseBriefly(p, rnd, suspendEvery < 10);
        }
        burstStop.Set();
        try { burstThread?.Join(4000); } catch { }
        r.Seconds = (int)(sw.Elapsed.TotalSeconds - paused);
        r.PausedSeconds = paused;
        r.Finished = !r.ExitedEarly && !r.Stalled && !ct.IsCancellationRequested && r.HardErrors == 0;
        try { if (!p.HasExited) { p.Kill(true); p.WaitForExit(5000); } } catch { }
        Thread.Sleep(300);
        Scan();
        // 回ごとに設定と結果を残す (次の回で上書きされても、あとから確かめられるように)
        try
        {
            string keep = Path.Combine(Root, "work", $"p95_{isa}_{minFft}-{maxFft}K_lp{string.Join("-", lps)}_{DateTime.Now:yyyyMMddHHmmss}");
            Directory.CreateDirectory(keep);
            File.Copy(Path.Combine(dir, "prime.txt"), Path.Combine(keep, "prime.txt"), true);
            if (File.Exists(results)) File.Copy(results, Path.Combine(keep, "results.txt"), true);
            File.WriteAllText(Path.Combine(keep, "summary.txt"),
                $"isa={isa} fft={minFft}-{maxFft}K lps={string.Join(",", lps)} threads={threads} suspendEvery={suspendEvery} seconds={r.Seconds} passes={r.Passes} " +
                $"fftSizes={r.FftSizesPassed} iterationDone={r.IterationDone} errors={r.HardErrors} exitedEarly={r.ExitedEarly} busyThreads={busy} affinity({aff})\r\n");
        }
        catch { }
        return r;
    }

    /// <summary>
    /// y-cruncher のコンポーネント・ストレステスト。設定ファイルで「使う論理CPU」を指定する
    /// (コマンドラインだと16スレッドを作って1コアに詰め込んでしまうことを実機で確認したため)。
    /// キャッシュに収まるテスト中心 (COの不安定が出やすい)。
    /// </summary>
    /// lps の数 = y-cruncher の計算スレッド数 (1 コアの 2 つの論理CPUを渡すと 2 スレッド)。
    /// 各テストの時間 = seconds ÷ テスト数 (CoreCycler の既定は各 60 秒。確認段階ではこれに合わせる)。
    public static EngineResult RunYCruncher(int[] lps, int seconds, CancellationToken ct, Action<int> onSecond, string binary = null, string[] tests = null,
                                            int suspendEvery = 0, PauseGate gate = null, bool burst = false)
    {
        // y-cruncher times its tests with the wall clock, so time spent suspended is lost inside y-cruncher.
        // Make it up afterwards with an extra run of the same tests for the suspended time (so the clean test time is kept).
        var r = RunYCruncherOnce(lps, seconds, ct, onSecond, binary, tests, suspendEvery, gate, 0, burst);
        double owed = r.PausedSeconds;
        int offset = r.Seconds;
        for (int k = 0; k < 3 && owed >= 15 && r.Started && r.HardErrors == 0 && !r.ExitedEarly && !r.Stalled && !ct.IsCancellationRequested; k++)
        {
            var extra = RunYCruncherOnce(lps, (int)Math.Ceiling(owed), ct, onSecond, binary, tests, suspendEvery, gate, offset, burst);
            r.Lines.Add($"(make-up run for {owed:0} s spent paused)");
            r.Lines.AddRange(extra.Lines);
            r.HardErrors += extra.HardErrors; r.SoftErrors += extra.SoftErrors; r.Passes += extra.Passes;
            r.ExitedEarly = extra.ExitedEarly; r.Stalled = extra.Stalled; r.Finished = extra.Finished;
            r.Speeds.AddRange(extra.Speeds);
            r.Seconds += extra.Seconds; offset += extra.Seconds;
            owed = extra.PausedSeconds;
            r.PausedSeconds += extra.PausedSeconds;
            if (!extra.Started) { r.StartError = extra.StartError; break; }
        }
        return r;
    }

    static EngineResult RunYCruncherOnce(int[] lps, int seconds, CancellationToken ct, Action<int> onSecond, string binary, string[] tests,
                                         int suspendEvery, PauseGate gate, int secOffset, bool burst)
    {
        var r = new EngineResult();
        var exe = binary != null ? FindYcBinary(binary) : YCruncherExe;
        if (exe == null) { r.StartError = T("y-cruncher is not installed") + (binary != null ? $" ({binary})" : ""); return r; }
        string work = Path.Combine(Root, "work", $"yc_{binary}_{string.Join("-", lps)}_{DateTime.Now:yyyyMMddHHmmss}");
        Directory.CreateDirectory(work);
        tests ??= new[] { "BKT", "BBP", "SFTv4", "SNT", "SVT" };
        int perTest = Math.Clamp(seconds / tests.Length, 5, 300);
        seconds = perTest * tests.Length;   // 全テストを同じ時間ずつ
        string cfg = Path.Combine(work, "stress.cfg");
        File.WriteAllText(cfg,
            "{\r\n    Action : \"StressTest\"\r\n    StressTest : {\r\n" +
            "        AllocateLocally : \"true\"\r\n" +
            $"        LogicalCores : [{string.Join(" ", lps)}]\r\n" +
            $"        TotalMemory : {256L * 1024 * 1024 * lps.Length}\r\n" +
            $"        SecondsPerTest : {perTest}\r\n" +
            $"        SecondsTotal : {seconds}\r\n" +
            "        StopOnError : \"true\"\r\n" +
            $"        Tests : [{string.Join(" ", tests.Select(t => $"\"{t}\""))}]\r\n" +
            "    }\r\n}\r\n");

        var sb = new StringBuilder();
        Process p;
        try
        {
            var psi = new ProcessStartInfo(exe, $"skip-warnings pause:-2 config \"{cfg}\"")
            {
                UseShellExecute = false, WorkingDirectory = work, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            p = new Process { StartInfo = psi };
            p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
            p.Start();
            Bind(p);
            p.ProcessorAffinity = Mask(lps);
            p.PriorityClass = ProcessPriorityClass.High;
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            r.Started = true;
        }
        catch (Exception ex) { r.StartError = ex.Message; return r; }

        // y-cruncher は SecondsTotal で自分から終わる。少し余裕を見て待つ
        var sw = Stopwatch.StartNew();
        double paused = 0;
        int sec = 0;
        var rnd = new Random();
        var stall = new StallWatch();
        using var burstStop = new ManualResetEventSlim(false);
        var burstThread = burst ? StartBurst(p, () => burstStop.IsSet) : null;
        // the output so far already shows an error: stop here (the run has failed; waiting would only keep the core at a bad value)
        int seen = 0;
        bool ErrorSoFar()
        {
            string add;
            lock (sb) { if (sb.Length <= seen) return false; add = sb.ToString(seen, sb.Length - seen); }
            int end = add.LastIndexOf('\n');
            if (end < 0) return false;   // only complete lines
            seen += end + 1;
            return YcErrorIn(add[..(end + 1)]);
        }
        bool errorStop = false;
        while (!p.HasExited && sw.Elapsed.TotalSeconds - paused < seconds + perTest + 90 && !ct.IsCancellationRequested)
        {
            Thread.Sleep(1000);
            if (ErrorSoFar()) { errorStop = true; break; }
            if (gate?.Requested == true) { paused += Hold(p, gate, ct); stall = new StallWatch(); if (ct.IsCancellationRequested) break; }
            if (sec < seconds) onSecond?.Invoke(sec + secOffset);
            sec++;
            if (suspendEvery > 0 && sec % suspendEvery == suspendEvery - 1) PauseBriefly(p, rnd, suspendEvery < 10);
            if (sec < seconds && !burst) { stall.Tick(p, sec); if (stall.Stalled) { r.Stalled = true; break; } }
        }
        burstStop.Set();
        try { burstThread?.Join(4000); } catch { }
        r.Seconds = (int)Math.Min(sw.Elapsed.TotalSeconds - paused, seconds);
        r.PausedSeconds = paused;
        bool timedOut = !p.HasExited && !ct.IsCancellationRequested && !r.Stalled && !errorStop;   // 自分で止めた場合は異常に数えない
        try { if (!p.HasExited) { p.Kill(true); p.WaitForExit(5000); } } catch { }
        try { r.ExitCode = p.ExitCode; } catch { }
        string all;
        lock (sb) all = Regex.Replace(sb.ToString(), @"\x1b\[[0-9;]*[A-Za-z]", "");
        foreach (var raw in all.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            r.Lines.Add(line);
            var m = YcResult.Match(line);
            if (m.Success)
            {
                if (m.Groups[2].Value.StartsWith("Passed"))
                {
                    r.Passes++;
                    var sm = YcSpeed.Match(m.Groups[2].Value);
                    if (sm.Success) r.Speeds.Add((m.Groups[1].Value, double.Parse(sm.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) * Math.Pow(10, int.Parse(sm.Groups[2].Value))));
                }
                else r.HardErrors++;                       // Passed 以外の結果 = エラー
            }
            else if (line.StartsWith("Test Finished")) r.Finished = true;
            else if (line.Contains("has crashed")) r.HardErrors++;   // "Oops... y-cruncher has crashed." = the core computed garbage (a bad pointer), not an early end
            else if (YcWords.IsMatch(line) && !line.Contains("Stop on Error")) r.SoftErrors++;
        }
        if (!ct.IsCancellationRequested && !r.Finished && r.HardErrors == 0) r.ExitedEarly = true;   // 終わりの合図なしで終わった・止まった
        if (timedOut) r.ExitedEarly = true;
        try
        {
            File.WriteAllText(Path.Combine(work, "output.txt"), all);
            File.WriteAllText(Path.Combine(work, "summary.txt"),
                $"binary={binary} lps={string.Join(",", lps)} perTest={perTest} seconds={r.Seconds} suspendEvery={suspendEvery} passes={r.Passes} errors={r.HardErrors} finished={r.Finished} exitedEarly={r.ExitedEarly}\r\n");
        }
        catch { }
        return r;
    }
}
