// MyDock: every app with sound, for the Media page's tabs (mac/Sources/AppAudio.swift does the same on the Mac).
// The platform lists what it finds (IAudioSource: Windows' audio sessions and media sessions); this keeps the list on the
// phone as the "media-apps" push key and turns the phone's actions into calls on the listed things.
//
// Nothing is looked at while the Media page is not on the phone's screen: act 9 (repeated by the page every 8 s) keeps the
// list fresh, every 1.5 s, for 25 s.
//
// act codes: 9 the page is on screen; else n = app * 100000 + item * 1000 + code, app 1-based in the list last sent, item
// 0 for the app itself or 1-based in its items; code 1 play/pause, 2 next, 3 previous, 6 mute on/off, 100…200 volume 0…100 %.

using System.Text.Json.Nodes;

namespace MyDock;

/// An app with sound: its own volume and mute when the platform has them (null: it has not), and what plays in it.
public sealed class AudioApp
{
    public string Key = "", Name = "", Icon = "";   // Icon: an app id for /appicon?b=, or ""
    public bool Sound;                               // making sound right now
    public int? Vol;                                 // 0–100
    public bool? Muted;
    public List<AudioItem> Items = [];
    public object? Tag;                              // the platform's own handle
}

/// One thing that plays inside an app: a track, a browser tab. Can: p play/pause, n next, b previous, v volume, m mute.
public sealed class AudioItem
{
    public string Title = "", Sub = "", Can = "";
    public bool? Playing;
    public int? Vol;
    public bool? Muted;
    public object? Tag;
}

public interface IAudioSource
{
    /// what has sound now (blocking: called off the main loop, one call at a time)
    List<AudioApp> List();
    /// does code (as in act) to an app, or to one of its items (off the main loop, after List)
    void Do(AudioApp app, AudioItem? item, int code);
    /// a sentence for the page when something needs the person (a permission), or null
    string? Hint { get; }
}

public sealed class AppAudio
{
    readonly Hub hub;
    readonly IAudioSource src;
    readonly SerialQueue q = new("app-audio");
    List<AudioApp> shown = [];                       // the list last sent (the queue's)
    DateTime wantUntil = DateTime.MinValue;          // main loop
    Tick? tick;
    bool busy;

    public AppAudio(Hub hub, IAudioSource src) { this.hub = hub; this.src = src; }

    public void Act(int n)
    {
        if (n == 9) { Want(); return; }
        int a = n / 100000, i = n / 1000 % 100, code = n % 1000;
        if (a < 1 || !(code is 1 or 2 or 3 or 6 || code is >= 100 and <= 200)) return;
        Want();
        q.Post(() =>
        {
            if (a > shown.Count) return;
            var app = shown[a - 1];
            var item = i == 0 ? null : i <= app.Items.Count ? app.Items[i - 1] : null;
            if (i > 0 && item == null) return;
            try { src.Do(app, item, code); } catch (Exception e) { Log.W("app audio: " + e.Message); }
            Thread.Sleep(150); // let it take effect, then show it
            Refresh();
        });
    }

    void Want()
    {
        var was = DateTime.UtcNow < wantUntil;
        wantUntil = DateTime.UtcNow.AddSeconds(25);
        if (was) return;
        tick ??= Main.Every(1.5, Poll, 0);
    }

    void Poll()
    {
        if (DateTime.UtcNow >= wantUntil) { tick?.Dispose(); tick = null; return; }
        if (busy) return;
        busy = true;
        q.Post(() => { Refresh(); Main.Post(() => busy = false); });
    }

    /// on the queue
    void Refresh()
    {
        List<AudioApp> l;
        try { l = src.List(); } catch (Exception e) { Log.W("app audio: " + e.Message); return; }
        // the ones making sound first, then by name; at most 24 apps of 12 items
        l = l.OrderByDescending(x => x.Sound).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).Take(24).ToList();
        foreach (var x in l) if (x.Items.Count > 12) x.Items = x.Items.Take(12).ToList();
        shown = l;
        var o = Json(l, src.Hint);
        Main.Post(() => hub.Set("media-apps", o));
    }

    public static JsonObject Json(List<AudioApp> l, string? hint)
    {
        var apps = new JsonArray();
        foreach (var x in l)
        {
            var items = new JsonArray();
            foreach (var it in x.Items)
                items.Add((JsonNode?)new JsonObject
                {
                    ["title"] = it.Title, ["sub"] = it.Sub, ["can"] = it.Can, ["playing"] = it.Playing,
                    ["vol"] = it.Vol, ["muted"] = it.Muted,
                });
            apps.Add((JsonNode?)new JsonObject
            {
                ["key"] = x.Key, ["name"] = x.Name, ["icon"] = x.Icon, ["sound"] = x.Sound, ["vol"] = x.Vol, ["muted"] = x.Muted, ["items"] = items,
            });
        }
        var o = new JsonObject { ["apps"] = apps };
        if (hint != null) o["hint"] = hint;
        return o;
    }
}
