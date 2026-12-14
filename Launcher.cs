using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ClaudeSwitcher;

/// <summary>An error meant for the user; its message is shown as-is.</summary>
internal sealed class LaunchException(string message) : Exception(message);

/// <summary>
/// Starts tools for a profile. CLAUDE_CONFIG_DIR is only ever set in the environment block of the
/// process we start, never machine- or user-wide. Nothing here opens files inside the profile
/// folders, so credential files and tokens are never read, copied or changed.
/// </summary>
internal static class Launcher
{
    private const string ClaudeConfigDirVariable = "CLAUDE_CONFIG_DIR";
    private const string ClaudeUrl = "https://claude.ai/";

    public static void OpenTerminal(Profile profile)
    {
        string configDir = RequireExistingDir(profile, profile.ClaudeConfigDir, "claudeConfigDir");
        string startFolder = ResolveStartFolder(profile, configDir);
        string shell = PathUtil.FindOnPath("pwsh.exe") is not null ? "pwsh.exe" : "powershell.exe";
        // Windows Terminal treats ';' as a command separator, so keep it out of the title.
        string title = $"Claude - {profile.Name}".Replace(';', ',');
        string[] shellArgs = ["-NoLogo", "-NoExit", "-EncodedCommand", EncodePowerShell(BuildShellInit(profile.Name, configDir, title, profile.EnvironmentVariables))];

        string? windowsTerminal = FindWindowsTerminal();
        if (windowsTerminal is not null)
        {
            string[] wtArgs =
            [
                "-w", "new", "new-tab",
                "--title", title, "--suppressApplicationTitle",
                "--tabColor", profile.HexColor,
                "-d", startFolder,
                shell, .. shellArgs,
            ];
            try
            {
                var wtStart = CreateStartInfo(windowsTerminal, wtArgs, configDir, profile);
                wtStart.WorkingDirectory = startFolder;
                Process.Start(wtStart)?.Dispose();
                return;
            }
            catch (Win32Exception)
            {
                // Fall through to plain PowerShell.
            }
        }

        var shellStart = CreateStartInfo(shell, shellArgs, configDir, profile);
        shellStart.WorkingDirectory = startFolder;
        Start(shellStart, "PowerShell");
    }

    public static void OpenVsCode(Profile profile, SwitcherConfig config, string? folder)
    {
        string configDir = RequireExistingDir(profile, profile.ClaudeConfigDir, "claudeConfigDir");
        string userDataDir = RequireExistingDir(profile, profile.VscodeUserDataDir, "vscodeUserDataDir");
        string extensionsDir = RequireExistingDir(profile, profile.VscodeExtensionsDir, "vscodeExtensionsDir");
        string code = FindVsCode(config);
        // Always open a folder. An empty window runs the Claude Code extension in the home folder, where
        // %USERPROFILE%\.claude\settings.json (usually another account's setup) loads as project settings.
        if (folder is not null)
            RejectFolderWithOtherSettings(profile, folder, configDir);
        else
            folder = ResolveStartFolder(profile, configDir);

        var args = new List<string> { "--user-data-dir", userDataDir, "--extensions-dir", extensionsDir, folder };

        ProcessStartInfo psi;
        if (IsBatchFile(code))
        {
            // code.cmd is a batch file, so it runs through cmd.exe. Build that command line ourselves
            // so every argument is quoted exactly once. /s strips only the outer pair of quotes.
            var commandLine = new StringBuilder("/d /s /c \"").Append(CmdQuote(code));
            foreach (string arg in args)
                commandLine.Append(' ').Append(CmdQuote(arg));
            commandLine.Append('"');
            psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe", commandLine.ToString())
            {
                CreateNoWindow = true,
            };
        }
        else
        {
            psi = new ProcessStartInfo(code);
            foreach (string arg in args)
                psi.ArgumentList.Add(arg);
        }

        psi.UseShellExecute = false;
        psi.WorkingDirectory = folder;
        RefreshFromRegistry(psi);
        psi.Environment[ClaudeConfigDirVariable] = configDir;
        ApplyEnvironment(psi, profile);
        Start(psi, "VS Code");
    }

