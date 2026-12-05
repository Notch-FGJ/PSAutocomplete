namespace PSAutocomplete;

// Configured chords map onto the editor's existing (context-sensitive) actions. Unmapped keys
// go down the original Win32/VT path, including IME packets, surrogate pairs and Ctrl+J aliases.
internal sealed class KeyBindings
{
    internal const ushort VkSelectAll = 0x0101;
    internal const ushort VkAcceptSuggestion = 0x0102;
    internal const ushort VkAcceptSuggestionWord = 0x0103;
    private const uint C = ConsoleModeScope.LeftCtrlPressed, S = ConsoleModeScope.ShiftPressed, A = ConsoleModeScope.LeftAltPressed;
    private static readonly Dictionary<string, int> Named = new(StringComparer.OrdinalIgnoreCase) {
        ["Enter"] = 13, ["Tab"] = 9, ["Escape"] = 27, ["Backspace"] = 8, ["Delete"] = 46,
        ["Left"] = 37, ["Up"] = 38, ["Right"] = 39, ["Down"] = 40, ["Home"] = 36, ["End"] = 35,
        ["PageUp"] = 33, ["PageDown"] = 34
    };
    private static readonly Dictionary<string, (int Vk, uint Mod)> Actions = new(StringComparer.OrdinalIgnoreCase) {
        ["Ignore"]=(0,0), ["AcceptLine"]=(13,0), ["Complete"]=(9,0), ["PreviousCompletion"]=(9,S), ["Escape"]=(27,0),
        ["History"]=('R',C), ["Up"]=(38,0), ["Down"]=(40,0), ["Left"]=(37,0), ["Right"]=(39,0),
        ["PageUp"]=(33,0), ["PageDown"]=(34,0),
        ["SelectLeft"]=(37,S), ["SelectRight"]=(39,S), ["SelectUp"]=(38,S), ["SelectDown"]=(40,S),
        ["SelectAll"]=(VkSelectAll,0),
        ["WordLeft"]=(37,C), ["WordRight"]=(39,C), ["SelectWordLeft"]=(37,C|S), ["SelectWordRight"]=(39,C|S),
        ["Home"]=(36,0), ["End"]=(35,0), ["BufferStart"]=(36,C), ["BufferEnd"]=(35,C),
        ["SelectHome"]=(36,S), ["SelectEnd"]=(35,S), ["SelectBufferStart"]=(36,C|S), ["SelectBufferEnd"]=(35,C|S),
        ["Backspace"]=(8,0), ["Delete"]=(46,0), ["DeleteWordLeft"]=(8,C), ["DeleteWordRight"]=(46,C),
        ["DeleteToStart"]=('U',C), ["DeleteToEnd"]=('K',C), ["NewLine"]=(13,S),
        ["ClearScreen"]=('L',C), ["AcceptSuggestion"]=(VkAcceptSuggestion,0), ["AcceptSuggestionWord"]=(VkAcceptSuggestionWord,0),
        ["Undo"]=('Z',C), ["Redo"]=('Y',C), ["CopyOrCancel"]=('C',C), ["Cut"]=('X',C), ["Paste"]=('V',C), ["ExitIfEmpty"]=('D',C),
    };
    internal static readonly KeyBindings Empty = new([]);
    private readonly Dictionary<(int, uint), (int Vk, uint Mod)> _map = [];
    internal bool HasCustom => _map.Count != 0;
    internal KeyBindings(Dictionary<string, string> map)
    {
        foreach (var (key, action) in map)
        {
            if (action == null || !Actions.TryGetValue(action, out var output)) throw new ArgumentException($"Unknown key action '{action}'.");
            string[] parts = key.Split('+', StringSplitOptions.TrimEntries);
            uint mods = 0;
            foreach (string part in parts[..^1])
            {
                uint flag = part.ToUpperInvariant() switch { "CTRL" => C, "SHIFT" => S, "ALT" => A, _ => 0 };
                if (flag == 0 || (mods & flag) != 0) throw new ArgumentException($"Invalid modifiers in {key}.");
                mods |= flag;
            }
            string last = parts[^1].ToUpperInvariant();
            if (!Named.TryGetValue(last, out int vk))
            {
                if (last.Length != 1 || !char.IsAsciiLetter(last[0]) || (mods & (C | A)) == 0)
                    throw new ArgumentException($"Invalid key '{key}'. Use a named editing key or a modified letter.");
                vk = last[0];
            }
            if (!_map.TryAdd((vk, mods), output)) throw new ArgumentException($"Duplicate chord '{key}'.");
        }
    }
    // Legacy VT Alt+letter is ESC followed by a letter; only consume it as a chord when explicitly bound.
    internal bool TryVtAlt(char ch, out KeyEventRecord key)
    {
        key = default;
        bool ctrl = ch is >= '\x01' and <= '\x1a';
        if (!ctrl && !char.IsAsciiLetter(ch)) return false;
        int vk = ctrl ? '@' + ch : char.ToUpperInvariant(ch);
        uint mods = A | (ctrl ? C : 0) | (char.IsAsciiLetterUpper(ch) ? S : 0);
        if (!_map.ContainsKey((vk, mods))) return false;
        key = new KeyEventRecord { bKeyDown=1, wRepeatCount=1, wVirtualKeyCode=(ushort)vk, UnicodeChar=ch, dwControlKeyState=mods };
        return true;
    }
    internal KeyEventRecord Resolve(KeyEventRecord key)
    {
        if (!HasCustom) return key;
        int vk = key.wVirtualKeyCode;
        uint mods = (key.Ctrl ? C : 0) | (key.Alt ? A : 0) | (key.Shift ? S : 0);
        if (!_map.TryGetValue((vk, mods), out var action))
        {
            // A physical chord wins over its control-character alias; anonymous VT LF is Ctrl+J.
            if (!key.Ctrl || key.Alt || key.UnicodeChar is < '\x01' or > '\x1a' || (vk != 0 && key.UnicodeChar != '\n') ||
                !_map.TryGetValue(('@' + key.UnicodeChar, mods), out action)) return key;
        }
        key.wVirtualKeyCode = (ushort)action.Vk; key.UnicodeChar = '\0'; key.dwControlKeyState = action.Mod;
        return key;
    }
}
