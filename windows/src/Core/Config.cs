// MyDock: the settings (config.json in the data folder). The first start copies the defaults that came inside the app;
// the Customise window changes them; every change goes straight to the phone. `Clean` is mac/Sources/Config.swift's clean.

using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MyDock;

/// The web files, defaults and phone app inside the exe (MYDOCK_WEB = a folder to read web/ from instead, for tests).
public static class Res
{
    static readonly string? dir = Environment.GetEnvironmentVariable("MYDOCK_WEB");
    static readonly Assembly asm = typeof(Res).Assembly;

    public static byte[]? Bytes(string name)
    {
        if (dir != null && name.StartsWith("web/"))
        {
            var f = Path.Combine(dir, name[4..].Replace('/', Path.DirectorySeparatorChar));
            return Util.ReadBytes(f);
        }
        using var s = asm.GetManifestResourceStream(name);
        if (s == null) return null;
        var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
    public static string? Text(string name) => Bytes(name) is byte[] b ? System.Text.Encoding.UTF8.GetString(b) : null;
    public static Stream? Open(string name) => asm.GetManifestResourceStream(name);
    /// changes when a file in the override folder changes (never for files inside the exe)
    public static string Stamp(string name)
    {
        if (dir == null) return "";
        try { return File.GetLastWriteTimeUtc(Path.Combine(dir, name[4..].Replace('/', Path.DirectorySeparatorChar))).Ticks.ToString(); } catch { return ""; }
    }
}

public sealed class Config
{
    public JsonObject Data { get; private set; } = new();
    public byte[] Json { get; private set; } = "{}"u8.ToArray();
    public Action? OnChange;
    readonly string file = K.P("config.json");

    public static readonly string[] PageIds = ["shortcuts", "apps", "clipboard", "media"];
    static readonly HashSet<string> actionTypes = ["app", "open", "command", "chrome", "vscode", "page", "media", "obs", "keys"];
    static readonly string[] shows = ["icon", "label", "keys"], shapes = ["square", "round", "cap", "hex"];
    static readonly HashSet<string> tileTypes = ["key", "clock", "weather", "stat", "media", "volume", "clipboard", "apps", "note", "space",
                                                 "obs", "obs-rec", "obs-scenes", "obs-audio"];
    static readonly string[] obsDoes = ["record", "pause", "chapter", "stream", "replay", "scene", "mute"];
    static readonly HashSet<string> keyOnly = ["key"];

    public Config()
    {
        if (!File.Exists(file) && Res.Bytes("web/defaults.json") is byte[] d)
        {
            Util.WriteAtomic(file, d);
            Log.W("config: started from the installer's settings");
        }
        var raw = J.Obj(J.ReadFile(file)) ?? Defaults() ?? new JsonObject();
        Data = Clean(raw);
        Json = J.Bytes(Data);
    }

    static JsonObject? Defaults() => J.Obj(J.Parse(Res.Bytes("web/defaults.json")));
    public static JsonObject CleanDefaults() => Clean(Defaults() ?? new JsonObject());

    /// Replaces the settings (from the Customise window). Returns the cleaned settings.
    public JsonObject Save(JsonObject n)
    {
        var c = Clean(n);
        Data = c;
        Json = J.Bytes(c);
        Util.WriteAtomic(file, J.Bytes(c, pretty: true));
        OnChange?.Invoke();
        return c;
    }

    public void Update(Action<JsonObject> f)
    {
        var d = (JsonObject)Data.DeepClone();
        f(d);
        Save(d);
    }

