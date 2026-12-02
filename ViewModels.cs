using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace CurveScope;

public abstract class Notify : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler PropertyChanged;
    protected void Set<T>(ref T field, T value, [CallerMemberName] string name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>コアのカード1枚</summary>
public sealed class CoreVM : Notify
{
    public int Index { get; init; }
    public string Name => $"Core {Index}";

    string _bios = "—", _value = "—", _state = "", _hours = "", _detail = "", _live = "", _run = "", _rec = "";
    Brush _border = Brushes.Transparent, _sbg = Palette.MutedBg, _sfg = Palette.Muted;
    double _prog;

    public string BiosText { get => _bios; set => Set(ref _bios, value); }
    public string ValueText { get => _value; set => Set(ref _value, value); }
    public string StateText { get => _state; set => Set(ref _state, value); }
    public string HoursText { get => _hours; set => Set(ref _hours, value); }
    public string DetailText { get => _detail; set => Set(ref _detail, value); }
    public string LiveText { get => _live; set => Set(ref _live, value); }
    public string RunText { get => _run; set => Set(ref _run, value); }
    public string RecText { get => _rec; set => Set(ref _rec, value); }
    string _co = "";
    /// <summary>The Curve Optimizer value applied to this core right now (shown while a run is active)</summary>
    public string CoText { get => _co; set => Set(ref _co, value); }
    public double ItemProgress { get => _prog; set => Set(ref _prog, value); }
    public Brush CardBorder { get => _border; set => Set(ref _border, value); }
    public Brush StateBg { get => _sbg; set => Set(ref _sbg, value); }
    public Brush StateFg { get => _sfg; set => Set(ref _sfg, value); }
}

/// <summary>Colours for states in code (light or dark, from the theme)</summary>
public static class Palette
{
    // the theme's colours (light or dark); the old coloured chip backgrounds are not used in the plain Windows look
    public static Brush Accent => Theme.Accent;
    public static Brush Accent2 => Theme.Accent2;
    public static Brush Good => Theme.Good;
    public static Brush Warn => Theme.Warn;
    public static Brush Bad => Theme.Bad;
    public static Brush Info => Theme.Info;
    public static Brush Muted => Theme.Muted;
    public static Brush AccentBg => Brushes.Transparent;
    public static Brush GoodBg => Brushes.Transparent;
    public static Brush WarnBg => Brushes.Transparent;
    public static Brush BadBg => Brushes.Transparent;
    public static Brush InfoBg => Brushes.Transparent;
    public static Brush MutedBg => Brushes.Transparent;
}
