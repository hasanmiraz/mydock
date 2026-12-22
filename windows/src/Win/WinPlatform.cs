// MyDock for Windows: what Windows adds to the core (src/Core): Running apps, Clipboard, Media, the lock state, the
// Shortcuts keys, the Chrome and VS Code lists, the Customise window, the network announcement and the USB tool.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MyDock.Win;

public sealed class WinPlatform : IPlatform
{
    public App? App { get; private set; }
    RunningApps? running;
    Clipboard? clip;
    Media? media;
    LockWatch? lockWatch;
    Pickers? pickers;
    Customise? customise;
    readonly DnsSd dnssd = new();
    readonly KeyPresser keys = new();
    public IAudioSource? AudioSource { get; } = new AudioSessions();

    public string Os => "windows";
    public string Kind => "PC";
    public string FilesApp => "Explorer";
    // no "ax" (Windows asks no permission to control other apps) and no "notifications" (not mirrored on Windows yet)
    public string[] Features => ["chromeProfiles", "vscode", "media", "usb", "wifi", "obs", "appAudio"];
    public string ComputerName => Environment.MachineName;
    public bool Locked => lockWatch?.Locked ?? false;
    public IAdvertiser? Advertiser => dnssd;
    public string? AdbExe() => PlatformTools.Find();

    public void Start(App app)
    {
        keys.Locked = () => Locked;
        App = app;
        lockWatch = new LockWatch(app.Hub);
        lockWatch.Start();
        pickers = new Pickers(app.Hub);
        running = new RunningApps(app, this);
        pickers.Apps = running;
        running.Start();
        clip = new Clipboard(app, this);
        clip.Start();
        media = new Media(app.Hub);
        media.Start();
        app.OnWirelessChanged = () => customise?.WirelessChanged();
        app.OnObsChanged = () => customise?.ObsChanged();
        Main.Background(() => Catalog.All()); // the Start menu's list, ready for keys and Customise
    }

    public void Stop()
    {
        try { running?.Stop(); } catch { }
        try { media?.Stop(); } catch { }
        try { dnssd.Stop(); } catch { }
    }

    bool asking; // Windows is asking who is there

    /// Customise holds the settings, the commands the keys run and the pairing code: whoever opens it shows first that the
    /// PC is theirs (Windows Hello or the Windows password).
    public async void OpenCustomise()
    {
        if (App == null || asking) return;
        if (customise == null)
        {
            asking = true;
            try { if (!await SignIn.Ask(Program.Hwnd)) { Log.W("customise: not opened"); return; } }
            catch (Exception e) { Log.W("customise: " + e.Message); return; }
            finally { asking = false; }
        }
        customise ??= new Customise(App, () => customise = null);
        customise.Show();
    }

    public void PhonesChanged() { } // the clipboard is followed by Windows' own messages, phone or no phone
    public void HoldKey(string id, string binding, bool down) => keys.Hold(id, binding, down);
    public void ReleaseKeys() => keys.ReleaseAll();
    public void PageOpened() => pickers?.Refresh();

    public bool Act(string kind, int n)
    {
        switch (kind)
        {
            case "apps": running?.Act(n); return true;
            case "clip": clip?.Act(n); return true;
            case "pick": pickers?.Act(n); return true;
            case "media": media?.Act(n); return true;
        }
        return false;
    }

    // ---------- the Shortcuts keys ----------
    static readonly Regex scheme = new("^[a-zA-Z][a-zA-Z0-9+.-]+:"); // two letters at least: "C:\…" is a path

