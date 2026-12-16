// MyDock for Windows: the Browser and VS Code shortcut keys (mac/Sources/Pickers.swift). A tap opens Chrome's profile
// picker or a new Claude Code session in VS Code; a hold shows a list on the phone (Chrome profiles, VS Code's recent
// folders) to open one directly.
//
// Codes from the phone: 1 tap Chrome, 2 tap VS Code, 3 refresh the Chrome list, 4 refresh the VS Code list,
// 10*i + 5 open Chrome profile i, 10*i + 6 open VS Code folder i (1-based, from the list last sent).

using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace MyDock.Win;

public sealed class Pickers
{
    readonly Hub hub;
    public RunningApps? Apps;
    readonly string dir = K.P("pick");
    static readonly string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    readonly string chromeDir = Path.Combine(local, "Google", "Chrome", "User Data");
    readonly string codeStorage = Path.Combine(roaming, "Code", "User", "globalStorage", "storage.json");
    const int maxItems = 12;
    List<JsonObject> browser = [], vscode = [];
    JsonObject known;                                   // dir -> label, sub, color, pic, n: the last profiles read
    readonly object gate = new();                       // the lists are read and made off the main loop
    string KnownFile => Path.Combine(dir, "profiles.json");

    public Pickers(Hub hub)
    {
        this.hub = hub;
        Util.EnsureDir(dir);
        known = J.Obj(J.ReadFile(KnownFile)) ?? new JsonObject();
    }

    static void Bg(Action a) => Main.Background(() => { lock (typeof(Pickers)) a(); });