    // ---------- reading ----------
    public IEnumerable<JsonObject> Keys => (J.Arr(J.Obj(Data["shortcuts"])?["keys"]) ?? []).OfType<JsonObject>();
    /// the tiles on the person's own pages
    public IEnumerable<JsonObject> Tiles => (J.Arr(Data["pages"]) ?? []).OfType<JsonObject>().SelectMany(p => (J.Arr(p["tiles"]) ?? []).OfType<JsonObject>());
    public JsonObject? Key(string id) => Keys.Concat(Tiles).FirstOrDefault(k => J.S(k["id"]) == id && k["action"] != null);
    bool HasTile(string type) => Tiles.Any(t => J.S(t["type"]) == type);
    JsonObject Sec(string k) => J.Obj(Data[k]) ?? new JsonObject();
    public List<string> Pins => (J.Arr(Sec("apps")["pins"]) ?? []).Select(J.S).OfType<string>().ToList();
    public int ClipKeep => Math.Max(5, Math.Min(100, J.I(Sec("clipboard")["keep"]) ?? 20));
    public bool Screenshots => J.B(Sec("clipboard")["screenshots"]) ?? true;
    // on the Running apps page, or on a page of the person's own
    public bool StatsOn => (J.B(Sec("apps")["stats"]) ?? true) || HasTile("stat");
    public bool WeatherOn => (J.B(Sec("apps")["weather"]) ?? true) || HasTile("weather");
    /// a tile or key needs OBS (Obs.cs connects to it only then)
    public bool ObsUsed => Keys.Concat(Tiles).Any(t => (J.S(t["type"]) ?? "").StartsWith("obs") || J.S(J.Obj(t["action"])?["type"]) == "obs");
    public bool NotificationsOn => J.B(Sec("phone")["notifications"]) ?? true;
    public bool WirelessOn => J.B(Sec("wireless")["on"]) ?? false;

    // ---------- cleaning: whatever comes in, what is kept has the right shape ----------
    static readonly Regex colorRe = new("^#[0-9a-fA-F]{6}$"), hhmmRe = new(@"^([01][0-9]|2[0-3]):[0-5][0-9]\z");

    // Like Swift's `as? [[String: Any]]` / `as? [String]`: one element of another kind and the whole list counts as not given.
    static List<JsonObject> Objs(JsonNode? v) => J.Arr(v) is JsonArray a && a.All(x => x is JsonObject) ? a.Select(x => (JsonObject)x!).ToList() : [];
    static List<string>? Strs(JsonNode? v) => J.Arr(v) is JsonArray a && a.All(x => J.S(x) != null) ? a.Select(x => J.S(x)!).ToList() : null;
    static JsonArray Arr(IEnumerable<string> l) { var a = new JsonArray(); foreach (var x in l) a.Add((JsonNode?)x); return a; }

    /// ASCII letters, digits and "-" only (by whole characters, as Swift filters them), cut to 40
    static string CleanId(JsonNode? v)
    {
        var b = new System.Text.StringBuilder();
        var e = System.Globalization.StringInfo.GetTextElementEnumerator((J.S(v) ?? "").ToLowerInvariant());
        while (b.Length < 40 && e.MoveNext()) if ((string)e.Current is [var c] && (char.IsAsciiLetterOrDigit(c) || c == '-')) b.Append(c);
        return b.ToString();
    }
    /// a number as Swift's cast reads it: true and false count as 1 and 0
    static double? Dbl(JsonNode? v) => J.D(v) ?? (J.B(v) is bool b ? (b ? 1 : 0) : null);
    /// A page's layout on a tablet (PROTOCOL.md): more columns and rows than on the phone, and for a free page each tile's place
    /// there, by its id: [x, y, w, h]. A tile without one is placed by the phone. Null when there is none.
    static JsonObject? CleanTablet(JsonNode? v, JsonArray tiles, bool free, int cols, int rows)
    {
        if (v is not JsonObject tb) return null;
        int tc = Num(tb["columns"], 1, free ? 24 : 12, cols), tr = Num(tb["rows"], 1, free ? 16 : 8, rows);
        var o = new JsonObject { ["columns"] = tc, ["rows"] = tr };
        if (!free) return o;
        var at = new JsonObject();
        if (tb["at"] is JsonObject was)
            foreach (var t in tiles)
                if (J.S(t?["id"]) is string id && was[id] is JsonArray a && a.Count == 4)
                {
                    int x = Num(a[0], 0, tc - 1, 0), y = Num(a[1], 0, tr - 1, 0);
                    at[id] = new JsonArray(x, y, Num(a[2], 1, tc - x, 1), Num(a[3], 1, tr - y, 1));
                }
        o["at"] = at;
        return o;
    }