    public static void OpenClaudeAi(Profile profile)
    {
        string browser = RequireValue(profile, profile.BrowserExe, "browserExe");
        if (!File.Exists(browser))
            throw new LaunchException($"The browser for \"{profile.Name}\" was not found:\n{browser}\n\nCheck \"browserExe\" in profiles.json.");
        string profileDirectory = profile.BrowserProfileDirectory?.Trim() ?? "";
        if (profileDirectory.Length == 0)
            throw new LaunchException($"\"browserProfileDirectory\" is not set for profile \"{profile.Name}\" in profiles.json.");

        Start(CreateStartInfo(browser, [$"--profile-directory={profileDirectory}", ClaudeUrl], claudeConfigDir: null, profile: null), "the browser");
    }

    public static void OpenClaudeDesktop(Profile profile, SwitcherConfig config)
    {
        string? appId = config.ClaudeDesktopAppId?.Trim();
        string exe = ResolveClaudeDesktopExe(config);
        if (string.IsNullOrEmpty(appId) && !File.Exists(exe))
            throw new LaunchException(
                $"Claude Desktop was not found at:\n{exe}\n\n" +
                "Set \"claudeDesktopExe\" in profiles.json. If Claude Desktop came from the Microsoft Store (it runs from " +
                "C:\\Program Files\\WindowsApps), set \"claudeDesktopAppId\" instead; PowerShell shows it with:\n" +
                "Get-StartApps | Where-Object Name -like '*Claude*'");

        var args = new List<string>();
        if (PathUtil.Expand(profile.ClaudeDesktopUserDataDir) is not null)
        {
            string userDataDir = RequireExistingDir(profile, profile.ClaudeDesktopUserDataDir, "claudeDesktopUserDataDir");
            args.Add($"--user-data-dir={userDataDir}");
        }

        // Claude Desktop can start Claude Code, so it gets the profile's config dir too (child process only).
        string? configDir = PathUtil.Expand(profile.ClaudeConfigDir);
        if (configDir is not null && !Directory.Exists(configDir))
            configDir = null;

        if (!string.IsNullOrEmpty(appId))
        {
            // Store edition: started by Windows, so the profile's environment variables can't be passed along.
            PackagedApp.Activate(appId, args);
            return;
        }
        Start(CreateStartInfo(exe, args, configDir, profile), "Claude Desktop");
    }

    internal static string ResolveClaudeDesktopExe(SwitcherConfig config) =>
        PathUtil.Expand(config.ClaudeDesktopExe)
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AnthropicClaude", "claude.exe");

