using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using CurveScope.Model;
using static CurveScope.L10n;

namespace CurveScope;

public partial class SettingsWindow : Window
{
    public Settings Result { get; private set; }

    public SettingsWindow(Settings s)
    {
        InitializeComponent();
        Theme.TitleBar(this);
        Select(TimeSeg, s.SearchSeconds.ToString());
        Select(MarginSeg, s.Margin.ToString());
        Select(HuntSeg, s.HuntForever ? "1" : "0");
        Select(IdleSeg, s.IdleMinutes.ToString());
        Select(DepthSeg, s.Depth ?? "Thorough");
        AutoVerify.IsChecked = s.AutoVerify;
        PauseOnLoad.IsChecked = s.PauseOnOtherLoad;
        Notify.IsChecked = s.Notify;
        NotifyLoad.IsChecked = s.NotifyOtherLoad;
        Tray.IsChecked = s.TrayOnMinimize;
        AutoResume.IsChecked = s.AutoResume;
        DataPath.Text = Store.Folder;
        Notify.Checked += (_, _) => NotifyLoad.IsEnabled = true;
        Notify.Unchecked += (_, _) => NotifyLoad.IsEnabled = false;
        NotifyLoad.IsEnabled = s.Notify;
        foreach (var (code, name) in Languages)
            LangSeg.Children.Add(new RadioButton { Style = (Style)FindResource("Seg"), GroupName = "lang", Content = code == "auto" ? T("System default") : name, Tag = code });
        Select(LangSeg, s.Language ?? "auto");
        RefreshInstall();
    }

    static void Select(Panel p, string value)
    {
        var rb = p.Children.OfType<RadioButton>().FirstOrDefault(r => r.Tag?.ToString() == value) ?? p.Children.OfType<RadioButton>().First();
        rb.IsChecked = true;
    }

    static string Value(Panel p) => p.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string;
    static int Value(Panel p, int fallback) => int.TryParse(Value(p), out var v) ? v : fallback;

    void RefreshInstall()
    {
        bool inst = false, watch = false;
        try { inst = Launcher.Installed; watch = Launcher.WatchRegistered; } catch { }
        InstallState.Text = inst ? T("Installed ({0}). Start CurveScope from the desktop or Start menu shortcut and no prompt appears.", Launcher.InstallDir) : T("Not installed");
        InstallBtn.Content = inst ? T("Reinstall (copy this version)") : T("Install");
        UninstallBtn.IsEnabled = inst || watch;
        WatchLogon.IsChecked = watch;
    }

    void Install_Click(object sender, RoutedEventArgs e)
    {
        try { MessageBox.Show(this, Launcher.Install(WatchLogon.IsChecked == true), "CurveScope", MessageBoxButton.OK, MessageBoxImage.Information); }
        catch (Exception ex) { MessageBox.Show(this, T("Could not install.") + "\n\n" + ex.Message, "CurveScope", MessageBoxButton.OK, MessageBoxImage.Warning); }
        RefreshInstall();
    }

    void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, T("Remove the no-prompt start-up?\n(The tasks and shortcuts are deleted. Your records are kept.)"), "CurveScope",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try { MessageBox.Show(this, Launcher.Uninstall(), "CurveScope", MessageBoxButton.OK, MessageBoxImage.Information); }
        catch (Exception ex) { MessageBox.Show(this, T("Could not uninstall.") + "\n\n" + ex.Message, "CurveScope", MessageBoxButton.OK, MessageBoxImage.Warning); }
        RefreshInstall();
    }

    void WatchLogon_Click(object sender, RoutedEventArgs e)
    {
        try { Launcher.SetWatch(WatchLogon.IsChecked == true); }
        catch (Exception ex) { MessageBox.Show(this, T("Could not change this setting.") + "\n\n" + ex.Message, "CurveScope", MessageBoxButton.OK, MessageBoxImage.Warning); }
        RefreshInstall();
    }

    void OpenData_Click(object sender, RoutedEventArgs e)
    {
        try { System.IO.Directory.CreateDirectory(Store.Folder); Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Store.Folder}\"") { UseShellExecute = true }); } catch { }
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        Result = new Settings
        {
            SearchSeconds = Value(TimeSeg, 60),
            Margin = Value(MarginSeg, 0),
            HuntForever = Value(HuntSeg, 0) == 1,
            IdleMinutes = Value(IdleSeg, 30),
            Depth = Value(DepthSeg) ?? "Thorough",
            AutoVerify = AutoVerify.IsChecked == true,
            PauseOnOtherLoad = PauseOnLoad.IsChecked == true,
            Notify = Notify.IsChecked == true,
            NotifyOtherLoad = NotifyLoad.IsChecked == true,
            TrayOnMinimize = Tray.IsChecked == true,
            AutoResume = AutoResume.IsChecked == true,
            Language = Value(LangSeg) ?? "auto"
        };
        DialogResult = true;
    }
}
