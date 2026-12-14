# Claude Switcher

A small Windows tray app for switching between Claude accounts (for example **Private** and **Work**).
Each profile gets its own Claude Code config folder, VS Code data and extensions, browser profile and,
optionally, its own Claude Desktop data folder. Nothing is changed globally: `CLAUDE_CONFIG_DIR` is only set
in the environment of the program the switcher starts.

## Requirements

- Windows 10 or 11
- [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) to run it, or the .NET 8 SDK to build it
- Whatever you want to launch: Windows Terminal (optional, falls back to PowerShell), VS Code,
  a Chromium-based browser (Chrome, Edge, Brave, Vivaldi) and Claude Desktop

## Build

From the folder that contains `ClaudeSwitcher.csproj`:

```powershell
dotnet build -c Release
# or a single ClaudeSwitcher.exe:
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

Add `--self-contained true` to the publish command if you don't want to install the .NET runtime
(the exe gets much bigger).

## Setup

1. Put `ClaudeSwitcher.exe` somewhere permanent, for example `%LOCALAPPDATA%\Programs\ClaudeSwitcher\`, and run it.
   On first run it writes a starter `%APPDATA%\ClaudeSwitcher\profiles.json` with a Private and a Work profile.
2. Click the tray icon, choose **Edit profiles...** and adjust the paths. `profiles.example.json` shows every
   option. Changes apply the next time you open the menu.
3. For each profile, choose **Set up profile**. It creates the missing folders and tells you what it found.
4. Sign in once per profile: open a terminal from the profile and run `claude` (then `/login`), open claude.ai in
   the profile's browser, and sign in to Claude Desktop if that profile uses its own data folder.
5. Optionally tick **Start with Windows**.

Left- or right-click the icon to open the menu. The icon takes the color of the profile you used last (in Multiple
desktops mode: the profile of the desktop you're on), and that profile has a check mark in the menu. Hover over the icon to see the version, or choose **About Claude Switcher**
for the version, the commit it was built from, and where the exe and `profiles.json` are.

## One profile at a time

Terminal, VS Code and Claude Desktop only ever run with one profile at a time (in Multiple desktops mode: one per
desktop, see below). If you open, say, VS Code for
Work while a Private VS Code window is still open, the switcher asks you to close the Private one first and
waits (**Try again** / **Cancel**).

For Claude Desktop the popup also offers **Quit … and open …**. The switcher first closes the other Claude Desktop
the way its close button would. If it's still running after 5 seconds, usually because it went to the tray, the
switcher asks before force-quitting it. Force quit stops a reply it's still writing or a task it's running, and
loses a message you haven't sent. Chats you've already sent stay in your account. VS Code and terminals are never
closed for you.

How it tells which profile is running, per tool:

- **VS Code**: the `--user-data-dir` on the running `Code.exe`. A VS Code you started yourself, without the
  switcher, doesn't count.
- **Terminal**: shells the switcher opened (they carry the profile's `CLAUDE_CONFIG_DIR`). Other terminals don't count.
- **Claude Desktop**: the `--user-data-dir` on the running Claude Desktop. One started without it belongs to the
  profile(s) that have no `claudeDesktopUserDataDir`.

The check only reads process names, paths and command lines; it never looks inside profile folders.
claude.ai in the browser isn't checked, because each browser profile is already fully separate.

## Multiple desktops

If you keep each account on its own Windows desktop (Ctrl+Win+Left/Right to switch), tick **Multiple desktops** in
the menu and give each profile a `desktop` number in `profiles.json`, for example `"desktop": 1` for Work and
`"desktop": 2` for Private. Desktop 1 is the leftmost one in Task View (Win+Tab). The profile menus then show their
desktop, and everything a profile opens (terminal, VS Code, claude.ai, Claude Desktop) opens on that desktop: the
switcher first switches to it the way Ctrl+Win+arrow does, then opens the program. Untick it to go back to single
desktop mode, where everything opens on the desktop you're on. A profile without `desktop` always opens on the current
desktop.

In this mode the tray icon takes the color of the profile whose desktop is showing, and turns grey on a desktop that
has no profile. Profiles on different desktops can also have the same tool open at the same time (a Work and a
Private terminal, VS Code or Claude Desktop), since each keeps its own config and data folders. The one-profile-at-a-time
check only applies to profiles that share a desktop or have none. Two Claude Desktops can only run side by side when
at least one profile has its own `claudeDesktopUserDataDir`.

- If the desktop doesn't exist yet (say you have one desktop and a profile wants desktop 2), nothing opens and the
  switcher tells you. Add a desktop with Ctrl+Win+D.
- Windows can only be switched, not moved: Windows doesn't let one program move another program's windows between
  desktops. A window that's already open stays where it is, and a program that reuses its open window, such as
  Claude Desktop or a VS Code window with the same folder, jumps back to that window's desktop. Move it once with
  Win+Tab (right-click the window, **Move to**), and from then on it stays there.
- Switching between desktops quickly while a program is still starting can make it appear on the desktop you
  switched to.

## Usage in the icon

The tray icon shows how much of the active profile's limit you've used, as a number in the icon (Windows doesn't
allow text next to a tray icon). Hover over the icon to see the usage of every profile that's showing, and the menu
lists the details, such as when a limit resets. The icon is also a gauge: it fills up from the bottom in the profile
color as the percentage rises, and from 90% the fill turns red. Untick **Show usage in icon** for
the plain icon; the tooltip and menu keep the figures.

Where the number comes from depends on how the profile's Claude Code is logged in:

- **Pro or Max login (subscription)**: the plan's usage limits, the same figures as `/usage` in Claude Code and
  Settings > Usage on claude.ai. The icon shows the 5-hour session limit; set `"window": "week"` for the weekly
  limit. The switcher reads the login token Claude Code keeps in `<claudeConfigDir>\.credentials.json` and asks
  `api.anthropic.com` every 5 minutes. It never changes or refreshes that token. When the token has expired (after
  some hours without Claude Code), the menu asks you to start Claude Code in that profile once.
- **API key, for example via `apiKeyHelper` (apiSpend)**: an API key has no plan limit, so the switcher estimates
  what this profile's Claude Code spent this calendar month, from the token counts Claude Code writes to its local
  history (`<claudeConfigDir>\projects`) and Anthropic's list prices. Set `monthlyBudget` (US dollars) to see it as a
  percentage; without one the tooltip and menu show the amount only. The month runs from the 1st (00:00, your local time), so the figure starts at 0 again on the first day of each month. It's an estimate: it only counts Claude Code on
  this PC with this profile, Claude Code deletes history older than 30 days by default (`cleanupPeriodDays`), and a
  company gateway may charge other prices. The key itself is never read.

```jsonc
"usage": { "source": "apiSpend", "monthlyBudget": 100 }   // Work: API key
"usage": { "source": "subscription", "window": "week" }    // Private: weekly instead of 5-hour limit
```

`source` is `auto` by default: `subscription` when the profile has a Pro/Max login, otherwise `apiSpend`. Use
`"source": "off"` to show nothing for a profile.

## Updates

The switcher looks for a new stable release on GitHub a minute after it starts and then once a day. When there is
one, a notification pops up and the menu shows **Update to x.y.z...** at the top. That opens the release notes with
**Update now** (downloads the release zip, replaces `ClaudeSwitcher.exe` and restarts the switcher; terminals, VS Code
and Claude Desktop stay open), **Release page**, **Skip this version** and **Later**. **Check for updates** in the menu
checks right away.

**Update channel.** Under **Update channel** in the menu, choose **Stable** (default) or **Beta (test versions)**.
Beta also offers beta versions (`1.8.0-beta.3`), for trying out changes before they're ready for everyone. A beta
comes before the release it leads up to (`1.8.0-beta.3` < `1.8.0-beta.12` < `1.8.0`), so when `1.8.0` comes out you
get it on either channel. Switching back to Stable doesn't go back to an older version: you keep the beta until a
newer stable release appears.

The exe must be in a folder you can write to (not Program Files). Optional settings in `profiles.json`:

```jsonc
"updates": {
  "check": true,                              // false: no automatic check
  "repository": "Martijn5/claude-switcher",   // owner/name on GitHub
  "token": null                               // only for a private repository: a token that can read it
}
```

### Making releases

The **Release** GitHub Action makes them; nobody has to tag or upload anything:

- **Stable**: raise `<Version>` in `ClaudeSwitcher.csproj` (say to `1.8.0`) and merge to `main`. The Action builds
  `claude-switcher-1.8.0.zip` and publishes release `v1.8.0`. Pushes to main that keep the same `<Version>` make no
  release.
- **Beta**: push to the `beta` branch. Every push publishes a pre-release `v<Version>-beta.<number>`, for example
  `v1.8.0-beta.12`. On `beta`, set `<Version>` to the version you're working towards (higher than the current stable
  one). When it's ready, merge `beta` into `main`: that publishes the stable `1.8.0`.

A release you make by hand on GitHub (**Draft a new release** with a new tag like `v1.8.0`, matching `<Version>`) also
gets its zip attached by the Action.

## Work only

Tick **Work only** to hide your personal profiles: they disappear from the menu, the icon and the tooltip, and their
usage isn't fetched. Untick it to bring them back. A profile named `Private`, `Personal` or `Privé` counts as
personal; set `"personal": true` or `false` on a profile to decide yourself. In Multiple desktops mode the icon turns
grey on a personal profile's desktop. The setting is kept in `state.json`.

## Profile fields

| Field | Required | What it does |
|---|---|---|
| `name` | yes | Menu label. Must be unique. |
| `trayColor` | yes | `#RRGGBB` or a color name. Used for the tray icon and the Windows Terminal tab. |
| `claudeConfigDir` | for terminal and VS Code | Passed to Claude Code as `CLAUDE_CONFIG_DIR`. |
| `vscodeUserDataDir` | for VS Code | Passed as `--user-data-dir`. |
| `vscodeExtensionsDir` | for VS Code | Passed as `--extensions-dir`. |
| `browserExe` | for claude.ai | Full path to a Chromium-based browser. |
| `browserProfileDirectory` | for claude.ai | Browser profile folder name, such as `Default` or `Profile 1`. |
| `claudeDesktopUserDataDir` | no | Passed to Claude Desktop as `--user-data-dir`. Leave it out to use Claude Desktop's normal data. |
| `startFolder` | no | Folder terminals open in, and the folder **Open VS Code** opens. Defaults to Documents. |
| `desktop` | no | Desktop number (1 = leftmost) this profile opens on when **Multiple desktops** is ticked. |
| `environment` | no | Variables for everything the profile opens. A value sets one; `null` removes one inherited from Windows. |
| `showClaudeAi` | no | `false` hides **Open claude.ai** for this profile, e.g. where claude.ai is blocked at work. Default `true`. |
| `showClaudeDesktop` | no | `false` hides **Open Claude Desktop** for this profile, e.g. where Claude Desktop is blocked at work. Default `true`. |
| `personal` | no | `true` hides this profile in **Work only** mode. Default: `true` for a profile named Private, Personal or Privé. |
| `usage` | no | What the icon shows for this profile: `source` (`auto`, `subscription`, `apiSpend`, `off`), `window` (`session` or `week`) and `monthlyBudget`. See **Usage in the icon**. |

