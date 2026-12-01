using System.Management.Automation;
using System.Text;

namespace PSAutocomplete;

internal sealed class TerminalRenderer(EditorOptions options, HistoryStore history)
{
    private const string BeginSync = "\x1b[?2026h";
    private const string EndSync = "\x1b[?2026l";
    private const string HideCursor = "\x1b[?25l";
    private const string ShowCursor = "\x1b[?25h";
    private const string ClearToEndOfScreen = "\x1b[J";
    private const string Reset = "\x1b[0m";
    private const string Bold = "\x1b[1m";

    private string FgText => options.Palette["Text"];
    private string FgSubtext0 => options.Palette["Subtext"];
    private string FgOverlay0 => options.Palette["Muted"];
    private string FgSurface2 => options.Palette["Rule"];
    private string FgBlue => options.Palette["Command"];
    private string FgPeach => options.Palette["Parameter"];
    private string FgMauve => options.Palette["Keyword"];
    private string FgLavender => options.Palette["SelectionText"];
    private string BgSurface1 => options.Palette["SelectionBackground"];
    private bool Ascii => options.GlyphMode == GlyphMode.Ascii;
    private string Marker => options.GlyphMode switch { GlyphMode.Ascii => ">", GlyphMode.NerdFont => "\uf0da", _ => "▸" };
    private string Clip(string text, int width) => TextWidth.Truncate(text, width, Ascii ? "..." : "…");
    private string? _filter;
    private IReadOnlyList<string> _matches = [];
    private string Display(string text)
    {
        var line = TextWidth.SingleLine(text);
        return Ascii && text.Any(char.IsControl) ? line.Replace(" ↵ ", " / ") : line;
    }

