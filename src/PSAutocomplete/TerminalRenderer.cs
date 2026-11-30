using System.Management.Automation;
using System.Text;

namespace PSAutocomplete;

internal sealed class TerminalRenderer
{
    private const string BeginSync = "\x1b[?2026h";
    private const string EndSync = "\x1b[?2026l";
    private const string HideCursor = "\x1b[?25l";
    private const string ShowCursor = "\x1b[?25h";
    private const string ClearToEndOfScreen = "\x1b[J";
    private const string Reset = "\x1b[0m";
    private const string Bold = "\x1b[1m";

    // Catppuccin Mocha palette
    private const string FgText = "\x1b[38;2;205;214;244m";
    private const string FgSubtext0 = "\x1b[38;2;166;173;200m";
    private const string FgOverlay0 = "\x1b[38;2;108;112;134m";
    private const string FgSurface2 = "\x1b[38;2;88;91;112m";
    private const string FgBlue = "\x1b[38;2;137;180;250m";
    private const string FgGreen = "\x1b[38;2;166;227;161m";
    private const string FgPeach = "\x1b[38;2;250;179;135m";
    private const string FgMauve = "\x1b[38;2;203;166;247m";
    private const string FgLavender = "\x1b[38;2;180;190;254m";
    private const string BgSurface1 = "\x1b[48;2;69;71;90m";

    private int _originCol;
    private int _originRow;
    private string? _styledText;
    private SyntaxHighlighter? _styles;

    public void CaptureOrigin()
    {
        (int left, int top) = Console.GetCursorPosition();
        _originCol = left;
        _originRow = Math.Max(0, top - Console.WindowTop);
    }

    private SyntaxHighlighter Styles(string text)
    {
        if (_styles is null || !ReferenceEquals(text, _styledText))
        {
            _styles = new SyntaxHighlighter(text);
            _styledText = text;
        }
        return _styles;
    }

    public void Render(LineBuffer buffer, MenuState menu, bool isBusy)
    {
        int w = Math.Max(1, Console.WindowWidth), h = Math.Max(1, Console.WindowHeight);
        var layout = new InputLayout(buffer.Text, _originCol, w);
        var (row, col) = layout.Position(buffer.Cursor);
        int reserve = menu.Mode != MenuMode.Hidden && w >= 12 && h >= 4 ? Math.Min(3, h - 2) : 0;
        int visible = Math.Min(h - reserve, layout.Rows.Count);
        var lines = BuildMenuLines(menu, isBusy, w, h, h - visible);
        int menuCount = Math.Min(lines.Count, h - visible);
        var sb = new StringBuilder(BeginSync).Append(HideCursor);
        MakeRoom(sb, h, visible + menuCount);
        MoveTo(sb, layout.Rows[0].Column, _originRow);
        sb.Append(ClearToEndOfScreen);
        // Pin the prompt row; if input exceeds the screen, keep the caret's rows below it visible.
        int skip = Math.Max(0, row - visible + 1), token = 0;
        var styles = Styles(buffer.Text);
        for (int i = 0; i < visible; i++)
        {
            int source = i == 0 && visible > 1 ? 0 : i + skip;
            MoveTo(sb, layout.Rows[source].Column, _originRow + i);
            layout.AppendRow(sb, source, styles, ref token, buffer.SelectionStart, buffer.SelectionEnd);
        }
        for (int i = 0; i < menuCount; i++)
        {
            MoveTo(sb, 0, _originRow + visible + i);
            sb.Append(lines[i]);
        }
        MoveTo(sb, col, _originRow + row - skip);
        Console.Write(sb.Append(ShowCursor).Append(EndSync).ToString());
    }

    private void MakeRoom(StringBuilder sb, int height, int rows)
    {
        _originRow = Math.Min(_originRow, height - 1);
        int scroll = Math.Max(0, _originRow + rows - height);
        if (scroll == 0) return;
        MoveTo(sb, 0, height - 1);
        for (int i = 0; i < scroll; i++) sb.Append("\r\n");
        _originRow -= scroll;
    }

