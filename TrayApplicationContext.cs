using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ClaudeSwitcher;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private const string AppName = "Claude Switcher";
    private static readonly Color NeutralColor = Color.FromArgb(0x6B, 0x72, 0x80);

    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _menu = new();
    private readonly List<Image> _menuImages = new();
    private readonly AppState _state = AppState.Load();
    private SwitcherConfig _config = new();
    private string? _configError;
    private Icon? _icon;
    private string? _iconKey;
    private readonly UsageMonitor _usage = new();
    private readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 60_000 };
    private UpdateInfo? _update;
    private bool _checkingForUpdate;
    private Font? _boldMenuFont;
    private readonly System.Windows.Forms.Timer _desktopTimer = new() { Interval = 500 };
    private int? _desktopNumber;

    public TrayApplicationContext()
    {
        StartupRegistration.RefreshPathIfEnabled();

        _tray = new NotifyIcon { ContextMenuStrip = _menu, Text = AppName };
        _tray.MouseUp += OnTrayMouseUp;
        // Re-read profiles.json every time the menu opens, so edits apply without a restart.
        _menu.Opening += (_, e) =>
        {
            LoadConfig();
            _usage.Refresh();
            BuildMenu();
            UpdateTrayIcon();
            e.Cancel = false;
        };

        LoadConfig();
        BuildMenu();
        UpdateTrayIcon();
        _tray.Visible = true;

        // In Multiple desktops mode the icon takes the color of the profile on the desktop that's showing.
        _desktopTimer.Tick += (_, _) => OnDesktopTimer();
        UpdateDesktopTracking();

        // Usage of the profiles that are showing; in Work only mode personal profiles aren't asked at all.
        _usage.Changed += UpdateTrayIcon;
        _usage.Start(VisibleProfiles);

        // New stable releases on GitHub: first a minute after startup, then hourly to see if a day has passed.
        _tray.BalloonTipClicked += (_, _) => ShowUpdateDialog();
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer.Interval = 3_600_000;
            if (_config.Updates.Check && (_state.LastUpdateCheck is not { } last || DateTimeOffset.Now - last > TimeSpan.FromHours(20)))
                await CheckForUpdatesAsync(manual: false);
        };
        _updateTimer.Start();

        if (_configError is not null)
            ShowWarning(_configError);
    }

    private void LoadConfig()
    {
        try
        {
            _config = ConfigStore.Load();
            _configError = null;
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException)
        {
            _config = new SwitcherConfig();
            _configError = ex.Message;
        }
    }

    private void BuildMenu()
    {
        _menu.SuspendLayout();
        foreach (ToolStripItem item in _menu.Items.Cast<ToolStripItem>().ToList())
            item.Dispose();
        _menu.Items.Clear();
        foreach (Image image in _menuImages)
            image.Dispose();
        _menuImages.Clear();

        if (_update is { } update && update.Version.ToString() != _state.SkippedVersion)
        {
            var updateItem = new ToolStripMenuItem($"Update to {update.Version.ToString()}...", null, (_, _) => ShowUpdateDialog());
            updateItem.Font = _boldMenuFont ??= new Font(updateItem.Font, FontStyle.Bold);
            _menu.Items.Add(updateItem);
            _menu.Items.Add(new ToolStripSeparator());
        }

        if (_configError is not null)
            _menu.Items.Add(new ToolStripMenuItem("profiles.json has an error (click to edit)", null, (_, _) => EditProfiles()) { ForeColor = Color.Firebrick });
        else if (_config.Profiles.Count == 0)
            _menu.Items.Add(new ToolStripMenuItem("No profiles in profiles.json") { Enabled = false });
        else if (VisibleProfiles().Count == 0)
            _menu.Items.Add(new ToolStripMenuItem("Work only: no work profile in profiles.json") { Enabled = false });

        List<Profile> visible = VisibleProfiles();
        foreach (Profile profile in visible)
            _menu.Items.Add(BuildProfileMenu(profile, _config));

        List<ToolStripItem> usageLines = BuildUsageLines(visible);
        if (usageLines.Count > 0)
        {
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.AddRange(usageLines.ToArray());
        }

        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Edit profiles...", null, (_, _) => EditProfiles());
        _menu.Items.Add(new ToolStripMenuItem("Work only", null, (_, _) => ToggleWorkOnly()) { Checked = _state.WorkOnly });
        _menu.Items.Add(new ToolStripMenuItem("Show usage in icon", null, (_, _) => ToggleShowUsage()) { Checked = _state.ShowUsage });
        _menu.Items.Add(new ToolStripMenuItem("Multiple desktops", null, (_, _) => ToggleMultipleDesktops()) { Checked = _state.MultipleDesktops });
        _menu.Items.Add(new ToolStripMenuItem("Start with Windows", null, (_, _) => ToggleStartup()) { Checked = StartupRegistration.IsEnabled() });
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Check for updates", null, async (_, _) => await CheckForUpdatesAsync(manual: true));
        var channel = new ToolStripMenuItem("Update channel");
        channel.DropDownItems.Add(new ToolStripMenuItem("Stable", null, async (_, _) => await SetChannelAsync("stable")) { Checked = !_state.BetaChannel });
        channel.DropDownItems.Add(new ToolStripMenuItem("Beta (test versions)", null, async (_, _) => await SetChannelAsync("beta")) { Checked = _state.BetaChannel });
        _menu.Items.Add(channel);
        _menu.Items.Add("About Claude Switcher", null, (_, _) => ShowAbout());
        _menu.Items.Add("Exit", null, (_, _) => ExitThread());
        _menu.ResumeLayout();
    }

    /// <summary>The profiles the menu and icon show: all of them, or in Work only mode all but the personal ones.</summary>
    private List<Profile> VisibleProfiles() =>
        _config.Profiles.Where(p => !_state.WorkOnly || !p.IsPersonal).ToList();

    /// <summary>One grey line per usage figure, e.g. "Private · Pro: 42% of 5-hour limit, resets 15:00".</summary>
    private List<ToolStripItem> BuildUsageLines(List<Profile> profiles)
    {
        var lines = new List<ToolStripItem>();
        foreach (Profile profile in profiles)
        {
            if (_usage.Get(profile) is not { } reading)
                continue;
            foreach (string detail in reading.Details)
            {
                lines.Add(new ToolStripMenuItem($"{profile.Name} · {detail}")
                {
                    Enabled = false,
                    ToolTipText = $"Updated {reading.At.ToLocalTime():HH:mm}",
                });
            }
        }
        return lines;
    }

    private void ToggleWorkOnly()
    {
        _state.WorkOnly = !_state.WorkOnly;
        _state.Save();
        _usage.Refresh();
        UpdateTrayIcon();
        if (_state.WorkOnly && _config.Profiles.Count > 0 && _config.Profiles.All(p => !p.IsPersonal))
        {
            ShowInfo("Work only is on, but no profile counts as personal, so nothing is hidden.\n\n" +
                     "Choose Edit profiles... and add \"personal\": true to the profiles to hide (a profile named " +
                     "Private or Personal counts as personal without it).");
        }
    }

    /// <summary>Asks GitHub for a newer stable release. Automatic checks stay quiet unless there is one.</summary>
    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_checkingForUpdate)
            return;
        _checkingForUpdate = true;
        try
        {
            _update = await Updater.CheckAsync(_config.Updates, _state.BetaChannel, CancellationToken.None);
            _state.LastUpdateCheck = DateTimeOffset.Now;
            _state.Save();
        }
        catch (Exception ex) when (ex is UpdateException or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            if (manual)
                ShowWarning(ex is UpdateException ? ex.Message : $"Could not reach GitHub: {ex.Message}");
            return;
        }
        finally
        {
            _checkingForUpdate = false;
        }

        if (_update is not { } update)
        {
            if (manual)
                ShowInfo($"You have the newest version ({Updater.CurrentVersion.ToString()}).");
            return;
        }
        string version = update.Version.ToString();
        if (manual)
        {
            ShowUpdateDialog();
        }
        else if (version != _state.SkippedVersion && version != _state.NotifiedVersion)
        {
            _state.NotifiedVersion = version;
            _state.Save();
            _tray.ShowBalloonTip(10_000, update.Version.IsTest ? $"Beta {version} is available" : $"{AppName} {version} is available", "Click here or open the menu to update.", ToolTipIcon.Info);
        }
    }

    /// <summary>
    /// Stable: only stable releases. Beta: also beta versions (GitHub pre-releases, tags like v1.8.0-beta.3).
    /// Switching checks right away.
    /// </summary>
    private async Task SetChannelAsync(string channel)
    {
        if (string.Equals(_state.UpdateChannel, channel, StringComparison.OrdinalIgnoreCase))
            return;
        _state.UpdateChannel = channel;
        _state.Save();
        _update = null;
        await CheckForUpdatesAsync(manual: true);
    }

    private async void ShowUpdateDialog()
    {
        if (_update is not { } update)
            return;
        string version = update.Version.ToString();
        string notes = update.Notes.Trim();
        if (notes.Length > 1200)
            notes = notes[..1200].TrimEnd() + "...";

        var install = new TaskDialogButton("Update now");
        var releasePage = new TaskDialogButton("Release page");
        var skip = new TaskDialogButton("Skip this version");
        var later = new TaskDialogButton("Later");
        var page = new TaskDialogPage
        {
            Caption = AppName,
            Icon = TaskDialogIcon.Information,
            Heading = update.Version.IsTest ? $"Beta {version} is available" : $"{AppName} {version} is available",
            Text = $"You have {Updater.CurrentVersion.ToString()}. Updating replaces ClaudeSwitcher.exe and restarts the " +
                   "switcher; terminals, VS Code and Claude Desktop stay open." + (notes.Length > 0 ? $"\n\n{notes}" : ""),
            Buttons = { install, releasePage, skip, later },
            DefaultButton = install,
        };
        TaskDialogButton choice = TaskDialog.ShowDialog(page);
        if (choice == releasePage)
        {
            if (update.PageUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
                Process.Start(new ProcessStartInfo(update.PageUrl) { UseShellExecute = true })?.Dispose();
            return;
        }
        if (choice == skip)
        {
            _state.SkippedVersion = version;
            _state.Save();
            return;
        }
        if (choice != install)
            return;

        try
        {
            using (new WaitCursor())
                await Updater.InstallAsync(update, _config.Updates, CancellationToken.None);
        }
        catch (Exception ex) when (ex is UpdateException or HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowWarning($"The update didn't work: {ex.Message}");
            return;
        }
        ExitThread();
    }

    private void ToggleShowUsage()
    {
        _state.ShowUsage = !_state.ShowUsage;
        _state.Save();
        UpdateTrayIcon();
    }

    private ToolStripMenuItem BuildProfileMenu(Profile profile, SwitcherConfig config)
    {
        Image swatch = IconFactory.CreateSwatch(profile.Color, 16);
        _menuImages.Add(swatch);

        string label = _state.MultipleDesktops && profile.Desktop is int desktop ? $"{profile.Name} (desktop {desktop})" : profile.Name;
        var item = new ToolStripMenuItem(label, swatch)
        {
            Checked = ReferenceEquals(profile, ActiveProfile()),
        };
        item.DropDownItems.Add("Open terminal", null, (_, _) =>
            RunExclusive(AppKind.Terminal, profile, config, () => OnProfileDesktop(profile, () => Launcher.OpenTerminal(profile))));
        item.DropDownItems.Add("Open VS Code", null, (_, _) =>
            RunExclusive(AppKind.VsCode, profile, config, () => OnProfileDesktop(profile, () => Launcher.OpenVsCode(profile, config, folder: null))));
        item.DropDownItems.Add("Open VS Code in folder...", null, (_, _) => OpenVsCodeInFolder(profile, config));
        if (profile.ShowClaudeAi)
            item.DropDownItems.Add("Open claude.ai", null, (_, _) => Run(profile, () => OnProfileDesktop(profile, () => Launcher.OpenClaudeAi(profile))));
        if (profile.ShowClaudeDesktop)
            item.DropDownItems.Add("Open Claude Desktop", null, (_, _) =>
                RunExclusive(AppKind.ClaudeDesktop, profile, config, () => OnProfileDesktop(profile, () => Launcher.OpenClaudeDesktop(profile, config))));
        item.DropDownItems.Add(new ToolStripSeparator());
        item.DropDownItems.Add("Set up profile", null, (_, _) => Run(profile, () =>
            MessageBox.Show(Launcher.SetUpProfile(profile), AppName, MessageBoxButtons.OK, MessageBoxIcon.Information)));
        return item;
    }

    private void OpenVsCodeInFolder(Profile profile, SwitcherConfig config) =>
        RunExclusive(AppKind.VsCode, profile, config, () =>
        {
            using var dialog = new FolderBrowserDialog
            {
                Description = $"Open a folder in VS Code ({profile.Name})",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = true,
            };
            if (_state.LastFolders.TryGetValue(profile.Name, out string? lastFolder) && Directory.Exists(lastFolder))
                dialog.InitialDirectory = lastFolder;
            if (dialog.ShowDialog() != DialogResult.OK)
                throw new OperationCanceledException();

            string folder = dialog.SelectedPath;
            OnProfileDesktop(profile, () => Launcher.OpenVsCode(profile, config, folder));
            _state.LastFolders[profile.Name] = dialog.SelectedPath;
        });

    /// <summary>In Multiple desktops mode, switches to the profile's desktop first so <paramref name="launch"/> opens there.</summary>
    private void OnProfileDesktop(Profile profile, Action launch)
    {
        if (_state.MultipleDesktops && profile.Desktop is int desktop)
        {
            using (new WaitCursor())
                VirtualDesktops.SwitchTo(desktop, profile.Name);
        }
        launch();
    }

    private void ToggleMultipleDesktops()
    {
        _state.MultipleDesktops = !_state.MultipleDesktops;
        _state.Save();
        UpdateDesktopTracking();
        if (_state.MultipleDesktops && _config.Profiles.Count > 0 && _config.Profiles.All(p => p.Desktop is null))
        {
            ShowInfo("Multiple desktops is on, but no profile has a desktop number yet, so everything still opens on the " +
                     "current desktop.\n\nChoose Edit profiles... and add \"desktop\": 1 or \"desktop\": 2 to each profile " +
                     "(1 is the leftmost desktop in Task View).");
        }
    }

    private void UpdateDesktopTracking()
    {
        _desktopNumber = _state.MultipleDesktops ? SafeCurrentDesktop() : null;
        _desktopTimer.Enabled = _state.MultipleDesktops;
        UpdateTrayIcon();
    }

    private void OnDesktopTimer()
    {
        int? number = SafeCurrentDesktop();
        if (number == _desktopNumber)
            return;
        _desktopNumber = number;
        UpdateTrayIcon();
    }

    private static int? SafeCurrentDesktop()
    {
        try
        {
            return VirtualDesktops.CurrentNumber();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// The profile the icon and the menu check mark show: in Multiple desktops mode the one on the desktop that's
    /// showing (none on a desktop without a profile), otherwise the one used last.
    /// </summary>
    private Profile? ActiveProfile()
    {
        Profile? active = _state.MultipleDesktops && _desktopNumber is int number
            ? _config.Profiles.FirstOrDefault(p => p.Desktop == number)
            : _config.Profiles.FirstOrDefault(p => string.Equals(p.Name, _state.LastProfile, StringComparison.OrdinalIgnoreCase));
        if (!_state.WorkOnly || active is { IsPersonal: false })
            return active;
        // Work only: never show a personal profile. With a single work profile, that one is the active one.
        List<Profile> visible = VisibleProfiles();
        return visible.Count == 1 ? visible[0] : null;
    }

    /// <summary>Like <see cref="Run"/>, but first makes sure no other profile has this tool open.</summary>
    private void RunExclusive(AppKind kind, Profile profile, SwitcherConfig config, Action action) =>
        Run(profile, () =>
        {
            if (!OtherProfilesClosed(kind, profile, config, counts: other => Conflicts(profile, other)))
                throw new OperationCanceledException();
            action();
        });

    /// <summary>
    /// In Multiple desktops mode, profiles on different desktops can run the same tool side by side: each terminal,
    /// VS Code and Claude Desktop of a profile has its own config and data folders, so nothing is shared.
    /// Profiles on the same desktop (or without one) stay one at a time.
    /// </summary>
    private bool Conflicts(Profile target, Profile other) =>
        !(_state.MultipleDesktops && target.Desktop is int desktop && other.Desktop is int otherDesktop && desktop != otherDesktop);

    /// <summary>
    /// While another profile has <paramref name="kind"/> open, asks the user to close it first.
    /// Returns false if they cancel. This keeps two profiles from ever running side by side in the same tool.
    /// </summary>
    private static bool OtherProfilesClosed(AppKind kind, Profile profile, SwitcherConfig config, Func<Profile, bool> counts)
    {
        while (true)
        {
            List<Profile> others = ProfileGuard.FindOtherProfilesRunning(kind, profile, config).Where(counts).ToList();
            if (others.Count == 0)
                return true;

            string names = JoinNames(others.Select(p => p.Name).ToList());
            string text = kind switch
            {
                AppKind.VsCode =>
                    $"VS Code is still open with the {names} profile. Close all of its windows, then choose Try again.",
                AppKind.Terminal =>
                    $"A terminal with the {names} profile is still open. Close those tabs (or type exit), then choose Try again.",
                _ =>
                    $"Claude Desktop is still running with the {names} profile. Quit it completely (from its tray icon or the File menu), then choose Try again.",
            };
            var tryAgain = new TaskDialogButton("Try again");
            var quitAndSwitch = new TaskDialogButton($"Quit {names} and open {profile.Name}");
            var page = new TaskDialogPage
            {
                Caption = AppName,
                Icon = TaskDialogIcon.Warning,
                Heading = $"Close {names} first",
                Text = $"{text}\n\nThis keeps {profile.Name} and {names} from mixing.",
                DefaultButton = tryAgain,
            };
            if (kind == AppKind.ClaudeDesktop)
                page.Buttons.Add(quitAndSwitch);
            page.Buttons.Add(tryAgain);
            page.Buttons.Add(TaskDialogButton.Cancel);

            TaskDialogButton choice = TaskDialog.ShowDialog(page);
            if (choice == quitAndSwitch)
            {
                if (!QuitClaudeDesktop(profile, config, names))
                    return false;
            }
            else if (choice != tryAgain)
            {
                return false;
            }
            // Loop: check again, and launch once nothing of another profile is left.
        }
    }

    /// <summary>
    /// Closes the other profile's Claude Desktop like clicking its X, then force-quits it only if the user agrees.
    /// Returns false if the user cancels.
    /// </summary>
    private static bool QuitClaudeDesktop(Profile profile, SwitcherConfig config, string names)
    {
        List<int> processes = ProfileGuard.OtherProfileClaudeDesktopProcesses(profile, config);
        if (processes.Count == 0)
            return true;

        using (new WaitCursor())
        {
            AppCloser.RequestClose(processes);
            if (AppCloser.WaitForExit(processes, TimeSpan.FromSeconds(5)))
                return true;
        }

        // Claude Desktop usually keeps running in the tray when its window is closed.
        var forceQuit = new TaskDialogButton("Force quit");
        var page = new TaskDialogPage
        {
            Caption = AppName,
            Icon = TaskDialogIcon.Warning,
            Heading = $"{names} Claude Desktop is still running",
            Text = "It probably went to the tray instead of quitting. Force quit ends it right away: a reply it is " +
                   "still writing or a task it is running stops, and a message you haven't sent is lost. " +
                   "Chats that are already sent are kept in your account.",
            Buttons = { forceQuit, TaskDialogButton.Cancel },
            DefaultButton = TaskDialogButton.Cancel,
        };
        if (TaskDialog.ShowDialog(page) != forceQuit)
            return false;

        using (new WaitCursor())
        {
            AppCloser.ForceQuit(processes);
            AppCloser.WaitForExit(processes, TimeSpan.FromSeconds(5));
        }
        return true;
    }

    private sealed class WaitCursor : IDisposable
    {
        private readonly Cursor _previous = Cursor.Current ?? Cursors.Default;

        public WaitCursor() => Cursor.Current = Cursors.WaitCursor;

        public void Dispose() => Cursor.Current = _previous;
    }

    private static string JoinNames(IReadOnlyList<string> names) =>
        names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];

    /// <summary>Runs a profile action, shows any error, and remembers the profile as last used on success.</summary>
    private bool Run(Profile profile, Action action)
    {
        try
        {
            action();
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (LaunchException ex)
        {
            ShowWarning(ex.Message);
            return false;
        }
        catch (Exception ex)
        {
            ShowWarning($"Something went wrong: {ex.Message}");
            return false;
        }

        _state.LastProfile = profile.Name;
        _state.Save();
        UpdateTrayIcon();
        return true;
    }

    private void UpdateTrayIcon()
    {
        Profile? last = ActiveProfile();
        UsageReading? reading = last is null ? null : _usage.Get(last);

        // Tooltip: version and active profile, then a line per visible profile with usage (active one first).
        var tooltip = new List<string> { last is null ? $"{AppName} {AppVersion.Display}" : $"{AppName} {AppVersion.Display}: {last.Name}" };
        foreach (Profile profile in VisibleProfiles().OrderBy(p => ReferenceEquals(p, last) ? 0 : 1))
        {
            if (_usage.Get(profile) is { } r)
                tooltip.Add($"{profile.Name}: {r.Short}");
        }
        _tray.Text = Truncate(string.Join("\n", tooltip), 127);

        Color color = last?.Color ?? NeutralColor;
        string? number = _state.ShowUsage && reading?.Percent is double percent ? IconFactory.FormatPercent(percent) : null;
        string key = $"{color.ToArgb()}|{number}";
        if (_icon is not null && _iconKey == key)
            return;
        Icon? old = _icon;
        int size = SystemInformation.SmallIconSize.Width;
        _icon = number is null ? IconFactory.CreateTrayIcon(color, size) : IconFactory.CreateUsageIcon(color, number, reading!.Percent!.Value, size);
        _iconKey = key;
        _tray.Icon = _icon;
        old?.Dispose();
    }

    private static void ShowAbout()
    {
        var page = new TaskDialogPage
        {
            Caption = $"About {AppName}",
            Icon = TaskDialogIcon.Information,
            Heading = $"{AppName} {AppVersion.Display}",
            Text = $"""
                Build: {AppVersion.Informational}
                Running from: {Environment.ProcessPath}
                Profiles: {AppPaths.ProfilesFile}
                .NET runtime: {Environment.Version}
                """,
            Buttons = { TaskDialogButton.OK },
        };
        TaskDialog.ShowDialog(page);
    }

    private void EditProfiles()
    {
        try
        {
            ConfigStore.EnsureExists();
            var psi = new ProcessStartInfo("notepad.exe") { UseShellExecute = false };
            psi.ArgumentList.Add(AppPaths.ProfilesFile);
            Process.Start(psi)?.Dispose();
        }
        catch (Exception ex)
        {
            ShowWarning($"Could not open {AppPaths.ProfilesFile}: {ex.Message}");
        }
    }

    private static void ToggleStartup()
    {
        try
        {
            StartupRegistration.SetEnabled(!StartupRegistration.IsEnabled());
        }
        catch (Exception ex)
        {
            ShowWarning($"Could not change the startup setting: {ex.Message}");
        }
    }

    private void OnTrayMouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left)
            return;
        // NotifyIcon only opens its menu on right-click; reuse its own (non-public) method for left-click.
        typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(_tray, null);
    }

    private static void ShowInfo(string message) =>
        MessageBox.Show(message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);

    private static void ShowWarning(string message) =>
        MessageBox.Show(message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];

    protected override void ExitThreadCore()
    {
        _tray.Visible = false;
        _desktopTimer.Dispose();
        _usage.Dispose();
        _updateTimer.Dispose();
        _boldMenuFont?.Dispose();
        _tray.Dispose();
        _menu.Dispose();
        _icon?.Dispose();
        foreach (Image image in _menuImages)
            image.Dispose();
        base.ExitThreadCore();
    }
}