    /// <summary>Creates the profile's folders if they are missing. Only checks and creates directories.</summary>
    public static string SetUpProfile(Profile profile)
    {
        var report = new StringBuilder($"Profile \"{profile.Name}\"\n\n");
        (string Field, string? Value, bool Optional)[] folders =
        [
            ("claudeConfigDir", profile.ClaudeConfigDir, false),
            ("vscodeUserDataDir", profile.VscodeUserDataDir, false),
            ("vscodeExtensionsDir", profile.VscodeExtensionsDir, false),
            ("claudeDesktopUserDataDir", profile.ClaudeDesktopUserDataDir, true),
            ("startFolder", profile.StartFolder, true),
        ];

        foreach (var (field, value, optional) in folders)
        {
            string? path = PathUtil.Expand(value);
            if (path is null)
            {
                report.AppendLine(optional ? $"{field}: not set (optional)" : $"{field}: not set in profiles.json");
                continue;
            }
            if (!Path.IsPathFullyQualified(path))
            {
                report.AppendLine($"{field}: not an absolute path, skipped ({path})");
                continue;
            }
            try
            {
                if (Directory.Exists(path))
                {
                    report.AppendLine($"{field}: already exists\n    {path}");
                }
                else
                {
                    Directory.CreateDirectory(path);
                    report.AppendLine($"{field}: created\n    {path}");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                report.AppendLine($"{field}: could not create ({ex.Message})\n    {path}");
            }
        }

        if (profile.ShowClaudeAi)
        {
            string? browser = PathUtil.Expand(profile.BrowserExe);
            report.AppendLine(browser is not null && File.Exists(browser)
                ? $"browserExe: found (the browser creates \"{profile.BrowserProfileDirectory}\" itself on first use)"
                : $"browserExe: not found ({browser ?? "not set"})");
        }
        var inherited = InheritedAuthVariables(profile, Environment.GetEnvironmentVariables().Keys.Cast<string>());
        if (inherited.Count > 0)
        {
            report.AppendLine();
            report.AppendLine($"Heads-up: {string.Join(", ", inherited)} {(inherited.Count == 1 ? "is" : "are")} set on this PC and is passed on to \"{profile.Name}\".");
            report.AppendLine("Claude Code then uses it instead of the account you log in with. To stop that for this profile, add to it in profiles.json:");
            report.AppendLine($"    \"environment\": {{ \"{inherited[0]}\": null }}");
        }
        return report.ToString().TrimEnd();
    }

    /// <summary>
    /// Where terminals start: "startFolder" if set, else Documents. Never the home folder by default, because
    /// Claude Code started there also loads %USERPROFILE%\.claude\settings.json as project settings, which is
    /// where another (often work) install keeps its login settings.
    /// </summary>
    internal static string ResolveStartFolder(Profile profile, string configDir)
    {
        if (PathUtil.Expand(profile.StartFolder) is null)
        {
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            return Directory.Exists(documents) ? documents : configDir;
        }
        string folder = RequireExistingDir(profile, profile.StartFolder, "startFolder");
        RejectFolderWithOtherSettings(profile, folder, configDir);
        return folder;
    }

    /// <summary>Refuses the home folder when its .claude\settings.json belongs to a different config dir.</summary>
    private static void RejectFolderWithOtherSettings(Profile profile, string folder, string configDir)
    {
        if (LoadsOtherSettings(folder, configDir, PathUtil.Home, File.Exists))
        {
            string settings = Path.Combine(PathUtil.Home, ".claude", "settings.json");
            throw new LaunchException(
                $"Claude Code started in {folder} also loads {settings}, the settings of another Claude setup " +
                $"(such as a work login). That would mix them into \"{profile.Name}\".\n\nPick a subfolder instead, " +
                "or set \"startFolder\" for this profile in profiles.json.");
        }
    }

    internal static bool LoadsOtherSettings(string folder, string configDir, string home, Func<string, bool> fileExists)
    {
        string homeClaude = Path.Combine(home, ".claude");
        return ProfileGuard.SameDir(ProfileGuard.Normalize(folder), ProfileGuard.Normalize(home))
            && fileExists(Path.Combine(homeClaude, "settings.json"))
            && !ProfileGuard.SameDir(ProfileGuard.Normalize(configDir), ProfileGuard.Normalize(homeClaude));
    }

    private static ProcessStartInfo CreateStartInfo(string fileName, IEnumerable<string> args, string? claudeConfigDir, Profile? profile)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            WorkingDirectory = PathUtil.Home,
        };
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);
        RefreshFromRegistry(psi);
        if (claudeConfigDir is not null)
            psi.Environment[ClaudeConfigDirVariable] = claudeConfigDir;
        if (profile is not null)
            ApplyEnvironment(psi, profile);
        return psi;
    }

    /// <summary>
    /// Brings the child's environment up to date with Windows' current user and system variables. The switcher
    /// usually starts at sign-in, so its own copy misses anything installed since (such as Python on PATH);
    /// Explorer picks those changes up, which is why programs started from the Start menu do see them.
    /// </summary>
    private static void RefreshFromRegistry(ProcessStartInfo psi)
    {
        try
        {
            using RegistryKey? machine = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Environment");
            using RegistryKey? user = Registry.CurrentUser.OpenSubKey("Environment");
            MergeEnvironment(psi.Environment, ReadVariables(machine), ReadVariables(user));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Keep the environment the switcher started with.
        }
    }

    private static Dictionary<string, string> ReadVariables(RegistryKey? key)
    {
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (key is null)
            return variables;
        foreach (string name in key.GetValueNames())
        {
            if (name.Length > 0 && key.GetValue(name) is string value)
                variables[name] = value; // REG_EXPAND_SZ values come back expanded.
        }
        return variables;
    }

    /// <summary>System variables, then user variables on top; Path is both joined, the way Windows builds it at sign-in.</summary>
    internal static void MergeEnvironment(IDictionary<string, string?> environment, IReadOnlyDictionary<string, string> machine, IReadOnlyDictionary<string, string> user)
    {
        foreach (var (name, value) in machine)
            environment[name] = value;
        foreach (var (name, value) in user)
        {
            if (!name.Equals("Path", StringComparison.OrdinalIgnoreCase))
                environment[name] = value;
        }

        string machinePath = machine.FirstOrDefault(v => v.Key.Equals("Path", StringComparison.OrdinalIgnoreCase)).Value ?? "";
        string userPath = user.FirstOrDefault(v => v.Key.Equals("Path", StringComparison.OrdinalIgnoreCase)).Value ?? "";
        if (machinePath.Length > 0 || userPath.Length > 0)
        {
            string? existing = environment.Keys.FirstOrDefault(k => k.Equals("Path", StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
                environment.Remove(existing);
            environment["Path"] = string.Join(';', new[] { machinePath.TrimEnd(';'), userPath.TrimEnd(';') }.Where(p => p.Length > 0));
        }
    }

    /// <summary>Applies the profile's "environment" overrides: a value sets the variable, null removes it.</summary>
    private static void ApplyEnvironment(ProcessStartInfo psi, Profile profile)
    {
        foreach (var (name, value) in profile.EnvironmentVariables ?? new())
        {
            if (value is null)
                psi.Environment.Remove(name);
            else
                psi.Environment[name] = value;
        }
    }

    /// <summary>
    /// Variables inherited from this PC that change which account or backend Claude Code uses, and that the
    /// profile doesn't override. Only names are read, never values.
    /// </summary>
    internal static List<string> InheritedAuthVariables(Profile profile, IEnumerable<string> presentNames)
    {
        var overridden = profile.EnvironmentVariables ?? new();
        return presentNames
            .Where(IsAuthVariable)
            .Where(name => !overridden.ContainsKey(name))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool IsAuthVariable(string name) =>
        name.Equals("ANTHROPIC_API_KEY", StringComparison.OrdinalIgnoreCase)
        || name.Equals("ANTHROPIC_AUTH_TOKEN", StringComparison.OrdinalIgnoreCase)
        || name.Equals("ANTHROPIC_BASE_URL", StringComparison.OrdinalIgnoreCase)
        || name.Equals("CLAUDE_CODE_OAUTH_TOKEN", StringComparison.OrdinalIgnoreCase)
        || name.Equals("CLAUDE_CODE_USE_BEDROCK", StringComparison.OrdinalIgnoreCase)
        || name.Equals("CLAUDE_CODE_USE_VERTEX", StringComparison.OrdinalIgnoreCase);

    private static void Start(ProcessStartInfo psi, string what)
    {
        try
        {
            Process.Start(psi)?.Dispose();
        }
        catch (Win32Exception ex)
        {
            throw new LaunchException($"Could not start {what}: {ex.Message}");
        }
    }

    private static string RequireValue(Profile profile, string? raw, string field)
    {
        string? value = PathUtil.Expand(raw);
        if (value is null)
            throw new LaunchException($"\"{field}\" is not set for profile \"{profile.Name}\" in profiles.json.");
        if (!Path.IsPathFullyQualified(value))
            throw new LaunchException($"\"{field}\" for profile \"{profile.Name}\" must be an absolute path:\n{value}");
        return value;
    }

    private static string RequireExistingDir(Profile profile, string? raw, string field)
    {
        string dir = RequireValue(profile, raw, field);
        if (!Directory.Exists(dir))
            throw new LaunchException($"The {field} folder for \"{profile.Name}\" does not exist yet:\n{dir}\n\nUse \"Set up profile\" to create it.");
        return dir;
    }

    private static string? FindWindowsTerminal()
    {
        string alias = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "wt.exe");
        return PathUtil.FindOnPath("wt.exe") ?? (File.Exists(alias) ? alias : null);
    }

    private static string FindVsCode(SwitcherConfig config)
    {
        string? configured = PathUtil.Expand(config.VscodeCommand);
        if (configured is not null)
        {
            return File.Exists(configured)
                ? configured
                : throw new LaunchException($"\"vscodeCommand\" in profiles.json points to a file that does not exist:\n{configured}");
        }

        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Microsoft VS Code", "bin", "code.cmd"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft VS Code", "bin", "code.cmd"),
        ];
        return PathUtil.FindOnPath("code.cmd")
            ?? candidates.FirstOrDefault(File.Exists)
            ?? throw new LaunchException("Could not find VS Code (code.cmd). Set \"vscodeCommand\" in profiles.json.");
    }

    private static bool IsBatchFile(string path) =>
        path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Quotes one argument for a cmd.exe command line that ends up in an MSVC-style argv parser (Code.exe).
    /// Inside quotes, cmd leaves &amp; | &lt; &gt; ^ alone, but it still expands %VAR% and cannot escape a quote.
    /// </summary>
    internal static string CmdQuote(string arg)
    {
        if (arg.IndexOfAny(['"', '%', '\r', '\n']) >= 0)
            throw new LaunchException($"This path contains \" or %, which can't be passed safely to code.cmd:\n{arg}\n\nSet \"vscodeCommand\" to Code.exe instead, or rename the folder.");
        // Backslashes right before the closing quote would escape it for Code.exe, so double them.
        int trailingBackslashes = arg.Length - arg.TrimEnd('\\').Length;
        return "\"" + arg + new string('\\', trailingBackslashes) + "\"";
    }

    /// <summary>Single-quoted PowerShell literal. PowerShell also treats typographic single quotes as quotes.</summary>
    internal static string PsQuote(string value) =>
        "'" + Regex.Replace(value, "['‘’‚‛]", "$0$0") + "'";

    /// <summary>
    /// The variable is also set inside the shell itself: Windows Terminal may host the new window in an
    /// already-running process, and then the environment we pass to wt.exe is not guaranteed to reach it.
    /// </summary>
    internal static string BuildShellInit(string profileName, string configDir, string title, IReadOnlyDictionary<string, string?>? environment = null) =>
        $"""
        $env:{ClaudeConfigDirVariable} = {PsQuote(configDir)}
        {string.Join("\n", (environment ?? new Dictionary<string, string?>()).Select(kv =>
            $"[Environment]::SetEnvironmentVariable({PsQuote(kv.Key)}, {(kv.Value is null ? "$null" : PsQuote(kv.Value))}, 'Process')"))}
        $Host.UI.RawUI.WindowTitle = {PsQuote(title)}
        Write-Host ('Claude profile: ' + {PsQuote(profileName)}) -ForegroundColor Cyan
        Write-Host ('{ClaudeConfigDirVariable} = ' + $env:{ClaudeConfigDirVariable}) -ForegroundColor DarkGray
        """;

    internal static string EncodePowerShell(string script) => Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
}