    static int Num(JsonNode? v, int lo, int hi, int dflt)
        => v is JsonValue j && j.TryGetValue<long>(out var l) ? (int)Math.Max(lo, Math.Min(hi, l)) : Dbl(v) is double d && d == Math.Floor(d) && Math.Abs(d) < 9.2e18 ? (int)Math.Max(lo, Math.Min(hi, d)) : dflt;
    static string One(JsonNode? v, string[] of, string dflt) => J.S(v) is string s && of.Contains(s) ? s : dflt;
    /// the known values that were given, in the usual order; all of them when nothing was given
    static JsonArray Some(JsonNode? v, string[] of) => Arr(Strs(v) is List<string> g ? of.Where(g.Contains) : of);
    static string? CleanColor(JsonNode? v) => J.S(v) is string c && colorRe.IsMatch(c) ? c : null;
    /// spaces and line breaks off both ends; the Mac counts the zero-width space as one too
    static string Trim(string s)
    {
        static bool Space(char c) => char.IsWhiteSpace(c) || c == '\u200b';
        int a = 0, b = s.Length;
        while (a < b && Space(s[a])) a++;
        while (b > a && Space(s[b - 1])) b--;
        return s[a..b];
    }
    static string NewId(string prefix) => prefix + Util.ShortHash(Guid.NewGuid().ToString());

    /// Keys (the Shortcuts page) or tiles (the person's own pages: keys too, and live widgets, each with a size; on a page with
    /// free placement each also has its place, x and y, and stays inside the page's columns and rows).
    static JsonArray CleanTiles(JsonNode? v, int most, HashSet<string> only, int columns, HashSet<string> seen, int rows = 6, bool free = false)
    {
        var o = new JsonArray();
        bool plain = only == keyOnly;
        foreach (var k in Objs(v))
        {
            var type = plain ? "key" : J.S(k["type"]) ?? "";
            if (!only.Contains(type)) continue;
            JsonObject t;
            if (type == "key")
            {
                if (CleanAction(k["action"]) is not JsonObject act) continue;
                t = new JsonObject { ["label"] = Cut(J.S(k["label"]) ?? "", 40), ["icon"] = Cut(J.S(k["icon"]) ?? "square", 40), ["color"] = CleanColor(k["color"]) ?? "#7f8ea3", ["action"] = act };
                if (J.B(k["symbol"]) == true) t["symbol"] = true; // the symbol instead of the app's icon
                // what the key shows (absent: its icon, and its name when look.names), its shape, and whether its colour fills it
                if (Strs(k["show"]) is List<string> sh && shows.Where(sh.Contains).ToList() is { Count: > 0 } s) t["show"] = Arr(s);
                if (One(k["shape"], shapes, "") is { Length: > 0 } shape) t["shape"] = shape;
                if (J.B(k["fill"]) == true) t["fill"] = true;
            }
            else
            {
                t = new JsonObject();
                if (CleanColor(k["color"]) is string col) t["color"] = col; // none: the phone page uses the accent
                if (type == "stat") t["stat"] = One(k["stat"], ["cpu", "gpu", "mem", "net"], "cpu");
                if (type == "note")
                {
                    t["text"] = Cut(J.S(k["text"]) ?? "", 500);
                    if (One(k["size"], ["small", "large"], "") is { Length: > 0 } z) t["size"] = z;
                }
            }
            if (!plain && free)
            {
                int x = Num(k["x"], 0, columns - 1, 0), y = Num(k["y"], 0, rows - 1, 0);
                t["type"] = type; t["x"] = x; t["y"] = y; t["w"] = Num(k["w"], 1, columns - x, 1); t["h"] = Num(k["h"], 1, rows - y, 1);
            }
            else if (!plain) { t["type"] = type; t["w"] = Num(k["w"], 1, columns, 1); t["h"] = Num(k["h"], 1, 6, 1); }
            var id = CleanId(k["id"]);
            if (id.Length == 0 || seen.Contains(id)) id = NewId("k");
            seen.Add(id);
            t["id"] = id;
            o.Add((JsonNode?)t);
            if (o.Count >= most) break;
        }
        return o;
    }

