using System.Text;

namespace PSAutocomplete;

internal sealed class LineBuffer
{
    private readonly StringBuilder _sb = new();

    public int Cursor { get; private set; }
    public int Length => _sb.Length;
    public string Text => _sb.ToString();

    public void Clear()
    {
        _sb.Clear();
        Cursor = 0;
    }

    public void SetText(string text, int? cursor = null)
    {
        _sb.Clear();
        _sb.Append(text);
        Cursor = BoundaryAtOrBefore(Math.Clamp(cursor ?? _sb.Length, 0, _sb.Length));
    }

    public void Insert(string text)
    {
        _sb.Insert(Cursor, text);
        Cursor += text.Length;
    }

    public bool Backspace()
    {
        if (Cursor <= 0)
            return false;
        int end = Cursor;
        MoveLeft();
        _sb.Remove(Cursor, end - Cursor);
        return true;
    }

    public bool Delete()
    {
        if (Cursor >= _sb.Length)
            return false;
        _sb.Remove(Cursor, NextBoundary(Cursor) - Cursor);
        return true;
    }

    public bool MoveLeft()
    {
        if (Cursor <= 0)
            return false;
        Cursor = BoundaryAtOrBefore(Cursor - 1);
        return true;
    }

    public bool MoveRight()
    {
        if (Cursor >= Length)
            return false;
        Cursor = NextBoundary(Cursor);
        return true;
    }

    public void MoveHome() => Cursor = 0;
    public void MoveEnd() => Cursor = _sb.Length;

    public bool MoveWordLeft()
    {
        if (Cursor <= 0)
            return false;
        int pos = Cursor;
        while (pos > 0 && IsWordSeparator(_sb[pos - 1]))
            pos--;
        while (pos > 0 && !IsWordSeparator(_sb[pos - 1]))
            pos--;
        Cursor = pos;
        return true;
    }

    public bool MoveWordRight()
    {
        if (Cursor >= _sb.Length)
            return false;
        int pos = Cursor;
        while (pos < _sb.Length && !IsWordSeparator(_sb[pos]))
            pos++;
        while (pos < _sb.Length && IsWordSeparator(_sb[pos]))
            pos++;
        Cursor = pos;
        return true;
    }

    public bool DeleteWordBackward()
    {
        if (Cursor <= 0)
            return false;
        int end = Cursor;
        MoveWordLeft();
        _sb.Remove(Cursor, end - Cursor);
        return true;
    }

    public bool DeleteToStart()
    {
        if (Cursor <= 0)
            return false;
        _sb.Remove(0, Cursor);
        Cursor = 0;
        return true;
    }

    public bool DeleteToEnd()
    {
        if (Cursor >= _sb.Length)
            return false;
        _sb.Remove(Cursor, _sb.Length - Cursor);
        return true;
    }

    public void ReplaceRange(int startIndex, int length, string replacement)
    {
        int clampedStart = Math.Clamp(startIndex, 0, _sb.Length);
        int end = clampedStart + Math.Clamp(length, 0, _sb.Length - clampedStart);
        clampedStart = BoundaryAtOrBefore(clampedStart);
        end = length <= 0 ? clampedStart : SplitsPair(end) ? end + 1 : end;
        _sb.Remove(clampedStart, end - clampedStart);
        _sb.Insert(clampedStart, replacement);
        Cursor = clampedStart + replacement.Length;
    }

    private bool SplitsPair(int index) => index > 0 && index < Length
        && char.IsSurrogatePair(_sb[index - 1], _sb[index]);

    private int BoundaryAtOrBefore(int index) => SplitsPair(index) ? index - 1 : index;
    private int NextBoundary(int index) => SplitsPair(index + 1) ? index + 2 : index + 1;

    private static bool IsWordSeparator(char c) =>
        char.IsWhiteSpace(c) || c is '\\' or '/' or '.' or '-' or '_' or '=' or ':' or ';' or '|' or '(' or ')' or '"' or '\'';
}
