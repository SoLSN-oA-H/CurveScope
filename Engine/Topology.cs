using System.Runtime.InteropServices;

namespace CurveScope.Engine;

public sealed class PhysicalCore
{
    public int Index;
    public int[] LogicalProcessors = Array.Empty<int>();
    public int FirstLp => LogicalProcessors.Length > 0 ? LogicalProcessors[0] : Index;
}

/// <summary>Windowsから「どの論理CPUがどの物理コアか」を取得する。</summary>
public static class Topology
{
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetLogicalProcessorInformationEx(int relationship, IntPtr buffer, ref uint length);

    public static List<PhysicalCore> GetCores()
    {
        var list = new List<PhysicalCore>();
        try
        {
            uint len = 0;
            GetLogicalProcessorInformationEx(0, IntPtr.Zero, ref len);
            IntPtr buf = Marshal.AllocHGlobal((int)len);
            try
            {
                if (GetLogicalProcessorInformationEx(0, buf, ref len))
                {
                    int off = 0;
                    while (off < len)
                    {
                        IntPtr p = buf + off;
                        int rel = Marshal.ReadInt32(p, 0);
                        int size = Marshal.ReadInt32(p, 4);
                        if (rel == 0)
                        {
                            ushort groupCount = (ushort)Marshal.ReadInt16(p, 30);
                            var lps = new List<int>();
                            for (int g = 0; g < groupCount; g++)
                            {
                                ulong mask = (ulong)Marshal.ReadInt64(p, 32 + g * 16);
                                ushort group = (ushort)Marshal.ReadInt16(p, 40 + g * 16);
                                if (group != 0) continue;
                                for (int b = 0; b < 64; b++) if ((mask & (1UL << b)) != 0) lps.Add(b);
                            }
                            if (lps.Count > 0) list.Add(new PhysicalCore { Index = list.Count, LogicalProcessors = lps.ToArray() });
                        }
                        if (size <= 0) break;
                        off += size;
                    }
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { list.Clear(); }

        if (list.Count == 0)
        {
            int n = Environment.ProcessorCount;
            int cores = Math.Max(1, n / 2);
            for (int i = 0; i < cores; i++) list.Add(new PhysicalCore { Index = i, LogicalProcessors = new[] { i * 2, i * 2 + 1 } });
        }
        return list;
    }

    public static string CpuName()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return (k?.GetValue("ProcessorNameString") as string)?.Trim() ?? "CPU";
        }
        catch { return "CPU"; }
    }
}
