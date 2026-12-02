using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace CurveScope;

/// <summary>
/// Light or dark, following Windows' app mode (Settings → Personalization → Colors). App.xaml holds the light colours;
/// Apply changes the same brushes to the dark ones before any window opens, so every style picks them up.
/// CURVESCOPE_THEME=light|dark overrides it (screenshots, testing).
/// </summary>
public static class Theme
{
    public static bool Dark { get; private set; }

    static readonly (string Key, string Color)[] DarkColors =
    {
        ("Bg", "#202020"), ("Header", "#202020"), ("Panel", "#202020"), ("Card", "#2D2D2D"), ("Input", "#2D2D2D"),
        ("Line", "#555555"), ("Text", "#E6E6E6"), ("MutedBrush", "#A0A0A0"), ("Accent", "#4CA0E0"), ("Accent2", "#6CB4FF"),
        ("AccentSoft", "#1F3A55"), ("Good", "#50C878"), ("Warn", "#F0AA3C"), ("Bad", "#FF6E6E"), ("Info", "#6CB4FF"),
        ("AccentGrad", "#3CB043"), ("ButtonBack", "#373737"), ("ButtonBorder", "#555555"), ("ButtonHover", "#464646"),
        ("ButtonHoverBorder", "#7A7A7A"), ("ButtonPressed", "#555555"), ("TabBack", "#2B2B2B"), ("Link", "#6CB4FF"),
        ("ScrollThumb", "#5A5A5A"), ("ScrollThumbHover", "#787878"), ("Tick", "#E6E6E6"),
    };

    public static void Apply(ResourceDictionary r)
    {
        string forced = Environment.GetEnvironmentVariable("CURVESCOPE_THEME");
        Dark = forced == "dark" || (forced != "light" && WindowsIsDark());
        if (!Dark) return;
        foreach (var (key, hex) in DarkColors)
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            if (r[key] is SolidColorBrush b && !b.IsFrozen) b.Color = c;
            else r[key] = new SolidColorBrush(c);
        }
    }

    static bool WindowsIsDark()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>Dark title bar in dark mode (attribute 20 from Windows 10 20H1, 19 before)</summary>
    public static void TitleBar(Window w)
    {
        void set()
        {
            var h = new WindowInteropHelper(w).Handle;
            int on = Dark ? 1 : 0;
            try { if (DwmSetWindowAttribute(h, 20, ref on, 4) != 0) DwmSetWindowAttribute(h, 19, ref on, 4); } catch { }
        }
        if (new WindowInteropHelper(w).Handle != IntPtr.Zero) set(); else w.SourceInitialized += (_, _) => set();
    }

    static Brush R(string key) => (Brush)Application.Current.Resources[key];
    public static Brush Good => R("Good");
    public static Brush Bad => R("Bad");
    public static Brush Warn => R("Warn");
    public static Brush Info => R("Info");
    public static Brush Accent => R("Accent");
    public static Brush Accent2 => R("Accent2");
    public static Brush Muted => R("MutedBrush");
    public static Brush Text => R("Text");
}
