namespace PSAutocomplete;

internal enum MenuMode
{
    Hidden,
    CompletionGrid,
    HistoryList,
}

internal sealed class MenuState
{
    public MenuMode Mode { get; private set; } = MenuMode.Hidden;
    public CompletionSnapshot? Completions { get; private set; }
    public IReadOnlyList<string> HistoryItems { get; private set; } = [];

    /// <summary>
    /// -1 means preview-only (no item selected; cursor stays purely in editing state).
    /// >= 0 means the item at SelectedIndex is actively highlighted.
    /// </summary>
    public int SelectedIndex { get; private set; } = -1;

    /// <summary>Top visible row index for scrolling long completion grids or history lists.</summary>
    public int ScrollTopRow { get; private set; }

    /// <summary>Last computed column count of the completion grid (used for Up/Down navigation).</summary>
    public int GridColumns { get; set; } = 1;

    /// <summary>Last computed max visible rows.</summary>
    public int VisibleRows { get; set; } = 8;

    public bool HasSelection => SelectedIndex >= 0 && SelectedIndex < CurrentItemCount;

    public int CurrentItemCount => Mode switch
    {
        MenuMode.CompletionGrid => Completions?.Items.Count ?? 0,
        MenuMode.HistoryList => HistoryItems.Count,
        _ => 0,
    };

    public void Hide()
    {
        Mode = MenuMode.Hidden;
        Completions = null;
        SelectedIndex = -1;
        ScrollTopRow = 0;
    }

    public bool RestoreCompletionPreview(long revision, string text, int cursor)
    {
        if (Completions is not null
            && Completions.Items.Count > 0
            && Completions.Matches(revision, text, cursor))
        {
            Mode = MenuMode.CompletionGrid;
            SelectedIndex = -1;
            ScrollTopRow = 0;
            return true;
        }

        Hide();
        return false;
    }

    public void ClearSelection()
    {
        SelectedIndex = -1;
        ScrollTopRow = 0;
    }

    public void UpdateCompletions(CompletionSnapshot snapshot, bool keepSelection = false)
    {
        Completions = snapshot;
        if (Mode == MenuMode.HistoryList)
            return;

        if (snapshot.Items.Count == 0)
        {
            Mode = MenuMode.Hidden;
            SelectedIndex = -1;
            ScrollTopRow = 0;
            return;
        }

        Mode = MenuMode.CompletionGrid;
        if (keepSelection) return; // The old entries are an unchanged prefix.
        SelectedIndex = -1;
        ScrollTopRow = 0;
    }

    public void ForgetCompletions() => Completions = null;

    public void ShowHistory(IReadOnlyList<string> matches)
    {
        HistoryItems = matches;
        Mode = MenuMode.HistoryList;
        ClearSelection();
    }

    public bool PickCompletion(bool previous)
    {
        if (Mode != MenuMode.CompletionGrid || CurrentItemCount == 0) return false;
        if (previous) return PickPrevious();
        SelectedIndex = ScrollTopRow = 0;
        return true;
    }

    // BackTab walks display order (also in history), wrapping from the first/no selection.
    public bool PickPrevious()
    {
        if (CurrentItemCount == 0) return false;
        SelectedIndex = SelectedIndex <= 0 ? CurrentItemCount - 1 : SelectedIndex - 1;
        EnsureSelectedVisible();
        return true;
    }

    public bool PickNext()
    {
        if (CurrentItemCount == 0) return false;
        SelectedIndex = SelectedIndex < 0 || SelectedIndex + 1 >= CurrentItemCount ? 0 : SelectedIndex + 1;
        EnsureSelectedVisible();
        return true;
    }

    public bool PageDown()
    {
        int count = CurrentItemCount;
        if (count == 0) return false;
        int cols = Mode == MenuMode.CompletionGrid ? Math.Max(1, GridColumns) : 1;
        int step = Math.Max(1, VisibleRows) * cols;
        int next = SelectedIndex < 0 ? Math.Min(count - 1, count > step ? step : count - 1) : Math.Min(count - 1, SelectedIndex + step);
        if (next == SelectedIndex) return false;
        SelectedIndex = next;
        EnsureSelectedVisible();
        return true;
    }

    public bool PageUp()
    {
        if (CurrentItemCount == 0 || SelectedIndex <= 0) return false;
        int cols = Mode == MenuMode.CompletionGrid ? Math.Max(1, GridColumns) : 1;
        int step = Math.Max(1, VisibleRows) * cols;
        SelectedIndex = Math.Max(0, SelectedIndex - step);
        EnsureSelectedVisible();
        return true;
    }

    public bool MoveDown()
    {
        int count = CurrentItemCount;
        if (count == 0)
            return false;

        if (SelectedIndex < 0)
        {
            SelectedIndex = 0;
            EnsureSelectedVisible();
            return true;
        }

        if (Mode == MenuMode.HistoryList)
        {
            if (SelectedIndex + 1 < count)
            {
                SelectedIndex++;
                EnsureSelectedVisible();
                return true;
            }
            return false;
        }

        int cols = Math.Max(1, GridColumns);
        int next = SelectedIndex + cols;
        if (next < count)
        {
            SelectedIndex = next;
            EnsureSelectedVisible();
            return true;
        }
        return false;
    }

    /// <summary>
    /// Moves selection up. Returns false when moving past the top row (caller may exit selection).
    /// </summary>
    public bool MoveUp()
    {
        if (SelectedIndex < 0)
            return false;

        if (Mode == MenuMode.HistoryList)
        {
            if (SelectedIndex > 0)
            {
                SelectedIndex--;
                EnsureSelectedVisible();
                return true;
            }
            SelectedIndex = -1;
            return false;
        }

        int cols = Math.Max(1, GridColumns);
        int prev = SelectedIndex - cols;
        if (prev >= 0)
        {
            SelectedIndex = prev;
            EnsureSelectedVisible();
            return true;
        }

        SelectedIndex = -1;
        ScrollTopRow = 0;
        return false;
    }

    public bool MoveLeft()
    {
        if (Mode != MenuMode.CompletionGrid || SelectedIndex <= 0)
            return false;

        SelectedIndex--;
        EnsureSelectedVisible();
        return true;
    }

    public bool MoveRight()
    {
        if (Mode != MenuMode.CompletionGrid || SelectedIndex < 0)
            return false;

        int count = CurrentItemCount;
        if (SelectedIndex + 1 < count)
        {
            SelectedIndex++;
            EnsureSelectedVisible();
            return true;
        }
        return false;
    }

    public CompletionItem? GetSelectedCompletion()
    {
        if (Mode != MenuMode.CompletionGrid || Completions is null)
            return null;
        if (SelectedIndex < 0 || SelectedIndex >= Completions.Items.Count)
            return null;
        return Completions.Items[SelectedIndex];
    }

    public string? GetSelectedHistory()
    {
        if (Mode != MenuMode.HistoryList)
            return null;
        if (SelectedIndex < 0 || SelectedIndex >= HistoryItems.Count)
            return null;
        return HistoryItems[SelectedIndex];
    }

    public void EnsureSelectedVisible()
    {
        if (SelectedIndex < 0)
            return;

        int cols = Mode == MenuMode.CompletionGrid ? Math.Max(1, GridColumns) : 1;
        int visible = Math.Max(1, VisibleRows);
        int row = SelectedIndex / cols;

        if (row < ScrollTopRow)
            ScrollTopRow = row;
        else if (row >= ScrollTopRow + visible)
            ScrollTopRow = row - visible + 1;
    }
}
