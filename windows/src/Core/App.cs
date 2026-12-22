// MyDock: the app's core. One process does everything: the phone's web server, the cable link (adb), Wi‑Fi, and what
// the platform adds (Running apps, Clipboard, Media, the Shortcuts keys, the Customise window). The routes are those of
// mac/Sources/App.swift; the Customise bridge is that of mac/Sources/CustomiseWindow.swift.

using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MyDock;

/// What the operating system adds. Windows: src/Win; tests on the Mac: dev/.
public interface IPlatform
{
    string Os { get; }               // "windows"
    string Kind { get; }             // what the page calls this computer: "PC"
    string FilesApp { get; }         // "Explorer"
    string[] Features { get; }       // what Customise may show
    string ComputerName { get; }
    bool Locked { get; }
    IAdvertiser? Advertiser { get; }
    string? AdbExe();

    void Start(App app);
    void PhonesChanged();
    /// the first phone page opened (nothing was open)
    void PageOpened();
    void RunKey(JsonObject key);
    /// a "keys" key that holds: pressed (down) or let go on the phone; letting go of every held key when no phone page is left
    void HoldKey(string id, string keys, bool down);
    void ReleaseKeys();
    /// every app with sound, for the Media page's tabs (null: not on this computer)
    IAudioSource? AudioSource { get; }
    /// apps, clip, pick, media: false = no such thing
    bool Act(string kind, int n);
    /// a Shortcuts key's icon (b = app id, a = app name, p = path or URL): a PNG file, made once
    string? KeyIcon(string? b, string? a, string? p);

    // Customise
    Task<JsonNode?> ListApps();
    Task<string> AppIcon(string id);
    Task<string> ChooseFile();
    void OpenAX();
}

// ---------- the phone's page: one document built from the parts in web/phone ----------
public sealed class PhonePage
{
    static readonly string[] parts = ["index.html", "app.css", "app.js", "apps.html", "clip.html", "icons.json", "media.html", "tiles.html"];
    byte[] html = [];
    string hash = "", stamp = "-";
    readonly string kind, files;
    public PhonePage(string kind, string files) { this.kind = kind; this.files = files; }

    public byte[] Get() { Refresh(); return html; }
    public string Version { get { Refresh(); return hash; } }

    void Refresh()
    {
        var s = string.Join(",", parts.Select(p => Res.Stamp("web/phone/" + p)));
        if (s == stamp) return;
        stamp = s;
        var txt = parts.Select(p => Res.Text("web/phone/" + p) ?? "").ToArray();
        hash = Util.ShortHash(string.Join("\0", txt));
        var page = txt[0].Replace("/*CSS*/", txt[1])
            .Replace("<!--APPS-->", txt[3])
            .Replace("<!--CLIP-->", txt[4])
            .Replace("<!--MEDIA-->", txt[6])
            .Replace("<!--TILES-->", txt[7])
            .Replace("/*JS*/", txt[2].Replace("/*ICONS*/null", txt[5].Length == 0 ? "{}" : txt[5]).Replace("__UI__", hash))
            .Replace("__KIND__", kind).Replace("__FILES__", files);
        html = Encoding.UTF8.GetBytes(page);
    }
}

public sealed class App
{
    public readonly IPlatform Pf;
    public readonly HttpServer Server = new();
    public readonly Hub Hub;
    public readonly Config Config = new();
    public readonly PhonePage Page;
    public readonly Wireless Wireless = new();
    public readonly Adb Adb;
    public readonly Weather Weather;
    public readonly Obs Obs;
    public Action? OnObsChanged;
    public int Phones;
    public AppAudio? Audio;
    public Action? OnWirelessChanged;

    public App(IPlatform pf)
    {
        Pf = pf;
        Hub = new Hub(Server);
        Page = new PhonePage(pf.Kind, pf.FilesApp);
        Adb = new Adb(pf.AdbExe);
        Weather = new Weather(Hub) { PhoneLocation = () => Adb.Location() };
        Obs = new Obs(Hub) { OnState = () => OnObsChanged?.Invoke() };
        Wireless.HostName = () => pf.ComputerName;
        Wireless.Advertiser = pf.Advertiser;
        Wireless.Os = pf.Os;
    }

