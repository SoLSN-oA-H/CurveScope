using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace CurveScope;

/// <summary>
/// Detects that CurveScope was started by a packaged (MSIX) app whose container redirects AppData to a private copy.
/// It walks up the parent processes; for each one under \WindowsApps\ it writes a probe file to AppData\Local\CurveScope and checks
/// whether the file appears in that package's redirected folder (Packages\&lt;family&gt;\LocalCache\Local\CurveScope). Only an actual
/// redirection counts, so a packaged terminal that does not redirect does not block CurveScope.
/// </summary>
public static class Containment
{
    public static string RedirectedBy()
    {
        try
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string dir = Path.Combine(local, "CurveScope");
            foreach (string path in AncestorPaths())
            {
                int i = path.IndexOf(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase);
                if (i < 0) continue;
                string pkg = path.Substring(i + 13).Split('\\')[0];          // Name_Version_Arch__PublisherId
                int us = pkg.IndexOf('_'), dus = pkg.LastIndexOf("__", StringComparison.Ordinal);
                if (us <= 0 || dus < us) continue;
                string family = pkg[..us] + "_" + pkg[(dus + 2)..];
                string cache = Path.Combine(local, "Packages", family, "LocalCache", "Local");
                if (!Directory.Exists(cache)) continue;
                Directory.CreateDirectory(dir);
                string name = ".probe-" + Guid.NewGuid().ToString("N");
                string probe = Path.Combine(dir, name);
                File.WriteAllText(probe, "probe");
                bool redirected = File.Exists(Path.Combine(cache, "CurveScope", name));
                try { File.Delete(probe); } catch { }
                if (redirected) return pkg[..us];
            }
        }
        catch { }
        return null;
    }

    static IEnumerable<string> AncestorPaths()
    {
        var parent = new Dictionary<int, int>();
        IntPtr snap = CreateToolhelp32Snapshot(2, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) yield break;
        try
        {
            var pe = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            if (Process32FirstW(snap, ref pe))
                do parent[(int)pe.th32ProcessID] = (int)pe.th32ParentProcessID; while (Process32NextW(snap, ref pe));
        }
        finally { CloseHandle(snap); }
        int pid = Environment.ProcessId;
        for (int n = 0; n < 12 && parent.TryGetValue(pid, out int pp) && pp > 0 && pp != pid; n++)
        {
            pid = pp;
            string p = ImagePath(pid);
            if (p != null) yield return p;
        }
    }

    static string ImagePath(int pid)
    {
        IntPtr h = OpenProcess(0x1000, false, pid);   // PROCESS_QUERY_LIMITED_INFORMATION
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024); int len = sb.Capacity;
            return QueryFullProcessImageNameW(h, 0, sb, ref len) ? sb.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr h, ref PROCESSENTRY32 e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr h, ref PROCESSENTRY32 e);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(IntPtr h, int flags, StringBuilder name, ref int size);
}
