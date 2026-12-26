using System.Diagnostics;

using static CurveScope.L10n;

namespace CurveScope.Sensors;

public sealed class CpuLoad
{
    /// <summary>テスト用のプロセスと自分自身 (数えない)</summary>
    public static bool IsOwn(Process p, int self) =>
        p.Id == self || p.Id == 0 || p.ProcessName is "Idle" or "prime95" || p.ProcessName.StartsWith("y-cruncher") ||
        p.ProcessName.Contains("-ZN") || p.ProcessName.Contains("-P4P");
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

    public sealed record Reading(double Total, List<(string Name, double Lp)> Top);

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