    public void FinalizeLine(LineBuffer buffer, bool writeNewLine)
    {
        int w = Math.Max(1, Console.WindowWidth), h = Math.Max(1, Console.WindowHeight);
        var layout = new InputLayout(buffer.Text, _originCol, w);
        var sb = new StringBuilder(BeginSync).Append(HideCursor);
        MakeRoom(sb, h, Math.Min(h, layout.Rows.Count));
        int physical = _originRow, token = 0;
        MoveTo(sb, layout.Rows[0].Column, physical);
        sb.Append(ClearToEndOfScreen);
        var styles = Styles(buffer.Text);
        for (int i = 0; i < layout.Rows.Count; i++)
        {
            if (i > 0 && physical == h - 1) { MoveTo(sb, 0, physical); sb.Append("\r\n"); }
            else if (i > 0) physical++;
            MoveTo(sb, layout.Rows[i].Column, physical);
            layout.AppendRow(sb, i, styles, ref token, 0, 0);
        }
        MoveTo(sb, layout.Position(buffer.Length).Col, physical);
        if (writeNewLine) sb.Append("\r\n");
        Console.Write(sb.Append(ShowCursor).Append(EndSync).ToString());
    }

    private static List<string> BuildMenuLines(MenuState menu, bool isBusy, int winW, int winH, int availableRows)
    {
        var lines = new List<string>();
        if (menu.Mode == MenuMode.Hidden || winW < 12 || availableRows <= 0)
            return lines;

        int maxBodyRows = Math.Min(Math.Clamp(winH / 3, 3, 8), Math.Max(1, availableRows - 1));
        menu.VisibleRows = maxBodyRows;

        if (menu.Mode == MenuMode.HistoryList)
            BuildHistoryLines(lines, menu, winW, maxBodyRows);
        else if (menu.Mode == MenuMode.CompletionGrid)
            BuildCompletionGridLines(lines, menu, isBusy, winW, maxBodyRows);

        return lines;
    }

    private static void BuildHistoryLines(List<string> lines, MenuState menu, int winW, int maxBodyRows)
    {
        int total = menu.HistoryItems.Count;
        string header = total > 0
            ? $"─ History ({total}) · type to filter · ↑/↓ preview · Tab/Enter confirm · Esc back "
            : "─ History (no matches) · edit to filter · Esc back ";
        lines.Add(FormatHeader(header, FgMauve, winW));

        if (total == 0)
            return;

        menu.GridColumns = 1;
        menu.EnsureSelectedVisible();

        int start = Math.Clamp(menu.ScrollTopRow, 0, Math.Max(0, total - 1));
        int end = Math.Min(total, start + maxBodyRows);
        int contentWidth = winW - 4;

        for (int i = start; i < end; i++)
        {
            bool selected = i == menu.SelectedIndex;
            string item = TextWidth.Truncate(TextWidth.SingleLine(menu.HistoryItems[i]), contentWidth);
            if (selected)
            {
                string padded = TextWidth.PadRightDisplay(item, contentWidth);
                lines.Add($"{BgSurface1}{FgLavender}{Bold} ▸ {padded} {Reset}");
            }
            else
            {
                lines.Add($"{FgSubtext0}   {item}{Reset}");
            }
        }
    }