/// <summary>The version from the project file (&lt;Version&gt;), plus the git commit when the build had one.</summary>
internal static class AppVersion
{
    /// <summary>For example "1.1.0+9f6c0aa9efa1...": version, then the commit it was built from.</summary>
    public static readonly string Informational =
        typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? Application.ProductVersion;

    /// <summary>For example "1.1.0 (9f6c0aa)".</summary>
    public static string Display
    {
        get
        {
            string[] parts = Informational.Split('+', 2);
            return parts.Length == 2 && parts[1].Length >= 7 ? $"{parts[0]} ({parts[1][..7]})" : parts[0];
        }
    }
}

/// <summary>"Start with Windows" via HKCU\Software\Microsoft\Windows\CurrentVersion\Run.</summary>
internal static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ClaudeSwitcher";

    private static string Command => $"\"{Environment.ProcessPath}\"";

    public static bool IsEnabled()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string value && value.Length > 0;
    }

    public static void SetEnabled(bool enabled)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
            key.SetValue(ValueName, Command);
        else
            key.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    /// <summary>If the exe was moved since startup was enabled, point the Run entry at the new location.</summary>
    public static void RefreshPathIfEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key?.GetValue(ValueName) is string value && value.Length > 0 && !string.Equals(value, Command, StringComparison.OrdinalIgnoreCase))
                key.SetValue(ValueName, Command);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            // Leave the entry as it is.
        }
    }
}