    public void RunKey(JsonObject k)
    {
        var a = J.Obj(k["action"]);
        var id = J.S(k["id"]);
        switch (J.S(a?["type"]))
        {
            case "app":
                Catalog.Launch(J.S(a!["bundle"]), J.S(a["app"]));
                break;
            case "open":
                if (J.S(a!["path"]) is not string p) return;
                var target = scheme.IsMatch(p) ? p : Util.ExpandTilde(p);
                Sta.Run(() => { Fg.Allow(); N.Open(target, dir: Home); });
                break;
            case "command":
                if (J.S(a!["command"]) is not string c) return;
                try
                {
                    var si = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Home };
                    si.ArgumentList.Add("/d"); si.ArgumentList.Add("/c"); si.ArgumentList.Add(c);
                    Process.Start(si)?.Dispose();
                }
                catch (Exception e) { Log.W($"shortcut {id}: {e.Message}"); }
                break;
            case "keys":
                if (J.S(a!["keys"]) is string b) keys.Press(b);
                break;
            case "chrome": pickers?.TapChrome(); break;
            case "vscode": pickers?.TapVSCode(); break;
            // "page" and "media" keys: the phone page does these itself
        }
    }

    static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// a key's icon: the app's (b = app id, a = its name in the Start menu), or for p the file's own icon, a folder's
    /// Explorer, a link's browser; one PNG file per target, made once
    public string? KeyIcon(string? b, string? a, string? p)
    {
        string? target = null;
        if (b != null) target = AppTarget(b);
        else if (a != null) target = Catalog.ByName(a) is AppEntry e ? Catalog.ShellName(e.Id) : Exe(a);
        else if (p != null)
        {
            if (scheme.IsMatch(p)) target = Handler(p[..p.IndexOf(':')]);
            else
            {
                var path = Util.ExpandTilde(p);
                if (Directory.Exists(path)) target = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                else if (File.Exists(path)) target = path;
                else target = Exe(p);
            }
        }
        if (target == null) return null;
        var f = K.P("icons", "k" + Util.ShortHash(Img.IconPx + "|" + target.ToLowerInvariant()) + ".png");
        if (!File.Exists(f))
        {
            if (Img.ShellIcon(target, Img.IconPx) is not byte[] png) return null;
            Util.EnsureDir(K.P("icons"));
            Util.WriteAtomic(f, png);
        }
        return f;
    }

    /// what the shell knows an app by: its path, its id in the Start menu, or a program name a media session gives
    static string? AppTarget(string b)
    {
        if (AppIds.IsPath(b)) return File.Exists(b) ? b : null;
        // the Start menu knows these two by their path or by the id they give themselves, depending on how they were installed
        if (b == AppIds.Chrome) return Named(@"\chrome.exe", "Chrome");
        if (b == AppIds.VSCode) return Named(@"\code.exe", "Microsoft.VisualStudioCode");
        if (Catalog.ById(b) is AppEntry e) return Catalog.ShellName(e.Id);
        if (b.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            var tail = @"\" + b.ToLowerInvariant();
            if (Catalog.All().FirstOrDefault(x => x.Id.EndsWith(tail)) is AppEntry x2) return x2.Id;
            return Exe(b);
        }
        return b.Contains('!') || b.Contains('_') ? @"shell:AppsFolder\" + b : null;
    }

    static string? Named(string exe, string id) =>
        Catalog.All().FirstOrDefault(x => x.Id.EndsWith(exe) || x.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) is AppEntry e ? Catalog.ShellName(e.Id) : null;

    /// a program Windows finds by name ("taskmgr.exe", "notepad")
    static string? Exe(string name)
    {
        if (name.IndexOfAny(['\\', '/', ':']) >= 0) return null;
        var n = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe";
        var sb = new StringBuilder(520);
        return SearchPath(null, n, null, sb.Capacity, sb, IntPtr.Zero) > 0 ? sb.ToString() : null;
    }

    /// the program that opens a kind of link (https: the default browser, ms-settings: Settings)
    static string? Handler(string scheme)
    {
        if (scheme.Equals("ms-settings", StringComparison.OrdinalIgnoreCase))
            return @"shell:AppsFolder\windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel";
        uint n = 520;
        var sb = new StringBuilder((int)n);
        if (AssocQueryString(0, 2 /* ASSOCSTR_EXECUTABLE */, scheme, "open", sb, ref n) != 0) return null;
        var exe = sb.ToString();
        return File.Exists(exe) ? exe : null;
    }

    [DllImport("shlwapi", CharSet = CharSet.Unicode)]
    static extern int AssocQueryString(uint flags, int str, string assoc, string? extra, StringBuilder? outp, ref uint n);
    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    static extern uint SearchPath(string? path, string file, string? ext, int n, StringBuilder buf, IntPtr part);

    // ---------- Customise ----------
    public Task<JsonNode?> ListApps() => Task.Run<JsonNode?>(() =>
    {
        var arr = new JsonArray();
        foreach (var e in Catalog.All()) arr.Add((JsonNode?)(new JsonObject { ["name"] = e.Name, ["bundle"] = e.Id, ["file"] = e.Name }));
        return arr;
    });

    public Task<string> AppIcon(string id)
    {
        var png = Img.ShellIcon(Catalog.ShellName(id), 64);
        return Task.FromResult(png == null ? "" : "data:image/png;base64," + Convert.ToBase64String(png));
    }

    public Task<string> ChooseFile() => Task.FromResult(customise?.ChooseFile() ?? "");

    public void OpenAX() { } // nothing to allow on Windows
}

/// One background thread for the shell's slower calls (opening apps and files): the shell wants a single-threaded
/// apartment, and MyDock's main loop should not wait on it.
public static class Sta
{
    static readonly BlockingCollection<Action> q = [];
    static Sta()
    {
        var t = new Thread(() =>
        {
            foreach (var a in q.GetConsumingEnumerable())
                try { a(); } catch (Exception e) { Log.W("shell: " + e.Message); }
        }) { IsBackground = true, Name = "shell" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }
    public static void Run(Action a) => q.Add(a);
}
