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
    private int _lastBottomRow;

    public void CaptureOrigin()
    {
        (int left, int top) = Console.GetCursorPosition();
        _originCol = left;
        _originRow = top;
        _lastBottomRow = top;
    }

    public void Render(LineBuffer buffer, MenuState menu, bool isBusy)
    {
        int winW = Math.Max(20, Console.WindowWidth);
        int winH = Math.Max(6, Console.WindowHeight);

        string text = buffer.Text;
        int totalInputCols = _originCol + TextWidth.GetDisplayWidth(text);
        int inputRows = Math.Max(1, (totalInputCols / winW) + 1);

        int cursorCols = _originCol + TextWidth.GetDisplayWidth(text, buffer.Cursor);
        int cursorRowOffset = cursorCols / winW;
        int cursorCol = cursorCols % winW;

        var menuLines = BuildMenuLines(menu, isBusy, winW, winH);
        int neededRows = inputRows + menuLines.Count;

        var sb = new StringBuilder(1024);
        sb.Append(BeginSync).Append(HideCursor);

        // If the input + menu would overflow past the bottom of the viewport, scroll cleanly first.
        int desiredBottomRow = _originRow + neededRows - 1;
        if (desiredBottomRow >= winH)
        {
            int scroll = desiredBottomRow - (winH - 1);
            int anchorRow = Math.Clamp(_lastBottomRow, 0, winH - 1);
            MoveTo(sb, 0, anchorRow);
            for (int i = 0; i < scroll; i++)
                sb.Append('\n');
            _originRow = Math.Max(0, _originRow - scroll);
        }

        // Draw highlighted input line starting at prompt origin.
        MoveTo(sb, _originCol, _originRow);
        sb.Append(ClearToEndOfScreen);
        sb.Append(SyntaxHighlighter.Highlight(text));

        // Draw menu lines directly below the input rows.
        int menuStartRow = _originRow + inputRows;
        for (int i = 0; i < menuLines.Count; i++)
        {
            int row = menuStartRow + i;
            if (row >= winH)
                break;
            MoveTo(sb, 0, row);
            sb.Append(menuLines[i]);
        }

        _lastBottomRow = Math.Min(winH - 1, _originRow + neededRows - 1);

        // Place terminal cursor back at the exact editing position.
        int finalCursorRow = Math.Clamp(_originRow + cursorRowOffset, 0, winH - 1);
        MoveTo(sb, cursorCol, finalCursorRow);
        sb.Append(ShowCursor).Append(EndSync);

        Console.Write(sb.ToString());
    }

    public void FinalizeLine(LineBuffer buffer, bool writeNewLine)
    {
        int winW = Math.Max(20, Console.WindowWidth);
        int winH = Math.Max(6, Console.WindowHeight);

        string text = buffer.Text;
        int totalInputCols = _originCol + TextWidth.GetDisplayWidth(text);
        int inputRows = Math.Max(1, (totalInputCols / winW) + 1);

        var sb = new StringBuilder(256);
        sb.Append(BeginSync).Append(HideCursor);
        MoveTo(sb, _originCol, _originRow);
        sb.Append(ClearToEndOfScreen);
        sb.Append(SyntaxHighlighter.Highlight(text));

        int endRow = Math.Clamp(_originRow + inputRows - 1, 0, winH - 1);
        int endCol = totalInputCols % winW;
        MoveTo(sb, endCol, endRow);
        if (writeNewLine)
            sb.Append('\n');
        sb.Append(ShowCursor).Append(EndSync);

        Console.Write(sb.ToString());
    }

    private static List<string> BuildMenuLines(MenuState menu, bool isBusy, int winW, int winH)
    {
        var lines = new List<string>();
        if (menu.Mode == MenuMode.Hidden)
            return lines;

        int maxBodyRows = Math.Clamp(winH / 3, 3, 8);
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
            ? $"─ History ({total}) · ↑/↓ preview · Tab/Enter confirm · Esc/Ctrl+R undo "
            : "─ History (no matches) · Esc/Ctrl+R back ";
        lines.Add(FormatHeader(header, FgMauve, winW));

        if (total == 0)
            return;

        menu.GridColumns = 1;
        menu.EnsureSelectedVisible();

        int start = Math.Clamp(menu.ScrollTopRow, 0, Math.Max(0, total - 1));
        int end = Math.Min(total, start + maxBodyRows);
        int contentWidth = Math.Max(10, winW - 4);

        for (int i = start; i < end; i++)
        {
            bool selected = i == menu.SelectedIndex;
            string item = TextWidth.Truncate(menu.HistoryItems[i], contentWidth);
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
            maxItemWidth = Math.Max(maxItemWidth, TextWidth.GetDisplayWidth(items[i].ListItemText));

        int maxCellContent = Math.Clamp(Math.Min(36, winW - 4), 10, 36);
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
                string clipped = TextWidth.Truncate(item.ListItemText, cellContentWidth);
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
            string tip = selectedItem.ToolTip.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (!string.Equals(tip, selectedItem.ListItemText, StringComparison.Ordinal))
            {
                string clippedTip = TextWidth.Truncate(tip, Math.Max(10, winW - 4));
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
