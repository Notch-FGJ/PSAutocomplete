using System.Text;

namespace PSAutocomplete;

// Optional ConPTY input adapter. It emits the same editor actions as Win32 keys.
// Never request DEC ?9001: unread encoded key reports would leak to a cooked reader.
internal sealed class VtInputDecoder(LineEditor editor)
{
    private const string PasteEnd = "\x1b[201~";
    private readonly StringBuilder _sequence = new();
    private StringBuilder? _paste;
    private StringBuilder? _possibleName; // An unsupported bare CSI letter, or Esc followed by [name].
    private int _endMatched;
    private bool _oversize, _discardSequence;
    private long _escapeAt;
    private const string LateStart = "[200~";
    private int _latePrefix = -1;
    private LineEditor.PasteTarget? _escapeDraft;

    public int WaitMilliseconds => _sequence.Length == 1 ? (int)Math.Clamp(40 - (Environment.TickCount64 - _escapeAt), 0, 40) : 80;
    public bool FinishLoneEscape(long? now = null)
    {
        if (_sequence.Length != 1 || (now ?? Environment.TickCount64) - _escapeAt < 40) return false;
        // Keep recognizing a delayed paste introducer even after giving a real
        // standalone Esc its visual feedback. Never feed a split frame's CRs to Enter.
        _escapeDraft = editor.CapturePasteTarget(); _latePrefix = 0;
        _sequence.Clear(); return Send(27, '\x1b');
    }
    public bool Feed(KeyEventRecord key, out ushort remaining)
    {
        remaining = 0;
        if (key.bKeyDown == 0) return false;
        if (key.wVirtualKeyCode != 0 && _paste is null && _sequence.Length == 0 && _latePrefix < 0)
        {
            bool flushed = FlushName(false);
            return editor.HandleKey(key, out remaining) || flushed;
        }
        if (key.UnicodeChar == '\0') return false;
        bool dirty = false;
        int repeat = Math.Max(1, (int)key.wRepeatCount);
        for (int i = 0; i < repeat; i++)
        {
            dirty |= Consume(key.UnicodeChar);
            if (editor.Finished) { remaining = (ushort)(repeat - i - 1); break; }
        }
        return dirty;
    }
    private bool Consume(char ch)
    {
        if (_latePrefix >= 0)
        {
            if (ch == LateStart[_latePrefix])
            {
                if (++_latePrefix == LateStart.Length) { _latePrefix = -1; _paste = new(); }
                return false;
            }
            int held = _latePrefix; _latePrefix = -1; _escapeDraft = null;
            bool changed = false;
            for (int i = 0; i < held; i++) changed |= Character(LateStart[i]);
            return Consume(ch) | changed;
        }
        if (_paste is not null)
        {
            if (ch == PasteEnd[_endMatched])
            {
                if (++_endMatched != PasteEnd.Length) return false;
                if (!_oversize) editor.Paste(_paste.ToString(), _escapeDraft); else Console.Write('\a');
                _escapeDraft = null;
                _paste = null; _endMatched = 0; _oversize = false;
                return true;
            }
            if (!_oversize) _paste.Append(PasteEnd, 0, _endMatched);
            _endMatched = ch == '\x1b' ? 1 : 0;
            if (!_oversize && _endMatched == 0) _paste.Append(ch);
            // All-or-nothing: even an oversized paste stays framed until its terminator.
            if (!_oversize && _paste.Length > 4 * 1024 * 1024) { _oversize = true; _paste.Clear(); }
            return false;
        }
        if (_possibleName is { } name)
        {
            if (ch == ']') return FlushName(true);
            if (name.Length < 128 && (char.IsLetterOrDigit(ch) || ch is '_' or '.' or '+' or '['))
            { name.Append(ch); return false; }
            // No closing bracket: the initial byte was a report; don't lose subsequent text.
            bool dirty = FlushName(false);
            return Consume(ch) || dirty;
        }
        if (_sequence.Length == 0)
        {
            if (ch == '\x1b') { _sequence.Append(ch); _escapeAt = Environment.TickCount64; return false; }
            return Character(ch);
        }
        if (_sequence.Length == 1 && ch is not ('[' or 'O'))
        {
            _sequence.Clear();
            if (editor.TryVtAltBinding(ch, out var altKey)) return editor.HandleKey(altKey, out _);
            // Preserve explicitly bound control-letter aliases above; otherwise ESC CR is
            // legacy Alt+Enter, not two independent events (Escape + submit).
            if (ch is '\r' or '\t') return Send(ch, ch, alt: true);
            if (ch is '\x7f' or '\b') return Send(8, '\b', alt: true);
            if (ch == 'f') return Send('F', 'f', alt: true);
            bool dirty = Send(27, '\x1b'); return Consume(ch) | dirty;
        }
        if (_sequence.Length == 1) { _sequence.Append(ch); return false; }
        if (char.IsControl(ch) && _sequence[1] == '[' && !_discardSequence)
        {
            // A physical editing control can't continue a [digits] token or [200~.
            // Don't swallow Enter/Backspace waiting for a final byte that won't come.
            string digits = _sequence.ToString(2, _sequence.Length-2);
            if (digits.All(char.IsAsciiDigit))
            {
                _sequence.Clear(); bool dirty = ReplayBracket(digits, closed:false);
                return Consume(ch) || dirty;
            }
        }
        if (ch is >= '@' and <= '~')
        {
            string args = _sequence.ToString(2, _sequence.Length - 2);
            bool csi = _sequence[1] == '[';
            bool skip = _discardSequence;
            _sequence.Clear(); _discardSequence = false;
            if (skip) return false;
            if (csi && ch == '~' && args == "200") { _paste = new(); return false; }
            if (DecodeKey(args, ch)) return true;
            // Only recover printable bracketed text, never feed unknown private/numeric
            // keyboard reports back as keystrokes. Known keys and focus reports take priority.
            if (csi && ch == ']' && args.All(char.IsAsciiDigit)) return ReplayBracket(args);
            if (csi && args.Length == 0 && char.IsAsciiLetter(ch) && ch is not ('I' or 'O' or 'P' or 'Q' or 'R' or 'S'))
                _possibleName = new StringBuilder().Append(ch);
            return false;
        }
        if (_sequence.Length < 48 && !_discardSequence) _sequence.Append(ch); else _discardSequence = true;
        return false;
    }
    private bool FlushName(bool bracket)
    {
        if (_possibleName is not { } name) return false;
        _possibleName = null;
        if (bracket) return ReplayBracket(name.ToString());
        bool dirty = false;
        for (int i=1; i<name.Length; i++) dirty |= Character(name[i]); // Not the report final itself.
        return dirty;
    }