Top-level options, all optional: `vscodeCommand` (path to `code.cmd` or `Code.exe`), `claudeDesktopExe`
(defaults to `%LOCALAPPDATA%\AnthropicClaude\claude.exe`) and `claudeDesktopAppId` for the Microsoft Store edition of
Claude Desktop (see below).

Paths can use environment variables (`%USERPROFILE%`) and a leading `~`. Profile folders must exist before
the terminal or VS Code will open, so a typo can't silently create a new, empty profile. Use **Set up profile**.

## What each menu item does

- **Open terminal**: opens a new Windows Terminal window (or PowerShell if Windows Terminal isn't installed) in your
  user folder with `CLAUDE_CONFIG_DIR` set for that shell. Uses `pwsh` when installed, otherwise Windows PowerShell.
- **Open VS Code** / **Open VS Code in folder...**: runs `code.cmd --user-data-dir ... --extensions-dir ... [folder]`
  with `CLAUDE_CONFIG_DIR` set for VS Code, so the Claude Code extension and VS Code's terminals use the profile.
  **Open VS Code** opens the profile's `startFolder` (Documents by default), never an empty window. The folder picker
  remembers the last folder per profile.
- **Open claude.ai**: starts the browser with `--profile-directory=<browserProfileDirectory> https://claude.ai/`.
- **Open Claude Desktop**: starts Claude Desktop, with `--user-data-dir=<dir>` when `claudeDesktopUserDataDir` is set.
  `CLAUDE_CONFIG_DIR` is set for it too, when the folder exists.
- **Set up profile**: creates `claudeConfigDir`, `vscodeUserDataDir`, `vscodeExtensionsDir` and
  `claudeDesktopUserDataDir` if they're missing, and checks that `browserExe` exists.
- **Work only**: hides personal profiles (see above). The setting is kept in `state.json`.
- **Show usage in icon**: the usage percentage in the tray icon (see above).
- **Multiple desktops**: opens each profile on its own Windows desktop (see above). The setting is kept in `state.json`.
- **Start with Windows**: adds or removes `ClaudeSwitcher` under
  `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`. If you move the exe, starting it once updates the entry.

## Good to know

- **Not your home folder.** Claude Code started in `%USERPROFILE%` also loads `%USERPROFILE%\.claude\settings.json` as
  that folder's project settings. That file usually belongs to your normal (often work) Claude setup, for example an
  `apiKeyHelper` and a company `ANTHROPIC_BASE_URL`, so it would override the profile's own login. Terminals therefore
  start in Documents (or `startFolder`), **Open VS Code** opens that folder too, and the switcher refuses to open VS Code
  on the home folder itself. The Claude Code extension in an empty VS Code window also runs in the home folder, so in
  VS Code always work in a folder, and don't use **File > Open Folder** on your user folder.

- **API keys set in Windows win over your login.** If `ANTHROPIC_API_KEY` (or `ANTHROPIC_AUTH_TOKEN`) is set
  for your Windows user or the machine, every program inherits it, and Claude Code then bills that key instead of
  the Pro/Max account you logged in with (`/status` shows API key usage). Remove it for a profile with
  `"environment": { "ANTHROPIC_API_KEY": null }`. **Set up profile** tells you when such a variable is present. Values
  you put in `environment` end up on the terminal's command line, so don't put secrets there.

- **Fresh environment.** Everything the switcher opens gets your current Windows user and system variables, read
  when you click, so something installed after the switcher started (such as Python on `Path`) works without
  restarting it.
- **Credentials are never touched.** The switcher only checks whether folders exist and creates missing ones. It
  never opens, lists, copies or changes anything inside them, including `.credentials.json` and other token files.
- **Separate VS Code data folders are what make VS Code switchable.** VS Code reuses a running window that has the
  same `--user-data-dir`, and that window keeps the environment it started with. With a data folder per profile,
  each profile gets its own VS Code instance with its own `CLAUDE_CONFIG_DIR`.
- **Browser profiles**: find a profile's folder name at `chrome://version` or `edge://version` under *Profile Path*
  (the last part, for example `Profile 1`). A name that doesn't exist yet makes the browser create a new profile.
  Firefox isn't supported.
- **Claude Desktop** allows one window per data folder, so give at least one profile a `claudeDesktopUserDataDir`.
- **Claude Desktop from the Microsoft Store** runs from `C:\Program Files\WindowsApps`, which other programs can't
  start directly. Set `claudeDesktopAppId` to its app ID instead (`Get-StartApps | Where-Object Name -like '*Claude*'`,
  AppID column). The switcher then asks Windows to start it, passing `--user-data-dir`. Windows starts it, not the
  switcher, so the profile's `CLAUDE_CONFIG_DIR` and `environment` don't reach it.
- **Your own files**: state such as the last-used profile and the Multiple desktops, Work only and Show usage settings lives in `%APPDATA%\ClaudeSwitcher\state.json`, separate
  from `profiles.json`, so the app never rewrites your profiles file.
- **Unsigned exe**: Windows SmartScreen may warn the first time you run a build you didn't make yourself.

## Files

| File | Purpose |
|---|---|
| `Program.cs` | Entry point; allows one running instance. |
| `TrayApplicationContext.cs` | Tray icon, menu, "Start with Windows", icon drawing. |
| `ProfileGuard.cs` | Finds tools already running with another profile. |
| `AppCloser.cs` | Closes or, after you confirm, force-quits the other profile's Claude Desktop. |
| `PackagedApp.cs` | Starts the Microsoft Store edition of Claude Desktop by app ID. |
| `VirtualDesktops.cs` | Switches to a profile's Windows desktop in Multiple desktops mode. |
| `Updater.cs` | Checks GitHub for a new stable release and installs it. |
| `Usage.cs` | Reads plan usage (Pro/Max) and estimates API spend for the icon. |
| `Launcher.cs` | Starts the terminal, VS Code, browser and Claude Desktop; sets up profile folders. |
| `Config.cs` | Reads and validates `profiles.json`; keeps `state.json`. |
