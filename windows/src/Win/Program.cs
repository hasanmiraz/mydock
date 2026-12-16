// MyDock for Windows: start-up, the one main loop (a hidden window's message queue: everything MyDock keeps lives on this
// thread, like the Mac's main queue), the notification-area icon and its menu.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MyDock.Win;

public static class Program
{
    public const uint WM_RUN = N.WM_APP + 1, WM_TRAY = N.WM_APP + 2;
    public static IntPtr Hwnd;
    static readonly ConcurrentQueue<Action> queue = new();
    static WndProc? proc;                       // kept alive: Windows calls it
    static readonly List<Action<uint, IntPtr, IntPtr>> listeners = [];
    static uint taskbarCreated;
    public static WinPlatform? Pf;
    static Mutex? running;

    [STAThread]
    public static int Main(string[] args)
    {
        N.SetCurrentProcessExplicitAppUserModelID("MyDock");
        if (args.Contains("--uninstall")) return Install.Uninstall(args.Contains("--quiet")) ? 0 : 1;
        // the downloaded MyDock.exe puts itself in place (or updates the copy there), starts that copy, and is done
        if (!Install.IsInstalled && !args.Contains("--here")) return Install.Run() ? 0 : 1;

        running = new Mutex(true, @"Local\MyDock.Running", out bool first);
        if (!first)
        {
            // opening MyDock again shows Customise in the copy that is already running
            try { using var e = EventWaitHandle.OpenExisting(@"Local\MyDock.Customise"); e.Set(); } catch { }
            return 0;
        }
        Util.EnsureDir(K.DataDir);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.W("crash: " + e.ExceptionObject);

        CreateWindow();
        MyDock.Main.Init(a => { queue.Enqueue(a); N.PostMessage(Hwnd, WM_RUN, 0, 0); });
        SynchronizationContext.SetSynchronizationContext(new MainContext());
        WatchSignals();

        Pf = new WinPlatform();
        var app = new App(Pf);
        MyDock.Main.Post(() =>
        {
            app.Start();
            Tray.Add();
            if (args.Contains("--customise")) Pf.OpenCustomise();
        });

        while (N.GetMessage(out var m, IntPtr.Zero, 0, 0) > 0)
        {
            N.TranslateMessage(ref m);
            N.DispatchMessage(ref m);
        }
        Tray.Remove();
        Pf.Stop();
        running.ReleaseMutex();
        return 0;
    }

    /// Another MyDock asks this one to show Customise (it was opened again) or to quit (an update is going in).
    static void WatchSignals()
    {
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\MyDock.Customise");
        var quit = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\MyDock.Quit");
        new Thread(() =>
        {
            while (true)
            {
                int i = WaitHandle.WaitAny([show, quit]);
                if (i == 0) MyDock.Main.Post(() => Pf?.OpenCustomise());
                else { MyDock.Main.Post(Quit); return; }
            }
        }) { IsBackground = true, Name = "signals" }.Start();
    }

    public static void Quit()
    {
        Log.W("quit");
        N.PostQuitMessage(0);
    }

    /// Messages the main window gets that someone else handles (clipboard, session, power)
    public static void Listen(Action<uint, IntPtr, IntPtr> f) => listeners.Add(f);

    static void CreateWindow()
    {
        proc = WindowProc;
        var hinst = N.GetModuleHandle(null);
        var wc = new WNDCLASSEX { cbSize = Marshal.SizeOf<WNDCLASSEX>(), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc), hInstance = hinst, lpszClassName = "MyDockMain" };
        N.RegisterClassEx(ref wc);
        // a hidden top-level window (not message-only: those miss the "taskbar restarted" broadcast)
        Hwnd = N.CreateWindowEx(N.WS_EX_TOOLWINDOW, "MyDockMain", "MyDock", N.WS_POPUP, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hinst, IntPtr.Zero);
        taskbarCreated = N.RegisterWindowMessage("TaskbarCreated");
    }

    static IntPtr WindowProc(IntPtr h, uint msg, IntPtr w, IntPtr l)
    {
        try
        {
            switch (msg)
            {
                case WM_RUN:
                    while (queue.TryDequeue(out var a)) a();
                    return 0;
                case WM_TRAY:
                    Tray.Message((uint)N.Lo(l));
                    return 0;
                case N.WM_ENDSESSION:
                    if (w != 0) { Log.W("Windows is signing out"); Pf?.Stop(); }
                    return 0;
            }
            if (msg == taskbarCreated && msg != 0) { Tray.Add(); return 0; }
            foreach (var f in listeners) f(msg, w, l);
        }
        catch (Exception e) { Log.W("main: " + e); }
        return N.DefWindowProc(h, msg, w, l);
    }

    /// awaits inside MyDock come back to the main loop (WebView2 needs that)
    sealed class MainContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => MyDock.Main.Post(() => d(state));
        public override void Send(SendOrPostCallback d, object? state) { if (MyDock.Main.IsMain) d(state); else MyDock.Main.Invoke(() => d(state)).Wait(); }
        public override SynchronizationContext CreateCopy() => this;
    }
}