    static JsonObject? CleanAction(JsonNode? v)
    {
        if (J.Obj(v) is not JsonObject a || J.S(a["type"]) is not string t || !actionTypes.Contains(t)) return null;
        var act = new JsonObject { ["type"] = t };
        foreach (var f in new[] { "app", "bundle", "path", "command" })
            if (J.S(a[f]) is { Length: > 0 } x) act[f] = Cut(x, 2000);
        switch (t)
        {
            case "app": if (act["app"] == null && act["bundle"] == null) return null; break;
            case "open": if (act["path"] == null) return null; break;
            case "command": if (act["command"] == null) return null; break;
            case "page": // the phone moves to that page itself
                var p = CleanId(a["page"]);
                if (p.Length == 0) return null;
                act["page"] = p;
                break;
            case "media": act["media"] = One(a["media"], ["play", "next", "prev", "up", "down", "mute"], "play"); break; // the phone sends the Media page's own action
            case "obs": // OBS Studio: a scene to switch to or an audio input to mute, by its name in OBS
                var o = One(a["obs"], obsDoes, "record");
                act["obs"] = o;
                if (o is "scene" or "mute")
                {
                    if (J.S(a["target"]) is not { Length: > 0 } target) return null;
                    act["target"] = Cut(target, 200);
                }
                break;
            case "keys": // keys pressed on the computer (KeyBinding); held while the phone's key is held: one chord only
                if (KeyBinding.Normalise(J.S(a["keys"])) is not string keys) return null;
                act["keys"] = keys;
                if (J.B(a["hold"]) == true && !keys.Contains(' ')) act["hold"] = true;
                break;
        }
        return act;
    }

    static readonly Dictionary<string, string> titles = new() { ["shortcuts"] = "Shortcuts", ["apps"] = "Running apps", ["clipboard"] = "Clipboard", ["media"] = "Media" };

