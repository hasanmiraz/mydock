// MyDock: what a "keys" key presses, written as text: "mod+shift+p", "cmd+k cmd+s", "ctrl+a 200ms delete".
// The same rules as mac/Sources/Keys.swift (KeyBinding) and Customise's own check:
//
//   steps   chords and waits, separated by spaces; at most 16, at least one chord
//   wait    1 to 4 digits and "ms" (at most 5000)
//   chord   modifiers and at most one key, joined by "+", in any case:
//           modifiers  mod (Cmd on a Mac, Ctrl on a PC), ctrl, alt, shift, cmd (Windows: the Windows key)
//           keys       a–z, 0–9, f1–f20, enter, tab, space, esc, backspace, delete, home, end, pageup, pagedown,
//                      up, down, left, right, insert, and - = [ ] \ ; ' , . /  `
//   aliases control→ctrl, option/opt→alt, command/meta/win/super→cmd, return→enter, escape→esc, del→delete,
//           pgup/pgdn→pageup/pagedown, ins→insert, arrowup…→up…, minus equal comma period slash backslash semicolon
//           quote bracketleft bracketright backquote→the character
//
// Normalise gives the canonical text (lower case, modifiers in the order mod ctrl alt shift cmd, one space between
// steps), or null when it is not a binding.

namespace MyDock;

public static class KeyBinding
{
    public static readonly string[] Modifiers = ["mod", "ctrl", "alt", "shift", "cmd"];
    static readonly HashSet<string> named = ["enter", "tab", "space", "esc", "backspace", "delete", "home", "end", "pageup", "pagedown", "up", "down", "left", "right", "insert"];
    static readonly Dictionary<string, string> alias = new()
    {
        ["control"] = "ctrl", ["option"] = "alt", ["opt"] = "alt", ["command"] = "cmd", ["meta"] = "cmd", ["win"] = "cmd", ["super"] = "cmd",
        ["return"] = "enter", ["escape"] = "esc", ["del"] = "delete", ["pgup"] = "pageup", ["pgdn"] = "pagedown", ["ins"] = "insert",
        ["arrowup"] = "up", ["arrowdown"] = "down", ["arrowleft"] = "left", ["arrowright"] = "right",
        ["minus"] = "-", ["equal"] = "=", ["equals"] = "=", ["comma"] = ",", ["period"] = ".", ["dot"] = ".", ["slash"] = "/", ["backslash"] = "\\",
        ["semicolon"] = ";", ["quote"] = "'", ["apostrophe"] = "'", ["bracketleft"] = "[", ["bracketright"] = "]", ["backquote"] = "`", ["grave"] = "`", ["backtick"] = "`",
    };
    const string punct = "-=[]\\;',./`";

    public static bool IsKey(string k) =>
        named.Contains(k) || (k.Length == 1 && ((k[0] >= 'a' && k[0] <= 'z') || (k[0] >= '0' && k[0] <= '9') || punct.Contains(k[0])))
        || (k.Length is 2 or 3 && k[0] == 'f' && int.TryParse(k[1..], out var n) && n >= 1 && n <= 20 && k[1] != '0');

    /// one step: a wait (Ms > 0) or a chord (its modifiers, canonical order, and its key or null)
    public readonly record struct Step(int Ms, string[] Mods, string? Key);

    public static List<Step>? Parse(string? text)
    {
        if (text == null) return null;
        var parts = text.ToLowerInvariant().Split(new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Length > 16) return null;
        var steps = new List<Step>();
        foreach (var p in parts)
        {
            if (p.Length is >= 3 and <= 6 && p.EndsWith("ms") && p[..^2].All(char.IsAsciiDigit))
            {
                var ms = int.Parse(p[..^2]);
                if (ms < 1 || ms > 5000) return null;
                steps.Add(new Step(ms, [], null));
                continue;
            }
            var mods = new HashSet<string>();
            string? key = null;
            foreach (var raw in p.Split('+'))
            {
                if (raw.Length == 0) return null;
                var t = alias.TryGetValue(raw, out var a) ? a : raw;
                if (Modifiers.Contains(t)) { if (!mods.Add(t)) return null; }
                else if (IsKey(t) && key == null) key = t;
                else return null;
            }
            steps.Add(new Step(0, Modifiers.Where(mods.Contains).ToArray(), key));
        }
        return steps.Any(s => s.Ms == 0) ? steps : null;
    }

    public static string? Normalise(string? text) =>
        Parse(text) is List<Step> s ? string.Join(" ", s.Select(x => x.Ms > 0 ? x.Ms + "ms" : string.Join("+", x.Key == null ? x.Mods : [.. x.Mods, x.Key]))) : null;
}
