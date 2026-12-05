using System.Diagnostics;
using System.IO;
using System.Security;

using static CurveScope.L10n;

namespace CurveScope;

/// <summary>
/// 管理者の確認 (UAC) なしで起動できるようにする。
///  1. CurveScope を C:\Program Files\CurveScope にコピー (管理者しか書き換えられない場所 = ほかのプログラムが exe を差し替えて管理者権限を得られない)
///  2. タスク スケジューラに「最上位の特権で実行」するタスクを登録 (実行時間の上限なし)
///  3. そのタスクを起動するショートカットをデスクトップとスタート メニューに作る
/// 任意で、サインイン時に通知領域で起動して見守るタスクも登録する。
/// </summary>
public static class Launcher
{
    public const string TaskName = "CurveScope";
    public const string WatchTask = "CurveScope Watch";
    public static string InstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CurveScope");
    public static string InstalledExe => Path.Combine(InstallDir, "CurveScope.exe");
    static string Desktop => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "CurveScope.lnk");
    static string StartMenu => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "CurveScope.lnk");

    public static bool Installed => File.Exists(InstalledExe) && TaskExists(TaskName);
    public static bool WatchRegistered => TaskExists(WatchTask);
    public const string BootTask = "CurveScope Boot";
    public static bool BootRegistered => TaskExists(BootTask);

    static int Schtasks(string args, out string output)
    {
        var psi = new ProcessStartInfo("schtasks.exe", args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = Process.Start(psi);
        output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(15000);
        return p.ExitCode;
    }

    static bool TaskExists(string name) { try { return Schtasks($"/Query /TN \"{name}\"", out _) == 0; } catch { return false; } }

    /// <param name="atBoot">runs at startup, before anyone signs in ("whether the user is signed in or not", S4U: no password is stored;
    /// it runs without a window in the background and only when a run was interrupted by a crash)</param>
    static string TaskXml(string exe, string args, bool atLogon, bool atBoot = false)
    {
        string user = SecurityElement.Escape(System.Security.Principal.WindowsIdentity.GetCurrent().Name);
        string trigger = atBoot ? "<Triggers><BootTrigger><Enabled>true</Enabled><Delay>PT20S</Delay></BootTrigger></Triggers>"
                       : atLogon ? $"<Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId><Delay>PT30S</Delay></LogonTrigger></Triggers>" : "<Triggers/>";
        string logonType = atBoot ? "S4U" : "InteractiveToken";
        return $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo><Description>Starts CurveScope (Curve Optimizer tuning) without a UAC prompt.</Description></RegistrationInfo>
  {trigger}
  <Principals><Principal id=""Author""><UserId>{user}</UserId><LogonType>{logonType}</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>false</StartWhenAvailable>
    <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>4</Priority>
  </Settings>
  <Actions Context=""Author""><Exec><Command>{SecurityElement.Escape(exe)}</Command>{(args.Length > 0 ? $"<Arguments>{SecurityElement.Escape(args)}</Arguments>" : "")}<WorkingDirectory>{SecurityElement.Escape(Path.GetDirectoryName(exe))}</WorkingDirectory></Exec></Actions>
</Task>";
    }

    static void Register(string name, string xml)
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"curvescope_task_{Guid.NewGuid():N}.xml");
        File.WriteAllText(tmp, xml, System.Text.Encoding.Unicode);
        try
        {
            if (Schtasks($"/Create /TN \"{name}\" /XML \"{tmp}\" /F", out var o) != 0) throw new Exception(T("Could not register the task: {0}", o.Trim()));
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    static void Shortcut(string path, string exe)
    {
        var t = Type.GetTypeFromProgID("WScript.Shell") ?? throw new Exception(T("Cannot create shortcuts (WScript.Shell is missing)"));
        dynamic shell = Activator.CreateInstance(t);
        dynamic lnk = shell.CreateShortcut(path);
        lnk.TargetPath = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
        lnk.Arguments = $"/Run /TN \"{TaskName}\"";
        lnk.IconLocation = exe + ",0";
        lnk.WindowStyle = 7;   // 最小化 (一瞬出る画面を目立たせない)
        lnk.Description = T("CurveScope (no UAC prompt)");
        lnk.Save();
    }

    /// <summary>登録する。戻り値は結果の説明</summary>
    public static string Install(bool watchAtLogon)
    {
        string src = Environment.ProcessPath;
        string srcDir = Path.GetDirectoryName(src);
        Directory.CreateDirectory(InstallDir);
        if (!string.Equals(Path.GetFullPath(srcDir).TrimEnd('\\'), Path.GetFullPath(InstallDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            // A released CurveScope is one exe, usually started from Downloads: copy that exe only, never the folder's other files.
            // A build folder (CurveScope.dll beside the exe) also needs its libraries and runtime settings.
            var files = new List<string> { src };
            if (File.Exists(Path.Combine(srcDir, "CurveScope.dll")))
                files.AddRange(Directory.GetFiles(srcDir).Where(f => f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                    || (Path.GetFileName(f).StartsWith("CurveScope.", StringComparison.OrdinalIgnoreCase) && f.EndsWith(".json", StringComparison.OrdinalIgnoreCase))));
            foreach (var f in files)
                File.Copy(f, Path.Combine(InstallDir, f == src ? "CurveScope.exe" : Path.GetFileName(f)), true);
        }
        Register(TaskName, TaskXml(InstalledExe, "", false));
        SetWatch(watchAtLogon);
        Shortcut(Desktop, InstalledExe);
        Directory.CreateDirectory(Path.GetDirectoryName(StartMenu));
        Shortcut(StartMenu, InstalledExe);
        return T("Installed.\n\n- App: {0}\n- Task: \"{1}\" (run with highest privileges)\n- Shortcuts: \"CurveScope\" on the desktop and in the Start menu\n\nFrom now on, start CurveScope from these shortcuts and no UAC prompt appears.\n(The window open now runs from the original location. After updating CurveScope, press Install again to copy the new version.)", InstallDir, TaskName);
    }

    /// <summary>
    /// The shortcuts and the sign-in task start the installed copy. When a newer CurveScope is started from somewhere else
    /// (a download, a new build), it replaces the installed copy; otherwise the update would never be the version that runs.
    /// Returns a note for the log (null = nothing to do).
    /// </summary>
    public static string UpdateInstalled(out bool updated)
    {
        updated = false;
        string me = Environment.ProcessPath, old = null;
        try
        {
            if (me == null || !File.Exists(InstalledExe)) return null;
            if (string.Equals(Path.GetFullPath(me), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase)) return null;
            var a = new FileInfo(me); var b = new FileInfo(InstalledExe);
            static Version Ver(string f) { try { return Version.Parse(System.Diagnostics.FileVersionInfo.GetVersionInfo(f).FileVersion ?? "0.0"); } catch { return new Version(0, 0); } }
            var va = Ver(me); var vb = Ver(InstalledExe);
            if (va < vb || (va == vb && a.LastWriteTimeUtc <= b.LastWriteTimeUtc)) return null;   // never replace a newer copy with an older one
            if (a.Length == b.Length && File.ReadAllBytes(me).AsSpan().SequenceEqual(File.ReadAllBytes(InstalledExe))) return null;
            // the installed copy may be running: a running exe can be renamed, not overwritten
            old = Path.Combine(InstallDir, "CurveScope.previous.exe");
            try { if (File.Exists(old)) File.Delete(old); } catch { old = Path.Combine(InstallDir, $"CurveScope.previous-{DateTime.Now:yyyyMMddHHmmss}.exe"); }
            File.Move(InstalledExe, old);
            File.Copy(me, InstalledExe);
            File.SetLastWriteTimeUtc(InstalledExe, a.LastWriteTimeUtc);
            updated = true;
            return T("The installed copy ({0}) was updated to this version. The shortcuts and the sign-in start use it from now on.", InstallDir);
        }
        catch (Exception ex)
        {
            try { if (old != null && !File.Exists(InstalledExe) && File.Exists(old)) File.Move(old, InstalledExe); } catch { }   // never leave the shortcuts without an exe
            return T("The installed copy ({0}) could not be updated: {1}", InstallDir, ex.Message);
        }
    }

    /// <summary>Replace the installed copy with <paramref name="src"/> (the running exe is renamed, a running exe cannot be overwritten).
    /// null = done, otherwise the reason it failed (the old copy is put back).</summary>
    public static string ReplaceInstalled(string src)
    {
        string old = null;
        try
        {
            if (!File.Exists(InstalledExe)) return T("CurveScope is not installed in {0}.", InstallDir);
            if (string.Equals(Path.GetFullPath(src), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase)) return null;
            old = Path.Combine(InstallDir, "CurveScope.previous.exe");
            try { if (File.Exists(old)) File.Delete(old); } catch { old = Path.Combine(InstallDir, $"CurveScope.previous-{DateTime.Now:yyyyMMddHHmmss}.exe"); }
            File.Move(InstalledExe, old);
            File.Copy(src, InstalledExe);
            File.SetLastWriteTimeUtc(InstalledExe, File.GetLastWriteTimeUtc(src));
            return null;
        }
        catch (Exception ex)
        {
            try { if (old != null && !File.Exists(InstalledExe) && File.Exists(old)) File.Move(old, InstalledExe); } catch { }
            return ex.Message;
        }
    }

    /// <summary>Start the installed copy after an update. A window opened from the shortcut is the task's running instance, and the task
    /// ignores a new start while that instance runs (MultipleInstancesPolicy IgnoreNew), so the restart never came. This process is
    /// already elevated, so it starts the new version directly (the child is elevated too); the task is only the fallback.</summary>
    public static bool StartInstalled()
    {
        if (Sensors.CpuSensors.IsAdmin && File.Exists(InstalledExe))
            try { using var p = Process.Start(new ProcessStartInfo(InstalledExe) { UseShellExecute = true, WorkingDirectory = InstallDir }); return p != null; } catch { }
        return RunInstalled();
    }

    /// <summary>Start the installed copy through the task (no UAC prompt); false = no task</summary>
    public static bool RunInstalled()
    {
        try { return TaskExists(TaskName) && Schtasks($"/Run /TN \"{TaskName}\"", out _) == 0; } catch { return false; }
    }

    public static void SetWatch(bool on)
    {
        // The tasks run with the highest privileges, the boot task before anyone signs in. They must start the copy in Program Files,
        // which only administrators can change: an exe in Downloads or a build folder can be replaced by any program the user runs,
        // and that program would then start elevated at the next boot without a UAC prompt. Not installed yet → install first
        // (Install copies CurveScope there and comes back here).
        if (on && !File.Exists(InstalledExe)) { Install(true); return; }
        string exe = InstalledExe;
        if (on)
        {
            Register(WatchTask, TaskXml(exe, "--minimized", true));
            Register(BootTask, TaskXml(exe, "--background", false, atBoot: true));   // continues a crashed run at the lock screen
        }
        else foreach (var n in new[] { WatchTask, BootTask })
            if (TaskExists(n) && Schtasks($"/Delete /TN \"{n}\" /F", out var o) != 0) throw new Exception(T("Could not delete the task: {0}", o.Trim()));
    }

    public static string Uninstall()
    {
        foreach (var n in new[] { TaskName, WatchTask, BootTask }) if (TaskExists(n)) Schtasks($"/Delete /TN \"{n}\" /F", out _);
        foreach (var l in new[] { Desktop, StartMenu }) { try { File.Delete(l); } catch { } }
        string note = "";
        bool runningFromInstall = Environment.ProcessPath?.StartsWith(InstallDir, StringComparison.OrdinalIgnoreCase) == true;
        if (!runningFromInstall) { try { Directory.Delete(InstallDir, true); } catch { note = "\n" + T("({0} could not be deleted)", InstallDir); } }
        else note = "\n" + T("(CurveScope is running from {0}, so that folder was kept)", InstallDir);
        return T("Uninstalled (the tasks and shortcuts were removed). Your records are kept.") + note;
    }
}
