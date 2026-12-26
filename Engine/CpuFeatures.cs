using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace CurveScope.Engine;

/// <summary>
/// What the CPU is and what it supports. Decides which test binaries to use, the Curve Optimizer range,
/// and how APIC IDs (used by WHEA events) map to logical processors.
/// </summary>
public static class CpuFeatures
{
    public static bool HasAvx2Fma => Avx2.IsSupported && Fma.IsSupported;
    public static bool HasAvx512 => Avx512F.IsSupported;

    static readonly Lazy<(int Family, int Model)> Fm = new(() =>
    {
        if (!X86Base.IsSupported) return (0, 0);
        var (eax, _, _, _) = X86Base.CpuId(1, 0);
        int baseFamily = (eax >> 8) & 0xF, baseModel = (eax >> 4) & 0xF;
        int family = baseFamily == 0xF ? baseFamily + ((eax >> 20) & 0xFF) : baseFamily;
        int model = baseFamily == 0xF ? baseModel | (((eax >> 16) & 0xF) << 4) : baseModel;
        return (family, model);
    });
    public static int Family => Fm.Value.Family;
    public static int Model => Fm.Value.Model;

    static readonly Lazy<bool> Amd = new(() =>
    {
        if (!X86Base.IsSupported) return false;
        var (_, ebx, ecx, edx) = X86Base.CpuId(0, 0);
        return ebx == 0x68747541 && edx == 0x69746E65 && ecx == 0x444D4163;   // "AuthenticAMD"
    });
    public static bool IsAmd => Amd.Value;

    /// <summary>Zen 5 = family 1Ah, Zen 3/4 = 19h (Zen 4 has AVX-512), Zen 2 = 17h model ≥ 30h</summary>
    public static string Generation => !IsAmd ? "non-AMD" : Family switch
    {
        0x1A => "Zen 5",
        0x19 => HasAvx512 ? "Zen 4" : "Zen 3",
        0x17 => Model >= 0x30 ? "Zen 2" : "Zen / Zen+",
        _ => $"family {Family:X}h"
    };

    /// <summary>Per-core Curve Optimizer exists from Zen 3. Ryzen 9000 (Zen 5) accepts down to -50, Zen 3 / Zen 4 to -30.</summary>
    public static bool HasCurveOptimizer => IsAmd && Family >= 0x19;
    public static int CoFloor => Family >= 0x1A ? -50 : -30;

    /// <summary>y-cruncher binary for the heaviest (AVX-512) load: 24-ZN5 on Zen 5, 22-ZN4 on Zen 4. null = no AVX-512.</summary>
    public static string YcAvx512 => !HasAvx512 ? null : Family >= 0x1A ? "24-ZN5" : "22-ZN4";
    public const string YcAvx2 = "19-ZN2", YcSse = "04-P4P";

    // ---- APIC ID of every logical processor (run CPUID on each one)
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] static extern UIntPtr SetThreadAffinityMask(IntPtr thread, UIntPtr mask);
    [DllImport("kernel32.dll")] static extern bool GetProcessAffinityMask(IntPtr process, out UIntPtr processMask, out UIntPtr systemMask);
    [DllImport("kernel32.dll")] static extern uint GetCurrentProcessorNumber();

    /// <summary>Logical CPUs in the system. Environment.ProcessorCount counts only the ones this process may use, which is
    /// fewer when another app limits the process (an affinity tool).</summary>
    public static int LogicalCount
    {
        get
        {
            try
            {
                using var self = System.Diagnostics.Process.GetCurrentProcess();
                if (GetProcessAffinityMask(self.Handle, out _, out var sm) && (ulong)sm != 0)
                    return Math.Max(Environment.ProcessorCount, 64 - System.Numerics.BitOperations.LeadingZeroCount((ulong)sm));
            }
            catch { }
            return Environment.ProcessorCount;
        }
    }

    /// <summary>logical processor → x2APIC ID (CPUID 0Bh EDX, falling back to the 8-bit ID in CPUID 1). Missing entries = unknown.</summary>
    // A thread can only move to a logical CPU the process may use: when another app has limited the process (an affinity tool),
    // the process is widened to every logical CPU for the measurement and put back afterwards. Without that, the CPUs outside
    // the limit had no entry and a WHEA error on them could not be pinned on a core.
    public static Dictionary<int, int> ApicIds(int logicalProcessors)
    {
        var map = new Dictionary<int, int>();
        if (!X86Base.IsSupported) return map;
        void ReadIds()
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            IntPtr before = IntPtr.Zero;
            void Widen()   // the other app may put its limit back at any time: widen again before each logical CPU
            {
                try
                {
                    if (GetProcessAffinityMask(self.Handle, out var pm, out var sm) && pm != sm)
                    {
                        if (before == IntPtr.Zero) before = (IntPtr)(long)(ulong)pm;
                        self.ProcessorAffinity = (IntPtr)(long)(ulong)sm;
                    }
                }
                catch { }
            }
            try
            {
                for (int attempt = 0; attempt < 3; attempt++, Thread.Sleep(50))
                for (int lp = 0; lp < Math.Min(64, logicalProcessors); lp++)
                {
                    lock (map) if (map.ContainsKey(lp)) continue;
                    try
                    {
                        Widen();
                        if (SetThreadAffinityMask(GetCurrentThread(), (UIntPtr)(1UL << lp)) == UIntPtr.Zero) continue;
                        Thread.Sleep(1);   // make sure we were moved
                        if (GetCurrentProcessorNumber() != lp) continue;   // not (or no longer) on that logical CPU: the ID would be another's
                        var (maxLeaf, _, _, _) = X86Base.CpuId(0, 0);
                        int apic = maxLeaf >= 0xB ? X86Base.CpuId(0xB, 0).Edx : (X86Base.CpuId(1, 0).Ebx >> 24) & 0xFF;
                        if (GetCurrentProcessorNumber() != lp) continue;
                        lock (map) map[lp] = apic;
                    }
                    catch { }
                }
            }
            finally { try { if (before != IntPtr.Zero) self.ProcessorAffinity = before; } catch { } }
        }
        var t = new Thread(() =>
        {
            try { ReadIds(); } catch { }   // report any missing IDs as unknown, not as another CPU's ID
        }) { IsBackground = true };
        t.Start();
        t.Join(5000);
        lock (map) return new Dictionary<int, int>(map);   // a copy: the thread may still be running after a timeout
    }

    /// <summary>Bits of the APIC ID used for the SMT thread (CPUID 0Bh level 0 shift). 0 when SMT is not present.</summary>
    public static int SmtShift()
    {
        if (!X86Base.IsSupported) return 1;
        var (maxLeaf, _, _, _) = X86Base.CpuId(0, 0);
        if (maxLeaf < 0xB) return 1;
        return X86Base.CpuId(0xB, 0).Eax & 0x1F;
    }
}
