using ZenStates.Core;
using static CurveScope.L10n;

namespace CurveScope.Engine;

/// <summary>
/// Reads and writes per-core Curve Optimizer values through the SMU (ZenStates-Core + the PawnIO driver).
/// - Writes are temporary: a reboot (or a crash) brings back the BIOS values.
/// - Every write is read back; a mismatch is treated as failure and the caller stops.
/// - Core → SMU mask: the firmware core map (APOB) when available, otherwise the APIC ID layout
///   (bits above the SMT bit = physical core; 8 core slots per CCD on Zen 3/4/5).
/// </summary>
public sealed class CoController : IDisposable
{
    Cpu _cpu;
    readonly object _lock = new();
    uint[] _masks = Array.Empty<uint>();
    public bool Available { get; private set; }
    public bool Verified { get; private set; }   // generation that has been validated end-to-end
    public string Status { get; private set; } = T("Not initialized");
    public string CodeName { get; private set; } = "";
    public int MinCo { get; private set; } = -30;
    public IReadOnlyList<uint> Masks => _masks;
    public const int MaxCo = 30;

    /// <param name="cores">physical cores in Windows order</param>
    /// <param name="apic">logical processor → APIC ID (for the fallback mapping)</param>
    /// <summary>MSRC001_0074 CPU Watchdog Timer, low 32 bits (read only; bit 0 = enabled in AMD's register reference). null = cannot read</summary>
    public uint? ReadCpuWatchdog()
    {
        if (_cpu == null) return null;
        uint eax = 0, edx = 0;
        try { return _cpu.ReadMsr(0xC0010074, ref eax, ref edx) ? eax : null; } catch { return null; }
    }

    public bool Open(IReadOnlyList<PhysicalCore> cores, IReadOnlyDictionary<int, int> apic)
    {
        try
        {
            if (!CpuFeatures.HasCurveOptimizer)
            {
                Status = T("This CPU ({0}) has no per-core Curve Optimizer (Ryzen 5000 or newer is required)", CpuFeatures.Generation);
                return false;
            }
            _cpu = new Cpu();
            CodeName = _cpu.info.codeName.ToString();
            MinCo = CpuFeatures.CoFloor;
            int shift = CpuFeatures.SmtShift();
            _masks = new uint[cores.Count];
            for (int i = 0; i < cores.Count; i++)
            {
                uint? m = null;
                try { m = _cpu.MakeCoreMaskForLogicalCore(i); } catch { }
                if (m == null && apic.TryGetValue(cores[i].FirstLp, out int a))
                {
                    int phys = a >> shift;
                    m = _cpu.MakeCoreMask((uint)(phys & 7), (uint)(phys >> 3), 0);
                }
                m ??= _cpu.MakeCoreMask((uint)(i % 8), (uint)(i / 8), 0);
                _masks[i] = m.Value;
            }
            if (_masks.Distinct().Count() != _masks.Length)
            {
                Status = T("Could not map the cores of this CPU ({0}) safely", CodeName);
                return false;
            }
            // Probe: read every core, then write core 0's current value back and read it again (changes nothing)
            var now = new int?[cores.Count];
            for (int i = 0; i < cores.Count; i++) now[i] = Read(i);
            if (now.Any(v => v == null))
            {
                Status = T("Curve Optimizer values cannot be read on this CPU ({0})", CodeName);
                return false;
            }
            Available = true;
            if (!Set(0, now[0].Value, out var rb) || rb != now[0])
            {
                Available = false;
                Status = T("Curve Optimizer values cannot be written on this CPU ({0})", CodeName);
                return false;
            }
            Verified = _cpu.info.codeName == Cpu.CodeName.GraniteRidge;
            Status = Verified ? T("Read/write OK ({0})", CodeName) : T("Read/write OK ({0}, experimental)", CodeName);
            return true;
        }
        catch (Exception ex)
        {
            Status = T("Cannot access Curve Optimizer: {0}", ex.Message);
            Available = false;
            return false;
        }
    }

    int? Read(int core)
    {
        lock (_lock)
        {
            try
            {
                uint? v = _cpu.GetPsmMarginSingleCore(_masks[core]);
                return v == null ? null : (short)(v.Value & 0xFFFF);
            }
            catch { return null; }
        }
    }

    /// <summary>Current value, or null if it cannot be read</summary>
    public int? Get(int core) => Available && core < _masks.Length ? Read(core) : null;

    /// <summary>Write and read back. False if the write failed or the read-back differs.</summary>
    public bool Set(int core, int value, out int? readBack)
    {
        readBack = null;
        if (!Available || core >= _masks.Length || value < MinCo || value > MaxCo) return false;
        lock (_lock)
        {
            try
            {
                bool ok = false;
                for (int attempt = 0; attempt < 3 && !ok; attempt++)   // the SMU occasionally refuses; retry (CoreCycler does the same)
                {
                    ok = _cpu.SetPsmMarginSingleCore(_masks[core], value);
                    if (!ok) Thread.Sleep(50);
                }
                uint? v = _cpu.GetPsmMarginSingleCore(_masks[core]);
                readBack = v == null ? null : (short)(v.Value & 0xFFFF);
                return ok && readBack == value;
            }
            catch { return false; }
        }
    }

    public int?[] GetAll(int coreCount) => Enumerable.Range(0, coreCount).Select(Get).ToArray();

    public void Dispose()
    {
        try { _cpu?.Dispose(); } catch { }
        Available = false;
    }
}
