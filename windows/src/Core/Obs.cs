// MyDock: OBS Studio on the phone, through OBS's own WebSocket server (obs-websocket 5, inside OBS 28 and newer).
// The same as mac/Sources/Obs.swift: connected only while a tile or key needs OBS, to this computer only; the port and
// password in obs.json, never in the settings that go to the phones. Events keep the phone's "obs" item current; while
// an OBS tile is on the phone's screen, stats every 2 s, the audio meters, and the program's picture on a ladder that
// steps down whenever OBS shows strain.
//
// act codes: 9 the page is on screen; 1 start recording, 2 stop recording, 3 pause or resume, 4 chapter marker,
// 5 start streaming, 6 stop streaming, 7 save the replay buffer; 100 + i scene i, 200 + i mute or unmute audio input i.

using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace MyDock;

public sealed class Obs
{
    readonly Hub hub;
    readonly string file = K.P("obs.json");
    public int Port { get; private set; } = 4455;
    string password = "";
    public bool Control { get; private set; } = true;
    /// off (not used), connecting, on, noobs (nothing answers), auth (password wrong or missing)
    public string State { get; private set; } = "off";
    public Action? OnState;

    bool used, identified, meters, queued;
    List<string> keyInputs = [];
    ClientWebSocket? ws;
    CancellationTokenSource? cts;
    Tick? retry, poller;
    int nextId;
    readonly Dictionary<string, Action<JsonObject?>> pending = new();
    DateTime wantUntil = DateTime.MinValue;

    string scene = "";
    List<string> scenes = [];
    List<(string name, string kind)> audio = [];
    readonly Dictionary<string, bool> muted = new();
    JsonObject rec = Off(true), stream = Off(false), stats = new();
    double meterAt;
    readonly Dictionary<string, int> meterLevels = new();

    readonly record struct Level(int W, int Q, double Fps);
    static readonly Level[] ladder = [new(1280, 65, 5), new(960, 55, 5), new(960, 45, 3), new(640, 40, 2), new(480, 35, 1)];
    int level = 1;
    DateTime calmSince = DateTime.UtcNow;
    (double render, double output)? lastSkip;
    readonly List<double> rtts = [];

    static JsonObject Off(bool paused)
    {
        var o = new JsonObject { ["on"] = false, ["ms"] = 0, ["t"] = 0 };
        if (paused) o["paused"] = false;
        return o;
    }

    public Obs(Hub hub) { this.hub = hub; Load(); }

    // ---------- settings ----------
    void Load()
    {
        var d = J.Obj(J.ReadFile(file)) ?? new JsonObject();
        Port = Math.Max(1, Math.Min(65535, J.I(d["port"]) ?? 4455));
        password = J.S(d["password"]) ?? "";
        Control = J.B(d["control"]) ?? true;
    }
    /// with the names OBS has, for Customise to offer when a key switches scenes or mutes an input
    public JsonObject Status()
    {
        var sc = new JsonArray(); var ins = new JsonArray();
        if (State == "on")
        {
            foreach (var s in scenes) sc.Add((JsonNode?)s);
            foreach (var n in audio.Select(a => a.name).Concat(muted.Keys).Distinct().Order(StringComparer.Ordinal)) ins.Add((JsonNode?)n);
        }
        return new() { ["port"] = Port, ["hasPassword"] = password.Length > 0, ["control"] = Control, ["state"] = State, ["used"] = used, ["scenes"] = sc, ["inputs"] = ins };
    }
    public void Set(JsonObject d)
    {
        var (oldPort, oldPassword) = (Port, password);
        if (J.I(d["port"]) is int p) Port = Math.Max(1, Math.Min(65535, p));
        if (J.S(d["password"]) is string pw) password = Config.Cut(pw, 200);
        if (J.B(d["control"]) is bool c) Control = c;
        Util.WriteAtomic(file, J.Bytes(new JsonObject { ["port"] = Port, ["password"] = password, ["control"] = Control }));
        Publish();
        if (used && (Port != oldPort || password != oldPassword)) { Disconnect(); Connect(); } // the control switch needs no new connection
    }

