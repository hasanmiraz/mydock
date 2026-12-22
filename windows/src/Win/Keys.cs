// MyDock for Windows: keys pressed on the PC for a "keys" key (mac/Sources/Keys.swift). The binding's rules are in
// src/Core/KeyBinding.cs. SendInput presses them as a keyboard would: the modifiers down in order, the key down and up,
// the modifiers up in reverse. A letter, digit or sign is found by what it types on the keyboard layout of the window in
// front (VkKeyScanEx), so "mod+z" is the Z key on a German keyboard too. "mod" is Ctrl here, "cmd" the Windows key.
// A key that holds (one chord) goes down when the phone's key is pressed and up when it is let go, or after 30 s, or when
// the last phone page goes away. Windows does not let a program press keys in a window that runs as administrator
// (unless it does too); such presses are lost.

using System.Runtime.InteropServices;

namespace MyDock.Win;

public sealed class KeyPresser
{
    readonly SerialQueue q = new("keys");
    readonly Dictionary<string, (List<Chord> steps, string binding, Tick timer)> held = new(); // main loop
    readonly record struct Chord(int Ms, ushort[] Mods, ushort Vk, IntPtr Hkl);
    int queued; // presses waiting or running
    /// whether the PC is locked now: checked before each step, so nothing is typed into the lock screen
    public Func<bool> Locked = () => false;

    [DllImport("user32", CharSet = CharSet.Unicode)] static extern short VkKeyScanExW(char ch, IntPtr hkl);
    [DllImport("user32")] static extern IntPtr GetKeyboardLayout(uint thread);
    [DllImport("user32")] static extern uint MapVirtualKeyExW(uint code, uint type, IntPtr hkl);

    static readonly Dictionary<string, ushort> mods = new() { ["mod"] = N.VK_CONTROL, ["ctrl"] = N.VK_CONTROL, ["alt"] = N.VK_MENU, ["shift"] = N.VK_SHIFT, ["cmd"] = N.VK_LWIN };
    static readonly Dictionary<string, ushort> named = new()
    {
        ["enter"] = 0x0D, ["tab"] = 0x09, ["space"] = 0x20, ["esc"] = 0x1B, ["backspace"] = 0x08, ["delete"] = 0x2E, ["home"] = 0x24, ["end"] = 0x23,
        ["pageup"] = 0x21, ["pagedown"] = 0x22, ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27, ["insert"] = 0x2D,
    };
    // where the signs are on a US keyboard: used when the layout in front has no key that types one
    static readonly Dictionary<char, ushort> oem = new() { ['-'] = 0xBD, ['='] = 0xBB, ['['] = 0xDB, [']'] = 0xDD, ['\\'] = 0xDC, [';'] = 0xBA, ['\''] = 0xDE, [','] = 0xBC, ['.'] = 0xBE, ['/'] = 0xBF, ['`'] = 0xC0 };
    // these are told apart from the number pad's by the "extended" flag
    static readonly HashSet<ushort> extended = [0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E, N.VK_LWIN];

    static ushort Vk(string key, IntPtr hkl)
    {
        if (named.TryGetValue(key, out var v)) return v;
        if (key[0] == 'f' && key.Length > 1) return (ushort)(0x70 + int.Parse(key[1..]) - 1); // F1 = 0x70
        var c = key[0];
        var s = VkKeyScanExW(c, hkl);
        // only a key that types it alone; a sign that needs Shift or AltGr here (/ on a German keyboard) is pressed
        // where it is on a US keyboard, as the Mac does
        if (s != -1 && (s & 0xFF00) == 0) return (ushort)(s & 0xFF);
        if (c is >= 'a' and <= 'z') return (ushort)char.ToUpperInvariant(c);
        if (c is >= '0' and <= '9') return c;
        return oem.TryGetValue(c, out var o) ? o : (ushort)0;
    }

    static List<Chord>? Resolve(string binding)
    {
        if (KeyBinding.Parse(binding) is not List<KeyBinding.Step> steps) return null;
        var hkl = GetKeyboardLayout(N.GetWindowThreadProcessId(N.GetForegroundWindow(), out _));
        return steps.Select(s => new Chord(s.Ms, s.Mods.Select(m => mods[m]).Distinct().ToArray(), s.Key == null ? (ushort)0 : Vk(s.Key, hkl), hkl)).ToList();
    }

    /// the keys of a binding, one step after another (off the main loop: waits and small gaps between presses)
    public void Press(string binding)
    {
        if (Resolve(binding) is not List<Chord> cs) return;
        if (Interlocked.Increment(ref queued) > 4) { Interlocked.Decrement(ref queued); Log.W("keys: a press dropped, taps faster than their keys"); return; }
        q.Post(() =>
        {
            try
            {
                foreach (var c in cs)
                {
                    if (Locked()) { Log.W("keys: the rest let go, the PC locked"); break; }
                    if (c.Ms > 0) Thread.Sleep(c.Ms); else { Send(c, true); Send(c, false); }
                }
            }
            finally { Interlocked.Decrement(ref queued); }
        });
    }

    /// a key that holds: down while the phone's key is pressed
    public void Hold(string id, string binding, bool down)
    {
        if (!down) { Release(id); return; }
        if (Resolve(binding) is not [Chord c]) return;
        Tick Safety() => Main.After(30, () => { Log.W($"keys {id}: let go after 30 s"); Release(id); });
        if (held.TryGetValue(id, out var h) && h.binding == binding) { h.timer.Dispose(); held[id] = (h.steps, binding, Safety()); return; } // still held: the phone says so every 10 s
        Release(id); // a down without its up (a lost touch): let go first
        held[id] = ([c], binding, Safety());
        q.Post(() => Send(c, true));
    }
    public void Release(string id)
    {
        if (!held.Remove(id, out var h)) return;
        h.timer.Dispose();
        q.Post(() => { foreach (var c in h.steps) Send(c, false); });
    }
    public void ReleaseAll() { foreach (var id in held.Keys.ToList()) Release(id); }

    static void Send(Chord c, bool down)
    {
        var list = new List<INPUT>();
        if (down)
        {
            foreach (var m in c.Mods) list.Add(Key(m, false, c.Hkl));
            if (c.Vk != 0) list.Add(Key(c.Vk, false, c.Hkl));
        }
        else
        {
            if (c.Vk != 0) list.Add(Key(c.Vk, true, c.Hkl));
            for (int i = c.Mods.Length - 1; i >= 0; i--) list.Add(Key(c.Mods[i], true, c.Hkl));
        }
        foreach (var i in list)
        {
            N.SendInput(1, [i], Marshal.SizeOf<INPUT>());
            Thread.Sleep(3); // some apps miss presses that come all at once
        }
    }
    // with the key's scan code too: browsers, Electron apps (VS Code), remote desktops and games go by it, not by the key code
    static INPUT Key(ushort vk, bool up, IntPtr hkl) => new()
    {
        type = N.INPUT_KEYBOARD,
        u = new INPUTUNION { ki = new KEYBDINPUT { wVk = vk, wScan = (ushort)(MapVirtualKeyExW(vk, 4 /* MAPVK_VK_TO_VSC_EX */, hkl) & 0xFF), dwFlags = (up ? N.KEYEVENTF_KEYUP : 0) | (extended.Contains(vk) ? N.KEYEVENTF_EXTENDEDKEY : 0) } },
    };
}
