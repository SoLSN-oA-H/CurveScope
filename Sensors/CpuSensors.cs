using System.Security.Principal;
using System.Text.RegularExpressions;
using LibreHardwareMonitor.Hardware;

using static CurveScope.L10n;

namespace CurveScope.Sensors;

public sealed class CpuSnapshot
{
    public double[] ReqMHz;      // そのコアがいま動こうとしているクロック (目標クロック)
    public double[] EffMHz;      // 実効クロック (APERF/MPERF 系、更新間隔の平均)
    public double[] CorePowerW;
    public double Tctl = double.NaN, Ccd = double.NaN, PackageW = double.NaN;
}

/// <summary>
/// PawnIOドライバ経由でCPUのセンサーを読む (LibreHardwareMonitorLib)。管理者権限が必要。
/// </summary>
public sealed class CpuSensors : IDisposable
{
    Computer _pc;
    IHardware _cpu;
    readonly Dictionary<int, ISensor> _req = new(), _eff = new(), _pwr = new();
    ISensor _tctl, _ccd, _pkg;
    readonly object _lock = new();

    public bool Available { get; private set; }
    public string Status { get; private set; } = T("Not initialized");

    public static bool IsAdmin
    {
        get { try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); } catch { return false; } }
    }

    static readonly Regex ReCore = new(@"^Core #(\d+)$");
    static readonly Regex ReEff = new(@"^Core #(\d+) \(Effective\)$");
    static readonly Regex RePwr = new(@"^Core #(\d+) \(SMU\)$");

    public bool Open(int coreCount)
    {
        if (!IsAdmin) { Status = T("Sensors need administrator rights"); return false; }
        try
        {
            _pc = new Computer { IsCpuEnabled = true };
            _pc.Open();
            _cpu = _pc.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
            if (_cpu == null) { Status = T("No CPU found"); return false; }
            _cpu.Update();
            foreach (var s in _cpu.Sensors)
            {
                Match m;
                if (s.SensorType == SensorType.Clock && (m = ReCore.Match(s.Name)).Success) _req[int.Parse(m.Groups[1].Value) - 1] = s;
                else if (s.SensorType == SensorType.Clock && (m = ReEff.Match(s.Name)).Success) _eff[int.Parse(m.Groups[1].Value) - 1] = s;
                else if (s.SensorType == SensorType.Power && (m = RePwr.Match(s.Name)).Success) _pwr[int.Parse(m.Groups[1].Value) - 1] = s;
                else if (s.SensorType == SensorType.Temperature && s.Name.StartsWith("Core (Tctl")) _tctl = s;
                else if (s.SensorType == SensorType.Temperature && s.Name.StartsWith("CCD1")) _ccd = s;
                else if (s.SensorType == SensorType.Power && s.Name == "Package") _pkg = s;
            }
            Thread.Sleep(300);
            _cpu.Update();
            bool clocksOk = _req.Count >= coreCount && _req.Values.Any(s => s.Value is > 100);
            bool tempOk = _tctl?.Value is > 1;
            Available = clocksOk;
            Status = clocksOk
                ? T("Connected (PawnIO)") + (tempOk ? "" : " · " + T("no temperature"))
                : T("Clocks cannot be read. Make sure the PawnIO driver is installed");
            return Available;
        }
        catch (Exception ex)
        {
            Status = T("Sensors could not start: {0}", ex.Message);
            Available = false;
            return false;
        }
    }

    public CpuSnapshot Read(int coreCount)
    {
        if (!Available) return null;
        lock (_lock)
        {
            try
            {
                _cpu.Update();
                var s = new CpuSnapshot { ReqMHz = new double[coreCount], EffMHz = new double[coreCount], CorePowerW = new double[coreCount] };
                for (int i = 0; i < coreCount; i++)
                {
                    s.ReqMHz[i] = _req.TryGetValue(i, out var a) ? a.Value ?? double.NaN : double.NaN;
                    s.EffMHz[i] = _eff.TryGetValue(i, out var b) ? b.Value ?? double.NaN : double.NaN;
                    s.CorePowerW[i] = _pwr.TryGetValue(i, out var c) ? c.Value ?? double.NaN : double.NaN;
                }
                s.Tctl = _tctl?.Value ?? double.NaN;
                s.Ccd = _ccd?.Value ?? double.NaN;
                s.PackageW = _pkg?.Value ?? double.NaN;
                return s;
            }
            catch { return null; }
        }
    }

    public void Dispose()
    {
        try { _pc?.Close(); } catch { }
        Available = false;
    }
}
