// MyDock for Windows: the Media page: play/pause, next, previous, volume and mute for whatever plays on the PC
// (mac/Sources/Media.swift). Nothing polls. What is playing comes from Windows' media sessions (the ones the volume
// flyout shows: Spotify, browsers, Media Player…), with their change events; volume and mute come from Core Audio's
// callbacks on the default output device, which is followed when it changes. One small "media" item goes to the phone,
// only on change.
//
// act codes: 1 play/pause, 2 next, 3 previous, 4 volume up, 5 volume down, 6 mute on/off, 1000…1100 volume 0…100 %

using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Windows.Media.Control;

namespace MyDock.Win;

public sealed class Media
{
    readonly Hub hub;
    IMMDeviceEnumerator? en;
    IAudioEndpointVolume? vol;
    string outName = "";
    readonly VolumeCb volCb;
    readonly DeviceCb devCb;
    GlobalSystemMediaTransportControlsSessionManager? mgr;
    GlobalSystemMediaTransportControlsSession? session;
    JsonObject? track;
    bool queued;
    Guid ctx = Guid.NewGuid();

    public Media(Hub hub)
    {
        this.hub = hub;
        volCb = new VolumeCb(() => Main.Post(Publish));
        devCb = new DeviceCb(() => Main.Post(Follow));
    }

    public void Start()
    {
        en = N.Com<IMMDeviceEnumerator>(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"));
        en?.RegisterEndpointNotificationCallback(devCb);
        Follow();
        _ = Sessions();
    }

    public void Stop()
    {
        try { if (vol != null) vol.UnregisterControlChangeNotify(volCb); } catch { }
        try { en?.UnregisterEndpointNotificationCallback(devCb); } catch { }
    }

    // ---------- volume (Core Audio, on the default output device) ----------
    static readonly PROPERTYKEY friendlyName = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 14);
    static Guid iidVol = typeof(IAudioEndpointVolume).GUID;

