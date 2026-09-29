using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace ClaudeSwitcher;

internal enum AppKind
{
    Terminal,
    VsCode,
    ClaudeDesktop,
}

/// <summary>
/// Finds tools that are already running with another profile, so the user can close them before the same
/// tool starts with a different profile. Only process names, image paths and command lines are read.
/// </summary>
internal static partial class ProfileGuard
{
    private const string ClaudeConfigDirPattern = @"^\$env:CLAUDE_CONFIG_DIR = '((?:''|[^'])*)'";

    /// <summary>Other profiles that have <paramref name="kind"/> running right now.</summary>
    public static List<Profile> FindOtherProfilesRunning(AppKind kind, Profile target, SwitcherConfig config)
    {
        List<string?> running = kind switch
        {
            AppKind.VsCode => RunningVsCodeDataDirs(),
            AppKind.Terminal => RunningTerminalConfigDirs(),
            AppKind.ClaudeDesktop => RunningClaudeDesktops(config).Select(d => d.DataDir).ToList(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        return MatchOtherProfiles(kind, target, config, running);
    }

    /// <summary>
    /// Maps the folders running instances use (null = the tool's default folder) to profiles other than
    /// <paramref name="target"/>. A profile that uses the same folder as the target is never a conflict.
    /// </summary>
    internal static List<Profile> MatchOtherProfiles(AppKind kind, Profile target, SwitcherConfig config, IReadOnlyCollection<string?> running)
    {
        string? targetDir = FolderFor(kind, target);
        var conflicts = new List<Profile>();
        foreach (Profile profile in config.Profiles)
        {
            if (ReferenceEquals(profile, target))
                continue;
            string? dir = FolderFor(kind, profile);
            if (SameDir(dir, targetDir))
                continue;
            // Only Claude Desktop has a meaningful "default folder" profile (no claudeDesktopUserDataDir).
            if (dir is null && kind != AppKind.ClaudeDesktop)
                continue;
            if (running.Any(r => SameDir(Normalize(r), dir)))
                conflicts.Add(profile);
        }
        return conflicts;
    }

    private static string? FolderFor(AppKind kind, Profile profile) => Normalize(PathUtil.Expand(kind switch
    {
        AppKind.VsCode => profile.VscodeUserDataDir,
        AppKind.Terminal => profile.ClaudeConfigDir,
        _ => profile.ClaudeDesktopUserDataDir,
    }));

    private static List<string?> RunningVsCodeDataDirs()
    {
        var dirs = new List<string?>();
        foreach (var (_, args) in CommandLinesOf("Code"))
        {
            // VS Code started without --user-data-dir isn't one of our profiles.
            if (!IsChromiumChild(args) && GetOption(args, "--user-data-dir") is string dir)
                dirs.Add(dir);
        }
        return dirs;
    }

    private static List<string?> RunningTerminalConfigDirs()
    {
        // Our shells carry the profile in their -EncodedCommand (see Launcher.BuildShellInit).
        var dirs = new List<string?>();
        foreach (string shell in new[] { "pwsh", "powershell" })
        {
            foreach (var (_, args) in CommandLinesOf(shell))
            {
                if (ConfigDirFromShellArgs(args) is string dir)
                    dirs.Add(dir);
            }
        }
        return dirs;
    }

    /// <summary>Main process IDs of Claude Desktop instances that belong to profiles other than <paramref name="target"/>.</summary>
    public static List<int> OtherProfileClaudeDesktopProcesses(Profile target, SwitcherConfig config) =>
        RunningClaudeDesktops(config)
            .Where(d => MatchOtherProfiles(AppKind.ClaudeDesktop, target, config, [d.DataDir]).Count > 0)
            .Select(d => d.Pid)
            .ToList();

    /// <summary>Main Claude Desktop processes and their data folder (null = Claude Desktop's default).</summary>
    private static List<(int Pid, string? DataDir)> RunningClaudeDesktops(SwitcherConfig config)
    {
        // Claude Desktop and the Claude Code CLI are both claude.exe; only count the one in Desktop's install folder
        // (or, for the Microsoft Store edition, its package folder).
        string? appId = config.ClaudeDesktopAppId?.Trim();
        Func<string?, bool> isDesktop;
        if (!string.IsNullOrEmpty(appId))
        {
            isDesktop = imagePath => PackagedApp.IsInPackage(imagePath, appId);
        }
        else
        {
            string? installDir = Path.GetDirectoryName(Launcher.ResolveClaudeDesktopExe(config));
            if (string.IsNullOrEmpty(installDir))
                return new();
            isDesktop = imagePath => IsUnder(imagePath, installDir);
        }

        var instances = new List<(int Pid, string? DataDir)>();
        foreach (var (pid, args) in CommandLinesOf("claude", isDesktop))
        {
            if (!IsChromiumChild(args))
                instances.Add((pid, GetOption(args, "--user-data-dir")));
        }
        return instances;
    }

    internal static string? ConfigDirFromShellArgs(string[] args)
    {
        string? encoded = GetOption(args, "-EncodedCommand");
        if (encoded is null)
            return null;
        string script;
        try
        {
            script = Encoding.Unicode.GetString(Convert.FromBase64String(encoded));
        }
        catch (FormatException)
        {
            return null;
        }
        Match match = ConfigDirRegex().Match(script);
        return match.Success ? match.Groups[1].Value.Replace("''", "'") : null;
    }

    /// <summary>Value of "--name value" or "--name=value" (case-insensitive), or null.</summary>
    internal static string? GetOption(string[] args, string name)
    {
        for (int i = 1; i < args.Length; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                return i + 1 < args.Length ? args[i + 1] : null;
            if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                return args[i][(name.Length + 1)..];
        }
        return null;
    }

    /// <summary>Electron/Chromium helper processes (renderer, GPU, ...) aren't separate instances.</summary>
    internal static bool IsChromiumChild(string[] args) => args.Any(a => a.StartsWith("--type=", StringComparison.Ordinal));

    internal static bool SameDir(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    internal static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.Trim();
        }
    }

    private static bool IsUnder(string? path, string dir)
    {
        string? normalizedPath = Normalize(path);
        string? normalizedDir = Normalize(dir);
        return normalizedPath is not null && normalizedDir is not null
            && normalizedPath.StartsWith(normalizedDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(ClaudeConfigDirPattern, RegexOptions.Multiline)]
    private static partial Regex ConfigDirRegex();

    // ---- Reading other processes' command lines (same user; PROCESS_QUERY_LIMITED_INFORMATION is enough) ----

    private const int ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessCommandLineInformation = 60;

    private static IEnumerable<(int Pid, string[] Args)> CommandLinesOf(string processName, Func<string?, bool>? imagePathFilter = null)
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(processName);
        }
        catch (InvalidOperationException)
        {
            yield break;
        }

        foreach (Process process in processes)
        {
            int pid = process.Id;
            string[]? args = null;
            try
            {
                using SafeProcessHandle handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
                if (!handle.IsInvalid && (imagePathFilter is null || imagePathFilter(GetImagePath(handle))))
                {
                    string? commandLine = GetCommandLine(handle);
                    if (!string.IsNullOrWhiteSpace(commandLine))
                        args = SplitCommandLine(commandLine);
                }
            }
            catch (Win32Exception)
            {
                // Process exited or belongs to someone else; skip it.
            }
            finally
            {
                process.Dispose();
            }

            if (args is not null)
                yield return (pid, args);
        }
    }

