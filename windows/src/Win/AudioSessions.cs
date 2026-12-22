// MyDock for Windows: every app with sound (src/Core/AppAudio.cs shows them on the Media page's tabs).
//
// Two of Windows' own lists, joined by app:
// - audio sessions on the default output (Core Audio, as the Volume mixer shows them): each app's own volume, mute, and
//   whether it is making sound now (its level meter). Windows' system sounds are left out.
// - media sessions (the ones in the volume flyout): what plays, with play/pause, next and previous. Chrome and Edge give
//   one per tab that plays, so each such tab is an item of its own under the browser.
// A media session belongs to the app with the same id, or the same program (Spotify.exe), or the same name as the Start
// menu gives it; one that matches none is an app of its own, without a volume.

using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Media.Control;

namespace MyDock.Win;

public sealed class AudioSessions : IAudioSource
{
    IMMDeviceEnumerator? en;
    GlobalSystemMediaTransportControlsSessionManager? mgr;
    readonly Dictionary<uint, (string key, string name, string exe)> procs = new();
    public string? Hint => null;

    sealed record AppTag(List<ISimpleAudioVolume> Vols);

    /// a Windows call that answers later, waited for no longer than ms: an app that stops answering its media session
    /// must not stop this list for good
    static T? Wait<T>(Windows.Foundation.IAsyncOperation<T> op, int ms)
    {
        var t = op.AsTask();
        try { if (t.Wait(ms)) return t.Result; } catch { }
        Log.W($"app audio: no answer in {ms} ms");
        return default;
    }
    static void Free(object? o) { if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o); }

    readonly List<object> sessions = []; // the last list's audio sessions: kept for Do, let go when the next list is made

    public List<AudioApp> List()
    {
        // List and Do take turns on one queue, and Do acts on the latest list only: the one before is done with
        foreach (var o in sessions) Free(o);
        sessions.Clear();
        var apps = new Dictionary<string, AudioApp>(StringComparer.OrdinalIgnoreCase);
        var exes = new Dictionary<string, AudioApp>(StringComparer.OrdinalIgnoreCase); // "spotify.exe" → its app
        en ??= N.Com<IMMDeviceEnumerator>(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"));
        if (en != null && en.GetDefaultAudioEndpoint(0 /* render */, 1 /* multimedia */, out var dev) == 0 && dev != null)
        {
            object? mo = null; IAudioSessionEnumerator? se = null;
            try
            {
                var iid = typeof(IAudioSessionManager2).GUID;
                if (dev.Activate(ref iid, 0x17 /* CLSCTX_ALL */, IntPtr.Zero, out mo) == 0 && mo is IAudioSessionManager2 sm && sm.GetSessionEnumerator(out se) == 0)
                {
                    se.GetCount(out var count);
                    for (int i = 0; i < count; i++)
                    {
                        if (se.GetSession(i, out var so) != 0 || so == null) continue;
                        sessions.Add(so);
                        if (so is not IAudioSessionControl2 sc) continue;
                        if (sc.IsSystemSoundsSession() == 0 || sc.GetState(out var state) != 0 || state == 2 /* expired */) continue;
                        if (sc.GetProcessId(out var pid) != 0 || pid == 0) continue;
                        var (key, name, exe) = Proc(pid);
                        if (key.Length == 0 || exe.Equals("audiodg.exe", StringComparison.OrdinalIgnoreCase)) continue; // Windows' own sound service, not an app
                        var vol = (ISimpleAudioVolume)so;
                        float peak = 0;
                        try { ((IAudioMeterInformation)so).GetPeakValue(out peak); } catch { }
                        if (!apps.TryGetValue(key, out var a))
                        {
                            a = apps[key] = new AudioApp { Key = key, Name = name, Icon = key, Tag = new AppTag([]) };
                            vol.GetMasterVolume(out var v); vol.GetMute(out var m);
                            a.Vol = (int)Math.Round(v * 100); a.Muted = m != 0;
                        }
                        else if (vol.GetMute(out var m2) == 0 && m2 == 0) a.Muted = false; // muted only when all of its sessions are
                        ((AppTag)a.Tag!).Vols.Add(vol);
                        a.Sound |= state == 1 /* active */ && peak > 0.001f;
                        if (exe.Length > 0) exes.TryAdd(exe, a);
                    }
                }
            }
            catch (Exception e) { Log.W("app audio: sessions: " + e.Message); }
            finally { Free(se); Free(mo); Free(dev); } // made anew each time: let them go now, not when .NET gets round to it
        }
        // what plays, from the media sessions
        try
        {
            mgr ??= Wait(GlobalSystemMediaTransportControlsSessionManager.RequestAsync(), 3000);
            foreach (var s in mgr?.GetSessions() ?? [])
            {
                var id = s.SourceAppUserModelId ?? "";
                if (id.Length == 0) continue;
                var a = Owner(id, apps, exes);
                if (a == null)
                {
                    var name = Catalog.ById(id)?.Name ?? (id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(id) : id);
                    a = apps[id] = new AudioApp { Key = id, Name = name, Icon = id };
                }
                var it = new AudioItem { Tag = s };
                try
                {
                    var mp = Wait(s.TryGetMediaPropertiesAsync(), 500);
                    it.Title = mp?.Title ?? ""; it.Sub = string.Join(" — ", new[] { mp?.Artist, mp?.AlbumTitle }.Where(x => !string.IsNullOrEmpty(x)));
                }
                catch { }
                var pb = s.GetPlaybackInfo();
                var c = pb?.Controls;
                it.Playing = pb?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                it.Can = (c != null && (c.IsPlayPauseToggleEnabled || c.IsPlayEnabled || c.IsPauseEnabled) ? "p" : "") + (c?.IsNextEnabled == true ? "n" : "") + (c?.IsPreviousEnabled == true ? "b" : "");
                if (it.Title.Length == 0) it.Title = a.Name;
                a.Items.Add(it);
                a.Sound |= it.Playing == true && a.Vol == null; // no level to go by: playing counts
            }
        }
        catch (Exception e) { Log.W("app audio: media sessions: " + e.Message); }

        // an app is listed while it makes sound, or has something that plays
        return apps.Values.Where(a => a.Sound || a.Items.Count > 0).ToList();
    }

    /// the app a media session belongs to: same id, same program, or same name
    static AudioApp? Owner(string id, Dictionary<string, AudioApp> apps, Dictionary<string, AudioApp> exes)
    {
        if (apps.TryGetValue(id, out var a)) return a;
        if (id.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && exes.TryGetValue(Path.GetFileName(id), out a)) return a;
        var name = Catalog.ById(id)?.Name;
        return name == null ? null : apps.Values.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.CurrentCultureIgnoreCase));
    }

    /// a process's app: its AppUserModelID, or its program's path in lower case; the name Windows shows for it
    (string key, string name, string exe) Proc(uint pid)
    {
        if (procs.TryGetValue(pid, out var c)) return c;
        var path = N.ProcessPath(pid);
        var key = N.ProcessAumid(pid) ?? (path != null ? AppIds.Norm(path) : "");
        string name = Catalog.ById(key)?.Name ?? "";
        if (name.Length == 0 && path != null)
        {
            try { var vi = FileVersionInfo.GetVersionInfo(path); name = (vi.FileDescription is { Length: > 0 and < 60 } d ? d : vi.ProductName) ?? ""; } catch { }
            if (name.Length == 0) name = Path.GetFileNameWithoutExtension(path);
        }
        c = (key, name, path != null ? Path.GetFileName(path) : "");
        if (procs.Count > 500) procs.Clear();
        procs[pid] = c;
        return c;
    }

    public void Do(AudioApp app, AudioItem? item, int code)
    {
        var ctx = Guid.Empty;
        if (item?.Tag is GlobalSystemMediaTransportControlsSession s)
        {
            _ = code switch
            {
                1 => Wait(s.TryTogglePlayPauseAsync(), 1500),
                2 => Wait(s.TrySkipNextAsync(), 1500),
                3 => Wait(s.TrySkipPreviousAsync(), 1500),
                _ => false,
            };
            return;
        }
        if (item == null && app.Tag is AppTag t)
        {
            if (code == 6) { var mute = app.Muted != true ? 1 : 0; foreach (var v in t.Vols) v.SetMute(mute, ref ctx); }
            else if (code is >= 100 and <= 200) { var level = (code - 100) / 100f; foreach (var v in t.Vols) { v.SetMasterVolume(level, ref ctx); if (level > 0) v.SetMute(0, ref ctx); } }
        }
        else if (item == null && code is 1 or 2 or 3 && app.Items.FirstOrDefault()?.Tag is GlobalSystemMediaTransportControlsSession) Do(app, app.Items[0], code); // the app's own buttons: its first item
    }
}

