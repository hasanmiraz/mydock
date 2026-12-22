// MyDock dev: the platform-neutral core (server, pairing, TLS, the phone page, settings) as a console app, to test on a
// Mac or Linux. Never on MyDock's own ports (it would meet the real MyDock), never advertised on the network, no adb.
//
//   MYDOCK_DATA=/tmp/mydock-test dotnet run --project windows/dev
//
// Ports: 18790 (the window), 18791 (Wi‑Fi) and 18792 (cable), or MYDOCK_PORT and the two after it. The window's key is in
// the file window-key in the data folder (the real MyDock never writes it down). Test-only route, with that key:
// POST /dev/call?op=<bridge op> with the op's data as the body, answers what the Customise window would get.
//
//   dotnet run --project windows/dev -- --clean a.json b.json    prints each file's settings after Config.Clean, one line each
//   (to compare with the Mac's rules; new random ids print as kRND / pRND)

using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using MyDock;

if (args is ["--clean", .. var cleanFiles])
{
    foreach (var f in cleanFiles)
    {
        if (J.Obj(J.ReadFile(f)) is not JsonObject given) { Console.WriteLine("not a JSON object"); continue; }
        var known = new HashSet<string>();
        void Ids(JsonNode? n)
        {
            if (n is JsonObject o) { if (J.S(o["id"]) is string s) known.Add(s); foreach (var kv in o) Ids(kv.Value); }
            else if (n is JsonArray a) foreach (var x in a) Ids(x);
        }
        Ids(given);
        var txt = J.Str(Config.Clean(given));
        // a made-up id is k or p + a base-36 hash that the file did not have
        Console.WriteLine(System.Text.RegularExpressions.Regex.Replace(txt, "\"(id|homePage)\":\"([kp])([0-9a-z]{9,13})\"", m => known.Contains(m.Groups[2].Value + m.Groups[3].Value) ? m.Value : $"\"{m.Groups[1].Value}\":\"{m.Groups[2].Value}RND\""));
    }
    return 0;
}

var port = int.TryParse(Environment.GetEnvironmentVariable("MYDOCK_PORT"), out var pp) ? pp : 18790;
if (port is 8790 or 8791) { Console.Error.WriteLine("not on MyDock's own ports"); return 1; }
K.Port = port; K.LanPort = port + 1; K.CablePort = port + 2;
Log.Echo = true;

var q = new BlockingCollection<Action>();
Main.Init(q.Add);
var pf = new DevPlatform();
var app = new App(pf);
q.Add(() =>
{
    app.Start();
    Util.WriteAtomic(K.P("window-key"), app.Server.WindowKey);
    var route = app.Server.Handler!;
    app.Server.Handler = (r, c) =>
    {
        if (r.Path != "/dev/call") { route(r, c); return; }
        if (c.Way != Way.Window || !app.Server.Authorized(r, c)) { c.Fail(401, "not allowed"); return; }
        var op = r.Q("op") ?? "";
        if (op == "qrLink") { c.Json(new JsonObject { ["value"] = app.Wireless.QrLink()?.link }); return; } // test only: the link a QR code holds
        JsonNode? data = r.Body.Length == 0 ? null : JsonValue.Create(Encoding.UTF8.GetString(r.Body));
        app.Call(op, data).ContinueWith(t => Main.Post(() =>
        {
            if (t.IsFaulted) c.Json(new JsonObject { ["error"] = t.Exception!.InnerException!.Message }, 400);
            else c.Json(new JsonObject { ["value"] = t.Result?.DeepClone() });
        }));
    };
    Console.WriteLine($"dev: http://127.0.0.1:{K.Port}/  (data {K.DataDir}); key in {K.P("window-key")}");
});
foreach (var a in q.GetConsumingEnumerable()) a();
return 0;