    private static string? GetImagePath(SafeProcessHandle handle)
    {
        var buffer = new char[1024];
        int size = buffer.Length;
        return QueryFullProcessImageName(handle, 0, buffer, ref size) ? new string(buffer, 0, size) : null;
    }

    private static string? GetCommandLine(SafeProcessHandle handle)
    {
        NtQueryInformationProcess(handle, ProcessCommandLineInformation, IntPtr.Zero, 0, out int length);
        if (length <= 0)
            return null;
        IntPtr buffer = Marshal.AllocHGlobal(length);
        try
        {
            if (NtQueryInformationProcess(handle, ProcessCommandLineInformation, buffer, length, out _) != 0)
                return null;
            var text = Marshal.PtrToStructure<UnicodeString>(buffer);
            return text.Buffer == IntPtr.Zero ? null : Marshal.PtrToStringUni(text.Buffer, text.Length / 2);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string[] SplitCommandLine(string commandLine)
    {
        IntPtr argv = CommandLineToArgvW(commandLine, out int argc);
        if (argv == IntPtr.Zero)
            return [];
        try
        {
            var args = new string[argc];
            for (int i = 0; i < argc; i++)
                args[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)) ?? "";
            return args;
        }
        finally
        {
            LocalFree(argv);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(int desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "QueryFullProcessImageNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, [Out] char[] exeName, ref int size);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process, int infoClass, IntPtr info, int infoLength, out int returnLength);

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW([MarshalAs(UnmanagedType.LPWStr)] string commandLine, out int argc);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