    // ---------- the programs ----------
    static string? AppPath(string exe)
    {
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var k = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\" + exe);
            if (k?.GetValue(null) is string p && File.Exists(p.Trim('"'))) return p.Trim('"');
        }
        return null;
    }
    static string? Chrome() => AppPath("chrome.exe") ?? new[]
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Google\Chrome\Application\chrome.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Google\Chrome\Application\chrome.exe"),
        Path.Combine(local, @"Google\Chrome\Application\chrome.exe"),
    }.FirstOrDefault(File.Exists);
    static string? Code() => new[]
    {
        Path.Combine(local, @"Programs\Microsoft VS Code\Code.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Microsoft VS Code\Code.exe"),
    }.FirstOrDefault(File.Exists) ?? AppPath("Code.exe");

    static void Start(string exe, params string[] args)
    {
        try
        {
            var si = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = home };
            foreach (var a in args) si.ArgumentList.Add(a);
            Fg.Allow();
            Process.Start(si)?.Dispose();
        }
        catch (Exception e) { Log.W($"pick: {Path.GetFileName(exe)}: {e.Message}"); }
    }

    // ---------- taps ----------
    public void TapChrome()
    {
        Bg(() =>
        {
            if (Chrome() is not string c) { Log.W("pick: Chrome is not installed"); return; }
            Start(c, "--profile-picker");
            // a picker that was already open is reused but left behind Chrome's other windows: bring it forward
            Thread.Sleep(800);
            Main.Post(() => { foreach (var t in new[] { "Who's using Chrome?", "Who\u2019s using Chrome?" }) Apps?.Raise(AppIds.Chrome, t); });
            RefreshChrome();
        });
    }
    public void TapVSCode()
    {
        Fg.Allow();
        N.Open("vscode://anthropic.claude-code/open");
        Bg(RefreshVSCode);
    }
    public void Refresh() => Bg(() => { RefreshChrome(); RefreshVSCode(); });

    public void Act(int n)
    {
        switch (n)
        {
            case 1: TapChrome(); break;
            case 2: TapVSCode(); break;
            case 3: Bg(RefreshChrome); break;
            case 4: Bg(RefreshVSCode); break;
            default:
                int i = n / 10;
                if (n % 10 == 5)
                    Bg(() =>
                    {
                        if (browser.ElementAtOrDefault(i - 1) is not JsonObject p || J.S(p["dir"]) is not string d) { Log.W($"pick: profile {i} not in the list"); return; }
                        if (Chrome() is string c) Start(c, "--profile-directory=" + d);
                        RefreshChrome();
                    });
                else if (n % 10 == 6)
                    Bg(() =>
                    {
                        if (vscode.ElementAtOrDefault(i - 1) is not JsonObject f || J.S(f["uri"]) is not string uri) { Log.W($"pick: folder {i} not in the list"); return; }
                        if (Code() is string c) Start(c, "--folder-uri", uri);
                        else { Fg.Allow(); N.Open(J.S(f["open"]) ?? uri); }
                        Thread.Sleep(1500); // VS Code reorders its recent list once the folder opens
                        RefreshVSCode();
                    });
                break;
        }
    }

    /// a profile's picture file for the phone
    public string? PicPath(string name)
    {
        if (!Regex.IsMatch(name, "^[a-z0-9]+\\.jpg$")) return null;
        var p = Path.Combine(dir, name);
        return File.Exists(p) ? p : null;
    }

    // ---------- Chrome ----------
    void RefreshChrome()
    {
        var items = ChromeProfiles();
        browser = items;
        var arr = new JsonArray();
        for (int i = 0; i < items.Count; i++)
        {
            var p = items[i];
            var o = new JsonObject { ["v"] = 10 * (i + 1) + 5, ["label"] = J.S(p["label"]), ["sub"] = J.S(p["sub"]) ?? "" };
            if (J.S(p["color"]) is string c) o["color"] = c;
            if (J.S(p["pic"]) is string pic) o["icon"] = pic;
            arr.Add((JsonNode?)(o));
        }
        var outo = new JsonObject { ["value"] = items.Count.ToString(), ["title"] = "Chrome profile", ["refresh"] = 3, ["items"] = arr };
        Main.Post(() => hub.Set("picker-browser", outo));
    }

    List<JsonObject> ChromeProfiles()
    {
        if (J.Obj(J.ReadFile(Path.Combine(chromeDir, "Local State"))) is not JsonObject ls) return ChromeProfilesByDir();
        var prof = J.Obj(ls["profile"]) ?? new JsonObject();
        var info = J.Obj(prof["info_cache"]) ?? new JsonObject();
        var order0 = (J.Arr(prof["profiles_order"]) ?? []).Select(J.S).OfType<string>().ToList();
        var order = order0.Where(d => info.ContainsKey(d)).Concat(info.Select(kv => kv.Key).Order(StringComparer.Ordinal).Where(d => !order0.Contains(d)));
        var outl = new List<JsonObject>();
        foreach (var d in order.Take(maxItems))
        {
            var v = J.Obj(info[d]) ?? new JsonObject();
            var o = new JsonObject { ["dir"] = d, ["label"] = J.S(v["name"]) is { Length: > 0 } nm ? nm : d, ["sub"] = J.S(v["user_name"]) ?? "" };
            if (J.L(v["default_avatar_fill_color"]) is long col) o["color"] = "#" + (col & 0xFFFFFF).ToString("x6");
            if ((Picture(d) ?? J.S(J.Obj(known[d])?["pic"])) is string pic) o["pic"] = pic;
            outl.Add(o);
        }
        var k = new JsonObject();
        for (int i = 0; i < outl.Count; i++)
        {
            var x = (JsonObject)outl[i].DeepClone();
            var d = J.S(x["dir"])!;
            x.Remove("dir"); x["n"] = i;
            k[d] = x;
        }
        if (J.Str(k) != J.Str(known)) { known = k; Util.WriteAtomic(KnownFile, J.Bytes(k)); }
        return outl;
    }

    /// The profile's Google picture as a small JPEG, made again only when Chrome's file changes.
    string? Picture(string d)
    {
        var src = Path.Combine(chromeDir, d, "Google Profile Picture.png");
        if (!File.Exists(src)) return null;
        var mt = File.GetLastWriteTimeUtc(src);
        var name = Util.ShortHash(d + "@" + new DateTimeOffset(mt).ToUnixTimeSeconds()) + ".jpg";
        var outp = Path.Combine(dir, name);
        if (!File.Exists(outp))
        {
            if (Util.ReadBytes(src) is not byte[] png || Img.Thumb(png, 72) is not var (jpg, _)) return null;
            // drop pictures not made again for a month
            try
            {
                foreach (var f in Directory.GetFiles(dir, "*.jpg"))
                    if (Path.GetFileName(f) != name && (DateTime.UtcNow - File.GetLastWriteTimeUtc(f)).TotalDays > 30) File.Delete(f);
            }
            catch { }
            Util.WriteAtomic(outp, jpg);
        }
        return "/pick/" + name;
    }

    /// Chrome's list is not readable (Chrome not set up yet, or the file is mid-write): its folders by name
    List<JsonObject> ChromeProfilesByDir()
    {
        var found = new List<(DateTime, string)>();
        foreach (var d in new[] { "Default" }.Concat(Enumerable.Range(1, 40).Select(i => "Profile " + i)))
        {
            var p = Path.Combine(chromeDir, d);
            if (!Directory.Exists(p)) continue;
            var pref = Path.Combine(p, "Preferences");
            found.Add((File.Exists(pref) ? File.GetLastWriteTimeUtc(pref) : DateTime.MinValue, d));
        }
        var byUse = found.OrderByDescending(x => x.Item1).Select(x => x.Item2).ToList();
        var names = byUse.ToHashSet();
        var ordered = known.Select(kv => kv.Key).Where(names.Contains).OrderBy(d => J.I(J.Obj(known[d])?["n"]) ?? 999).ThenBy(d => d, StringComparer.Ordinal)
            .Concat(byUse.Where(d => !known.ContainsKey(d)));
        return ordered.Take(maxItems).Select(d =>
        {
            var o = (J.Obj(known[d])?.DeepClone() as JsonObject) ?? new JsonObject { ["label"] = d == "Default" ? "Main profile" : d, ["sub"] = "Chrome" };
            o["dir"] = d;
            return o;
        }).ToList();
    }

    // ---------- VS Code ----------
    void RefreshVSCode()
    {
        if (J.Obj(J.ReadFile(codeStorage)) is not JsonObject st) { Log.W("pick: VS Code's recent list is not readable"); return; }
        var outl = new List<JsonObject>();
        var menus = J.Obj(J.Obj(st["lastKnownMenubarData"])?["menus"]);
        foreach (var it in (J.Arr(J.Obj(menus?["File"])?["items"]) ?? []).OfType<JsonObject>())
            foreach (var s in (J.Arr(J.Obj(it["submenu"])?["items"]) ?? []).OfType<JsonObject>())
            {
                if (J.S(s["id"]) != "openRecentFolder" || J.Obj(s["uri"]) is not JsonObject u) continue;
                string scheme = J.S(u["scheme"]) ?? "file", auth = J.S(u["authority"]) ?? "", path = J.S(u["path"]) ?? "";
                if (path.Length == 0) continue;
                var trimmed = path.TrimEnd('/');
                var name = trimmed.Contains('/') ? trimmed[(trimmed.LastIndexOf('/') + 1)..] : trimmed;
                if (name.Length == 0) name = path;
                var enc = string.Join("/", path.Split('/').Select(p => Uri.EscapeDataString(p).Replace("%3A", ":")));
                string sub, uri;
                string? open = null;
                if (scheme == "file")
                {
                    // "/c:/Users/me/proj" is C:\Users\me\proj
                    var win = Regex.IsMatch(path, "^/[A-Za-z]:") ? char.ToUpperInvariant(path[1]) + path[2..].Replace('/', '\\') : path.Replace('/', '\\');
                    if (auth.Length > 0) win = @"\\" + auth + win;
                    sub = Util.Tilde(win);
                    uri = "file://" + auth + enc;
                    open = "vscode://file/" + win.Replace('\\', '/');
                }
                else
                {
                    var parts = auth.Split('+', 2);
                    var host = parts.Length > 1 ? parts[1] : auth;
                    var kind = parts.Length > 1 ? parts[0].Replace("-remote", "").ToUpperInvariant() : scheme;
                    sub = $"{kind}: {host} · {path}";
                    uri = $"{scheme}://{auth}{enc}";
                }
                var o = new JsonObject { ["label"] = name, ["sub"] = sub, ["uri"] = uri, ["remote"] = scheme != "file" };
                if (open != null) o["open"] = open;
                outl.Add(o);
            }
        vscode = outl.Take(maxItems).ToList();
        var arr = new JsonArray();
        for (int i = 0; i < vscode.Count; i++)
        {
            var p = vscode[i];
            arr.Add((JsonNode?)(new JsonObject { ["v"] = 10 * (i + 1) + 6, ["label"] = J.S(p["label"]), ["sub"] = J.S(p["sub"]), ["glyph"] = J.B(p["remote"]) == true ? "remote" : "folder" }));
        }
        var msg = new JsonObject { ["value"] = vscode.Count.ToString(), ["title"] = "Open in VS Code", ["refresh"] = 4, ["items"] = arr };
        Main.Post(() => hub.Set("picker-vscode", msg));
    }
}