sealed class DevPlatform : IPlatform
{
    public string Os => "windows";
    public string Kind => "PC";
    public string FilesApp => "Explorer";
    public string[] Features => ["chromeProfiles", "vscode", "media", "usb", "wifi", "obs", "appAudio"];
    // MYDOCK_FAKE_AUDIO=1: made-up apps with sound, to try the Media page's tabs
    public IAudioSource? AudioSource { get; } = Environment.GetEnvironmentVariable("MYDOCK_FAKE_AUDIO") == "1" ? new FakeAudio() : null;
    public string ComputerName => "MyDock dev";
    public bool Locked => false;
    public IAdvertiser? Advertiser => null; // never on the network: a real phone would find it
    public string? AdbExe() => null;
    App? app;

    public void Start(App app)
    {
        this.app = app;
        app.Hub.Set("running-apps", new JsonObject { ["apps"] = new JsonArray(), ["here"] = true });
    }
    public void PhonesChanged() => Log.W($"dev: phones {app!.Phones}");
    public void PageOpened() => Log.W("dev: a page opened");
    public void RunKey(JsonObject key) => Log.W("dev: run " + J.Str(key));
    public void HoldKey(string id, string keys, bool down) => Log.W($"dev: hold {id} {keys} {(down ? "down" : "up")}");
    public void ReleaseKeys() => Log.W("dev: release keys");
    public bool Act(string kind, int n) { Log.W($"dev: act {kind} {n}"); return true; }
    public string? KeyIcon(string? b, string? a, string? p) => null;
    public Task<JsonNode?> ListApps() => Task.FromResult<JsonNode?>(new JsonArray());
    public Task<string> AppIcon(string id) => Task.FromResult("");
    public Task<string> ChooseFile() => Task.FromResult("");
    public void OpenAX() { }
}

/// Made-up apps with sound (MYDOCK_FAKE_AUDIO=1): Spotify, a browser with two tabs, a call app with only a volume. Every action
/// is logged and changes the state, as the real ones would.
sealed class FakeAudio : IAudioSource
{
    readonly List<AudioApp> apps =
    [
        new() { Key = "spotify.exe", Name = "Spotify", Icon = "spotify.exe", Sound = true, Vol = 70, Muted = false,
            Items = [new() { Title = "Teardrop", Sub = "Massive Attack — Mezzanine", Can = "pnb", Playing = true }] },
        new() { Key = "chrome", Name = "Google Chrome", Icon = "Chrome", Sound = true, Vol = 100, Muted = false,
            Items = [new() { Title = "Lo-fi beats to study to - YouTube", Can = "pnb", Playing = true }, new() { Title = "Podcast episode 42", Sub = "Some podcast", Can = "p", Playing = false }] },
        new() { Key = "discord", Name = "Discord", Icon = "", Sound = false, Vol = 35, Muted = true },
    ];
    public string? Hint => null;
    public List<AudioApp> List() => apps.Select(a => new AudioApp { Key = a.Key, Name = a.Name, Icon = a.Icon, Sound = a.Sound, Vol = a.Vol, Muted = a.Muted, Tag = a,
        Items = a.Items.Select(i => new AudioItem { Title = i.Title, Sub = i.Sub, Can = i.Can, Playing = i.Playing, Vol = i.Vol, Muted = i.Muted, Tag = i }).ToList() }).ToList();
    public void Do(AudioApp app, AudioItem? item, int code)
    {
        Log.W($"dev: audio {app.Name} / {item?.Title ?? "(app)"}: {code}");
        var a = (AudioApp)app.Tag!;
        if (item?.Tag is AudioItem i) { if (code == 1) i.Playing = !(i.Playing ?? false); return; }
        if (code == 6) a.Muted = !(a.Muted ?? false);
        if (code >= 100) { a.Vol = code - 100; if (a.Vol > 0) a.Muted = false; }
        if (code == 1 && a.Items.Count > 0) a.Items[0].Playing = !(a.Items[0].Playing ?? false);
    }
}