    private bool ReplayBracket(string body, bool closed = true)
    {
        // This is a disambiguated text path. A remapped Esc must never submit/cancel the
        // line on behalf of a control report; a real standalone Esc still uses its binding.
        if (!editor.VtEscapeMayEndLine) Send(27, '\x1b');
        bool dirty = Character('[');
        foreach (char ch in body) dirty |= Character(ch);
        return closed ? Character(']') || dirty : dirty;
    }

    private bool Character(char ch) => ch switch
    {
        '\r' => Send(13, ch), '\t' => Send(9, ch), '\x7f' => Send(8, '\b'),
        '\b' => Send(8, '\x7f', ctrl: true),
        >= '\x01' and <= '\x1a' => Send('@' + ch, ch, ctrl: true),
        _ => Send(0, ch),
    };
    private bool DecodeKey(string args, char final)
    {
        string[] fields = args.Split(';');
        if (fields.Length > 3 || !int.TryParse(fields[0].Length == 0 ? "1" : fields[0], out int code)) return false;
        int mods = 1;
        if (fields.Length > 1 && (!int.TryParse(fields[1], out mods) || mods is < 1 or > 8)) return false;
        bool shift = ((mods - 1) & 1) != 0, alt = ((mods - 1) & 2) != 0, ctrl = ((mods - 1) & 4) != 0;
        if (final == 'u' || (final == '~' && code == 27 && fields.Length == 3))
        {
            if (fields[0].Length == 0) return false; // CSI u with no code is not a keyboard report.
            if (final == '~' && !int.TryParse(fields[2], out code)) return false;
            int key = code switch { 13 => 13, 9 => 9, 27 => 27, 8 or 127 => 8,
                >= 'a' and <= 'z' => code - 32, >= 'A' and <= 'Z' => code, _ => 0 };
            if (!Rune.IsValid(code)) return false;
            if (code > char.MaxValue)
            {
                if (ctrl || alt) return false;
                string pair = char.ConvertFromUtf32(code); return Send(0, pair[0]) | Send(0, pair[1]);
            }
            return Send(key, code == 127 ? '\b' : (char)code, shift, ctrl, alt);
        }
        if (final == 'Z') return Send(9, '\t', shift: true, ctrl: ctrl, alt: alt); // CSI Z (BackTab)
        int vk = final switch
        {
            'A' => 38, 'B' => 40, 'C' => 39, 'D' => 37, 'H' => 36, 'F' => 35, 'M' => 13,
            '~' => code switch { 1 or 7 => 36, 3 => 46, 4 or 8 => 35, 5 => 33, 6 => 34, _ => 0 }, _ => 0,
        };
        return vk != 0 && Send(vk, '\0', shift, ctrl, alt);
    }
    private bool Send(int vk, char ch, bool shift = false, bool ctrl = false, bool alt = false) =>
        editor.HandleKey(new KeyEventRecord { bKeyDown = 1, wRepeatCount = 1, wVirtualKeyCode = (ushort)vk,
            UnicodeChar = ch, dwControlKeyState = (shift ? ConsoleModeScope.ShiftPressed : 0) |
                (ctrl ? ConsoleModeScope.LeftCtrlPressed : 0) | (alt ? ConsoleModeScope.LeftAltPressed : 0) }, out _);
}
