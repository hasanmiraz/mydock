// MyDock for Windows: the cable link needs Google's USB tool (adb, part of Android's "platform tools"). Google's own signed
// files are inside this exe (adb/adb.zip, put there by the build; adb-version.txt says which) and are unpacked into
// %LOCALAPPDATA%\MyDock\platform-tools, for MyDock alone: nothing is installed system-wide and PATH is left alone.
// When Android Studio is on the PC its adb is used instead, so the two share one adb server.

using System.Diagnostics;
using System.IO.Compression;

namespace MyDock.Win;

public static class PlatformTools
{
    public static readonly string Dir = K.P("platform-tools");
    static readonly string own = Path.Combine(Dir, "adb.exe"), stamp = Path.Combine(Dir, "version.txt");
    static readonly object gate = new();
    static bool current; // the unpacked copy is the one inside this exe

    /// adb.exe: Android Studio's, MyDock's own copy, or (a build without one) the one on PATH
    public static string? Find()
    {
        var c = new List<string> { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools", "adb.exe") };
        foreach (var v in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
            if (Environment.GetEnvironmentVariable(v) is { Length: > 0 } sdk) c.Add(Path.Combine(sdk, "platform-tools", "adb.exe"));
        if (c.FirstOrDefault(File.Exists) is string studio) return studio;
        if (Own() is string mine) return mine;
        c.Clear();
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try { c.Add(Path.Combine(d.Trim('"'), "adb.exe")); } catch { }
        }
        return c.FirstOrDefault(File.Exists);
    }

    /// MyDock's own copy, unpacked when it is missing or this exe brings another version.
    static string? Own()
    {
        lock (gate)
        {
            bool here = File.Exists(own);
            if (here && current) return own;
            var version = Res.Text("adb/version.txt")?.Trim();
            using var zip = Res.Open("adb/adb.zip");
            if (version == null || zip == null) return here ? own : null;
            try
            {
                if (here && File.Exists(stamp) && File.ReadAllText(stamp).Trim() == version) { current = true; return own; }
                var stage = Dir + ".new";
                if (Directory.Exists(stage)) Directory.Delete(stage, true);
                Directory.CreateDirectory(stage);
                using (var z = new ZipArchive(zip))
                    foreach (var e in z.Entries) e.ExtractToFile(Path.Combine(stage, Path.GetFileName(e.Name)), true);
                File.WriteAllText(Path.Combine(stage, "version.txt"), version);
                Remove();
                Directory.Move(stage, Dir);
                current = true;
                Log.W("adb: unpacked " + version.Split(' ')[0]);
                return own;
            }
            catch (Exception e)
            {
                Log.W("adb: could not unpack: " + e.Message);
                return File.Exists(own) ? own : null; // an older copy still does
            }
        }
    }

    /// Stops MyDock's own adb (its server keeps running, and keeps its files in use) and deletes the copy.
    public static void Remove()
    {
        if (!Directory.Exists(Dir)) return;
        foreach (var p in Process.GetProcessesByName("adb"))
        {
            try { if (string.Equals(p.MainModule?.FileName, own, StringComparison.OrdinalIgnoreCase)) { p.Kill(); p.WaitForExit(5000); } }
            catch { } // someone else's, or already gone
            finally { p.Dispose(); }
        }
        for (int i = 0; ; i++)
        {
            try { Directory.Delete(Dir, true); return; }
            catch (Exception e) when (i < 10 && e is IOException or UnauthorizedAccessException) { Thread.Sleep(200); }
        }
    }
}
