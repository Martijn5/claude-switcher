using System.Drawing;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClaudeSwitcher;

/// <summary>Contents of %APPDATA%\ClaudeSwitcher\profiles.json.</summary>
internal sealed class SwitcherConfig
{
    public List<Profile> Profiles { get; set; } = new();

    /// <summary>Optional: path to code.cmd (or Code.exe). Found automatically when empty.</summary>
    public string? VscodeCommand { get; set; }

    /// <summary>Optional: path to Claude Desktop's claude.exe. Defaults to %LOCALAPPDATA%\AnthropicClaude\claude.exe.</summary>
    public string? ClaudeDesktopExe { get; set; }

    /// <summary>
    /// Optional: app ID of the Microsoft Store edition of Claude Desktop, e.g. "Claude_pzs8sxrjxfjjc!Claude".
    /// When set, it is used instead of <see cref="ClaudeDesktopExe"/>.
    /// </summary>
    public string? ClaudeDesktopAppId { get; set; }
}

internal sealed class Profile
{
    public string Name { get; set; } = "";
    public string TrayColor { get; set; } = "#6B7280";
    public string? ClaudeConfigDir { get; set; }
    public string? VscodeUserDataDir { get; set; }
    public string? VscodeExtensionsDir { get; set; }
    public string? BrowserExe { get; set; }
    public string? BrowserProfileDirectory { get; set; }
    public string? ClaudeDesktopUserDataDir { get; set; }

    /// <summary>Optional folder terminals start in. Defaults to Documents; the home folder is refused (see Launcher).</summary>
    public string? StartFolder { get; set; }

    /// <summary>Virtual desktop (1 = leftmost) this profile opens on when Multiple desktops is on.</summary>
    public int? Desktop { get; set; }

    /// <summary>Shows "Open claude.ai" in this profile's menu. False hides it, e.g. where claude.ai is blocked at work.</summary>
    public bool ShowClaudeAi { get; set; } = true;

    /// <summary>Shows "Open Claude Desktop" in this profile's menu. False hides it, e.g. where Claude Desktop is blocked at work.</summary>
    public bool ShowClaudeDesktop { get; set; } = true;

    /// <summary>
    /// Optional variables for everything this profile starts (terminal, VS Code, Claude Desktop).
    /// A value sets the variable; null removes one inherited from Windows, such as a work ANTHROPIC_API_KEY.
    /// </summary>
    [JsonPropertyName("environment")]
    public Dictionary<string, string?>? EnvironmentVariables { get; set; }

    [JsonIgnore]
    public Color Color { get; private set; }

    [JsonIgnore]
    public string HexColor => $"#{Color.R:X2}{Color.G:X2}{Color.B:X2}";

    internal void ResolveColor() => Color = ColorTranslator.FromHtml(TrayColor.Trim());
}

internal sealed class ConfigException(string message) : Exception(message);

internal static class AppPaths
{
    public static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClaudeSwitcher");

    public static readonly string ProfilesFile = Path.Combine(Dir, "profiles.json");
    public static readonly string StateFile = Path.Combine(Dir, "state.json");
}