/// The icon in the notification area and its menu (the Mac's menu bar item).
public static class Tray
{
    static NOTIFYICONDATA data;
    static bool added;
    static IntPtr icon;

    public static void Add()
    {
        if (icon == IntPtr.Zero)
        {
            uint dpi = N.GetDpiForSystem();
            int size = N.GetSystemMetricsForDpi(49 /* SM_CXSMICON */, dpi);
            N.SHDefExtractIcon(Environment.ProcessPath ?? "", 0, 0, out icon, IntPtr.Zero, (uint)size);
        }
        data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(), hWnd = Program.Hwnd, uID = 1, uFlags = N.NIF_MESSAGE | N.NIF_ICON | N.NIF_TIP | N.NIF_SHOWTIP,
            uCallbackMessage = Program.WM_TRAY, hIcon = icon, szTip = "MyDock", szInfo = "", szInfoTitle = "", uVersion = 4,
        };
        N.Shell_NotifyIcon(N.NIM_DELETE, ref data);
        added = N.Shell_NotifyIcon(N.NIM_ADD, ref data);
        if (added) N.Shell_NotifyIcon(N.NIM_SETVERSION, ref data);
        else Log.W("tray: the icon could not be added (no taskbar yet?)");
    }
    public static void Remove() { if (added) { N.Shell_NotifyIcon(N.NIM_DELETE, ref data); added = false; } }

    public static void SetTip(string tip)
    {
        if (!added) return;
        data.szTip = tip.Length > 127 ? tip[..127] : tip;
        data.uFlags = N.NIF_TIP | N.NIF_SHOWTIP;
        N.Shell_NotifyIcon(N.NIM_MODIFY, ref data);
        data.uFlags = N.NIF_MESSAGE | N.NIF_ICON | N.NIF_TIP | N.NIF_SHOWTIP;
    }

    public static void Message(uint ev)
    {
        switch (ev)
        {
            case N.NIN_SELECT: case N.NIN_KEYSELECT: case N.WM_LBUTTONUP:
                Program.Pf?.OpenCustomise();
                break;
            case N.WM_CONTEXTMENU: case N.WM_RBUTTONUP:
                Menu();
                break;
        }
    }

    static void Menu()
    {
        var pf = Program.Pf;
        if (pf?.App is not App app) return;
        var items = new List<(string text, Action? run, bool on, bool check)>();
        void Add(string t, Action? a, bool on = true, bool check = false) => items.Add((t, a, on, check));
        Add("MyDock — " + app.Adb.Status, null, false);
        if (app.Phones > 0) Add(app.Phones == 1 ? "Phone page open" : $"{app.Phones} phone pages open", null, false);
        if (app.Config.WirelessOn)
        {
            var w = app.Wireless;
            var lan = app.Server.LanStreams;
            Add(w.Locked ? $"Wi‑Fi pairing locked until {DateTimeOffset.FromUnixTimeMilliseconds((long)(w.LockedUntil * 1000)).ToLocalTime():t}"
                : !w.HasPassword ? "Wi‑Fi: set a pairing password in Customise"
                : w.Listening ? $"Wi‑Fi on — {lan} phone{(lan == 1 ? "" : "s")} connected" : w.Problem ?? "Wi‑Fi starting…", null, false);
        }
        Add("-", null);
        Add("Customise…", pf.OpenCustomise);
        Add("Open MyDock on the phone", app.Adb.OpenOnPhone, app.Adb.Connected);
        Add("Reinstall the phone app", app.Adb.Reinstall, app.Adb.Devices.Count > 0);
        if (app.Adb.Exe == null) Add("Get the USB tool (Google’s adb)…", pf.GetAdb, !PlatformTools.Busy);
        Add("-", null);
        Add("Start MyDock when I sign in", () => Install.SetRunAtSignIn(!Install.RunsAtSignIn), true, Install.RunsAtSignIn);
        Add("Show log", () => N.Open(K.P("mydock.log")));
        Add("-", null);
        Add("Quit MyDock", Program.Quit);

        var m = N.CreatePopupMenu();
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (it.text == "-") { N.AppendMenu(m, N.MF_SEPARATOR, 0, null); continue; }
            N.AppendMenu(m, N.MF_STRING | (it.on ? 0 : N.MF_GRAYED) | (it.check ? N.MF_CHECKED : 0), (UIntPtr)(i + 1), it.text);
        }
        N.GetCursorPos(out var p);
        N.SetForegroundWindow(Program.Hwnd); // so the menu closes when the person clicks elsewhere
        uint cmd = N.TrackPopupMenuEx(m, N.TPM_RIGHTBUTTON | N.TPM_RETURNCMD | N.TPM_NONOTIFY | N.TPM_BOTTOMALIGN, p.X, p.Y, Program.Hwnd, IntPtr.Zero);
        N.PostMessage(Program.Hwnd, N.WM_NULL, 0, 0);
        N.DestroyMenu(m);
        if (cmd > 0 && cmd <= items.Count) items[(int)cmd - 1].run?.Invoke();
    }
}