    public static JsonObject Clean(JsonObject d)
    {
        var o = new JsonObject { ["version"] = 1 };
        var seen = new HashSet<string>(); // every key and tile id, on all pages: a key is run by its id alone
        var sc = J.Obj(d["shortcuts"]) ?? new JsonObject();
        var keys = CleanTiles(sc["keys"], 48, keyOnly, 1, seen); // first, so these keys keep their ids

        // pages, in the person's order. The built-in four are always there (a missing one goes last); the rest are the person's own
        var pages = new List<JsonObject>();
        var ids = new HashSet<string>();
        int own = 0;
        foreach (var g in Objs(d["pages"]))
        {
            var id = CleanId(g["id"]);
            var on = J.B(g["enabled"]) ?? true;
            var name = Cut(Trim(J.S(g["title"]) ?? ""), 24);
            if (titles.TryGetValue(id, out var usual))
            {
                if (ids.Add(id)) pages.Add(new JsonObject { ["id"] = id, ["title"] = name.Length == 0 ? usual : name, ["enabled"] = on });
            }
            else if (J.B(g["custom"]) == true && own < 12)
            {
                own++;
                if (id.Length == 0 || ids.Contains(id)) id = NewId("p");
                ids.Add(id);
                bool free = J.B(g["free"]) == true; // tiles where the person put them, on a finer grid
                int cols = Num(g["columns"], 1, free ? 24 : 8, 4), rows = Num(g["rows"], 1, free ? 16 : 6, 3);
                var pg = new JsonObject
                {
                    ["id"] = id, ["title"] = name.Length == 0 ? "My page" : name, ["enabled"] = on, ["custom"] = true, ["columns"] = cols, ["rows"] = rows,
                    ["tiles"] = CleanTiles(g["tiles"], 48, tileTypes, cols, seen, rows, free),
                };
                if (free) pg["free"] = true;
                if (CleanTablet(g["tablet"], pg["tiles"]!.AsArray(), free, cols, rows) is JsonObject tab) pg["tablet"] = tab;
                pages.Add(pg);
            }
        }
        foreach (var id in PageIds) if (!ids.Contains(id)) pages.Add(new JsonObject { ["id"] = id, ["title"] = titles[id], ["enabled"] = true });
        static bool On(JsonObject p) => J.B(p["enabled"]) == true;
        if (!pages.Any(On)) pages.First(p => J.S(p["id"]) == "apps")["enabled"] = true;
        var homeId = J.S(d["homePage"]) ?? "apps";
        o["homePage"] = pages.Any(p => On(p) && J.S(p["id"]) == homeId) ? homeId : J.S(pages.First(On)["id"]);
        var pa = new JsonArray();
        foreach (var p in pages) pa.Add((JsonNode?)p);
        o["pages"] = pa;

        o["shortcuts"] = new JsonObject { ["columns"] = Num(sc["columns"], 1, 8, 4), ["keys"] = keys };

        // the look: one accent colour, and whether keys show their names
        var lk = J.Obj(d["look"]) ?? new JsonObject();
        o["look"] = new JsonObject { ["accent"] = CleanColor(lk["accent"]) ?? "#f2ede4", ["names"] = J.B(lk["names"]) ?? false };

        // running apps
        var ap = J.Obj(d["apps"]) ?? new JsonObject();
        o["apps"] = new JsonObject
        {
            ["pins"] = Arr((Strs(ap["pins"]) ?? []).Take(50)), ["stats"] = J.B(ap["stats"]) ?? true, ["meters"] = Some(ap["meters"], ["cpu", "gpu", "mem", "net"]),
            ["weather"] = J.B(ap["weather"]) ?? true, ["clock"] = J.B(ap["clock"]) ?? true,
        };

        // clipboard
        var cb = J.Obj(d["clipboard"]) ?? new JsonObject();
        o["clipboard"] = new JsonObject
        {
            ["keep"] = Num(cb["keep"], 5, 100, 20), ["screenshots"] = J.B(cb["screenshots"]) ?? true,
            ["kinds"] = Some(cb["kinds"], ["text", "image", "files"]), ["size"] = One(cb["size"], ["small", "medium", "large"], "medium"),
        };

        // media
        var md = J.Obj(d["media"]) ?? new JsonObject();
        o["media"] = new JsonObject { ["playing"] = J.B(md["playing"]) ?? true, ["volume"] = J.B(md["volume"]) ?? true, ["output"] = J.B(md["output"]) ?? true, ["apps"] = J.B(md["apps"]) ?? true };

        // the phone itself
        var ph = J.Obj(d["phone"]) ?? new JsonObject();
        var ev = J.Obj(ph["evening"]) ?? new JsonObject();
        string Hhmm(JsonNode? v, string dflt) => J.S(v) is string s && hhmmRe.IsMatch(s) ? s : dflt;
        o["phone"] = new JsonObject
        {
            ["homeAfter"] = Num(ph["homeAfter"], 0, 3600, 120),
            ["dimAfter"] = Num(ph["dimAfter"], 0, 240, 10),
            ["restAfter"] = Num(ph["restAfter"], 0, 240, 30),
            ["clock"] = One(ph["clock"], ["simple", "bats"], "simple"),
            ["shift"] = J.B(ph["shift"]) ?? true,
            ["notifications"] = J.B(ph["notifications"]) ?? true,
            ["vibrate"] = J.B(ph["vibrate"]) ?? true,
            ["evening"] = new JsonObject
            {
                ["on"] = J.B(ev["on"]) ?? true, ["from"] = Hhmm(ev["from"], "23:00"), ["to"] = Hhmm(ev["to"], "07:00"),
                ["light"] = Math.Max(0.0, Math.Min(1.0, Dbl(ev["light"]) ?? 0.04)),
            },
        };
        // Wi‑Fi: only the switch lives here; the password and paired phones are in wireless.json
        o["wireless"] = new JsonObject { ["on"] = J.B(J.Obj(d["wireless"])?["on"]) ?? false };
        return o;
    }

    /// cut to n characters (whole characters, as Swift's prefix counts them)
    public static string Cut(string s, int n)
    {
        var e = System.Globalization.StringInfo.GetTextElementEnumerator(s);
        int count = 0, end = 0;
        while (e.MoveNext()) { if (count == n) return s[..end]; count++; end = e.ElementIndex + ((string)e.Current).Length; }
        return s;
    }
}
