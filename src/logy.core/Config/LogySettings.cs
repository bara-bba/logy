using Logy.Core.Theming;

namespace Logy.Core.Config;

/// <summary>Everything logy remembers between runs. Stored as settings.json in <see cref="JsonStore.DefaultFolder"/>.</summary>
public sealed class LogySettings
{
    public const string FileName = "settings.json";

    public static string DefaultRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "git");

    /// <summary>Folder whose direct subfolders are listed as repos.</summary>
    public string RootFolder { get; set; } = DefaultRoot;

    /// <summary>Accent for Push, +, the pin-on state and the active preset. "#RRGGBB".</summary>
    public string Accent { get; set; } = Palettes.DefaultAccent;

    /// <summary>Preset name, or <see cref="Palettes.CustomName"/> to use <see cref="CustomColors"/>.</summary>
    public string TreePreset { get; set; } = Palettes.Default.Name;

    /// <summary>The user's own tree colours (edited or randomly generated). Kept when a preset is picked.</summary>
    public List<string> CustomColors { get; set; } = [];

    /// <summary>Full paths of the open panels, left to right.</summary>
    public List<string> OpenRepos { get; set; } = [];

    /// <summary>Asana portfolio link(s), or one board link, for ticket links. Empty turns the Asana link off.</summary>
    public string AsanaBoard { get; set; } = "";

    /// <summary>Program that runs the Asana MCP server. Environment variables are expanded.</summary>
    public string AsanaMcpCommand { get; set; } = DefaultAsanaMcpCommand;

    /// <summary>Arguments for <see cref="AsanaMcpCommand"/>.</summary>
    public string AsanaMcpArgs { get; set; } = DefaultAsanaMcpArgs;

    /// <summary>
    /// The WSL toolbox server: its Midway login works where the Windows copy fails. An interactive
    /// shell loads ~/.bashrc, so node (nvm) and mcscli (~/.toolbox/bin) are on PATH.
    /// </summary>
    public const string DefaultAsanaMcpCommand = "wsl.exe";

    public const string DefaultAsanaMcpArgs = "-d AmazonWSL -- bash -ic enterprise-asana-mcp";

    public bool AlwaysOnTop { get; set; }

    public double? Left { get; set; }

    public double? Top { get; set; }

    public double Width { get; set; } = 960;

    public double Height { get; set; } = 600;

    /// <summary>The colours the tree draws with right now.</summary>
    public IReadOnlyList<string> TreeColors()
    {
        if (string.Equals(TreePreset, Palettes.CustomName, StringComparison.OrdinalIgnoreCase))
        {
            var valid = CustomColors.Where(Palettes.IsValid).ToList();
            if (valid.Count > 0)
            {
                return valid;
            }
        }

        return Palettes.Get(TreePreset).Colors;
    }

    public string AccentOrDefault() => Palettes.IsValid(Accent) ? Accent : Palettes.DefaultAccent;
}
