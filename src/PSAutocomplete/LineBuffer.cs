using System.Globalization;
using System.Text;

namespace PSAutocomplete;

internal readonly record struct EditPoint(string Text, int Cursor, int? Anchor);

internal sealed class LineBuffer
{
    private readonly StringBuilder _sb = new();
    private string? _text;
    private int[]? _elementStarts; // UTF-16 offsets, valid only for this text.
    public int Cursor { get; private set; }
    public int? Anchor { get; private set; }
    public int Length => _sb.Length;
    public string Text => _text ??= _sb.ToString();
    public bool HasSelection => Anchor.HasValue && Anchor != Cursor;
    public int SelectionStart => Math.Min(Cursor, Anchor ?? Cursor);
    public int SelectionEnd => Math.Max(Cursor, Anchor ?? Cursor);
    public string SelectedText => Text[SelectionStart..SelectionEnd];
    public EditPoint Capture() => new(Text, Cursor, Anchor);
    public void Restore(EditPoint state)
    {
        SetText(state.Text, state.Cursor);
        if (state.Anchor is int anchor) Anchor = ElementEdges(Math.Clamp(anchor, 0, Length)).Left;
    }

    // Only terminal CR/CRLF are newlines here. Other Unicode separators may be command data.
    public static string NormalizeNewlines(string s) => s.Contains('\r') ? s.Replace("\r\n", "\n").Replace('\r', '\n') : s;
    public void Clear() => SetText("");
    public void SetText(string text, int? cursor = null)
    {
        _sb.Clear().Append(text);
        _text = text;
        _elementStarts = null;
        Cursor = ElementEdges(Math.Clamp(cursor ?? Length, 0, Length)).Left;
        Anchor = null;
    }

    public void StartSelection() => Anchor ??= Cursor;
    public void ClearSelection() => Anchor = null;
    public bool SelectAll()
    {
        if (Length == 0) return false;
        bool changed = Anchor != 0 || Cursor != Length;
        Anchor = 0; Cursor = Length;
        return changed;
    }
    public void CollapseSelection(bool left) { Cursor = left ? SelectionStart : SelectionEnd; Anchor = null; }
    public bool DeleteSelection()
    {
        if (!HasSelection) return false;
        ReplaceRange(SelectionStart, SelectionEnd - SelectionStart, ""); return true;
    }
    public void Insert(string text) => ReplaceRange(SelectionStart, SelectionEnd - SelectionStart, text);

    public bool Backspace() => DeleteSelection() || (Cursor > 0 && Remove(PreviousBoundary(Cursor), Cursor));
    public bool Delete() => DeleteSelection() || (Cursor < Length && Remove(Cursor, NextBoundary(Cursor)));
    public bool MoveLeft() => Cursor > 0 && Move(PreviousBoundary(Cursor));
    public bool MoveRight() => Cursor < Length && Move(NextBoundary(Cursor));
    public bool MoveHome() => Move(0);
    public bool MoveEnd() => Move(Length);
    public bool MoveLineStart() => Move(LineStart(Cursor));
    public bool MoveLineEnd() => Move(LineEnd(Cursor));

    public bool MoveWordLeft() => Move(WordLeft(Cursor));
    public bool MoveWordRight() => Move(WordRight(Cursor));
    public bool DeleteWordBackward() => DeleteSelection() || Remove(WordLeft(Cursor), Cursor);
    public bool DeleteWordForward() => DeleteSelection() || Remove(Cursor, WordRight(Cursor));
    public bool DeleteToStart() => DeleteSelection() || Remove(LineStart(Cursor), Cursor);
    public bool DeleteToEnd() => DeleteSelection() || Remove(Cursor, LineEnd(Cursor));

    // Vertical editing follows logical lines; columns use the same tab stops and rune widths as drawing.
    public bool MoveVertical(int delta, ref int? goalColumn)
    {
        int start = LineStart(Cursor), end = LineEnd(Cursor);
        if (delta < 0 ? start == 0 : end == Length) return false;
        goalColumn ??= TextWidth.ColumnAfter(Text.AsSpan(start, Cursor - start), 0);
        int target = delta < 0 ? LineStart(start - 1) : end + 1;
        int col = 0;
        while (target < Length && _sb[target] != '\n')
        {
            int next = NextBoundary(target);
            int width = TextWidth.ColumnAfter(Text.AsSpan(target, next - target), col) - col;
            if (col + width > goalColumn.Value) break;
            col += width; target = next;
        }
        return Move(target);
    }

    private int LineStart(int pos) { while (pos > 0 && _sb[pos - 1] != '\n') pos--; return pos; }
    private int LineEnd(int pos) { while (pos < Length && _sb[pos] != '\n') pos++; return pos; }
    private int WordLeft(int pos)
    {
        bool inWord = false;
        while (pos > 0)
        {
            int prev = PreviousBoundary(pos);
            if (!IsWordSeparator(_sb[prev])) inWord = true;
            else if (inWord) break;
            pos = prev;
        }
        return pos;
    }
    private int WordRight(int pos)
    {
        while (pos < Length && !IsWordSeparator(_sb[pos])) pos = NextBoundary(pos);
        while (pos < Length && IsWordSeparator(_sb[pos])) pos = NextBoundary(pos);
        return pos;
    }
    private bool Move(int pos) { if (pos == Cursor) return false; Cursor = pos; return true; }
    private bool Remove(int start, int end)
    {
        if (start == end) return false;
        ReplaceRange(start, end - start, ""); return true;
    }
    public void ReplaceRange(int startIndex, int length, string replacement, int? caret = null)
    {
        int start = Math.Clamp(startIndex, 0, Length);
        int end = start + Math.Clamp(length, 0, Length - start);
        // Providers specify exact UTF-16 splices (e.g. just a skin-tone modifier).
        // User edits already supply whole graphemes. Never widen a provider edit to one.
        if (SplitsPair(start)) start--;
        end = length <= 0 ? start : SplitsPair(end) ? end + 1 : end;
        _sb.Remove(start, end - start).Insert(start, replacement);
        _text = null;
        _elementStarts = null;
        // The splice itself may join its two neighbors into a new grapheme. Continue
        // typing after that grapheme, not inside it or back before the inserted text.
        Cursor = ElementEdges(start + Math.Clamp(caret ?? replacement.Length, 0, replacement.Length)).Right;
        Anchor = null;
    }
    private bool SplitsPair(int index) => index > 0 && index < Length && char.IsSurrogatePair(_sb[index - 1], _sb[index]);
    private int PreviousBoundary(int index) => ElementEdges(index - 1).Left;
    private int NextBoundary(int index) => ElementEdges(index + 1).Right;

    // A boundary maps to itself on both sides; an interior offset maps to the edges
    // of its extended grapheme cluster. Cache segmentation for navigation/selection.
    private (int Left, int Right) ElementEdges(int index)
    {
        if (index == 0 || index == Length) return (index, index);
        char left = _sb[index - 1], right = _sb[index];
        if (char.IsAscii(left) && char.IsAscii(right) && !(left == '\r' && right == '\n')) return (index, index);
        var starts = _elementStarts ??= StringInfo.ParseCombiningCharacters(Text);
        int i = Array.BinarySearch(starts, index);
        if (i >= 0) return (index, index);
        i = ~i;
        return (starts[i - 1], i < starts.Length ? starts[i] : Length);
    }
    private static bool IsWordSeparator(char c) => char.IsWhiteSpace(c) || c is '\\' or '/' or '.' or '-' or '_' or '=' or ':' or ';' or '|' or '(' or ')' or '"' or '\'';
}