/// <summary>Draws the tray icon (a Claude-style spark on a disc in the profile color) and menu swatches.</summary>
internal static class IconFactory
{
    public static Icon CreateTrayIcon(Color color, int size)
    {
        using var bitmap = new Bitmap(size, size);
        using (Graphics g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            float inset = size * 0.03f;
            using (var fill = new SolidBrush(color))
                g.FillEllipse(fill, inset, inset, size - 2 * inset, size - 2 * inset);

            float center = size / 2f;
            float radius = size * 0.29f;
            using var pen = new Pen(Color.White, Math.Max(1.6f, size * 0.1f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            for (int i = 0; i < 4; i++)
            {
                double angle = Math.PI / 4 * i;
                float dx = (float)Math.Cos(angle) * radius;
                float dy = (float)Math.Sin(angle) * radius;
                g.DrawLine(pen, center - dx, center - dy, center + dx, center + dy);
            }
        }

        IntPtr handle = bitmap.GetHicon();
        try
        {
            using Icon borrowed = Icon.FromHandle(handle);
            return (Icon)borrowed.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    /// <summary>The number shown in the icon: "0" to "100", and "99+" over 100 (an API budget can be overspent).</summary>
    public static string FormatPercent(double percent)
    {
        double rounded = Math.Round(Math.Max(0, percent), MidpointRounding.AwayFromZero);
        return rounded > 100 ? "99+" : rounded.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// A level gauge with the usage percentage on it: a rounded square in a dark shade of the profile color, filled
    /// from the bottom up to the percentage in the profile color, with a thin profile-colored edge so it stands out
    /// on a dark taskbar. From 90% the fill turns red. Windows can't show text next to a tray icon, so the number
    /// goes inside.
    /// </summary>
    public static Icon CreateUsageIcon(Color color, string text, double percent, int size)
    {
        // Draw 4x larger and scale down, for smooth edges at 16 px.
        int big = size * 4;
        using var canvas = new Bitmap(big, big);
        using (Graphics g = Graphics.FromImage(canvas))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
            g.Clear(Color.Transparent);

            var bounds = new RectangleF(0, 0, big - 1, big - 1);
            using GraphicsPath shape = RoundedRect(bounds, big * 0.22f);
            using (var track = new SolidBrush(Shade(color, 0.38)))
                g.FillPath(track, shape);

            float level = (float)Math.Clamp(percent, 0, 100) / 100f;
            if (level > 0)
            {
                Color fillColor = percent >= 90 ? Color.FromArgb(0xE5, 0x48, 0x4D) : color;
                g.SetClip(shape);
                using (var fill = new SolidBrush(fillColor))
                    g.FillRectangle(fill, 0, big * (1 - level), big, big * level);
                g.ResetClip();
            }
            using (var edge = new Pen(color, Math.Max(2f, big / 16f)))
                g.DrawPath(edge, shape);

            using var format = new StringFormat(StringFormat.GenericTypographic)
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap,
            };
            // Largest bold font whose text fits the icon width.
            float fontSize = big * 0.74f;
            Font font = new("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
            while (fontSize > 8 && g.MeasureString(text, font, PointF.Empty, format).Width > big * 0.9f)
            {
                font.Dispose();
                fontSize -= 1f;
                font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
            }
            using (font)
            {
                var area = new RectangleF(0, big * 0.02f, big, big);
                float offset = Math.Max(1f, big / 40f);
                using (var shadow = new SolidBrush(Color.FromArgb(110, 0, 0, 0)))
                    g.DrawString(text, font, shadow, new RectangleF(area.X + offset, area.Y + offset, area.Width, area.Height), format);
                using (var brush = new SolidBrush(Color.White))
                    g.DrawString(text, font, brush, area, format);
            }
        }

        using var bitmap = new Bitmap(size, size);
        using (Graphics g = Graphics.FromImage(bitmap))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);
            g.DrawImage(canvas, new Rectangle(0, 0, size, size));
        }
        return ToIcon(bitmap);
    }

    private static Color Shade(Color color, double factor) =>
        Color.FromArgb((int)(color.R * factor), (int)(color.G * factor), (int)(color.B * factor));

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        float d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static Icon ToIcon(Bitmap bitmap)
    {
        IntPtr handle = bitmap.GetHicon();
        try
        {
            using Icon borrowed = Icon.FromHandle(handle);
            return (Icon)borrowed.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    public static Image CreateSwatch(Color color, int size)
    {
        var bitmap = new Bitmap(size, size);
        using Graphics g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);
        using var fill = new SolidBrush(color);
        float inset = size * 0.15f;
        g.FillEllipse(fill, inset, inset, size - 2 * inset, size - 2 * inset);
        return bitmap;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);
}