    void Follow()
    {
        if (vol != null)
        {
            try { vol.UnregisterControlChangeNotify(volCb); } catch { }
            Marshal.ReleaseComObject(vol);
            vol = null;
        }
        outName = "";
        if (en != null && en.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out var dev) == 0 && dev != null)
        {
            try
            {
                if (dev.Activate(ref iidVol, 0x17 /* CLSCTX_ALL */, IntPtr.Zero, out var o) == 0 && o is IAudioEndpointVolume v)
                {
                    vol = v;
                    vol.RegisterControlChangeNotify(volCb);
                }
                if (dev.OpenPropertyStore(0 /* STGM_READ */, out var st) == 0 && st != null)
                {
                    var k = friendlyName;
                    if (st.GetValue(ref k, out var pv) == 0) { outName = pv.Str ?? ""; N.PropVariantClear(ref pv); }
                    Marshal.ReleaseComObject(st);
                }
            }
            catch (Exception e) { Log.W("media: the output device: " + e.Message); }
            finally { Marshal.ReleaseComObject(dev); }
        }
        Publish();
    }

    float? Volume() => vol != null && vol.GetMasterVolumeLevelScalar(out var v) == 0 ? v : null;
    bool? Muted() => vol != null && vol.GetMute(out var m) == 0 ? m : null;
    void SetVolume(float v)
    {
        if (vol == null) return;
        v = Math.Clamp(v, 0, 1);
        vol.SetMasterVolumeLevelScalar(v, ref ctx);
        if (v > 0 && Muted() == true) SetMuted(false); // turning it up means wanting to hear it, as the keyboard does
    }
    void SetMuted(bool on) => vol?.SetMute(on, ref ctx);
    /// in sixteenths, as on the Mac
    void Step(int d) { if (Volume() is float v) SetVolume((MathF.Round(v * 16) + d) / 16); }

    // ---------- what is playing (Windows' media sessions) ----------
    async Task Sessions()
    {
        try
        {
            mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            mgr.CurrentSessionChanged += (_, _) => Main.Post(Current);
            Current();
        }
        catch (Exception e) { Log.W("media: Windows' media sessions are not available: " + e.Message); }
    }

    void Current()
    {
        var s = mgr?.GetCurrentSession();
        if (ReferenceEquals(s, session)) { _ = Read(); return; }
        if (session != null)
        {
            session.MediaPropertiesChanged -= OnProps;
            session.PlaybackInfoChanged -= OnPlayback;
        }
        session = s;
        if (session != null)
        {
            session.MediaPropertiesChanged += OnProps;
            session.PlaybackInfoChanged += OnPlayback;
        }
        _ = Read();
    }
    void OnProps(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs e) => Main.Post(() => _ = Read());
    void OnPlayback(GlobalSystemMediaTransportControlsSession s, PlaybackInfoChangedEventArgs e) => Main.Post(() => _ = Read());

    async Task Read()
    {
        var s = session;
        if (s == null) { track = null; Publish(); return; }
        try
        {
            var p = await s.TryGetMediaPropertiesAsync();
            if (!ReferenceEquals(s, session)) return;
            var pb = s.GetPlaybackInfo();
            var st = pb?.PlaybackStatus;
            if (st is GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed or GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped
                || string.IsNullOrWhiteSpace(p?.Title))
                track = null;
            else
                track = new JsonObject
                {
                    ["title"] = p!.Title.Trim(), ["artist"] = (p.Artist ?? "").Trim(), ["album"] = (p.AlbumTitle ?? "").Trim(),
                    ["app"] = s.SourceAppUserModelId ?? "", ["playing"] = st == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                };
        }
        catch (Exception e) { Log.W("media: " + e.Message); track = null; }
        Publish();
    }

    // ---------- from the phone ----------
    public void Act(int n)
    {
        switch (n)
        {
            case 1: Transport(s => s.TryTogglePlayPauseAsync(), N.VK_MEDIA_PLAY_PAUSE); break;
            case 2: Transport(s => s.TrySkipNextAsync(), N.VK_MEDIA_NEXT_TRACK); break;
            case 3: Transport(s => s.TrySkipPreviousAsync(), N.VK_MEDIA_PREV_TRACK); break;
            case 4: Step(+1); break;
            case 5: Step(-1); break;
            case 6: if (Muted() is bool m) SetMuted(!m); break;
            case >= 1000 and <= 1100: SetVolume((n - 1000) / 100f); break;
        }
    }

    /// the session in charge, or the media key (which Windows hands to the same session) when there is none
    async void Transport(Func<GlobalSystemMediaTransportControlsSession, Windows.Foundation.IAsyncOperation<bool>> f, ushort key)
    {
        try
        {
            if (session != null && await f(session)) return;
        }
        catch (Exception e) { Log.W("media: " + e.Message); }
        N.Keys(key);
    }

    /// several changes at once (a device switch moves volume and mute) make one message
    void Publish()
    {
        if (queued) return;
        queued = true;
        Main.After(0.05, () =>
        {
            queued = false;
            var o = new JsonObject
            {
                ["out"] = outName, ["canVol"] = vol != null, ["canMute"] = vol != null,
                ["vol"] = Volume() is float v ? (int)MathF.Round(v * 100) : null, ["muted"] = Muted() ?? false,
                ["track"] = track?.DeepClone(),
            };
            hub.Set("media", o);
        });
    }

    // Core Audio calls these on its own threads
    sealed class VolumeCb(Action f) : IAudioEndpointVolumeCallback
    {
        public int OnNotify(IntPtr data) { f(); return 0; }
    }
    sealed class DeviceCb(Action f) : IMMNotificationClient
    {
        public int OnDeviceStateChanged(string id, uint state) => 0;
        public int OnDeviceAdded(string id) => 0;
        public int OnDeviceRemoved(string id) => 0;
        public int OnDefaultDeviceChanged(int flow, int role, string? id) { if (flow == 0 && role == 1) f(); return 0; }
        public int OnPropertyValueChanged(string id, PROPERTYKEY key) => 0;
    }
}