    public void Start()
    {
        Util.EnsureDir(K.DataDir); Util.EnsureDir(K.P("icons"));
        Log.W($"MyDock {K.Version} starting ({Pf.Os})");
        // the licences of the work by others inside the exe, where a person can read them
        var notes = Encoding.UTF8.GetBytes(Res.Text("web/THIRD-PARTY.txt") + "\n" + Res.Text("THIRD-PARTY.txt"));
        if (Util.ReadBytes(K.P("THIRD-PARTY.txt")) is not byte[] had || !had.AsSpan().SequenceEqual(notes)) Util.WriteAtomic(K.P("THIRD-PARTY.txt"), notes);
        Server.Handler = Route;
        Server.Wireless = Wireless;
        var cable = Server.Cable = new Cable(Server, Wireless);
        Adb.Handover = cable.Handover;
        Wireless.Server = Server;
        Wireless.OnChange = () => OnWirelessChanged?.Invoke();
        Server.OnStreams = n =>
        {
            int was = Phones;
            Phones = n;
            if (n > 0 && was == 0) Pf.PageOpened();
            if (n == 0) Pf.ReleaseKeys(); // no phone page left to let go of a held key
            Pf.PhonesChanged();
        };
        Config.OnChange = () =>
        {
            Server.Broadcast([.. "{\"t\":\"config\",\"config\":"u8, .. Config.Json, (byte)'}']);
            Wireless.Set(Config.WirelessOn);
            Obs.Configure(Config);
            Pf.PhonesChanged();
        };
        Adb.OnChange = on =>
        {
            Log.W(on ? "phone connected" : "phone disconnected");
            Pf.PhonesChanged();
        };
        Server.Start();
        cable.Start();
        Wireless.Set(Config.WirelessOn);
        Pf.Start(this);
        Obs.Configure(Config);
        if (Pf.AudioSource is IAudioSource src) Audio = new AppAudio(Hub, src);
        Adb.Start();
    }

    /// a phone is here (cable or an open page)
    public bool PhoneHere => Adb.Connected || Phones > 0;

    // ---------- requests from the phone ----------
    static readonly Regex iconName = new("^[a-z0-9]+\\.png$"), clipName = new("^[0-9]+\\.thumb\\.(jpg|png)$"), pickName = new("^[a-z0-9]+\\.jpg$");

