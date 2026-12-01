using System.Management.Automation;
using System.Management.Automation.Language;

namespace PSAutocomplete;

// No hint: leave native completion alone. A recognized slot can instead request a
// provider lookup or suppress provider rows. These instructions are mutually exclusive.
internal record NativePathHint
{
    private NativePathHint() { }
    internal sealed record Lookup(string Prefix, EditRange Range) : NativePathHint;
    internal static readonly NativePathHint Suppress = new();
}

internal static class SpecCompletion
{
    // Only literal command/argument context is owned by specs. PowerShell owns redirections,
    // interpolation, stop-parsing, unknown options and all execution. Parsing never invokes a command.
    internal static NativePathHint? Add(IReadOnlyDictionary<string,CliSpec> specs, CompletionRequest q, List<CompletionItem> items)
    {
        if (specs.Count == 0 || q.Cursor <= 0 || q.Cursor > q.Text.Length) return null;
        var ast = Parser.ParseInput(q.Text, out var tokens, out _);
        if (tokens.Any(t => t.Kind == TokenKind.Comment && t.Extent.StartOffset <= q.Cursor && q.Cursor <= t.Extent.EndOffset)) return null;
        CommandAst? cmd = null;
        foreach (CommandAst c in ast.FindAll(a => a is CommandAst, true))
        {
            int start = c.Extent.StartOffset, end = c.Extent.EndOffset;
            if (start > q.Cursor || (end < q.Cursor && q.Text.AsSpan(end,q.Cursor-end).ContainsAnyExcept(' ','\t'))) continue;
            if (cmd == null || start > cmd.Extent.StartOffset) cmd = c;
        }
        if (cmd == null || cmd.CommandElements.Count == 0 || cmd.Redirections.Count != 0 || cmd.GetCommandName() is not { } command) return null;
        var head = cmd.CommandElements[0].Extent;
        if (q.Cursor < head.StartOffset) return null;
        if (q.Cursor <= head.EndOffset)
        {
            string prefix = q.Text[head.StartOffset..q.Cursor];
            if (prefix.Length > 0)
                foreach (var spec in specs.Values)
                    if (spec.Name.StartsWith(prefix,StringComparison.OrdinalIgnoreCase) && spec.Name != head.Text && items.Count < 64)
                        items.Add(new(spec.Name,spec.Name,spec.Description,CompletionResultType.Command,new(head.StartOffset,head.EndOffset-head.StartOffset)));
            return null;
        }
        command = command[(command.LastIndexOfAny(['\\','/'])+1)..];
        if (command.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)) command = command[..^4];
        if (!specs.TryGetValue(command, out var root)) return null;

        CliNode node = root; CliOption? pending = null;
        bool stopped = false, positional = false;
        int offset = q.Cursor; string raw = "";
        foreach (var elem in cmd.CommandElements.Skip(1))
        {
            var extent = elem.Extent;
            if (q.Cursor < extent.StartOffset) break;
            if (elem is not (StringConstantExpressionAst or CommandParameterAst {Argument: null}) || extent.Text.Contains('`') || extent.Text == "--%") return null;
            if (q.Cursor <= extent.EndOffset) { offset=extent.StartOffset; raw=extent.Text; break; }
            string word = elem is StringConstantExpressionAst literal ? literal.Value : extent.Text;
            if (pending != null) { pending=null; continue; }
            if (word == "--") { stopped=true; continue; }
            if (!stopped && word.StartsWith('-'))
            {
                int eq = word.IndexOf('=');
                if (!node.Flags.TryGetValue(eq < 0 ? word : word[..eq], out var flag)) return null;
                if (eq < 0 && flag.TakesValue && !flag.Name.EndsWith('=')) pending=flag;
            }
            else if (!stopped && !positional && node.Children.TryGetValue(word,out var child)) node=child;
            else if (node.Children.Count > 0 && !stopped && node.Argument == null) return null;
            else positional=true;
        }
        int caret = q.Cursor-offset;
        int equals = raw.IndexOf('=');
        if (!stopped && pending == null && raw.StartsWith('-') && equals > 0)
        {
            if (caret <= equals || !node.Flags.TryGetValue(raw[..equals],out pending) || !pending.TakesValue) return null;
            offset += equals+1; caret -= equals+1; raw=raw[(equals+1)..];
        }
        var range = new EditRange(offset,raw.Length);
        if (caret < 0 || caret > raw.Length || !LiteralPrefix(raw,caret,out string prefixText,out bool quoted)) return null;
        void Offer(string name, string description, CompletionResultType type)
        {
            if (items.Count >= 64 || !name.StartsWith(prefixText,StringComparison.Ordinal)) return;
            string insert = Encode(name,quoted);
            if (name.EndsWith('=') && type == CompletionResultType.ParameterName && !quoted) insert=name;
            if (insert != raw || caret < raw.Length) items.Add(new(insert,name,description,type,range));
        }
        if (pending != null)
        {
            foreach (string value in pending.Choices) Offer(value,pending.Description,CompletionResultType.ParameterValue);
            if (pending.Choices.Length != 0) return NativePathHint.Suppress; // Also when no choice matches.
            return pending.Value == "path" ? new NativePathHint.Lookup(prefixText, range) : null;
        }
        if (!stopped)
        {
            if (!positional) foreach (var child in node.Subcommands) Offer(child.Name,child.Description,CompletionResultType.ParameterValue);
            if (prefixText.Length == 0 || prefixText.StartsWith('-'))
                foreach (var flag in node.Options) Offer(flag.Name,flag.Description,CompletionResultType.ParameterName);
        }
        if (node.Argument != "path" || (!stopped && prefixText.StartsWith('-'))) return null;
        if (!node.ShowPathsOnEmpty && !stopped && !positional && raw.Length == 0) return NativePathHint.Suppress;
        return new NativePathHint.Lookup(prefixText, range);
    }

    private static bool LiteralPrefix(string raw, int caret, out string prefix, out bool quoted)
    {
        quoted=raw.Length > 0 && raw[0] is '\'' or '"';
        if (!quoted) { prefix=raw[..caret]; return raw.IndexOfAny(['\'', '"', '`', '$']) < 0; }
        char quote=raw[0];
        int end=raw.Length > 1 && raw[^1] == quote ? raw.Length-1 : raw.Length;
        prefix=raw[1..Math.Clamp(caret,1,end)];
        if (quote == '\'') { prefix=prefix.Replace("''","'"); return true; }
        return !raw.Contains('$') && !raw.Contains('`');
    }
    private static string Encode(string value,bool quoted) => !quoted && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-' or '/' or '\\' or ':')
        ? value : "'" + CodeGeneration.EscapeSingleQuotedStringContent(value) + "'";
}