internal static class ConfigStore
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Loads and validates profiles.json, writing a starter file first if there is none.</summary>
    public static SwitcherConfig Load()
    {
        EnsureExists();
        return Parse(File.ReadAllText(AppPaths.ProfilesFile));
    }

    public static void EnsureExists()
    {
        if (File.Exists(AppPaths.ProfilesFile))
            return;
        Directory.CreateDirectory(AppPaths.Dir);
        File.WriteAllText(AppPaths.ProfilesFile, JsonSerializer.Serialize(CreateDefault(), JsonOptions));
    }

    internal static SwitcherConfig Parse(string json)
    {
        SwitcherConfig? config;
        try
        {
            config = JsonSerializer.Deserialize<SwitcherConfig>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new ConfigException($"profiles.json is not valid JSON:\n{ex.Message}");
        }

        if (config is null)
            throw new ConfigException("profiles.json is empty.");
        config.Profiles ??= new();

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < config.Profiles.Count; i++)
        {
            var profile = config.Profiles[i] ?? throw new ConfigException($"profiles.json: profile #{i + 1} is null.");
            profile.Name = profile.Name?.Trim() ?? "";
            if (profile.Name.Length == 0)
                throw new ConfigException($"profiles.json: profile #{i + 1} has no \"name\".");
            if (!seen.Add(profile.Name))
                throw new ConfigException($"profiles.json: the profile name \"{profile.Name}\" is used twice.");
            if (profile.Desktop is < 1 or > 20)
                throw new ConfigException($"profiles.json: \"desktop\" for \"{profile.Name}\" must be a number from 1 to 20 (1 is the leftmost desktop).");
            if (profile.EnvironmentVariables is { } environment)
            {
                profile.EnvironmentVariables = new(environment, StringComparer.OrdinalIgnoreCase);
                foreach (string name in environment.Keys)
                {
                    if (name.Trim().Length == 0 || name.Contains('=') || name.Contains('\0'))
                        throw new ConfigException($"profiles.json: \"{name}\" in the environment of \"{profile.Name}\" is not a valid variable name.");
                    if (name.Equals("CLAUDE_CONFIG_DIR", StringComparison.OrdinalIgnoreCase))
                        throw new ConfigException($"profiles.json: set CLAUDE_CONFIG_DIR for \"{profile.Name}\" with \"claudeConfigDir\", not in \"environment\".");
                }
            }
            try
            {
                profile.ResolveColor();
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or NullReferenceException)
            {
                throw new ConfigException(
                    $"profiles.json: \"{profile.TrayColor}\" is not a valid trayColor for \"{profile.Name}\". Use a value like \"#D97757\".");
            }
        }
        return config;
    }

    private static SwitcherConfig CreateDefault() => new()
    {
        Profiles =
        {
            new Profile
            {
                Name = "Private",
                TrayColor = "#D97757",
                ClaudeConfigDir = @"%USERPROFILE%\.claude-private",
                VscodeUserDataDir = @"%LOCALAPPDATA%\ClaudeSwitcher\Private\vscode-data",
                VscodeExtensionsDir = @"%LOCALAPPDATA%\ClaudeSwitcher\Private\vscode-extensions",
                BrowserExe = @"%ProgramFiles%\Google\Chrome\Application\chrome.exe",
                BrowserProfileDirectory = "Default",
                Desktop = 2,
                // A personal subscription: don't let a work API key set on this PC take over.
                EnvironmentVariables = new() { ["ANTHROPIC_API_KEY"] = null },
            },
            new Profile
            {
                Name = "Work",
                TrayColor = "#2563EB",
                ClaudeConfigDir = @"%USERPROFILE%\.claude-work",
                VscodeUserDataDir = @"%LOCALAPPDATA%\ClaudeSwitcher\Work\vscode-data",
                VscodeExtensionsDir = @"%LOCALAPPDATA%\ClaudeSwitcher\Work\vscode-extensions",
                BrowserExe = @"%ProgramFiles%\Google\Chrome\Application\chrome.exe",
                BrowserProfileDirectory = "Profile 1",
                Desktop = 1,
                ClaudeDesktopUserDataDir = @"%LOCALAPPDATA%\ClaudeSwitcher\Work\claude-desktop",
            },
        },
    };
}

/// <summary>Small runtime state (last-used profile, last folders), kept apart from the user's profiles.json.</summary>
internal sealed class AppState
{
    public string? LastProfile { get; set; }

    /// <summary>Multiple desktops mode: open each profile on its own virtual desktop.</summary>
    public bool MultipleDesktops { get; set; }
    public Dictionary<string, string> LastFolders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static AppState Load()
    {
        try
        {
            if (File.Exists(AppPaths.StateFile))
            {
                var state = JsonSerializer.Deserialize<AppState>(File.ReadAllText(AppPaths.StateFile), ConfigStore.JsonOptions);
                if (state is not null)
                {
                    state.LastFolders = new(state.LastFolders ?? new(), StringComparer.OrdinalIgnoreCase);
                    return state;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A broken state file only costs us the remembered profile.
        }
        return new AppState();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Dir);
            string temp = AppPaths.StateFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, ConfigStore.JsonOptions));
            File.Move(temp, AppPaths.StateFile, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not worth interrupting the user over.
        }
    }
}

internal static class PathUtil
{
    public static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Expands %VARS% and a leading ~. Returns null for empty values.</summary>
    public static string? Expand(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        string expanded = Environment.ExpandEnvironmentVariables(value.Trim());
        if (expanded == "~")
            return Home;
        if (expanded.StartsWith(@"~\", StringComparison.Ordinal) || expanded.StartsWith("~/", StringComparison.Ordinal))
            return Path.Combine(Home, expanded[2..]);
        return expanded;
    }

    public static string? FindOnPath(string fileName)
    {
        string path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                string candidate = Path.Combine(Environment.ExpandEnvironmentVariables(dir.Trim('"')), fileName);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (ArgumentException)
            {
                // Malformed PATH entry; skip it.
            }
        }
        return null;
    }
}