    public void Configure(Config config)
    {
        keyInputs = config.Keys.Concat(config.Tiles).Select(k => J.Obj(k["action"])).Where(a => J.S(a?["type"]) == "obs" && J.S(a?["obs"]) == "mute")
            .Select(a => J.S(a!["target"])).OfType<string>().Distinct().Order(StringComparer.Ordinal).ToList();
        var need = config.ObsUsed;
        if (need == used) { if (identified) RefreshMutes(); return; }
        used = need;
        if (used) Connect();
        else { Disconnect(); State = "off"; hub.Remove("obs"); hub.Remove("obs-meters"); OnState?.Invoke(); }
    }

    // ---------- the connection (state on the main loop; the socket's reads off it) ----------
    void Connect()
    {
        retry?.Dispose(); retry = null;
        if (!used || ws != null) return;
        SetState("connecting");
        var s = ws = new ClientWebSocket();
        s.Options.Proxy = null; // straight to this computer
        var c = cts = new CancellationTokenSource();
        _ = Task.Run(() => Run(s, c.Token)); // off the main loop: a picture is a few hundred KB of JSON to read
    }

    async Task Run(ClientWebSocket s, CancellationToken ct)
    {
        try
        {
            await s.ConnectAsync(new Uri($"ws://127.0.0.1:{Port}"), ct);
            var buf = new byte[1 << 16];
            var msg = new MemoryStream();
            while (true)
            {
                var r = await s.ReceiveAsync(buf, ct);
                if (r.MessageType == WebSocketMessageType.Close) break;
                msg.Write(buf, 0, r.Count);
                if (msg.Length > 16 << 20) break; // a picture is far smaller
                if (!r.EndOfMessage) continue;
                var o = J.Obj(J.Parse(msg.ToArray()));
                msg.SetLength(0);
                if (o != null) Main.Post(() => { if (ws == s) Message(o); });
            }
        }
        catch (Exception) { }
        var auth = (int?)s.CloseStatus == 4009; // OBS did not take the password
        Main.Post(() => { if (ws == s) Lost(auth ? "auth" : "noobs"); });
    }

    void Disconnect()
    {
        retry?.Dispose(); retry = null;
        poller?.Dispose(); poller = null;
        cts?.Cancel(); cts = null;
        try { ws?.Dispose(); } catch { }
        ws = null;
        identified = false;
        meters = false;
        var p = pending.Values.ToList();
        pending.Clear();
        foreach (var cb in p) cb(null);
    }

    void Lost(string why)
    {
        if (ws == null) return;
        Disconnect();
        SetState(why);
        if (used) retry = Main.After(why == "auth" ? 60 : 5, Connect); // after a wrong password only new settings help
    }

    void SetState(string s)
    {
        if (s == State) return;
        if (s == "on" || State == "on") Log.W("obs: " + s);
        State = s;
        Publish();
        OnState?.Invoke();
    }

    void SendRaw(int op, JsonObject d)
    {
        if (ws is not ClientWebSocket s) return;
        var b = J.Bytes(new JsonObject { ["op"] = op, ["d"] = d });
        Main.Background(() =>
        {
            lock (s) // one message at a time on a socket
            {
                try { s.SendAsync(b, WebSocketMessageType.Text, true, CancellationToken.None).GetAwaiter().GetResult(); }
                catch (Exception) { Main.Post(() => { if (ws == s) Lost("noobs"); }); }
            }
        });
    }

    /// One request; done gets the answer's responseData (null on any failure). Gives up after 5 s.
    void Request(string type, JsonObject? data = null, Action<JsonObject?>? done = null)
    {
        if (!identified) { done?.Invoke(null); return; }
        var id = (++nextId).ToString();
        pending[id] = r => done?.Invoke(r);
        var d = new JsonObject { ["requestType"] = type, ["requestId"] = id };
        if (data != null) d["requestData"] = data;
        SendRaw(6, d);
        Main.After(5, () => { if (pending.Remove(id, out var cb)) cb(null); });
    }

    const int Subscriptions = 1 | 2 | 4 | 8 | 64; // General, Config, Scenes, Inputs, Outputs: the events Event() uses
    const int MeterEvents = 1 << 16;   // InputVolumeMeters, 20 a second

