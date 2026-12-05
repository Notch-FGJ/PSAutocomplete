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
    private string Display(string text) => TextWidth.SingleLine(text, Ascii);
    private string? _filter;
    private IReadOnlyList<string> _matches = [];
    private CompletionGridView? _grid, _passiveGrid;
    private IReadOnlyList<string>? _focusedHistory;

    private int _firstGridBodyLine;
    private int _originCol;
    private int _originRow;
    private int _width, _height, _caretRows, _drawnCursor;
    private string? _attachedText;
    private int _prefixUnits;
    private int _attachedDistance; // From the anchor to the old caret on the first physical row, or -1.
    private (int Width, int Height)? _unresolved;
    private bool _detached, _plainFrame;
    private string? _drawnText;
    private (int Start, int End) _drawnSelection;
    internal bool NeedsResizeRetry { get; private set; }
    private string? _promptTail; // Local to this read; never restyle, re-run or log the host prompt.
    private bool _afterPromptRow;
    private string? _styledText;
    private SyntaxHighlighter? _styles;

    public void CaptureOrigin()
    {
        var view = ConsoleModeScope.View();
        (_width,_height) = (view.Width,view.Height);
        (_originCol,_originRow) = (view.Col,view.Row);
        int left = view.Left+view.Col, top = view.Top+view.Row;
        // Read only the end of the already-painted prompt. If it ended with a newline,
        // its last non-padding cells are on the preceding row.
        const int tail = 64;
        int n = Math.Min(tail, _originCol);
        _afterPromptRow = _originCol == 0;
        if (n > 0) _promptTail = ConsoleModeScope.ReadCells(left-n, top, n, 1);
        else if (_originRow > 0 && ConsoleModeScope.ReadCells(view.Left, top-1, _width, 1)?.TrimEnd(' ') is { } previous)
            _promptTail = previous[Math.Max(0, previous.Length-tail)..];
    }

    // The Windows console reflows the previous frame, not the edit which woke the reader.
    // A drag can briefly expose a clipped buffer. A missing witness is not a request to
    // print another copy of the draft. Keep it and retry without touching host output.
    private bool Locate(ConsoleView v, LineBuffer buffer, bool finishing = false)
    {
        int w=v.Width, h=v.Height, live=v.Row*w+v.Col;
        if (_unresolved is null && w==_width)
        {
            if (h!=_height) _originRow=Math.Max(0,v.Row-_caretRows);
            _height=h; return true;
        }
        int anchor=FindAnchor(v,live);
        if (anchor<0 && (_detached || string.IsNullOrEmpty(_promptTail)))
        {
            // No prompt on this row (e.g. an empty prompt, or our own fallback row).
            var old=new InputLayout(_drawnText ?? "", _detached ? 0 : _originCol%w,w);
            var (r,c)=old.Position(_drawnCursor);
            if (c==v.Col) anchor=Math.Max(0,v.Row-r)*w+(_detached ? 0 : _originCol%w);
        }
        if (anchor<0)
        {
            bool fresh=_unresolved!=(w,h);
            _unresolved=(w,h); NeedsResizeRetry=fresh;
            bool edited = buffer.Cursor!=_drawnCursor || (_drawnText is null ? buffer.Length!=0 : !ReferenceEquals(buffer.Text,_drawnText));
            if (!finishing && (fresh || !edited)) return false;
            // Truly lost (e.g. prompt scrolled offscreen) and an actual edit must be
            // shown. Reserve one independent row, never forget the host's original tail.
            if (!_detached) { anchor=(v.Row+1)*w; _detached=true; }
            else anchor=Math.Max(0,v.Row-_caretRows)*w;
        }
        (_originRow,_originCol)=(anchor/w,anchor%w);
        (_width,_height)=(w,h); _unresolved=null; NeedsResizeRetry=false;
        return true;
    }

    private int FindAnchor(ConsoleView v, int live)
    {
        if (string.IsNullOrEmpty(_promptTail)) return -1;
        int w=v.Width, first=Math.Max(0,v.Row+1-ConsoleModeScope.MaxReadCells/w), start=first*w;
        if (ConsoleModeScope.ReadCells(v.Left,v.Top+first,w,v.Row-first+1) is not { } cells) return -1;
        var before=cells.AsSpan(0,live-start);
        var tail=_promptTail.AsSpan();
        // The original attached draft, not text subsequently edited on a fallback row,
        // distinguishes this prompt from previous commands with the same prompt text.
        Span<char> witness=stackalloc char[128];
        int n=EncodeCells(_attachedText.AsSpan(0,_prefixUnits),witness,out _);
        var prefix=witness[..n];
        for (int count=before.Length; count>0;)
        {
            int i=before[..count].LastIndexOf(tail[0]);
            if (i<0) break;
            count=i;
            int p=MatchCells(before,i,tail,w);
            if (p<0) continue;
            if (_afterPromptRow) p=((p-1)/w+1)*w;
            if (p>before.Length) continue;
            if ((prefix.Length>0 && MatchCells(cells,p,prefix,w)>=0) ||
                (!_detached && _attachedDistance>=0 && p==before.Length-_attachedDistance))
            {
                _detached=false;
                return start+p;
            }
        }
        // The prompt can be clipped while its draft is still visible. Reuse that input
        // only if its entire old prefix reaches the *live hardware caret* exactly.
        if (_drawnCursor is >0 and <=64)
        {
            n=EncodeCells(_drawnText.AsSpan(0,_drawnCursor),witness,out bool complete);
            if (complete)
                for (int p=before.Length-n; p>=Math.Max(0,before.Length-2*n); p--)
                    if (MatchCells(before,p,witness[..n],w)==before.Length) return start+p;
        }
        return -1;
    }

    private static int MatchCells(ReadOnlySpan<char> cells, int p, ReadOnlySpan<char> witness, int width)
    {
        for (int j=0;j<witness.Length;j++)
        {
            // Windows wraps a double-cell glyph as a unit, padding a lone rightmost cell.
            if (j+1<witness.Length && witness[j+1]==ConsoleModeScope.TrailingCell && p%width==width-1 && p<cells.Length && cells[p]==' ') p++;
            if (p>=cells.Length || cells[p++]!=witness[j]) return -1;
        }
        return p;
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

    public void ClearScreen(LineBuffer buffer)
    {
        var view = ConsoleModeScope.View();
        Locate(view, buffer);
        int scroll = _afterPromptRow ? Math.Max(0, _originRow - 1) : _originRow;
        var sb = new StringBuilder(BeginSync).Append(HideCursor);
        MoveTo(sb, _originCol, _originRow);
        sb.Append(ClearToEndOfScreen);
        if (scroll > 0)
        {
            sb.Append("\x1b[").Append(scroll).Append('S');
            _originRow -= scroll;
        }
        MoveTo(sb, _originCol, _originRow);
        sb.Append(ClearToEndOfScreen);
        ConsoleModeScope.WriteFrame(sb.Append(ShowCursor).Append(EndSync).ToString());
        _plainFrame = false;
        _unresolved = null;
        NeedsResizeRetry = false;
    }

    public bool Render(LineBuffer buffer, MenuState menu, bool isBusy, string filter, bool showHistory, bool resizeOnly = false, string? ghostText = null)
    {
        var view = ConsoleModeScope.View();
        if (!Locate(view,buffer)) return false;
        var (w,h) = (view.Width,view.Height);
        var layout = new InputLayout(buffer.Text, _originCol, w);
        var (row, col) = layout.Position(buffer.Cursor);
        int reserve = (menu.Mode != MenuMode.Hidden || (options.LayoutMode == LayoutMode.StackedSections && showHistory)) && w >= 12 && h >= 4 ? Math.Min(3, h - 2) : 0;
        int visible = Math.Min(h - reserve, layout.Rows.Count);
        var lines = BuildMenuLines(menu, isBusy, w, h, h - visible, filter, showHistory);
        int menuCount = Math.Min(lines.Count, h - visible);
        if (!options.ShowPanelHeaders) visible = Math.Min(layout.Rows.Count, h - menuCount);
        bool plain = menuCount==0 && string.IsNullOrEmpty(ghostText) && visible==layout.Rows.Count && _originRow+visible<=h;
        if (resizeOnly && !_detached && plain && _plainFrame && ReferenceEquals(buffer.Text,_drawnText) &&
            buffer.Cursor==_drawnCursor && _drawnSelection==(buffer.SelectionStart,buffer.SelectionEnd) && (view.Col,view.Row)==(col,_originRow+row))
        {
            // A fully visible draft uses genuine soft wraps. ConPTY already reflowed it;
            // don't clear and redraw at coordinates that may change in the next drag tick.
            Remember(buffer,layout,row,col,0,visible,plain); return false;
        }
        int unscrolled = _originRow;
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
            // A CUP before a soft continuation turns it into an independent physical
            // line. Only reposition for a hard newline or a jump across clipped rows.
            if (i==0 || (i==1 && skip>0) || layout.Rows[source].Start!=layout.Rows[source-1].End)
                MoveTo(sb, layout.Rows[source].Column, _originRow + i);
            layout.AppendRow(sb, source, styles, ref token, buffer.SelectionStart, buffer.SelectionEnd);
            if (!string.IsNullOrEmpty(ghostText) && source == row && source == layout.Rows.Count - 1 && col < w - 1)
            {
                if (source > 0 && layout.Rows[source].Start == layout.Rows[source].End)
                    MoveTo(sb, col, _originRow + i);
                string clippedGhost = Clip(Display(ghostText), w - col - 1);
                if (clippedGhost.Length > 0) sb.Append(FgOverlay0).Append(clippedGhost).Append(Reset);
            }
        }
        for (int i = 0; i < menuCount; i++)
        {
            MoveTo(sb, 0, _originRow + visible + i);
            sb.Append(lines[i]);
        }
        MoveTo(sb, col, _originRow + row - skip);
        string frame=sb.Append(ShowCursor).Append(EndSync).ToString();
        if (ConsoleModeScope.View()!=view)
        {
            _originRow=unscrolled; _unresolved=(w,h); NeedsResizeRetry=true; return false;
        }
        ConsoleModeScope.WriteFrame(frame);
        Remember(buffer,layout,row,col,skip,visible,plain);
        return _firstGridBodyLine < menuCount;
    }

    private void Remember(LineBuffer buffer, InputLayout layout, int row, int col, int skip, int visible, bool plain)
    {
        _plainFrame=plain && !_detached; _drawnText=buffer.Text;
        _drawnSelection=(buffer.SelectionStart,buffer.SelectionEnd);
        _drawnCursor = buffer.Cursor;
        _caretRows = row - skip;
        if (!_detached)
        {
            _attachedDistance = row == 0 ? col-_originCol : -1;
            _attachedText=buffer.Text;
            _prefixUnits=skip>0 && visible==1 ? 0 : Math.Min(16,layout.Rows[0].End);
        }
    }

    private static int EncodeCells(ReadOnlySpan<char> text, Span<char> cells, out bool complete)
    {
        int n=0, used=0;
        foreach (var rune in text.EnumerateRunes())
        {
            int size=TextWidth.GetRuneWidth(rune);
            if (!rune.IsBmp || Rune.IsControl(rune) || size is not (1 or 2) || n+size>cells.Length) break;
            cells[n++]=(char)rune.Value;
            if (size==2) cells[n++]=ConsoleModeScope.TrailingCell;
            used++;
        }
        complete=used==text.Length;
        return n;
    }

    private void MakeRoom(StringBuilder sb, int height, int rows)
    {
        int scroll = Math.Max(0, _originRow + rows - height);
        if (scroll == 0) return;
        MoveTo(sb, 0, height - 1);
        for (int i = 0; i < scroll; i++) sb.Append("\r\n");
        _originRow -= scroll;
    }

    public void FinalizeLine(LineBuffer buffer, bool writeNewLine)
    {
        var view = ConsoleModeScope.View();
        Locate(view,buffer,finishing:true);
        var (w,h) = (view.Width,view.Height);
        var layout = new InputLayout(buffer.Text, _originCol, w);
        var sb = new StringBuilder(BeginSync).Append(HideCursor);
        MakeRoom(sb, h, Math.Min(h, layout.Rows.Count));
        int physical = _originRow, token = 0;
        MoveTo(sb, layout.Rows[0].Column, physical);
        sb.Append(ClearToEndOfScreen);
        var styles = Styles(buffer.Text);
        for (int i = 0; i < layout.Rows.Count; i++)
        {
            bool soft = i>0 && layout.Rows[i].Start==layout.Rows[i-1].End && layout.Rows[i].Start!=layout.Rows[i].End;
            if (i>0 && physical==h-1) { if (!soft) { MoveTo(sb,0,physical); sb.Append("\r\n"); } }
            else if (i>0) physical++;
            if (!soft) MoveTo(sb, layout.Rows[i].Column, physical);
            layout.AppendRow(sb, i, styles, ref token, 0, 0);
        }
        MoveTo(sb, layout.Position(buffer.Length).Col, physical);
        if (writeNewLine) sb.Append("\r\n");
        ConsoleModeScope.WriteFrame(sb.Append(ShowCursor).Append(EndSync).ToString());
    }

    internal List<string> BuildMenuLines(MenuState menu, bool isBusy, int winW, int winH, int availableRows, string filter, bool showHistory)
    {
        _firstGridBodyLine = int.MaxValue;
        var lines = new List<string>();
        if (winW < 12 || availableRows <= 0) return lines;
        bool stacked = options.LayoutMode == LayoutMode.StackedSections;
        int body = Math.Min(options.MaxRows, Math.Clamp(winH / 3, 3, 40));
        int header = options.ShowPanelHeaders ? 1 : 0;
        int sectionMin = header + 1; // Header (if visible) plus one candidate.
        int lineLimit = Math.Min(availableRows, body + header + (options.ShowTooltips ? 1 : 0));
        // Without headers the two sections share the body rows; don't spend the tooltip row on a candidate.
        int budget = options.ShowPanelHeaders ? lineLimit : Math.Min(availableRows, body);
        if (!ReferenceEquals(_grid?.Snapshot, menu.Completions))
        {
            _grid = menu.Completions is { } snap ? new(snap, Ascii) : null;
            _passiveGrid = null; _focusedHistory = null; _filter = null;
        }
        if (stacked && menu.Mode != MenuMode.HistoryList && showHistory && filter.Length > 0)
        {
            int room = Math.Min(body, budget - (menu.Mode == MenuMode.CompletionGrid ? sectionMin : 0)) - header;
            if (room > 0 && _filter != filter)
            {
                _filter = filter;
                _matches = history.Search(filter, 4, _grid?.HistoryLines); // Exclude before limiting; a fourth means 3+.
            }
            int n = Math.Min(3, Math.Min(_matches.Count, room));
            if (n > 0)
            {
                if (options.ShowPanelHeaders) lines.Add(FormatHeader($"─ History ({Math.Min(3,_matches.Count)}{(_matches.Count > 3 ? "+" : "")}) ", FgMauve, winW));
                foreach (var entry in _matches.Take(n)) lines.Add($"{FgSubtext0}   {Clip(Display(entry), winW - 4)}{Reset}");
            }
        }
        int available = budget - lines.Count;
        int rows = Math.Min(body, Math.Max(1, available - header));
        if (menu.Mode == MenuMode.HistoryList)
        {
            CompletionGridView? passive = null;
            if (stacked && budget >= 2 * sectionMin && _grid != null)
            {
                if (!ReferenceEquals(_focusedHistory, menu.HistoryItems))
                {
                    _focusedHistory = menu.HistoryItems;
                    var keep = _grid.ExceptHistory(_focusedHistory);
                    _passiveGrid = keep == null ? null : ReferenceEquals(keep, _grid.Snapshot) ? _grid : new(keep, Ascii);
                }
                passive = _passiveGrid;
            }
            bool hasGrid = passive is { Snapshot.Items.Count: > 0 };
            BuildHistoryLines(lines, menu, winW, hasGrid ? Math.Min(rows, Math.Min(3, budget - sectionMin - header)) : rows);
            if (hasGrid && lines.Count + sectionMin <= budget)
                BuildCompletionGridLines(lines, passive!, null, false, winW, budget - lines.Count - header);
        }
        else if (menu.Mode == MenuMode.CompletionGrid && _grid != null) BuildCompletionGridLines(lines, _grid, menu, isBusy, winW, rows);
        if (lines.Count > lineLimit) lines.RemoveRange(lineLimit, lines.Count - lineLimit);
        return lines;
    }

    private void BuildHistoryLines(List<string> lines, MenuState menu, int winW, int maxBodyRows)
    {
        menu.VisibleRows = maxBodyRows;
        int total = menu.HistoryItems.Count;
        if (options.ShowPanelHeaders)
        {
            string header = total > 0
                ? $"─ History ({total}) · type to filter · ↑/↓ preview · Tab/Enter confirm · Esc back "
                : "─ History (no matches) · edit to filter · Esc back ";
            if (!options.ShowHints || options.Bindings.HasCustom) header = $"─ History ({total}) ";
            else
            {
                if (!options.LiveInsertOnNavigate) header = header.Replace("preview", "select");
                bool enterRuns = options.EnterBehaviorWhenSelected != EnterBehavior.Confirm;
                if (options.TabBehavior == TabBehavior.Cycle)
                    header = header.Replace("Tab/Enter confirm", enterRuns ? "Tab next · Enter run" : "Tab next · Enter confirm");
                else if (enterRuns)
                    header = header.Replace("Tab/Enter confirm", "Tab confirm / Enter run");
            }
            lines.Add(FormatHeader(header, FgMauve, winW));
        }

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

    private void BuildCompletionGridLines(List<string> lines, CompletionGridView grid, MenuState? focus, bool isBusy, int winW, int maxBodyRows)
    {
        var items = grid.Snapshot.Items;
        int total = items.Count;
        int cellContentWidth = Math.Clamp(grid.PreferredWidth, 8, Math.Min(options.MaxColumnWidth, winW - 3));
        int cellOuterWidth = cellContentWidth + 3; // 1 leading space + content + 2 gap spaces
        int cols = Math.Clamp(winW / cellOuterWidth, 1, options.MaxColumns);
        if (focus != null)
        {
            focus.VisibleRows = maxBodyRows;
            focus.GridColumns = cols;
            focus.EnsureSelectedVisible();
        }

        int totalRows = (total + cols - 1) / cols;
        int startRow = Math.Clamp(focus?.ScrollTopRow ?? 0, 0, Math.Max(0, totalRows - 1));
        int endRow = Math.Min(totalRows, startRow + maxBodyRows);

        if (options.ShowPanelHeaders)
        {
            string busyMark = isBusy ? " …" : string.Empty;
            string rangeInfo = totalRows > maxBodyRows
                ? $" [{startRow * cols + 1}-{Math.Min(total, endRow * cols)}/{total}]"
                : $" ({total})";
            string hint = focus?.HasSelection == true
                ? "↑↓←→ preview · Tab/Enter confirm · Esc undo"
                : "↓/Tab select · ↑ history · Enter run";
            bool hints = options.ShowHints && !options.Bindings.HasCustom && focus != null;
            if (!options.LiveInsertOnNavigate) hint = hint.Replace("preview", "select");
            bool enterRuns = options.EnterBehaviorWhenSelected == EnterBehavior.ConfirmAndExecute ||
                (options.EnterBehaviorWhenSelected == EnterBehavior.ExecuteHistoryOnly &&
                 focus?.GetSelectedCompletion()?.ResultType == CompletionResultType.History);
            if (options.TabBehavior == TabBehavior.Cycle)
                hint = hint.Replace("Tab/Enter confirm", enterRuns ? "Tab next · Enter run" : "Tab next · Enter confirm");
            else if (enterRuns)
                hint = hint.Replace("Tab/Enter confirm", "Tab confirm / Enter run");
            lines.Add(FormatHeader($"─ Completions{rangeInfo}{busyMark}{(hints ? " · " + hint : "")} ", FgBlue, winW));
        }

        if (focus != null) _firstGridBodyLine = lines.Count;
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
                bool selected = idx == focus?.SelectedIndex;
                string clipped = grid.Label(item, cellContentWidth);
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
        var selectedItem = focus?.GetSelectedCompletion();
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
        CompletionResultType.History => FgSubtext0,
        CompletionResultType.ProviderContainer => FgBlue,
        CompletionResultType.ParameterName => FgPeach,
        CompletionResultType.Command => options.Palette.CandidateCommand,
        CompletionResultType.Variable or CompletionResultType.Property or CompletionResultType.Method => FgMauve,
        _ => FgText,
    };

    private static void MoveTo(StringBuilder sb, int col, int row) =>
        sb.Append("\x1b[").Append(row + 1).Append(';').Append(col + 1).Append('H');
}
