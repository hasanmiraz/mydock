// MyDock for Windows: apps. The catalogue is the Start menu's own list (shell:AppsFolder: Store apps by their app id,
// programs by their path), so Customise lists what Start lists and a key opens what Start opens. An app's id is its
// AppUserModelID, or for a plain program its path in lower case; Running apps groups windows by the same id, the way the
// taskbar does.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MyDock.Win;

public sealed record AppEntry(string Id, string Name, string Parsing);

public static class AppIds
{
    public const string Chrome = "com.google.Chrome", VSCode = "com.microsoft.VSCode"; // the ids the phone page uses for those keys

    public static bool IsPath(string id) => id.Length > 3 && (id[1] == ':' || id.StartsWith(@"\\")) && id.Contains('\\');
    public static string Norm(string path) { try { return Path.GetFullPath(path).ToLowerInvariant(); } catch { return path.ToLowerInvariant(); } }

    /// "{known folder guid}\rest" (how the Start menu names programs) to a full path
    static readonly Regex kf = new(@"^\{([0-9A-Fa-f-]{36})\}\\(.*)$");
    public static string? Expand(string parsing)
    {
        var m = kf.Match(parsing);
        if (m.Success) return N.KnownFolder(Guid.Parse(m.Groups[1].Value)) is string root ? Path.Combine(root, m.Groups[2].Value) : null;
        return IsPath(parsing) ? parsing : null;
    }

    /// what the phone's dots use for a running program: Chrome and VS Code also by their Mac names
    public static IEnumerable<string> Aliases(string id)
    {
        if (id.EndsWith(@"\chrome.exe") || id == "chrome" || id.StartsWith("chrome.")) yield return Chrome;
        if (id.EndsWith(@"\code.exe") || id == "microsoft.visualstudiocode") yield return VSCode;
    }
}

public static class Catalog
{
    static List<AppEntry>? list;
    static readonly object gate = new();
    static Guid bhidEnum = new("94f60519-2850-4924-aa5a-d15e84868039"), iidEnum = typeof(IEnumShellItems).GUID, iidItem = typeof(IShellItem).GUID;

    /// The Start menu's apps (blocking: call off the main loop; kept until Refresh)
    public static List<AppEntry> All()
    {
        lock (gate) return list ??= Load();
    }
    public static void Refresh() { lock (gate) list = null; }

    static List<AppEntry> Load()
    {
        List<AppEntry> res = []; // the shell's folder wants an STA thread
        var th = new Thread(() => res = LoadSta()) { IsBackground = true };
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
        th.Join(TimeSpan.FromSeconds(20));
        return res;
    }

    static List<AppEntry> LoadSta()
    {
        var sw = Stopwatch.StartNew();
        var outd = new Dictionary<string, AppEntry>(StringComparer.OrdinalIgnoreCase);
        if (N.SHCreateItemFromParsingName("shell:AppsFolder", IntPtr.Zero, ref iidItem, out var o) != 0 || o is not IShellItem folder) return [];
        try
        {
            if (folder.BindToHandler(IntPtr.Zero, ref bhidEnum, ref iidEnum, out var eo) != 0 || eo is not IEnumShellItems en) return [];
            while (en.Next(1, out var it, out var n) == 0 && n == 1)
            {
                try
                {
                    var parsing = Name(it, 0x80018001 /* SIGDN_PARENTRELATIVEPARSING */);
                    var name = Name(it, 0 /* SIGDN_NORMALDISPLAY */);
                    if (string.IsNullOrEmpty(parsing) || string.IsNullOrEmpty(name)) continue;
                    if (name.StartsWith("Uninstall ", StringComparison.OrdinalIgnoreCase)) continue;
                    string id;
                    if (AppIds.Expand(parsing) is string path)
                    {
                        if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue; // documents, help files, web links
                        id = AppIds.Norm(path);
                    }
                    else if (parsing.Contains("://") || parsing.Contains('\\')) continue;
                    else id = parsing; // an AppUserModelID (Store apps, and programs that name themselves)
                    outd.TryAdd(id, new AppEntry(id, name, parsing));
                }
                finally { Marshal.ReleaseComObject(it); }
            }
            Marshal.ReleaseComObject(en);
        }
        catch (Exception e) { Log.W("apps: the Start menu's list: " + e.Message); }
        finally { Marshal.ReleaseComObject(folder); }
        var l = outd.Values.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        Log.W($"apps: {l.Count} apps in the Start menu ({sw.ElapsedMilliseconds} ms)");
        return l;
    }

