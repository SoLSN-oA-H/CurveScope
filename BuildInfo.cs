using System;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace CurveScope;

/// <summary>When a build was made, read from its version (3.0.0+bYYYYMMDDHHmm)</summary>
public static class BuildInfo
{
    static DateTime? Parse(string v)
    {
        var m = Regex.Match(v ?? "", @"\+b(\d{12})");
        return m.Success && DateTime.TryParseExact(m.Groups[1].Value, "yyyyMMddHHmm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;
    }

    /// <summary>This build</summary>
    public static DateTime? Current { get; } =
        Parse(Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    public static string Version { get; } =
        (Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "").Split('+')[0];

    /// <summary>The build time of another CurveScope.exe (null = not a CurveScope build that carries one)</summary>
    public static DateTime? Of(string file)
    {
        try { return Parse(FileVersionInfo.GetVersionInfo(file).ProductVersion); } catch { return null; }
    }
}