    void Message(JsonObject m)
    {
        var d = J.Obj(m["d"]) ?? new JsonObject();
        switch (J.I(m["op"]))
        {
            case 0: // Hello: answer with the password, if OBS asks for one
                var id = new JsonObject { ["rpcVersion"] = 1, ["eventSubscriptions"] = Subscriptions };
                if (J.Obj(d["authentication"]) is JsonObject a && J.S(a["challenge"]) is string ch && J.S(a["salt"]) is string salt)
                {
                    if (password.Length == 0) { Lost("auth"); return; }
                    var secret = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(password + salt)));
                    id["authentication"] = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(secret + ch)));
                }
                SendRaw(1, id);
                break;
            case 2: // Identified
                identified = true;
                SetState("on");
                RefreshAll();
                poller ??= Main.Every(2, TickStats);
                break;
            case 5:
                Event(J.S(d["eventType"]) ?? "", J.Obj(d["eventData"]) ?? new JsonObject());
                break;
            case 7:
                if (J.S(d["requestId"]) is not string rid || !pending.Remove(rid, out var cb)) return;
                var st = J.Obj(d["requestStatus"]);
                var ok = J.B(st?["result"]) ?? false;
                if (!ok) Log.W($"obs: {J.S(d["requestType"])}: {J.S(st?["comment"]) ?? "code " + J.I(st?["code"])}");
                cb(ok ? J.Obj(d["responseData"]) ?? new JsonObject() : null);
                break;
        }
    }

    // ---------- what OBS is doing ----------
    // a scene collection's sources arrive one event each: ask once they have settled
    Tick? refreshT;
    void RefreshSoon() { refreshT?.Dispose(); refreshT = Main.After(0.3, () => { refreshT = null; if (identified) RefreshAll(); }); }

    void RefreshAll()
    {
        Request("GetSceneList", null, TakeScenes);
        Request("GetSpecialInputs", null, r =>
        {
            if (r == null) return;
            audio = [];
            foreach (var k in new[] { "mic1", "mic2", "mic3", "mic4", "desktop1", "desktop2" })
                if (J.S(r[k]) is { Length: > 0 } n) audio.Add((n, k.StartsWith("mic") ? "mic" : "desktop"));
            RefreshMutes();
        });
        RefreshOutputs();
    }
    void TakeScenes(JsonObject? r)
    {
        if (r == null) return;
        // OBS numbers its scenes from the bottom of its list: the phone shows them as OBS does, top first
        scenes = (J.Arr(r["scenes"]) ?? []).OfType<JsonObject>().OrderByDescending(x => J.I(x["sceneIndex"]) ?? 0)
            .Select(x => J.S(x["sceneName"])).OfType<string>().Take(24).ToList();
        if (J.S(r["currentProgramSceneName"]) is string s) scene = s;
        Publish();
    }
    void RefreshMutes()
    {
        foreach (var n in audio.Select(a => a.name).Concat(keyInputs).Distinct())
            Request("GetInputMute", new JsonObject { ["inputName"] = n }, r =>
            {
                if (J.B(r?["inputMuted"]) is bool m) muted[n] = m; else muted.Remove(n);
                Publish();
            });
    }
    void RefreshOutputs()
    {
        Request("GetRecordStatus", null, r =>
        {
            if (r == null) return;
            var on = J.B(r["outputActive"]) ?? false; var paused = J.B(r["outputPaused"]) ?? false;
            if (J.B(rec["on"]) == on && J.B(rec["paused"]) == paused && (on || J.I(rec["ms"]) == 0)) return; // the phone counts on its own: nothing new to send
            rec = new JsonObject { ["on"] = on, ["paused"] = paused, ["ms"] = (long)(J.D(r["outputDuration"]) ?? 0), ["t"] = Util.NowMs() };
            Publish();
        });
        Request("GetStreamStatus", null, r =>
        {
            if (r == null) return;
            var on = J.B(r["outputActive"]) ?? false;
            if (J.B(stream["on"]) == on && (on || J.I(stream["ms"]) == 0)) return;
            stream = new JsonObject { ["on"] = on, ["ms"] = (long)(J.D(r["outputDuration"]) ?? 0), ["t"] = Util.NowMs() };
            Publish();
        });
    }

    void Event(string type, JsonObject d)
    {
        switch (type)
        {
            case "CurrentProgramSceneChanged": if (J.S(d["sceneName"]) is string s) { scene = s; Publish(); } break;
            case "SceneListChanged": case "SceneNameChanged": case "SceneCreated": case "SceneRemoved": Request("GetSceneList", null, TakeScenes); break;
            case "InputMuteStateChanged":
                if (J.S(d["inputName"]) is string n && J.B(d["inputMuted"]) is bool m) { muted[n] = m; Publish(); }
                break;
            case "InputNameChanged": case "InputCreated": case "InputRemoved": case "CurrentSceneCollectionChanged": RefreshSoon(); break;
            case "RecordStateChanged": case "StreamStateChanged": RefreshOutputs(); break;
            case "InputVolumeMeters": TakeMeters(d); break;
            case "ExitStarted": Lost("noobs"); break; // OBS is quitting
        }
    }

    /// The loudest channel of each input, in dB (-60 to 0), at most 8 times a second.
    void TakeMeters(JsonObject d)
    {
        var names = audio.Select(a => a.name).ToHashSet();
        foreach (var i in (J.Arr(d["inputs"]) ?? []).OfType<JsonObject>())
        {
            if (J.S(i["inputName"]) is not string n || !names.Contains(n)) continue;
            double peak = 0;
            foreach (var ch in (J.Arr(i["inputLevelsMul"]) ?? []).OfType<JsonArray>())
                if (ch.Count > 1 && J.D(ch[1]) is double p) peak = Math.Max(peak, p);
            meterLevels[n] = (int)Math.Round(Math.Max(-60, Math.Min(0, 20 * Math.Log10(Math.Max(peak, 1e-6)))));
        }
        var now = Util.NowSec();
        if (now - meterAt < 0.125) return;
        meterAt = now;
        var o = new JsonObject();
        foreach (var kv in meterLevels) o[kv.Key] = kv.Value;
        hub.Set("obs-meters", o, 3);
    }

    // ---------- while an OBS tile is on the phone's screen ----------
    bool Wanted => DateTime.UtcNow < wantUntil;
    void Want()
    {
        wantUntil = DateTime.UtcNow.AddSeconds(25);
        if (identified && !meters) { meters = true; SendRaw(3, new JsonObject { ["eventSubscriptions"] = Subscriptions | MeterEvents }); }
    }
    void TickStats()
    {
        if (!identified) return;
        if (!Wanted)
        {
            if (meters) { meters = false; SendRaw(3, new JsonObject { ["eventSubscriptions"] = Subscriptions }); meterLevels.Clear(); hub.Remove("obs-meters"); }
            if (stats.Count > 0) { stats = new JsonObject(); Publish(); }
            return;
        }
        RefreshOutputs();
        Request("GetStats", null, TakeStats);
    }

    void TakeStats(JsonObject? r)
    {
        if (r == null) return;
        double N(string k) => J.D(r[k]) ?? 0;
        double fps = N("activeFps"), render = N("averageFrameRenderTime"), cpu = N("cpuUsage"), rs = N("renderSkippedFrames"), os = N("outputSkippedFrames"), ot = N("outputTotalFrames");
        var bad = new List<string>();
        if (lastSkip is var (lr, lo))
        {
            if (rs > lr) bad.Add("lagged frames");
            if (os > lo) bad.Add("skipped frames");
        }
        lastSkip = (rs, os);
        if (fps > 0 && render > 0.6 * 1000 / fps) bad.Add($"render {render:0.0} ms");
        if (cpu > 80) bad.Add($"CPU {(int)cpu}%");
        var rtt = rtts.Count == 0 ? 0 : rtts.Average();
        rtts.Clear();
        if (rtt > 0.15) bad.Add($"pictures take {(int)(rtt * 1000)} ms");
        if (bad.Count > 0)
        {
            if (level < ladder.Length - 1) { level++; Log.W($"obs: picture down to level {level} ({string.Join(", ", bad)})"); }
            calmSince = DateTime.UtcNow;
        }
        else if (level > 0 && (DateTime.UtcNow - calmSince).TotalSeconds > 15) { level--; calmSince = DateTime.UtcNow; }
        stats = new JsonObject
        {
            ["fps"] = Math.Round(fps, 1), ["cpu"] = (int)Math.Round(cpu), ["render"] = Math.Round(render, 1),
            ["drop"] = ot > 0 ? Math.Round(os / ot * 100, 1) : 0, ["disk"] = Math.Round(N("availableDiskSpace") / 1024, 1),
        };
        Publish();
    }

    /// The program's picture as a JPEG at most w pixels wide, and how long the phone waits before the next (ms).
    public void Frame(int w, Action<byte[]?, int> done)
    {
        Want();
        if (!identified || scene.Length == 0) { done(null, 2000); return; }
        var l = ladder[level];
        var t0 = DateTime.UtcNow;
        Request("GetSourceScreenshot", new JsonObject { ["sourceName"] = scene, ["imageFormat"] = "jpg", ["imageWidth"] = Math.Max(64, Math.Min(w, l.W)), ["imageCompressionQuality"] = l.Q }, r =>
        {
            var took = (DateTime.UtcNow - t0).TotalSeconds;
            rtts.Add(took);
            byte[]? jpg = null;
            if (J.S(r?["imageData"]) is string s && s.IndexOf(',') is int comma and >= 0)
                try { jpg = Convert.FromBase64String(s[(comma + 1)..]); } catch { }
            done(jpg, jpg == null ? 1000 : Math.Max(0, (int)((1 / l.Fps - took) * 1000)));
        });
    }

    // ---------- from the phone ----------
    public void Act(int n)
    {
        if (n == 9) { Want(); return; }
        if (!Control || !identified) return;
        switch (n)
        {
            case 1: Request("StartRecord"); break;
            case 2: Request("StopRecord"); break;
            case 3: Request("ToggleRecordPause"); break;
            case 4: Request("CreateRecordChapter"); break; // OBS 30.2 and newer, recording to Hybrid MP4
            case 5: Request("StartStream"); break;
            case 6: Request("StopStream"); break;
            case 7: Request("SaveReplayBuffer"); break;
            case >= 100 and < 200 when n - 100 < scenes.Count: Request("SetCurrentProgramScene", new JsonObject { ["sceneName"] = scenes[n - 100] }); break;
            case >= 200 and < 300 when n - 200 < audio.Count: Request("ToggleInputMute", new JsonObject { ["inputName"] = audio[n - 200].name }); break;
        }
    }

    /// A key with action type "obs".
    public void RunKey(JsonObject a)
    {
        if (!Control || !identified) { Log.W("obs: key not run (" + (Control ? "OBS is not connected" : "phones may not control OBS") + ")"); return; }
        var target = J.S(a["target"]) ?? "";
        bool recOn = J.B(rec["on"]) == true, streamOn = J.B(stream["on"]) == true;
        switch (J.S(a["obs"]))
        {
            case "record": Request(recOn ? "StopRecord" : "StartRecord"); break;
            case "pause": if (recOn) Request("ToggleRecordPause"); break;
            case "chapter": Request("CreateRecordChapter"); break;
            case "stream": Request(streamOn ? "StopStream" : "StartStream"); break;
            case "replay": Request("SaveReplayBuffer"); break;
            case "scene": if (target.Length > 0) Request("SetCurrentProgramScene", new JsonObject { ["sceneName"] = target }); break;
            case "mute": if (target.Length > 0) Request("ToggleInputMute", new JsonObject { ["inputName"] = target }); break;
        }
    }

    // ---------- to the phone: one "obs" item, only on change ----------
    void Publish()
    {
        if (!used || queued) return;
        queued = true;
        Main.After(0.05, () =>
        {
            queued = false;
            if (!used) return;
            bool on = State == "on";
            var sc = new JsonArray(); var au = new JsonArray(); var mu = new JsonObject();
            if (on)
            {
                foreach (var s in scenes) sc.Add((JsonNode?)s);
                foreach (var (name, kind) in audio) au.Add((JsonNode?)new JsonObject { ["n"] = name, ["k"] = kind, ["m"] = muted.GetValueOrDefault(name) });
                foreach (var kv in muted) mu[kv.Key] = kv.Value;
            }
            hub.Set("obs", new JsonObject
            {
                ["state"] = State, ["control"] = Control, ["q"] = level,
                ["scene"] = on ? scene : "", ["scenes"] = sc, ["audio"] = au, ["muted"] = mu,
                ["rec"] = on ? rec.DeepClone() : Off(true), ["stream"] = on ? stream.DeepClone() : Off(false),
                ["stats"] = on && Wanted ? stats.DeepClone() : new JsonObject(),
            });
        });
    }
}
