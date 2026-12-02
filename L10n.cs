using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Markup;

namespace CurveScope;

/// <summary>
/// UI text. The source text is English and doubles as the lookup key (gettext style), so the code stays readable
/// and a missing translation simply falls back to English. Translations live in Lang/&lt;code&gt;.json (embedded),
/// each a flat { "English text": "translated text" } map. Placeholders use string.Format syntax ({0}, {1:0.0}).
/// </summary>
public static class L10n
{
    public static readonly (string Code, string Name)[] Languages =
    {
        ("auto", "System default"), ("en", "English"), ("ja", "日本語"), ("zh", "简体中文"), ("ko", "한국어")
    };

    static Dictionary<string, string> _map = new();
    public static string Lang { get; private set; } = "en";

    public static void Init(string preference)
    {
        Lang = preference is null or "" or "auto" ? FromCulture(CultureInfo.CurrentUICulture) : preference;
        _map = Lang == "en" ? new() : LoadMap(Lang);
    }

    static string FromCulture(CultureInfo c) => c.TwoLetterISOLanguageName switch { "ja" => "ja", "zh" => "zh", "ko" => "ko", _ => "en" };

    public static Dictionary<string, string> LoadMap(string code)
    {
        try
        {
            using var s = typeof(L10n).Assembly.GetManifestResourceStream($"CurveScope.Lang.{code}.json");
            if (s == null) return new();
            return JsonSerializer.Deserialize<Dictionary<string, string>>(s) ?? new();
        }
        catch { return new(); }
    }

    /// <summary>Translate (no placeholders)</summary>
    public static string T(string en) => _map.TryGetValue(en, out var t) && !string.IsNullOrEmpty(t) ? t : en;

    /// <summary>Translate and fill placeholders. Numbers are formatted with the invariant culture (decimal point = ".")</summary>
    public static string T(string en, params object[] args)
    {
        try { return string.Format(CultureInfo.InvariantCulture, T(en), args); }
        catch (FormatException) { return string.Format(CultureInfo.InvariantCulture, en, args); }   // a broken translation never breaks the app
    }

    /// <summary>Font stack per language (WPF picks the first installed family that has the glyphs)</summary>
    public static string FontFamily => Lang switch
    {
        "ja" => "Segoe UI Variable Text, Yu Gothic UI, Meiryo UI, Segoe UI",
        "zh" => "Segoe UI Variable Text, Microsoft YaHei UI, Microsoft YaHei, Segoe UI",
        "ko" => "Segoe UI Variable Text, Malgun Gothic, Segoe UI",
        _ => "Segoe UI Variable Text, Segoe UI"
    };
}

/// <summary>XAML: Text="{l:Tr 'Start tuning'}"</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TrExtension : MarkupExtension
{
    public TrExtension() { }
    public TrExtension(string key) => Key = key;
    [ConstructorArgument("key")] public string Key { get; set; }

    /// <summary>On a dependency property: a binding that is re-read when the language changes. Anywhere else: the text.</summary>
    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var target = serviceProvider?.GetService(typeof(IProvideValueTarget)) as IProvideValueTarget;
        if (target?.TargetProperty is System.Windows.DependencyProperty && target.TargetObject is System.Windows.DependencyObject)
        {
            var b = new System.Windows.Data.Binding(nameof(LiveText.Version))
            {
                Source = LiveText.Instance, Mode = System.Windows.Data.BindingMode.OneWay,
                Converter = LiveText.Converter, ConverterParameter = Key ?? ""
            };
            return b.ProvideValue(serviceProvider);
        }
        return L10n.T(Key ?? "");
    }
}

/// <summary>Raises a change when the language switches, so every {l:Tr} text in the windows is translated again</summary>
public sealed class LiveText : System.ComponentModel.INotifyPropertyChanged
{
    public static LiveText Instance { get; } = new();
    public static System.Windows.Data.IValueConverter Converter { get; } = new TrConverter();
    public int Version { get; private set; }
    public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
    public void Changed() { Version++; PropertyChanged?.Invoke(this, new(nameof(Version))); }

    sealed class TrConverter : System.Windows.Data.IValueConverter
    {
        public object Convert(object value, Type t, object parameter, CultureInfo c) => L10n.T(parameter as string ?? "");
        public object ConvertBack(object value, Type t, object parameter, CultureInfo c) => throw new NotSupportedException();
    }
}
