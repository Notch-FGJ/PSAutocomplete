using System.Management.Automation.Language;

namespace PSAutocomplete;

internal sealed class SyntaxHighlighter
{
    // Catppuccin Mocha foreground ANSI sequences
    private const string TextColor = "\x1b[38;2;205;214;244m";      // #cdd6f4
    private const string BlueColor = "\x1b[38;2;137;180;250m";      // #89b4fa (command)
    private const string PeachColor = "\x1b[38;2;250;179;135m";     // #fab387 (parameter / number)
    private const string GreenColor = "\x1b[38;2;166;227;161m";     // #a6e3a1 (string)
    private const string MauveColor = "\x1b[38;2;203;166;247m";     // #cba6f7 (variable / keyword)
    private const string SkyColor = "\x1b[38;2;137;220;235m";       // #89dceb (operator)
    private const string Overlay0Color = "\x1b[38;2;108;112;134m";  // #6c7086 (comment)
    private const string RedColor = "\x1b[38;2;243;139;168m";       // #f38ba8 (error)

    private readonly List<(int Start, int End, string Color)> _spans = [];

    public SyntaxHighlighter(string input)
    {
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
                if (end > start) _spans.Add((start, end, error ? RedColor : GetTokenColor(token)));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _spans.Clear(); }
    }

    // The renderer visits source offsets in ascending order, even for a clipped viewport.
    public string At(int offset, ref int index)
    {
        while (index < _spans.Count && _spans[index].End <= offset) index++;
        return index < _spans.Count && _spans[index].Start <= offset ? _spans[index].Color : TextColor;
    }

    private static string GetTokenColor(Token token)
    {
        if ((token.TokenFlags & TokenFlags.CommandName) != 0)
            return BlueColor;
        if ((token.TokenFlags & TokenFlags.Keyword) != 0)
            return MauveColor;
        if ((token.TokenFlags & (TokenFlags.BinaryOperator | TokenFlags.UnaryOperator | TokenFlags.AssignmentOperator)) != 0)
            return SkyColor;

        return token.Kind switch
        {
            TokenKind.Parameter => PeachColor,
            TokenKind.Number => PeachColor,
            TokenKind.StringLiteral or TokenKind.StringExpandable or TokenKind.HereStringLiteral or TokenKind.HereStringExpandable => GreenColor,
            TokenKind.Variable or TokenKind.SplattedVariable => MauveColor,
            TokenKind.Comment => Overlay0Color,
            TokenKind.Pipe or TokenKind.Semi or TokenKind.Ampersand => SkyColor,
            _ => TextColor,
        };
    }
}