    void Route(Request r, Conn c)
    {
        var p = r.Path;
        switch (p)
        {
            case "/": case "/index.html":
                if (!Server.Authorized(r, c)) { c.Fail(401, c.Lan ? "pair this phone with MyDock first" : "not allowed"); return; }
                c.Send(200, "text/html; charset=utf-8", Page.Get(), new Dictionary<string, string> { ["Set-Cookie"] = Server.KeyCookie(r, c) });
                return;
            case "/customise":
                if (c.Way != Way.Window) { c.Fail(404, "not here"); return; } // Customise is for this computer only
                if (!Server.Authorized(r, c)) { c.Fail(401, "Customise opens from MyDock's menu"); return; }
                c.Send(200, "text/html; charset=utf-8", Res.Bytes("web/customise/customise.html") ?? [], new Dictionary<string, string> { ["Set-Cookie"] = Server.KeyCookie(r, c) });
                return;
            case "/favicon.ico":
                c.Send(204, "text/plain", []);
                return;
            case "/api/hello":
                Wireless.PrepareCode(); // the phone notes the Wi‑Fi certificate over the cable, before it ever uses Wi‑Fi
                c.Json(new JsonObject { ["os"] = Pf.Os, ["host"] = Wireless.Name, ["name"] = Wireless.Name, ["id"] = Wireless.HostId,
                    ["fp"] = Wireless.Fingerprint, ["port"] = K.LanPort, ["wireless"] = Wireless.Listening });
                return;
            case "/api/join":
                if (!c.Lan) { c.Fail(404, "not here"); return; }
                Pair(r, c);
                return;
        }
        if (!Server.Authorized(r, c)) { c.Fail(401, "not allowed"); return; }
        if (p == "/api/live")
        {
            Server.AddStream(c);
            c.Event(Hub.Snapshot(Config.Json, Page.Version));
            return;
        }
        if (p == "/api/ok") { c.Ok(); return; }
        if (p.StartsWith("/api/"))
        {
            if (r.Method != "POST") { c.Fail(405, "POST only"); return; }
            int n = r.Qi("n") ?? 0;
            switch (p)
            {
                case "/api/press": RunKey(r.Q("k") ?? "", r.Q("d") is string dn ? dn == "1" : null); break;
                case "/api/act/apps": Pf.Act("apps", n); break;
                case "/api/act/clip": Pf.Act("clip", n); break;
                case "/api/act/pick": Pf.Act("pick", n); break;
                case "/api/act/media": Pf.Act("media", n); break;
                case "/api/act/obs":
                    if (n == 9 || !Pf.Locked) Obs.Act(n); else Log.W($"obs: refused, the {Pf.Kind} is locked");
                    break;
                case "/api/act/audio":
                    if (n == 9 || !Pf.Locked) Audio?.Act(n, r.Q("k")); else Log.W($"app audio: refused, the {Pf.Kind} is locked");
                    break;
                default: c.Fail(404, "no such thing"); return;
            }
            c.Ok();
            return;
        }
        if (p == "/obs/frame.jpg")
        {
            // OBS's picture, one at a time: X-Wait says how long the page waits before it asks for the next (ms)
            if (Pf.Locked) { c.Send(503, "text/plain", "locked"u8.ToArray(), new Dictionary<string, string> { ["X-Wait"] = "3000" }); return; }
            Obs.Frame(Math.Max(64, Math.Min(1920, r.Qi("w") ?? 960)), (jpg, wait) =>
            {
                var h = new Dictionary<string, string> { ["X-Wait"] = wait.ToString() };
                if (jpg != null) c.Send(200, "image/jpeg", jpg, h); else c.Send(503, "text/plain", "no picture"u8.ToArray(), h);
            });
            return;
        }
        if (p == "/appicon")
        {
            string? b = r.Q("b"), a = r.Q("a"), pp = r.Q("p");
            if (b != null && !Regex.IsMatch(b, "^[^\\x00-\\x1f/]{1,400}$")) b = null; // an app id or a program's path
            if (a != null && (a.Contains('/') || a.Contains('\\') || a.Length >= 200)) a = null;
            if (pp != null && pp.Length >= 2000) pp = null;
            var f = Pf.KeyIcon(b, b == null ? a : null, b == null && a == null ? pp : null);
            if (f != null && Util.ReadBytes(f) is byte[] d) c.Send(200, "image/png", d, new Dictionary<string, string> { ["Cache-Control"] = "max-age=86400" });
            else c.Fail(404, "no icon");
            return;
        }
        string? file = null, type = "image/png", cache = "max-age=604800";
        var name = p[(p.LastIndexOf('/') + 1)..];
        if (p.StartsWith("/icon/") && iconName.IsMatch(name)) { file = K.P("icons", name); cache = "max-age=86400"; }
        else if (p.StartsWith("/clip/") && clipName.IsMatch(name)) { file = K.P("clip", "blobs", name); if (name.EndsWith(".jpg")) type = "image/jpeg"; }
        else if (p.StartsWith("/pick/") && pickName.IsMatch(name)) { file = K.P("pick", name); type = "image/jpeg"; }
        if (file != null && Util.ReadBytes(file) is byte[] fd) c.Send(200, type, fd, new Dictionary<string, string> { ["Cache-Control"] = cache });
        else c.Fail(404, "not found");
    }

    /// down: null = a tap; true / false = a "keys" key that holds, pressed or let go on the phone
    void RunKey(string id, bool? down = null)
    {
        if (down == false) { Pf.HoldKey(id, "", false); return; } // letting go is always allowed
        if (Config.Key(id) is not JsonObject k || J.Obj(k["action"]) is not JsonObject a || J.S(a["type"]) is not string t) { Log.W($"shortcut {id}: not found"); return; }
        if (Pf.Locked) { Log.W($"shortcut {id}: refused, the {Pf.Kind} is locked"); return; }
        if (down == true) { if (t == "keys" && J.B(a["hold"]) == true && J.S(a["keys"]) is string b) Pf.HoldKey(id, b, true); return; }
        if (t == "obs") { Obs.RunKey(a); return; } // the same on every computer
        Pf.RunKey(k);
    }

    static readonly Regex deviceId = new("^[A-Za-z0-9-]{8,64}$");

