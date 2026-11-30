using System.Text;

namespace PSAutocomplete;

// Physical rows reference the unmodified input, so PowerShell offsets remain UTF-16 offsets.
internal sealed class InputLayout
{
    private const string ContinuationPrompt = " >> ";
    internal readonly record struct Row(int Start, int End, int Column, bool HasPrompt = false)
    {
        public int TextColumn => Column + (HasPrompt ? ContinuationPrompt.Length : 0);
    }
    public List<Row> Rows { get; } = [];
    private readonly string _text;
    private readonly int _width;

    public InputLayout(string text, int firstColumn, int width)
    {
        _text = text; _width = Math.Max(1, width);
        int start = 0, first = Math.Clamp(firstColumn, 0, _width - 1), col = first;
        bool prompt = false;
        // At tiny widths prefer editable text: leave room for at least one wide rune.
        bool promptFits = _width >= ContinuationPrompt.Length + 2;
        for (int i = 0; i < text.Length;)
        {
            Rune.DecodeFromUtf16(text.AsSpan(i), out Rune rune, out int n);
            if (rune.Value == '\n')
            {
                Rows.Add(new(start, i, first, prompt));
                start = i + n; first = 0; prompt = promptFits;
                col = prompt ? ContinuationPrompt.Length : 0;
            }
            else
            {
                int cells = Cells(rune, col);
                if (cells > 0 && col + cells > _width)
                {
                    Rows.Add(new(start, i, first, prompt));
                    start = i; first = col = 0; prompt = false;
                    cells = Cells(rune, col);
                }
                col += cells;
            }
            i += n;
        }
        Rows.Add(new(start, text.Length, first, prompt));
        if (col == _width) Rows.Add(new(text.Length, text.Length, 0));
    }

    private int Cells(Rune rune, int col) => rune.Value == '\t' && col < _width
        ? Math.Min(TextWidth.CellWidth(rune, col), _width - col)
        : Math.Min(TextWidth.CellWidth(rune, col), _width);

    public (int Row, int Col) Position(int offset)
    {
        offset = Math.Clamp(offset, 0, _text.Length);
        int lo = 0, hi = Rows.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (Rows[mid].Start <= offset) lo = mid; else hi = mid - 1;
        }
        Row row = Rows[lo]; int col = row.TextColumn;
        foreach (Rune rune in _text.AsSpan(row.Start, Math.Min(offset, row.End) - row.Start).EnumerateRunes())
            col += Cells(rune, col);
        return (lo, Math.Min(col, _width - 1));
    }

    public void AppendRow(StringBuilder target, int index, SyntaxHighlighter colors, ref int token,
                          int selectionStart, int selectionEnd)
    {
        Row row = Rows[index]; int col = row.TextColumn;
        // Decoration precedes the source range, outside syntax colors and reverse-video selection.
        if (row.HasPrompt) target.Append(ContinuationPrompt);
        string? previous = null; bool highlight = false;
        for (int i = row.Start; i < row.End;)
        {
            string color = colors.At(i, ref token);
            if (previous != color) { target.Append(color); previous = color; }
            bool selected = i >= selectionStart && i < selectionEnd;
            if (selected != highlight) { target.Append(selected ? "\x1b[7m" : "\x1b[27m"); highlight = selected; }
            Rune.DecodeFromUtf16(_text.AsSpan(i), out Rune rune, out int n);
            int cells = Cells(rune, col);
            if (rune.Value == '\t') target.Append(' ', cells);
            else if (Rune.IsControl(rune) || TextWidth.GetRuneWidth(rune) > _width) target.Append('�');
            else target.Append(_text, i, n);
            i += n; col += cells;
        }
        target.Append("\x1b[0m");
    }
}
