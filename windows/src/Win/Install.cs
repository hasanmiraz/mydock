// MyDock for Windows: putting itself in place. The downloaded MyDock.exe copies itself to
// %LOCALAPPDATA%\Programs\MyDock (no administrator needed, nothing system-wide), adds a Start menu shortcut and an entry
// in Settings > Apps (to remove it), turns on start at sign-in the first time, and starts that copy. Running a newer
// download again replaces the copy (the running MyDock is asked to quit first). Settings and paired phones live in
// %LOCALAPPDATA%\MyDock and are kept.

using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace MyDock.Win;

public static class Install
{
    public static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "MyDock");
    public static readonly string Exe = Path.Combine(Dir, "MyDock.exe");
    static readonly string shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "MyDock.lnk");
    const string runKey = @"Software\Microsoft\Windows\CurrentVersion\Run", uninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\MyDock";

    public static bool IsInstalled => string.Equals(Path.GetFullPath(Environment.ProcessPath ?? ""), Exe, StringComparison.OrdinalIgnoreCase);

    public static bool RunsAtSignIn
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(runKey); return k?.GetValue("MyDock") is string; }
    }
    public static void SetRunAtSignIn(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(runKey);
            if (on) k.SetValue("MyDock", $"\"{Exe}\""); else k.DeleteValue("MyDock", false);
            Log.W("start at sign-in: " + (on ? "on" : "off"));
        }
        catch (Exception e) { Log.W("start at sign-in: " + e.Message); }
    }

    /// The running MyDock is asked to quit; true once it has (or none was running).
    static bool StopRunning()
    {
        try
        {
            using var quit = EventWaitHandle.OpenExisting(@"Local\MyDock.Quit");
            quit.Set();
        }
        catch (WaitHandleCannotBeOpenedException) { return true; }
        catch { }
        using var m = new Mutex(false, @"Local\MyDock.Running");
        try { if (!m.WaitOne(TimeSpan.FromSeconds(15))) return false; }
        catch (AbandonedMutexException) { }
        m.ReleaseMutex();
        return true;
    }

    public static bool Run()
    {
        var me = Environment.ProcessPath!;
        bool fresh = !File.Exists(Exe);
        try
        {
            if (!StopRunning())
            {
                N.MessageBox(IntPtr.Zero, "MyDock is running and did not quit. Quit it from its icon in the notification area, then open this file again.", "MyDock", 0x30);
                return false;
            }
            Directory.CreateDirectory(Dir);
            for (int i = 0; ; i++)
            {
                try { File.Copy(me, Exe, true); break; }
                catch (IOException) when (i < 20) { Thread.Sleep(250); } // the old copy is still closing
            }
            MakeShortcut();
            Register();
            if (fresh) SetRunAtSignIn(true);
            Process.Start(new ProcessStartInfo(Exe, "--customise") { UseShellExecute = false, WorkingDirectory = Dir });
            return true;
        }
        catch (Exception e)
        {
            N.MessageBox(IntPtr.Zero, "MyDock could not be installed:\n" + e.Message, "MyDock", 0x10);
            return false;
        }
    }

    static void MakeShortcut()
    {
        var link = N.Com<IShellLinkW>(new Guid("00021401-0000-0000-C000-000000000046"));
        if (link == null) return;
        try
        {
            link.SetPath(Exe);
            link.SetWorkingDirectory(Dir);
            link.SetDescription("Your phone as a panel for this PC");
            link.SetIconLocation(Exe, 0);
            ((IPersistFile)link).Save(shortcut, true);
        }
        finally { Marshal.ReleaseComObject(link); }
    }

    static void Register()
    {
        using var k = Registry.CurrentUser.CreateSubKey(uninstallKey);
        k.SetValue("DisplayName", "MyDock");
        k.SetValue("DisplayVersion", K.Version);
        k.SetValue("Publisher", "MyDock");
        k.SetValue("DisplayIcon", Exe + ",0");
        k.SetValue("InstallLocation", Dir);
        k.SetValue("UninstallString", $"\"{Exe}\" --uninstall");
        k.SetValue("QuietUninstallString", $"\"{Exe}\" --uninstall --quiet");
        k.SetValue("NoModify", 1, RegistryValueKind.DWord);
        k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        k.SetValue("EstimatedSize", (int)(new FileInfo(Exe).Length / 1024), RegistryValueKind.DWord);
    }

    public static bool Uninstall(bool quiet)
    {
        if (!quiet && N.MessageBox(IntPtr.Zero, $"Remove MyDock from this PC?\n\nYour settings and paired phones stay in {K.DataDir} (delete that folder too if you want them gone).",
                "MyDock", 0x21 /* OK/Cancel, question */) != 1) return false;
        StopRunning();
        SetRunAtSignIn(false);
        try { PlatformTools.Remove(); } catch { } // a program, not a setting
        try { File.Delete(shortcut); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(uninstallKey, false); } catch { }
        // this exe may be the one being removed: a hidden command deletes it a moment after MyDock has exited
        try
        {
            Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c ping -n 3 127.0.0.1 >nul & del /f /q \"{Exe}\" & rmdir \"{Dir}\"")
                { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath() });
        }
        catch { }
        return true;
    }
}