    /// A phone pairs over Wi‑Fi, with the password or a QR code. Only JSON is accepted, which a web page cannot send here
    /// without asking first (and nothing here answers that ask).
    void Pair(Request r, Conn c)
    {
        if (r.Method != "POST") { c.Fail(405, "POST only"); return; }
        var b = (r.H("content-type") ?? "").ToLowerInvariant().StartsWith("application/json") ? J.Obj(J.Parse(r.Body)) : null;
        var id = J.S(b?["id"]);
        string? pw = J.S(b?["password"]), ticket = J.S(b?["ticket"]);
        if (b == null || id == null || !deviceId.IsMatch(id) || (pw == null && ticket == null)) { c.Json(new JsonObject { ["error"] = "bad" }, 400); return; }
        var name = (J.S(b["name"]) ?? "Phone").Trim();
        switch (Wireless.Pair(pw, ticket, id, name.Length == 0 ? "Phone" : name))
        {
            case Wireless.PairResult.Ok ok:
                var ips = new JsonArray();
                foreach (var a in Wireless.Addresses()) ips.Add((JsonNode?)(a));
                c.Json(new JsonObject { ["token"] = ok.Token, ["mac"] = new JsonObject { ["id"] = Wireless.HostId, ["name"] = Wireless.Name },
                    ["fp"] = Wireless.Fingerprint, ["port"] = K.LanPort, ["ips"] = ips });
                break;
            case Wireless.PairResult.Wrong w: c.Json(new JsonObject { ["error"] = "wrong", ["left"] = w.Left }, 403); break;
            case Wireless.PairResult.LockedOut l:
                c.Json(new JsonObject { ["error"] = "locked", ["until"] = (long)(l.Until * 1000),
                    ["minutes"] = Math.Max(1, (int)Math.Ceiling((l.Until - Util.NowSec()) / 60)) }, 429);
                break;
            case Wireless.PairResult.Off: c.Json(new JsonObject { ["error"] = "off" }, 409); break;
            case Wireless.PairResult.Expired: c.Json(new JsonObject { ["error"] = "expired" }, 410); break;
        }
    }

    // ---------- the Customise window's bridge: call(op, data) ----------
    JsonNode? appList;

    /// Resolves with what the page expects (a JSON string for most ops; true or "" for some); throws to reject.
    public async Task<JsonNode?> Call(string op, JsonNode? data)
    {
        switch (op)
        {
            case "host":
                var f = new JsonArray();
                foreach (var x in Pf.Features) f.Add((JsonNode?)(x));
                return J.Str(new JsonObject { ["os"] = Pf.Os, ["name"] = Wireless.Name, ["features"] = f });
            case "getConfig":
                return Encoding.UTF8.GetString(Config.Json);
            case "saveConfig":
                if (J.S(data) is not string s || J.Obj(J.Parse(s)) is not JsonObject d) throw new BridgeError("bad settings");
                var saved = Config.Save(d);
                Log.W("customise: settings saved");
                return J.Str(saved);
            case "defaults":
                return J.Str(Config.CleanDefaults());
            case "icons":
                return Res.Text("web/phone/icons.json") ?? "{}";
            case "status":
                return J.Str(new JsonObject { ["phone"] = Adb.Status, ["connected"] = Adb.Connected, ["ax"] = true, ["version"] = K.Version });
            case "listApps":
                appList ??= await Pf.ListApps();
                return J.Str(appList);
            case "appIcon":
                return J.S(data) is string id ? await Pf.AppIcon(id) : "";
            case "chooseFile":
                return await Pf.ChooseFile();
            case "wireless":
                return J.Str(Wireless.Status());
            case "setPassword":
                return Wireless.SetPassword(J.S(data) ?? "") ?? ""; // "" = done, else what is wrong
            case "qr":
                if (Wireless.QrLink() is not var (link, until) || Qr.DataUrl(link) is not string img)
                    return J.Str(new JsonObject { ["error"] = Wireless.Listening ? $"This {Pf.Kind} has no Wi‑Fi address" : "Turn on Wi‑Fi first" });
                return J.Str(new JsonObject { ["img"] = img, ["until"] = (long)(until * 1000) });
            case "qrDone":
                Wireless.RetireTicket();
                return true;
            case "removeDevice":
                Wireless.Remove(J.S(data) ?? "");
                return true;
            case "obs":
                return J.Str(Obs.Status());
            case "obsSet":
                if (J.S(data) is not string os || J.Obj(J.Parse(os)) is not JsonObject od) throw new BridgeError("bad settings");
                Obs.Set(od);
                return J.Str(Obs.Status());
            case "openAX":
                Pf.OpenAX();
                return true;
            default:
                throw new BridgeError("unknown");
        }
    }
    /// the Customise window closed: its app list goes, and a QR code on screen stops working
    public void CustomiseClosed() { appList = null; Wireless.RetireTicket(); }
}

public sealed class BridgeError(string m) : Exception(m);

/// A QR code as a PNG data URL: black on white, sharp pixels (8 per module), error correction M.
public static class Qr
{
    public static string? DataUrl(string text)
    {
        try
        {
            using var gen = new QRCoder.QRCodeGenerator();
            using var data = gen.CreateQrCode(text, QRCoder.QRCodeGenerator.ECCLevel.M);
            var png = new QRCoder.PngByteQRCode(data).GetGraphic(8);
            return "data:image/png;base64," + Convert.ToBase64String(png);
        }
        catch (Exception e) { Log.W("qr: " + e.Message); return null; }
    }
}