// ---------- Core Audio's sessions ----------
[ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioSessionManager2
{
    [PreserveSig] int GetAudioSessionControl(IntPtr guid, uint flags, out IntPtr control);   // IAudioSessionManager
    [PreserveSig] int GetSimpleAudioVolume(IntPtr guid, uint flags, out IntPtr volume);
    [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator e);                  // IAudioSessionManager2
}

[ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioSessionEnumerator
{
    [PreserveSig] int GetCount(out int n);
    [PreserveSig] int GetSession(int i, [MarshalAs(UnmanagedType.IUnknown)] out object session);
}

[ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioSessionControl2
{
    // IAudioSessionControl
    [PreserveSig] int GetState(out int state);
    [PreserveSig] int GetDisplayName(out IntPtr name);
    [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, ref Guid ctx);
    [PreserveSig] int GetIconPath(out IntPtr path);
    [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid ctx);
    [PreserveSig] int GetGroupingParam(out Guid g);
    [PreserveSig] int SetGroupingParam(ref Guid g, ref Guid ctx);
    [PreserveSig] int RegisterAudioSessionNotification(IntPtr events);
    [PreserveSig] int UnregisterAudioSessionNotification(IntPtr events);
    // IAudioSessionControl2
    [PreserveSig] int GetSessionIdentifier(out IntPtr id);
    [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
    [PreserveSig] int GetProcessId(out uint pid);
    [PreserveSig] int IsSystemSoundsSession(); // S_OK (0): it is
    [PreserveSig] int SetDuckingPreference(int optOut);
}

[ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface ISimpleAudioVolume
{
    [PreserveSig] int SetMasterVolume(float level, ref Guid ctx);
    [PreserveSig] int GetMasterVolume(out float level);
    [PreserveSig] int SetMute(int mute, ref Guid ctx);
    [PreserveSig] int GetMute(out int mute);
}

[ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAudioMeterInformation
{
    [PreserveSig] int GetPeakValue(out float peak);
}