    private static void BuildCompletionGridLines(List<string> lines, MenuState menu, bool isBusy, int winW, int maxBodyRows)
    {
        var snapshot = menu.Completions;
        if (snapshot is null || snapshot.Items.Count == 0)
            return;

        var items = snapshot.Items;
        int total = items.Count;

        // Compute dynamic multi-column tile width (zsh-autocomplete style).
        int maxItemWidth = 0;
        int sampleCount = Math.Min(total, 80);
        for (int i = 0; i < sampleCount; i++)
            maxItemWidth = Math.Max(maxItemWidth, TextWidth.GetDisplayWidth(TextWidth.SingleLine(items[i].ListItemText)));

        int maxCellContent = Math.Min(36, winW - 3);
        int cellContentWidth = Math.Clamp(maxItemWidth, 8, maxCellContent);
        int cellOuterWidth = cellContentWidth + 3; // 1 leading space + content + 2 gap spaces
        int cols = Math.Clamp(winW / cellOuterWidth, 1, 6);
        menu.GridColumns = cols;
        menu.EnsureSelectedVisible();

        int totalRows = (total + cols - 1) / cols;
        int startRow = Math.Clamp(menu.ScrollTopRow, 0, Math.Max(0, totalRows - 1));
        int endRow = Math.Min(totalRows, startRow + maxBodyRows);

        string busyMark = isBusy ? " …" : string.Empty;
        string rangeInfo = totalRows > maxBodyRows
            ? $" [{startRow * cols + 1}-{Math.Min(total, endRow * cols)}/{total}]"
            : $" ({total})";
        string hint = menu.HasSelection
            ? "↑↓←→ preview · Tab/Enter confirm · Esc undo"
            : "↓/Tab select · ↑ history · Enter run";
        lines.Add(FormatHeader($"─ Completions{rangeInfo}{busyMark} · {hint} ", FgBlue, winW));

        var rowSb = new StringBuilder(winW * 2);
        for (int r = startRow; r < endRow; r++)
        {
            rowSb.Clear();
            for (int c = 0; c < cols; c++)
            {
                int idx = r * cols + c;
                if (idx >= total)
                    break;

                CompletionItem item = items[idx];
                bool selected = idx == menu.SelectedIndex;
                string clipped = TextWidth.Truncate(TextWidth.SingleLine(item.ListItemText), cellContentWidth);
                string padded = TextWidth.PadRightDisplay(clipped, cellContentWidth);

                if (selected)
                {
                    rowSb.Append(BgSurface1).Append(FgLavender).Append(Bold)
                         .Append(' ').Append(padded).Append(' ')
                         .Append(Reset).Append(' ');
                }
                else
                {
                    rowSb.Append(GetItemColor(item.ResultType))
                         .Append(' ').Append(padded).Append("  ")
                         .Append(Reset);
                }
            }
            lines.Add(rowSb.ToString());
        }

        // Show tooltip footer for the actively selected item if informative.
        var selectedItem = menu.GetSelectedCompletion();
        if (selectedItem is not null && !string.IsNullOrWhiteSpace(selectedItem.ToolTip))
        {
            string tip = TextWidth.SingleLine(selectedItem.ToolTip).Trim();
            if (!string.Equals(tip, selectedItem.ListItemText, StringComparison.Ordinal))
            {
                string clippedTip = TextWidth.Truncate(tip, winW - 4);
                lines.Add($"{FgOverlay0}  ↳ {FgSubtext0}{clippedTip}{Reset}");
            }
        }
    }

    private static string FormatHeader(string label, string accentColor, int winW)
    {
        int labelWidth = TextWidth.GetDisplayWidth(label);
        if (labelWidth >= winW)
            return $"{accentColor}{TextWidth.Truncate(label, winW)}{Reset}";

        int pad = winW - labelWidth;
        return $"{accentColor}{label}{FgSurface2}{new string('─', pad)}{Reset}";
    }

    private static string GetItemColor(CompletionResultType type) => type switch
    {
        CompletionResultType.ProviderContainer => FgBlue,
        CompletionResultType.ParameterName => FgPeach,
        CompletionResultType.Command => FgGreen,
        CompletionResultType.Variable or CompletionResultType.Property or CompletionResultType.Method => FgMauve,
        _ => FgText,
    };

    private static void MoveTo(StringBuilder sb, int col, int row) =>
        sb.Append("\x1b[").Append(row + 1).Append(';').Append(col + 1).Append('H');
}
