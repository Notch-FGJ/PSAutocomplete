using System.Management.Automation.Language;

namespace PSAutocomplete;

internal sealed class SyntaxHighlighter
{
    private readonly Palette _palette;
    private readonly List<(int Start, int End, string Color)> _spans = [];

    public SyntaxHighlighter(string input, Palette? palette = null)
    {
        _palette = palette ?? Palette.Default;
        // Large literal pastes remain editable without running the parser on the input thread.
        if (input.Length is 0 or > 65536) return;
        try
        {
            Parser.ParseInput(input, out Token[] tokens, out ParseError[] errors);
            foreach (var token in tokens)
            {
                if (token.Kind == TokenKind.EndOfInput) break;
                int start = token.Extent.StartOffset, end = token.Extent.EndOffset;
                bool error = errors.Any(e => start < e.Extent.EndOffset && end > e.Extent.StartOffset);
                if (end > start) _spans.Add((start, end, error ? _palette["Error"] : GetTokenColor(token)));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _spans.Clear(); }
    }

    // The renderer visits source offsets in ascending order, even for a clipped viewport.
    public string At(int offset, ref int index)
    {
        while (index < _spans.Count && _spans[index].End <= offset) index++;
        return index < _spans.Count && _spans[index].Start <= offset ? _spans[index].Color : _palette["Text"];
    }

    private string GetTokenColor(Token token)
    {
        if ((token.TokenFlags & TokenFlags.CommandName) != 0)
            return _palette["Command"];
        if ((token.TokenFlags & TokenFlags.Keyword) != 0)
            return _palette["Keyword"];
        if ((token.TokenFlags & (TokenFlags.BinaryOperator | TokenFlags.UnaryOperator | TokenFlags.AssignmentOperator)) != 0)
            return _palette["Operator"];

        return token.Kind switch
        {
            TokenKind.Parameter => _palette["Parameter"],
            TokenKind.Number => _palette["Parameter"],
            TokenKind.StringLiteral or TokenKind.StringExpandable or TokenKind.HereStringLiteral or TokenKind.HereStringExpandable => _palette["String"],
            TokenKind.Variable or TokenKind.SplattedVariable => _palette["Keyword"],
            TokenKind.Comment => _palette["Muted"],
            TokenKind.Pipe or TokenKind.Semi or TokenKind.Ampersand => _palette["Operator"],
            _ => _palette["Text"],
        };
    }
}
