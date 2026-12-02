using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PSAutocomplete;

internal static partial class TextWidth
{
    public static int GetRuneWidth(Rune rune)
    {
        int cp = rune.Value;
        if (cp == 0)
            return 0;
        if (cp < 0x20 || (cp >= 0x7F && cp < 0xA0))
            return 0;

        var cat = Rune.GetUnicodeCategory(rune);
        if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format)
            return 0;

        if (IsWide(cp))
            return 2;

        return 1;
    }

    public static int CellWidth(Rune rune, int column) => rune.Value == '\t' ? 4 - column % 4
        : Rune.IsControl(rune) ? 1 : GetRuneWidth(rune);

    public static int ColumnAfter(ReadOnlySpan<char> text, int column)
    {
        foreach (Rune rune in text.EnumerateRunes()) column += CellWidth(rune, column);
        return column;
    }

    // Providers such as carapace color display fields for PSReadLine. The grid owns its
    // palette and measures plain cells. Never strip a provider's literal insertion text.
    [GeneratedRegex(@"(?:\x1b\[|\x9b)[0-9;:]*m", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Sgr();
    internal static string WithoutSgr(string text) => text.AsSpan().ContainsAny('\x1b','\x9b') ? Sgr().Replace(text, "") : text;

    public static string SingleLine(string text, bool ascii = false)
    {
        if (!text.Any(char.IsControl)) return text;
        var result = new StringBuilder();
        foreach (char c in text.ReplaceLineEndings("\n"))
            result.Append(c == '\n' ? (ascii ? " / " : " ↵ ") : c == '\t' ? " " : char.IsControl(c) ? "�" : c.ToString());
        return result.ToString();
    }

    public static int GetDisplayWidth(ReadOnlySpan<char> text)
    {
        int width = 0;
        foreach (Rune rune in text.EnumerateRunes())
            width += GetRuneWidth(rune);
        return width;
    }

    public static int GetDisplayWidth(string text, int length)
    {
        int clamped = Math.Clamp(length, 0, text.Length);
        return GetDisplayWidth(text.AsSpan(0, clamped));
    }

    public static string Truncate(string text, int maxCols, string ellipsis = "…")
    {
        if (maxCols <= 0 || string.IsNullOrEmpty(text))
            return string.Empty;

        int ellipsisWidth = GetDisplayWidth(ellipsis);
        int width = 0;
        int fitLength = 0;
        int cutLength = 0;
        bool exceeded = false;

        int i = 0;
        while (i < text.Length)
        {
            Rune.DecodeFromUtf16(text.AsSpan(i), out Rune rune, out int charsConsumed);
            int w = GetRuneWidth(rune);
            if (width + w <= maxCols - ellipsisWidth)
                cutLength = i + charsConsumed;
            if (width + w > maxCols)
            {
                exceeded = true;
                break;
            }
            width += w;
            i += charsConsumed;
            fitLength = i;
        }

        if (!exceeded)
            return text[..fitLength];

        if (maxCols <= ellipsisWidth)
            return ellipsis[..Math.Min(ellipsis.Length, maxCols)];

        return text[..cutLength] + ellipsis;
    }

    public static string PadRightDisplay(string text, int targetCols)
    {
        int width = GetDisplayWidth(text);
        if (width >= targetCols)
            return text;
        return text + new string(' ', targetCols - width);
    }

    private static bool IsWide(int cp) =>
        (cp >= 0x1100 && cp <= 0x115F) ||
        cp == 0x2329 || cp == 0x232A ||
        (cp >= 0x2E80 && cp <= 0x303E) ||
        (cp >= 0x3040 && cp <= 0xA4CF) ||
        (cp >= 0xAC00 && cp <= 0xD7A3) ||
        (cp >= 0xF900 && cp <= 0xFAFF) ||
        (cp >= 0xFE10 && cp <= 0xFE19) ||
        (cp >= 0xFE30 && cp <= 0xFE6F) ||
        (cp >= 0xFF00 && cp <= 0xFF60) ||
        (cp >= 0xFFE0 && cp <= 0xFFE6) ||
        (cp >= 0x1F300 && cp <= 0x1F9FF) ||
        (cp >= 0x20000 && cp <= 0x3FFFD);
}
