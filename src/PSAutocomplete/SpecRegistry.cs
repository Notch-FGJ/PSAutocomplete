using System.Text.Json;
using System.Text.Json.Serialization;

namespace PSAutocomplete;

internal class CliNode
{
    public required string Name { get; init; }
    public string Description { get; init; } = "";
    public string? Argument { get; init; }
    public bool ShowPathsOnEmpty { get; init; } = true;
    public CliNode[] Subcommands { get; init; } = [];
    public CliOption[] Options { get; init; } = [];
    internal Dictionary<string, CliNode> Children { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, CliOption> Flags { get; } = new(StringComparer.Ordinal);
}
internal sealed class CliSpec : CliNode { public required int Version { get; init; } }
internal sealed class CliOption
{
    public required string Name { get; init; }
    public string Description { get; init; } = "";
    public string? Value { get; init; }
    public string[] Choices { get; init; } = [];
    internal bool TakesValue => Value != null || Choices.Length != 0;
}

public sealed record SpecInfo(string Name, string Source, bool Enabled);

internal sealed class SpecRegistry
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false, MaxDepth = 32 };
    internal static readonly IReadOnlyDictionary<string, CliSpec> BuiltIns = LoadBuiltIns();
    private readonly Dictionary<string, CliSpec> _custom = new(StringComparer.OrdinalIgnoreCase);

    internal IReadOnlyDictionary<string, CliSpec> Snapshot(EditorOptions options)
    {
        var map = new Dictionary<string, CliSpec>(StringComparer.OrdinalIgnoreCase);
        if (!options.SpecCompletion) return map;
        foreach (string name in options.BuiltInSpecs) map.Add(name, BuiltIns[name]);
        foreach (var (name, spec) in _custom) map[name] = spec;
        return map;
    }
    internal SpecInfo[] List(EditorOptions o) => BuiltIns.Keys.Concat(_custom.Keys).Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase).Select(n => new SpecInfo(n, _custom.ContainsKey(n) ? "Session" : "BuiltIn",
            o.SpecCompletion && (_custom.ContainsKey(n) || o.BuiltInSpecs.Contains(n,StringComparer.OrdinalIgnoreCase)))).ToArray();
    internal void Register(string json, bool force)
    {
        CliSpec spec = Parse(json);
        if (!force && (BuiltIns.ContainsKey(spec.Name) || _custom.ContainsKey(spec.Name))) throw new ArgumentException($"Spec '{spec.Name}' already exists. Use -Force to replace it in this session.");
        if (!_custom.ContainsKey(spec.Name) && _custom.Count >= 256) throw new ArgumentException("Maximum 256 session specs.");
        _custom[spec.Name] = spec;
    }
    internal void Remove(string name)
    {
        if (!_custom.Remove(name)) throw new ArgumentException($"No session spec '{name}'. Use BuiltInSpecs to select built-ins.");
    }
    private static IReadOnlyDictionary<string,CliSpec> LoadBuiltIns()
    {
        var specs = new Dictionary<string,CliSpec>(StringComparer.OrdinalIgnoreCase);
        var asm = typeof(SpecRegistry).Assembly;
        foreach (string res in asm.GetManifestResourceNames().Where(s => s.StartsWith("PSAutocomplete.Specs.", StringComparison.Ordinal)))
        {
            using var reader = new StreamReader(asm.GetManifestResourceStream(res)!);
            var spec = Parse(reader.ReadToEnd()); specs.Add(spec.Name, spec);
        }
        return specs;
    }
    private static CliSpec Parse(string json)
    {
        if (json.Length > 262144) throw new ArgumentException("Spec exceeds 256 Ki UTF-16 units.");
        var spec = JsonSerializer.Deserialize<CliSpec>(json, Json) ?? throw new ArgumentException("Expected a spec object.");
        if (spec.Version != 1) throw new ArgumentException("Expected spec version 1.");
        int budget = 4096;
        static bool Word(string? s) => s is {Length: > 0 and <= 80} && char.IsAsciiLetterOrDigit(s[0]) && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
        static bool Printable(string? s) => s is {Length: <= 256} && !s.Any(char.IsControl);
        void Visit(CliNode? node, int depth)
        {
            if (--budget < 0 || depth > 8 || node == null || !Word(node.Name) || !Printable(node.Description) || node.Argument is not (null or "native" or "path") || node.Options == null || node.Subcommands == null)
                throw new ArgumentException("Invalid command node, description, argument provider, or spec size.");
            if (!node.ShowPathsOnEmpty && node.Argument != "path")
                throw new ArgumentException($"showPathsOnEmpty:false requires argument:path on '{node.Name}'.");
            foreach (var f in node.Options)
            {
                if (f?.Name is not {Length: > 1} name || !name.StartsWith('-') || !Word(name[(name.StartsWith("--", StringComparison.Ordinal) ? 2 : 1)..].TrimEnd('=')) || name.Contains("==") ||
                    !Printable(f.Description) || f.Value is not (null or "text" or "native" or "path") || f.Choices == null ||
                    (f.Value != null && f.Choices.Length > 0) || (name.EndsWith('=') && !f.TakesValue) || !node.Flags.TryAdd(name.TrimEnd('='), f))
                    throw new ArgumentException($"Invalid or duplicate option in '{node.Name}'.");
                budget -= 1 + f.Choices.Length;
                if (budget < 0 || f.Choices.Any(v => !Printable(v) || v.Length == 0) || f.Choices.Distinct(StringComparer.Ordinal).Count() != f.Choices.Length)
                    throw new ArgumentException($"Invalid choices or spec size for '{name}'.");
            }
            foreach (var child in node.Subcommands)
            {
                Visit(child, depth+1);
                if (!node.Children.TryAdd(child.Name, child)) throw new ArgumentException($"Duplicate subcommand: {child.Name}.");
            }
        }
        Visit(spec, 0); return spec;
    }
}
