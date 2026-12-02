using System.Diagnostics;
using System.Runtime.InteropServices;

using static CurveScope.L10n;

namespace CurveScope.Sensors;

/// <summary>
/// 論理CPUごとの使用率 (Windows の NtQuerySystemInformation: SystemProcessorPerformanceInformation)。
/// テスト中に「テストが使っていない論理CPU」がどれだけ使われているか = ほかのアプリの負荷、を見るために使う。
/// </summary>
public sealed class CpuLoad
{
    [StructLayout(LayoutKind.Sequential)]
    struct Perf { public long Idle, Kernel, User, Dpc, Interrupt; public uint InterruptCount; uint _pad; }

    [DllImport("ntdll.dll")] static extern int NtQuerySystemInformation(int cls, [Out] Perf[] info, int len, out int ret);

    readonly int _n = CurveScope.Engine.CpuFeatures.LogicalCount;
    Perf[] _prev;

    Perf[] Read()
    {
        var a = new Perf[_n];
        return NtQuerySystemInformation(8, a, Marshal.SizeOf<Perf>() * _n, out _) == 0 ? a : null;
    }

    /// <summary>前回呼んでからの、論理CPUごとの使用率 (0〜1)。初回・失敗時は null</summary>
    public double[] Sample()
    {
        var now = Read();
        if (now == null) return null;
        var prev = _prev; _prev = now;
        if (prev == null) return null;
        var r = new double[_n];
        for (int i = 0; i < _n; i++)
        {
            long total = (now[i].Kernel - prev[i].Kernel) + (now[i].User - prev[i].User);   // Kernel には Idle が含まれる
            long idle = now[i].Idle - prev[i].Idle;
            r[i] = total <= 0 ? 0 : Math.Clamp(1.0 - (double)idle / total, 0, 1);
        }
        return r;
    }

    /// <summary>指定した論理CPU以外の使用率の合計 (論理CPU何個分か)</summary>
    public static double OthersBusy(double[] u, ICollection<int> exclude)
    {
        if (u == null) return 0;
        double s = 0;
        for (int i = 0; i < u.Length; i++) if (!exclude.Contains(i)) s += u[i];
        return s;
    }

    /// <summary>テスト用のプロセスと自分自身 (数えない)</summary>
    public static bool IsOwn(Process p, int self) =>
        p.Id == self || p.Id == 0 || p.ProcessName is "Idle" or "prime95" || p.ProcessName.StartsWith("y-cruncher") ||
        p.ProcessName.Contains("-ZN") || p.ProcessName.Contains("-P4P");

    /// <summary>いま CPU を多く使っているプロセス (自分とテスト用のプロセスを除く)。2 秒間の CPU 時間の増え方で決める</summary>
    public static string TopProcesses(int take = 2)
    {
        var m = new ProcLoad(); m.Sample(); Thread.Sleep(2000);
        return m.Sample().Describe(take);
    }
}

/// <summary>
/// ほかのアプリの CPU 使用量を、プロセスごとの CPU 時間の増え方で測る (論理CPU 何個分か)。
/// 自分自身・テスト用のプロセス・カーネルの割り込み処理は数えないので、「ほかのアプリが実際に使った量」だけになる。
/// </summary>
public sealed class ProcLoad
{
    readonly int _self = Environment.ProcessId;
    Dictionary<int, (string name, TimeSpan t)> _prev;
    DateTime _prevAt;

    public sealed record Reading(double Total, List<(string Name, double Lp)> Top)
    {
        /// <summary>例: "CrossDeviceService.exe 1.20 個分、webwallpaper64.exe 0.30 個分"。目立つものがなければ null</summary>
        public string Describe(int take = 2)
        {
            var t = Top.Where(x => x.Lp >= 0.1).Take(take).Select(x => $"{x.Name}.exe {x.Lp:0.00}").ToList();
            return t.Count > 0 ? string.Join(", ", t) : null;
        }
    }

    /// <summary>前回呼んでからの使用量。初回は Total=0</summary>
    public Reading Sample()
    {
        var now = new Dictionary<int, (string, TimeSpan)>();
        foreach (var p in Process.GetProcesses())
        {
            try { if (!CpuLoad.IsOwn(p, _self)) now[p.Id] = (p.ProcessName, p.TotalProcessorTime); } catch { }
            finally { p.Dispose(); }
        }
        var at = DateTime.UtcNow;
        var prev = _prev; var prevAt = _prevAt;
        _prev = now; _prevAt = at;
        if (prev == null) return new Reading(0, new());
        double sec = Math.Max(0.2, (at - prevAt).TotalSeconds);
        var by = new Dictionary<string, double>();
        foreach (var (id, (name, t)) in now)
            if (prev.TryGetValue(id, out var a) && a.name == name)
            {
                double lp = Math.Max(0, (t - a.t).TotalSeconds) / sec;
                by[name] = by.GetValueOrDefault(name) + lp;   // 同じ名前のプロセス (ブラウザのタブなど) はまとめる
            }
        return new Reading(by.Values.Sum(), by.OrderByDescending(x => x.Value).Select(x => (x.Key, x.Value)).ToList());
    }
}

/// <summary>
/// 一時停止の判定に使う、ほかのアプリの CPU 使用量の移動平均。2 秒ごとに測る。
/// </summary>
public sealed class LoadMeter
{
    public const int IntervalMs = 2000;
    readonly int _window;
    readonly ProcLoad _p = new();
    readonly Queue<ProcLoad.Reading> _q = new();
    /// <param name="seconds">平均を取る長さ (秒)</param>
    public LoadMeter(int seconds) { _window = Math.Max(1, seconds * 1000 / IntervalMs); _p.Sample(); }
    public int Seconds => _window * IntervalMs / 1000;

    /// <summary>2 秒待って測る。戻り値: 直近の平均 (まだ平均の長さに達していなければ null)</summary>
    public double? Next()
    {
        Thread.Sleep(IntervalMs);
        _q.Enqueue(_p.Sample());
        while (_q.Count > _window) _q.Dequeue();
        return _q.Count == _window ? _q.Average(r => r.Total) : null;
    }

    /// <summary>内訳。例: "msedge.exe 0.36、CrossDeviceService.exe 0.15、その他 0.79"</summary>
    public string Breakdown(int take = 3)
    {
        if (_q.Count == 0) return "";
        var by = new Dictionary<string, double>();
        foreach (var r in _q) foreach (var (n, lp) in r.Top) by[n] = by.GetValueOrDefault(n) + lp / _q.Count;
        double total = by.Values.Sum();
        var top = by.OrderByDescending(x => x.Value).Take(take).Where(x => x.Value >= 0.05).ToList();
        var parts = top.Select(x => $"{x.Key}.exe {x.Value:0.00}").ToList();
        double rest = total - top.Sum(x => x.Value);
        if (rest >= 0.05) parts.Add(T("other {0:0.00}", rest));
        return string.Join(", ", parts);
    }
}
