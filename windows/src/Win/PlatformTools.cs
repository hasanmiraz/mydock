// MyDock for Windows: the cable link needs Google's USB tool (adb, part of Android's "platform tools"). MyDock uses one
// that is already on the PC (Android Studio's, or one on PATH); if there is none, the tray menu offers to fetch it from
// Google, only when the person picks that and agrees to Google's terms. It goes in %LOCALAPPDATA%\MyDock\platform-tools,
// for MyDock alone (nothing is installed system-wide, PATH is left alone).

using System.IO.Compression;

namespace MyDock.Win;

public static class PlatformTools
{
    const string url = "https://dl.google.com/android/repository/platform-tools-latest-windows.zip";
    const string terms = "https://developer.android.com/studio/releases/platform-tools";
    public static readonly string Dir = K.P("platform-tools");
    public static bool Busy { get; private set; }

    /// adb.exe: MyDock's own copy, Android Studio's, or one on PATH
    public static string? Find()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var c = new List<string> { Path.Combine(Dir, "adb.exe"), Path.Combine(local, "Android", "Sdk", "platform-tools", "adb.exe") };
        foreach (var v in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
            if (Environment.GetEnvironmentVariable(v) is { Length: > 0 } sdk) c.Add(Path.Combine(sdk, "platform-tools", "adb.exe"));
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try { c.Add(Path.Combine(d.Trim('"'), "adb.exe")); } catch { }
        }
        return c.FirstOrDefault(File.Exists);
    }

    /// Asks, then fetches and unpacks Google's platform tools; done() runs on the main loop when adb is in place.
    public static void Get(Action done)
    {
        if (Busy) return;
        var a = N.MessageBox(IntPtr.Zero,
            "The cable link uses Google's USB tool for Android (adb). MyDock can fetch it from Google now (about 7 MB) and keep it in its own folder.\n\n" +
            "By fetching it you agree to Google's terms for the Android SDK Platform-Tools:\n" + terms + "\n\nFetch it now?",
            "MyDock", 0x24 /* Yes/No, question */ | 0x10000 /* foreground */);
        if (a != 6) return;
        Busy = true;
        Log.W("adb: fetching Google's platform tools");
        Main.Background(() =>
        {
            string? err = null;
            var tmp = Path.Combine(K.DataDir, "platform-tools.zip");
            try
            {
                using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) })
                {
                    http.DefaultRequestHeaders.UserAgent.ParseAdd("MyDock/1");
                    using var r = http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                    r.EnsureSuccessStatusCode();
                    using var f = File.Create(tmp);
                    r.Content.CopyToAsync(f).GetAwaiter().GetResult();
                }
                var stage = Dir + ".new";
                if (Directory.Exists(stage)) Directory.Delete(stage, true);
                Directory.CreateDirectory(stage);
                using (var z = ZipFile.OpenRead(tmp))
                {
                    foreach (var e in z.Entries)
                    {
                        // only the files adb needs, by name (nothing from the archive chooses where it goes)
                        var name = e.Name;
                        if (e.FullName != "platform-tools/" + name) continue;
                        if (name is not ("adb.exe" or "AdbWinApi.dll" or "AdbWinUsbApi.dll" or "NOTICE.txt" or "source.properties")) continue;
                        e.ExtractToFile(Path.Combine(stage, name), true);
                    }
                }
                if (!File.Exists(Path.Combine(stage, "adb.exe"))) throw new IOException("adb.exe was not in Google's archive");
                if (Directory.Exists(Dir)) Directory.Delete(Dir, true);
                Directory.Move(stage, Dir);
            }
            catch (Exception e) { err = e.Message; }
            finally { try { File.Delete(tmp); } catch { } }
            Main.Post(() =>
            {
                Busy = false;
                if (err != null)
                {
                    Log.W("adb: could not fetch the platform tools: " + err);
                    N.MessageBox(IntPtr.Zero, "MyDock could not fetch Google's USB tool:\n" + err, "MyDock", 0x30);
                    return;
                }
                Log.W("adb: platform tools in " + Util.Tilde(Dir));
                done();
            });
        });
    }
}
