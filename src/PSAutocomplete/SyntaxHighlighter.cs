using System.Management.Automation.Language;
using System.Text;

namespace PSAutocomplete;

internal static class SyntaxHighlighter
{
    // Catppuccin Mocha foreground ANSI sequences
    private const string Reset = "\x1b[0m";
    private const string TextColor = "\x1b[38;2;205;214;244m";      // #cdd6f4
    private const string BlueColor = "\x1b[38;2;137;180;250m";      // #89b4fa (command)
    private const string PeachColor = "\x1b[38;2;250;179;135m";     // #fab387 (parameter / number)
    private const string GreenColor = "\x1b[38;2;166;227;161m";     // #a6e3a1 (string)
    private const string MauveColor = "\x1b[38;2;203;166;247m";     // #cba6f7 (variable / keyword)
    private const string SkyColor = "\x1b[38;2;137;220;235m";       // #89dceb (operator)
    private const string Overlay0Color = "\x1b[38;2;108;112;134m";  // #6c7086 (comment)
    private const string RedColor = "\x1b[38;2;243;139;168m";       // #f38ba8 (error)

    public static string Highlight(string input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        try
        {
            Parser.ParseInput(input, out Token[] tokens, out ParseError[] errors);
            if (tokens is null || tokens.Length == 0)
                return TextColor + input + Reset;

            var errorSpans = new List<(int Start, int End)>();
            if (errors is not null)
            {
                foreach (ParseError err in errors)
                {
                    int s = Math.Clamp(err.Extent.StartOffset, 0, input.Length);
                    int e = Math.Clamp(err.Extent.EndOffset, s, input.Length);
                    if (e > s)
                        errorSpans.Add((s, e));
                }
            }

            var sb = new StringBuilder(input.Length + 64);
            int pos = 0;

            foreach (Token token in tokens)
            {
                if (token.Kind == TokenKind.EndOfInput)
                    break;

                int start = Math.Clamp(token.Extent.StartOffset, pos, input.Length);
                int end = Math.Clamp(token.Extent.EndOffset, start, input.Length);

                if (start > pos)
                {
                    sb.Append(TextColor);
                    sb.Append(input, pos, start - pos);
                }

                if (end > start)
                {
                    bool hasError = IsInsideError(start, end, errorSpans);
                    sb.Append(hasError ? RedColor : GetTokenColor(token));
                    sb.Append(input, start, end - start);
                }

                pos = end;
            }

            if (pos < input.Length)
            {
                sb.Append(TextColor);
                sb.Append(input, pos, input.Length - pos);
            }

            sb.Append(Reset);
            return sb.ToString();
        }
        catch
        {
            return TextColor + input + Reset;
        }
    }

    private static bool IsInsideError(int start, int end, List<(int Start, int End)> errorSpans)
    {
        foreach (var (s, e) in errorSpans)
        {
            if (start < e && end > s)
                return true;
        }
        return false;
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