    private int _firstGridBodyLine;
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
            _styles = new SyntaxHighlighter(text, options.Palette);
            _styledText = text;
        }
        return _styles;
    }

    public bool Render(LineBuffer buffer, MenuState menu, bool isBusy, string filter, bool showHistory)
    {
        int w = Math.Max(1, Console.WindowWidth), h = Math.Max(1, Console.WindowHeight);
        var layout = new InputLayout(buffer.Text, _originCol, w);
        var (row, col) = layout.Position(buffer.Cursor);
        int reserve = (menu.Mode != MenuMode.Hidden || (options.LayoutMode == LayoutMode.StackedSections && showHistory)) && w >= 12 && h >= 4 ? Math.Min(3, h - 2) : 0;
        int visible = Math.Min(h - reserve, layout.Rows.Count);
        var lines = BuildMenuLines(menu, isBusy, w, h, h - visible, filter, showHistory);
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
        return _firstGridBodyLine < menuCount;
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

    internal List<string> BuildMenuLines(MenuState menu, bool isBusy, int winW, int winH, int availableRows, string filter, bool showHistory)
    {
        _firstGridBodyLine = int.MaxValue;
        var lines = new List<string>();
        if (winW < 12 || availableRows <= 0) return lines;
        bool stacked = options.LayoutMode == LayoutMode.StackedSections;
        int body = Math.Min(options.MaxRows, Math.Clamp(winH / 3, 3, 40));
        int budget = Math.Min(availableRows, body + 1 + (options.ShowTooltips ? 1 : 0));
        const int header = 1;
        if (stacked && menu.Mode != MenuMode.HistoryList && showHistory && filter.Length > 0)
        {
            if (_filter != filter) { _filter = filter; _matches = history.Search(filter, 3); }
            // Passive section never takes ownership of selection, scroll or grid columns.
            int n = Math.Min(_matches.Count, Math.Min(body, budget - (menu.Mode == MenuMode.CompletionGrid ? 2 : 0)) - header);
            if (n > 0)
            {
                lines.Add(FormatHeader($"─ History ({_matches.Count}{(_matches.Count == 3 ? "+" : "")}) ", FgMauve, winW));
                foreach (var entry in _matches.Take(n)) lines.Add($"{FgSubtext0}   {Clip(Display(entry), winW - 4)}{Reset}");
            }
        }
        int available = budget - lines.Count;
        int rows = Math.Min(body, Math.Max(1, available - header));
        if (menu.Mode == MenuMode.HistoryList)
        {
            bool hasGrid = stacked && menu.Completions is { Items.Count: > 0 } && budget >= 4;
            BuildHistoryLines(lines, menu, winW, hasGrid ? Math.Min(rows, Math.Min(3, budget - 3)) : rows);
            if (hasGrid && menu.Completions is { } snap && lines.Count + 2 <= budget)
            {
                var passive = new MenuState(); passive.UpdateCompletions(snap);
                BuildCompletionGridLines(lines, passive, false, winW, budget - lines.Count - 1, passive: true);
            }
        }
        else if (menu.Mode == MenuMode.CompletionGrid) BuildCompletionGridLines(lines, menu, isBusy, winW, rows);
        if (lines.Count > budget) lines.RemoveRange(budget, lines.Count - budget);
        return lines;
    }

    private void BuildHistoryLines(List<string> lines, MenuState menu, int winW, int maxBodyRows)
    {
        menu.VisibleRows = maxBodyRows;
        int total = menu.HistoryItems.Count;
        string header = total > 0
            ? $"─ History ({total}) · type to filter · ↑/↓ preview · Tab/Enter confirm · Esc back "
            : "─ History (no matches) · edit to filter · Esc back ";
        if (!options.ShowHints || options.Bindings.HasCustom) header = $"─ History ({total}) ";
        else
        {
            if (!options.LiveInsertOnNavigate) header = header.Replace("preview", "select");
            if (options.EnterBehaviorWhenSelected != EnterBehavior.Confirm) header = header.Replace("Tab/Enter confirm", "Tab confirm / Enter run");
        }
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
            string item = Clip(Display(menu.HistoryItems[i]), contentWidth);
            if (selected)
            {
                string padded = TextWidth.PadRightDisplay(item, contentWidth);
                lines.Add($"{BgSurface1}{FgLavender}{Bold} {Marker} {padded} {Reset}");
            }
            else
            {
                lines.Add($"{FgSubtext0}   {item}{Reset}");
            }
        }
    }

    private void BuildCompletionGridLines(List<string> lines, MenuState menu, bool isBusy, int winW, int maxBodyRows, bool passive = false)
    {
        menu.VisibleRows = maxBodyRows;
        var snapshot = menu.Completions;
        if (snapshot is null || snapshot.Items.Count == 0)
            return;

        var items = snapshot.Items;
        int total = items.Count;

        // Compute dynamic multi-column tile width (zsh-autocomplete style).
        int maxItemWidth = 0;
        int sampleCount = Math.Min(total, 80);
        for (int i = 0; i < sampleCount; i++)
            maxItemWidth = Math.Max(maxItemWidth, TextWidth.GetDisplayWidth(Display(items[i].ListItemText)));

        int maxCellContent = Math.Min(options.MaxColumnWidth, winW - 3);
        int cellContentWidth = Math.Clamp(maxItemWidth, 8, maxCellContent);
        int cellOuterWidth = cellContentWidth + 3; // 1 leading space + content + 2 gap spaces
        int cols = Math.Clamp(winW / cellOuterWidth, 1, options.MaxColumns);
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
        bool hints = options.ShowHints && !options.Bindings.HasCustom && !passive;
        if (!options.LiveInsertOnNavigate) hint = hint.Replace("preview", "select");
        if (options.EnterBehaviorWhenSelected != EnterBehavior.Confirm) hint = hint.Replace("Tab/Enter confirm", "Tab confirm");
        lines.Add(FormatHeader($"─ Completions{rangeInfo}{busyMark}{(hints ? " · " + hint : "")} ", FgBlue, winW));

        if (!passive) _firstGridBodyLine = lines.Count;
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
                string clipped = Clip(Display(item.ListItemText), cellContentWidth);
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
        if (options.ShowTooltips && selectedItem is not null && !string.IsNullOrWhiteSpace(selectedItem.ToolTip))
        {
            string tip = Display(selectedItem.ToolTip).Trim();
            if (!string.Equals(tip, selectedItem.ListItemText, StringComparison.Ordinal))
            {
                string clippedTip = Clip(tip, winW - 4);
                lines.Add($"{FgOverlay0}  {(Ascii ? ">" : "↳")} {FgSubtext0}{clippedTip}{Reset}");
            }
        }
    }

    private string FormatHeader(string label, string accentColor, int winW)
    {
        if (Ascii) label = label.Replace("─", "-").Replace("↑", "Up").Replace("↓", "Down").Replace("←", "Left").Replace("→", "Right").Replace(" · ", " | ").Replace("…", "...");
        int labelWidth = TextWidth.GetDisplayWidth(label);
        if (labelWidth >= winW)
            return $"{accentColor}{Clip(label, winW)}{Reset}";

        int pad = winW - labelWidth;
        return $"{accentColor}{label}{FgSurface2}{new string(Ascii ? '-' : '─', pad)}{Reset}";
    }

    private string GetItemColor(CompletionResultType type) => type switch
    {
        CompletionResultType.ProviderContainer => FgBlue,
        CompletionResultType.ParameterName => FgPeach,
        CompletionResultType.Command => options.Palette.CandidateCommand,
        CompletionResultType.Variable or CompletionResultType.Property or CompletionResultType.Method => FgMauve,
        _ => FgText,
    };

    private static void MoveTo(StringBuilder sb, int col, int row) =>
        sb.Append("\x1b[").Append(row + 1).Append(';').Append(col + 1).Append('H');
}