    static string? Name(IShellItem it, uint sigdn)
    {
        if (it.GetDisplayName(sigdn, out var p) != 0 || p == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUni(p); } finally { N.CoTaskMemFree(p); }
    }

    public static AppEntry? ById(string id) => All().FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
    public static AppEntry? ByName(string name) =>
        All().FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.CurrentCultureIgnoreCase))
        ?? All().FirstOrDefault(a => a.Name.StartsWith(name + " ", StringComparison.CurrentCultureIgnoreCase));

    /// The shell name for an app's icon or for opening it
    public static string ShellName(string id) => AppIds.IsPath(id) ? id : @"shell:AppsFolder\" + id;

    /// Opens an app by id (or, failing that, by its name in the Start menu, or a program Windows knows by that name).
    public static void Launch(string? id, string? name)
    {
        Sta.Run(() =>
        {
            Fg.Allow();
            if (id != null)
            {
                if (AppIds.IsPath(id) ? File.Exists(id) && N.Open(id, dir: Path.GetDirectoryName(id)) : N.Open(ShellName(id))) return;
                if (ById(id) is AppEntry e && N.Open(@"shell:AppsFolder\" + e.Parsing)) return;
            }
            if (name != null)
            {
                if (ByName(name) is AppEntry e) { N.Open(@"shell:AppsFolder\" + e.Parsing); return; }
                N.Open(name); // "notepad", "taskmgr": programs Windows finds by name
            }
        });
    }
}

/// Windows lets only the app in front give the front to another; a tray app asks for it this way.
public static class Fg
{
    public static void Allow()
    {
        // an input event, with no movement, counts as the person using MyDock: then Windows lets it hand over the front
        var i = new INPUT { type = 0 /* mouse */ };
        N.SendInput(1, [i], Marshal.SizeOf<INPUT>());
        N.AllowSetForegroundWindow(-1);
    }
    public static void Focus(IntPtr h)
    {
        if (N.IsIconic(h)) N.ShowWindow(h, N.SW_RESTORE);
        if (N.SetForegroundWindow(h)) return;
        Allow();
        if (N.SetForegroundWindow(h)) return;
        var fg = N.GetForegroundWindow();
        uint a = N.GetWindowThreadProcessId(fg, out _), me = N.GetCurrentThreadId();
        if (a != 0 && N.AttachThreadInput(me, a, true))
        {
            N.BringWindowToTop(h);
            N.SetForegroundWindow(h);
            N.AttachThreadInput(me, a, false);
        }
    }
}

/// One top-level window as the taskbar would show it
public sealed class Win
{
    public IntPtr H;
    public string Title = "", Key = "", AppName = "";
    public uint Pid;          // the process that draws it (a Store app's own process, not its frame host)
    public bool Min, Full, Here, Visible;
    public long Seq;
}

public sealed class RunningApps
{
    readonly App app;
    readonly WinPlatform pf;
    double wantedUntil, firstAt, lastBuild;
    bool dirty = true;
    Tick? debounce, statsTimer;
    List<JsonObject> lastList = [];
    string lastSig = "";
    readonly Dictionary<string, int> ids = [];      // app id -> the number the phone uses for it ("pid")
    readonly Dictionary<IntPtr, long> seen = [];    // window -> when first seen (windows keep their slot)
    long seq;
    readonly Dictionary<uint, (string key, string name, string? path)> procs = []; // pid -> app
    readonly Dictionary<string, string> iconCache = [];
    readonly List<(IntPtr h, WinEventProc f)> hooks = [], liveHooks = [];
    readonly IVirtualDesktopManager? vdm = N.Com<IVirtualDesktopManager>(new Guid("aa509086-5ca9-4c25-8f95-589d3c07b48a"));
    Tick? openT;
    readonly Stats stats = new();
    static readonly uint myPid = (uint)Environment.ProcessId;

    public RunningApps(App app, WinPlatform pf) { this.app = app; this.pf = pf; }

    public bool IsWanted => wantedUntil > Util.NowSec();

    public void Start()
    {
        // always: windows shown, hidden and gone (for the dots under the Shortcuts keys); cheap, and filtered at once
        Hook(N.EVENT_OBJECT_DESTROY, N.EVENT_OBJECT_HIDE, hooks, (ev, h) => Changed(true));
        Hook(N.EVENT_SYSTEM_FOREGROUND, N.EVENT_SYSTEM_FOREGROUND, hooks, (_, _) => Changed(false));
        PublishOpen();
    }

    void Hook(uint min, uint max, List<(IntPtr, WinEventProc)> into, Action<uint, IntPtr> f)
    {
        WinEventProc p = (_, ev, h, obj, child, _, _) =>
        {
            if (obj != N.OBJID_WINDOW || child != 0 || h == IntPtr.Zero) return;
            // only top-level windows (a destroyed one is gone already: it counts if it was listed)
            if (ev == N.EVENT_OBJECT_DESTROY ? !seen.ContainsKey(h) : ev != N.EVENT_SYSTEM_FOREGROUND && N.GetAncestor(h, 2 /* GA_ROOT */) != h) return;
            f(ev, h);
        };
        var hk = N.SetWinEventHook(min, max, IntPtr.Zero, p, 0, 0, N.WINEVENT_OUTOFCONTEXT | N.WINEVENT_SKIPOWNPROCESS);
        if (hk != IntPtr.Zero) into.Add((hk, p));
    }

    public void Stop()
    {
        foreach (var (h, _) in hooks.Concat(liveHooks)) N.UnhookWinEvent(h);
        hooks.Clear(); liveHooks.Clear();
    }

    // ---------- the page tells us it is on screen ----------
    void Wanted()
    {
        bool was = IsWanted;
        wantedUntil = Util.NowSec() + 25;
        if (was) return;
        // while the page is on screen, also follow titles, minimising and moves between desktops
        Hook(N.EVENT_SYSTEM_MINIMIZESTART, N.EVENT_SYSTEM_MINIMIZEEND, liveHooks, (_, _) => Changed(false));
        Hook(N.EVENT_OBJECT_NAMECHANGE, N.EVENT_OBJECT_NAMECHANGE, liveHooks, (_, h) => { if (seen.ContainsKey(h)) Changed(false); });
        Hook(N.EVENT_OBJECT_CLOAKED, N.EVENT_OBJECT_UNCLOAKED, liveHooks, (_, _) => Changed(false));
        Hook(N.EVENT_OBJECT_LOCATIONCHANGE, N.EVENT_OBJECT_LOCATIONCHANGE, liveHooks, (_, h) => { if (seen.ContainsKey(h)) Changed(false); });
        if (dirty || lastList.Count == 0) Changed(false);
        StartStats();
        if (app.Config.WeatherOn) app.Weather.MaybeFetch();
    }
    void Unwanted()
    {
        foreach (var (h, _) in liveHooks) N.UnhookWinEvent(h);
        liveHooks.Clear();
    }

    /// Something changed: one rebuild 50 ms after the last event, at most 300 ms after the first, never more than one per
    /// 0.4 s; nothing but the open-apps check while the page is not on the phone's screen.
    public void Changed(bool appsMayChange)
    {
        dirty = true;
        if (appsMayChange) { openT ??= Main.After(1, () => { openT = null; PublishOpen(); }); }
        if (!IsWanted) return;
        var now = Util.NowSec();
        if (debounce == null) firstAt = now;
        var due = Math.Max(Math.Min(now + 0.05, firstAt + 0.3), lastBuild + 0.4);
        debounce?.Dispose();
        debounce = Main.After(Math.Max(0, due - now), () => { debounce = null; Build(); });
    }

    // ---------- windows ----------
    List<Win> Windows()
    {
        var list = new List<Win>();
        var fg = N.GetForegroundWindow();
        var alive = new HashSet<IntPtr>();
        var pids = new HashSet<uint>();
        N.EnumWindows((h, _) =>
        {
            if (Visible(h) is not bool here) return true;
            N.GetWindowThreadProcessId(h, out var pid);
            if (pid == myPid) return true;
            var title = N.WindowText(h);
            if (title.Length == 0) return true;
            uint owner = pid;
            string? aumid = null;
            if (N.ClassName(h) == "ApplicationFrameWindow")
            {
                // a Store app inside its frame: the app's own window and process are a child
                N.EnumChildWindows(h, (c, _) =>
                {
                    N.GetWindowThreadProcessId(c, out var cp);
                    if (cp != pid) { owner = cp; return false; }
                    return true;
                }, IntPtr.Zero);
                if (owner == pid) return true; // a frame with no app in it (suspended, closing)
                aumid = N.ProcessAumid(owner);
            }
            aumid ??= WindowAumid(h);
            var (key, name) = AppOf(owner, aumid);
            if (key.Length == 0) return true;
            alive.Add(h); pids.Add(owner);
            if (!seen.TryGetValue(h, out var s)) seen[h] = s = ++seq;
            list.Add(new Win { H = h, Title = title, Key = key, AppName = name, Pid = owner, Min = N.IsIconic(h), Full = IsFull(h), Here = here, Seq = s });
            return true;
        }, IntPtr.Zero);
        foreach (var h in seen.Keys.Where(h => !alive.Contains(h)).ToList()) seen.Remove(h);
        foreach (var p in procs.Keys.Where(p => !pids.Contains(p)).ToList()) procs.Remove(p);
        return list;
    }

    /// null = not a window the taskbar shows; else whether it is on the current desktop
    bool? Visible(IntPtr h)
    {
        if (!N.IsWindowVisible(h)) return null;
        long ex = (long)N.GetWindowLongPtr(h, N.GWL_EXSTYLE);
        if ((ex & N.WS_EX_TOOLWINDOW) != 0 && (ex & N.WS_EX_APPWINDOW) == 0) return null;
        if ((ex & N.WS_EX_NOACTIVATE) != 0 && (ex & N.WS_EX_APPWINDOW) == 0) return null;
        var owner = N.GetWindow(h, N.GW_OWNER);
        if (owner != IntPtr.Zero && (ex & N.WS_EX_APPWINDOW) == 0) return null; // dialogs belong to their window
        bool here = true;
        if (vdm != null && vdm.IsWindowOnCurrentVirtualDesktop(h, out var on) == 0) here = on != 0;
        if (N.Cloaked(h))
        {
            // windows on other desktops are cloaked by the shell; any other cloaked window is not really there
            if (here || vdm == null || vdm.GetWindowDesktopId(h, out var d) != 0 || d == Guid.Empty) return null;
        }
        return here;
    }

    static readonly PROPERTYKEY aumidKey = new(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5);
    static Guid iidStore = typeof(IPropertyStore).GUID;
    static string? WindowAumid(IntPtr h)
    {
        if (N.SHGetPropertyStoreForWindow(h, ref iidStore, out var st) != 0 || st == null) return null;
        try
        {
            var k = aumidKey;
            if (st.GetValue(ref k, out var v) != 0) return null;
            var s = v.Str;
            N.PropVariantClear(ref v);
            return string.IsNullOrEmpty(s) ? null : s;
        }
        finally { Marshal.ReleaseComObject(st); }
    }

    (string key, string name) AppOf(uint pid, string? aumid)
    {
        if (aumid == null && procs.TryGetValue(pid, out var c)) return (c.key, c.name);
        string? path = procs.TryGetValue(pid, out var c2) ? c2.path : N.ProcessPath(pid);
        aumid ??= N.ProcessAumid(pid);
        string key = aumid ?? (path != null ? AppIds.Norm(path) : "");
        string name = "";
        if (key.Length == 0) return ("", "");
        if (procs.TryGetValue(pid, out var c3) && c3.key == key) name = c3.name;
        else
        {
            name = NameOf(key, path);
            if (aumid == null) procs[pid] = (key, name, path);
        }
        return (key, name);
    }

    readonly Dictionary<string, string> names = [];
    string NameOf(string key, string? path)
    {
        if (names.TryGetValue(key, out var n)) return n;
        n = "";
        if (path != null && AppIds.IsPath(key))
        {
            try
            {
                var vi = FileVersionInfo.GetVersionInfo(path);
                n = (vi.FileDescription is { Length: > 0 } d && d.Length < 60 ? d : vi.ProductName) ?? "";
            }
            catch { }
            if (n.Length == 0) n = Path.GetFileNameWithoutExtension(path);
        }
        else n = ShellDisplayName(@"shell:AppsFolder\" + key) ?? (path != null ? Path.GetFileNameWithoutExtension(path) : key);
        names[key] = n;
        return n;
    }

    static Guid iidItem = typeof(IShellItem).GUID;
    static string? ShellDisplayName(string parsing)
    {
        if (N.SHCreateItemFromParsingName(parsing, IntPtr.Zero, ref iidItem, out var o) != 0 || o is not IShellItem it) return null;
        try
        {
            if (it.GetDisplayName(0, out var p) != 0) return null;
            try { return Marshal.PtrToStringUni(p); } finally { N.CoTaskMemFree(p); }
        }
        finally { Marshal.ReleaseComObject(it); }
    }

    static bool IsFull(IntPtr h)
    {
        if (N.IsZoomed(h)) return true;
        if (!N.GetWindowRect(h, out var r)) return false;
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!N.GetMonitorInfo(N.MonitorFromWindow(h, N.MONITOR_DEFAULTTONEAREST), ref mi)) return false;
        return r.Left <= mi.rcMonitor.Left && r.Top <= mi.rcMonitor.Top && r.Right >= mi.rcMonitor.Right && r.Bottom >= mi.rcMonitor.Bottom;
    }

    // ---------- the lists ----------
    /// Which apps are open, for the dots on the Shortcuts keys (the hub drops repeats)
    void PublishOpen()
    {
        var b = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var w in Windows()) { b.Add(w.Key); foreach (var a in AppIds.Aliases(w.Key.ToLowerInvariant())) b.Add(a); }
        var arr = new JsonArray();
        foreach (var x in b) arr.Add((JsonNode?)(x));
        app.Hub.Set("open-apps", new JsonObject { ["b"] = arr });
    }

    int IdOf(string key)
    {
        if (!ids.TryGetValue(key, out var n)) ids[key] = n = ids.Count + 1;
        return n;
    }

    void Build()
    {
        dirty = false;
        lastBuild = Util.NowSec();
        var pins = app.Config.Pins;
        var wins = Windows();
        var fg = N.GetForegroundWindow();
        var fgRoot = N.GetAncestor(fg, N.GA_ROOTOWNER);
        var groups = wins.GroupBy(w => w.Key).ToList();
        var list = new List<JsonObject>();
        foreach (var g in groups)
        {
            var ws = g.ToList();                         // in z-order: the first is the app's front window
            var front = ws[0];
            var slots = ws.OrderBy(w => w.Seq).Take(12).ToList();
            var wa = new JsonArray();
            int k = 0;
            foreach (var w in slots)
                wa.Add((JsonNode?)(new JsonObject { ["slot"] = ++k, ["title"] = w.Title, ["here"] = w.Here, ["front"] = w.H == front.H, ["min"] = w.Min, ["full"] = w.Full }));
            list.Add(new JsonObject
            {
                ["pid"] = IdOf(g.Key), ["key"] = g.Key, ["name"] = front.AppName, ["active"] = ws.Any(w => w.H == fg || w.H == fgRoot),
                ["hidden"] = ws.All(w => w.Min), ["pinned"] = pins.IndexOf(g.Key) + 1, ["fullscreen"] = front.Full && !front.Min, ["windows"] = wa,
                ["icon"] = IconUrl(g.Key, front.Pid),
            });
        }
        var count = list.GroupBy(a => J.S(a["name"])).ToDictionary(x => x.Key ?? "", x => x.Count());
        var nth = new Dictionary<string, int>();
        foreach (var a in list)
        {
            var n = J.S(a["name"]) ?? "";
            if (count[n] > 1) { nth[n] = nth.GetValueOrDefault(n) + 1; a["instance"] = nth[n]; }
        }
        // pinned first (in pin order), then by name: a tile stays where it is when its app comes forward
        list.Sort((x, y) =>
        {
            int px = J.I(x["pinned"]) is int a && a > 0 ? a : int.MaxValue, py = J.I(y["pinned"]) is int b && b > 0 ? b : int.MaxValue;
            if (px != py) return px.CompareTo(py);
            int c = string.Compare(J.S(x["name"]), J.S(y["name"]), StringComparison.CurrentCultureIgnoreCase);
            return c != 0 ? c : (J.I(x["pid"]) ?? 0).CompareTo(J.I(y["pid"]) ?? 0);
        });
        lastList = list;
        var arr = new JsonArray();
        foreach (var a in list) arr.Add(a.DeepClone());
        var sig = J.Str(arr);
        if (sig != lastSig)
        {
            lastSig = sig;
            app.Hub.Set("running-apps", new JsonObject { ["value"] = list.Count.ToString(), ["apps"] = arr, ["at"] = Util.NowMs() });
        }
        PublishOpen();
    }

    /// The app's icon as a file the phone loads once and keeps (not inside every list).
    string IconUrl(string key, uint pid)
    {
        if (iconCache.TryGetValue(key, out var u)) return u;
        var name = Util.ShortHash("app|" + Img.IconPx + "|" + key);
        var path = K.P("icons", name + ".png");
        if (!File.Exists(path))
        {
            // an id the Start menu does not list (a program that only names itself) gets a blank picture there: its program's own icon instead
            bool listed = AppIds.IsPath(key) || key.Contains('!') || Catalog.ById(key) != null;
            var png = (listed ? Img.ShellIcon(Catalog.ShellName(key), Img.IconPx) : null) ?? (N.ProcessPath(pid) is string p ? Img.ShellIcon(p, Img.IconPx) : null);
            if (png != null) Util.WriteAtomic(path, png);
        }
        u = File.Exists(path) ? "/icon/" + name + ".png" : "";
        iconCache[key] = u;
        return u;
    }

    // ---------- actions from the phone: n = (id * 100 + slot) * 10 + action; 9 = the page is on screen ----------
    // App:    1 bring to front, 2 hide (minimise all), 3 maximise on/off, 4 close all windows, 5 end the process, 7 pin / unpin
    // Window: 1 bring to front (switching desktop), 3 maximise on/off, 4 close, 6 minimise
    public void Act(int n)
    {
        if (n == 9) { Wanted(); return; }
        int action = n % 10, rest = n / 10, slot = rest % 100, id = rest / 100;
        var a = lastList.FirstOrDefault(x => J.I(x["pid"]) == id);
        var key = a != null ? J.S(a["key"]) : ids.FirstOrDefault(kv => kv.Value == id).Key;
        if (key == null) { Log.W($"apps: no app {id}"); return; }
        if (action == 7)
        {
            app.Config.Update(d =>
            {
                var ap = J.Obj(d["apps"]) ?? new JsonObject();
                var pins = (J.Arr(ap["pins"]) ?? []).Select(J.S).OfType<string>().ToList();
                if (pins.Contains(key)) pins.Remove(key); else pins.Add(key);
                var arr = new JsonArray();
                foreach (var p in pins) arr.Add((JsonNode?)(p));
                ap["pins"] = arr; d["apps"] = ap;
            });
            Changed(false);
            return;
        }
        if (pf.Locked) { Log.W("apps: action refused, the PC is locked"); return; }
        var wins = Windows().Where(w => w.Key == key).ToList(); // z-order
        if (wins.Count == 0) { Log.W($"apps: {key} has no windows"); Changed(true); return; }
        Win? target = wins[0];
        if (slot > 0)
        {
            var title = J.S(J.Arr(a?["windows"])?.OfType<JsonObject>().FirstOrDefault(w => J.I(w["slot"]) == slot)?["title"]);
            var bySlot = wins.OrderBy(w => w.Seq).ElementAtOrDefault(slot - 1);
            target = bySlot != null && (title == null || bySlot.Title == title) ? bySlot : wins.FirstOrDefault(w => w.Title == title);
            if (target == null) { Log.W($"apps: window {slot} not known"); return; }
        }
        switch (action)
        {
            case 1: Fg.Focus(target.H); break;
            case 2: foreach (var w in wins) N.ShowWindowAsync(w.H, N.SW_SHOWMINNOACTIVE); break;
            case 3: N.ShowWindowAsync(target.H, N.IsZoomed(target.H) ? N.SW_RESTORE : N.SW_MAXIMIZE); if (!N.IsZoomed(target.H)) Fg.Focus(target.H); break;
            case 4:
                foreach (var w in slot > 0 ? [target] : wins) N.PostMessage(w.H, N.WM_CLOSE, 0, 0);
                break;
            case 5:
                if (slot > 0) break;
                foreach (var pid in wins.Select(w => w.Pid).Distinct())
                {
                    var hp = N.OpenProcess(N.PROCESS_TERMINATE, false, pid);
                    if (hp == IntPtr.Zero) { Log.W($"apps: cannot end {key}"); continue; }
                    N.TerminateProcess(hp, 1);
                    N.CloseHandle(hp);
                }
                break;
            case 6: N.ShowWindowAsync(target.H, N.SW_SHOWMINNOACTIVE); break;
        }
        Main.After(0.25, () => Changed(true));
    }

    /// Brings a window of this app with this title forward (the Chrome profile picker).
    public bool Raise(string key, string title)
    {
        var w = Windows().FirstOrDefault(x => (x.Key == key || AppIds.Aliases(x.Key).Contains(key)) && x.Title == title);
        if (w == null) return false;
        Fg.Focus(w.H);
        return true;
    }

    // ---------- usage ----------
    void StartStats()
    {
        if (statsTimer != null) return;
        if (app.Config.StatsOn) Sample();
        statsTimer = Main.Every(2, () =>
        {
            if (!IsWanted) { statsTimer?.Dispose(); statsTimer = null; Unwanted(); return; }
            if (app.Config.StatsOn) Sample();
            if (Util.NowSec() - lastBuild > 15) Changed(false); // catches anything no event told us about
            if (app.Config.WeatherOn) app.Weather.MaybeFetch();
        });
    }
    void Sample() { if (stats.Sample() is JsonObject o) app.Hub.Set("running-apps-stats", o, 90); }
}

/// The PC's usage from the kernel's counters (no processes, no performance-counter service).
public sealed class Stats
{
    long pIdle, pKernel, pUser;
    (long rx, long tx, long at)? pNet;

    public JsonObject? Sample()
    {
        JsonNode? cpu = null;
        if (N.GetSystemTimes(out var idle, out var kernel, out var user))
        {
            if (pKernel != 0)
            {
                long di = idle - pIdle, dk = kernel - pKernel, du = user - pUser, total = dk + du;
                if (total > 0 && di >= 0) cpu = Math.Min(100, (int)Math.Round((total - di) * 100.0 / total));
            }
            pIdle = idle; pKernel = kernel; pUser = user;
        }
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!N.GlobalMemoryStatusEx(ref m)) return null;
        const double G = 1073741824.0;
        static double R1(double x) => Math.Round(x / G * 10) / 10;
        double swap = 0;
        var pi = new PERFORMANCE_INFORMATION { cb = (uint)Marshal.SizeOf<PERFORMANCE_INFORMATION>() };
        if (N.K32GetPerformanceInfo(ref pi, pi.cb))
        {
            double page = (double)pi.PageSize.ToUInt64();
            double commit = pi.CommitTotal.ToUInt64() * page, used = (pi.PhysicalTotal.ToUInt64() - pi.PhysicalAvailable.ToUInt64()) * page;
            swap = Math.Max(0, commit - used); // what is committed beyond memory lives in the page file
        }
        long t = Util.NowMs();
        JsonNode? rx = null, tx = null;
        if (Net() is var (i, o))
        {
            bool keep = true;
            if (pNet is var (pi2, po, pt))
            {
                double dt = (t - pt) / 1000.0;
                if (dt >= 0.5 && dt <= 30 && i >= pi2 && o >= po) { rx = (long)Math.Round((i - pi2) / dt); tx = (long)Math.Round((o - po) / dt); }
                keep = dt >= 0.5 || dt < 0;
            }
            if (keep) pNet = (i, o, t);
        }
        return new JsonObject
        {
            ["mt"] = R1(m.ullTotalPhys), ["ma"] = R1(m.ullTotalPhys - m.ullAvailPhys), ["mw"] = 0.0, ["mc"] = 0.0, ["sw"] = R1(swap),
            ["pr"] = m.dwMemoryLoad >= 90 ? 4 : m.dwMemoryLoad >= 80 ? 2 : 1, ["cpu"] = cpu, ["gpu"] = null, ["rx"] = rx, ["tx"] = tx, ["at"] = t,
        };
    }

    static (long, long)? Net()
    {
        try
        {
            long i = 0, o = 0;
            foreach (var n in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (n.NetworkInterfaceType is System.Net.NetworkInformation.NetworkInterfaceType.Loopback or System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;
                var s = n.GetIPStatistics();
                i += s.BytesReceived; o += s.BytesSent;
            }
            return (i, o);
        }
        catch { return null; }
    }
}
