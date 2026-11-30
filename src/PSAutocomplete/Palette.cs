using System.Globalization;

namespace PSAutocomplete;

internal sealed class Palette
{
    internal static readonly Palette Default = new(Theme.CatppuccinMocha, []);
    private static string Rgb(string hex, bool background)
    {
        if (hex is null || hex.Length != 7 || hex[0] != '#' || !int.TryParse(hex.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int n))
            throw new ArgumentException("A color must be #RRGGBB.");
        return $"\x1b[{(background ? 48 : 38)};2;{n >> 16};{(n >> 8) & 255};{n & 255}m";
    }
    private readonly Dictionary<string, string> _colors = new(StringComparer.OrdinalIgnoreCase);
    internal string this[string name] => _colors[name];
    internal string CandidateCommand { get; }
    internal Palette(Theme theme, Dictionary<string,string> overrides)
    {
        string[] names = ["Text","Subtext","Muted","Rule","Command","String","Parameter","Keyword","SelectionText","SelectionBackground","Operator","Error"];
        string[] values = theme == Theme.TokyoNight
            ? ["#c0caf5","#a9b1d6","#737aa2","#565f89","#7aa2f7","#9ece6a","#ff9e64","#bb9af7","#c0caf5","#33467c","#7dcfff","#f7768e"]
            : ["#cdd6f4","#a6adc8","#6c7086","#585b70","#89b4fa","#a6e3a1","#fab387","#cba6f7","#b4befe","#48465a","#89dceb","#f38ba8"];
        int[] ansi = [39,37,90,90,94,92,93,95,97,44,96,91];
        for (int i = 0; i < names.Length; i++)
            _colors.Add(names[i], theme == Theme.Terminal16 ? $"\x1b[{ansi[i]}m" : Rgb(values[i], names[i] == "SelectionBackground"));
        bool commandOverride = false;
        foreach (var (name, hex) in overrides)
        {
            if (!_colors.ContainsKey(name)) throw new ArgumentException($"Unknown color role '{name}'.");
            _colors[name] = Rgb(hex, name.Equals("SelectionBackground", StringComparison.OrdinalIgnoreCase));
            commandOverride |= name.Equals("Command", StringComparison.OrdinalIgnoreCase);
        }
        CandidateCommand = _colors[commandOverride ? "Command" : "String"]; // Default native grid uses green, as in the PoC.
    }
}
