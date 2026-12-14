using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;

namespace ClaudeSwitcher;

/// <summary>
/// A version such as 1.6.0 or a test version such as 1.7.0-beta2. A test version comes before the release it leads
/// up to: 1.7.0-beta1 &lt; 1.7.0-beta2 &lt; 1.7.0.
/// </summary>
internal sealed record ReleaseVersion(Version Core, string? Pre) : IComparable<ReleaseVersion>
{
    public bool IsTest => Pre is not null;

    /// <summary>"v1.6.0", "1.6", "1.7.0-beta2" (also with a +build suffix); null for anything else.</summary>
    public static ReleaseVersion? Parse(string? text)
    {
        string value = (text ?? "").Trim().TrimStart('v', 'V').Split('+')[0];
        int dash = value.IndexOf('-');
        string core = dash < 0 ? value : value[..dash];
        string? pre = dash < 0 ? null : value[(dash + 1)..];
        if (!Version.TryParse(core, out Version? version) || pre is { Length: 0 })
            return null;
        return new ReleaseVersion(new Version(version.Major, version.Minor, Math.Max(0, version.Build)), pre);
    }

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null)
            return 1;
        int core = Core.CompareTo(other.Core);
        if (core != 0)
            return core;
        if (Pre is null || other.Pre is null)
            return (Pre is null ? 1 : 0) - (other.Pre is null ? 1 : 0);
        // Compare "beta10" and "beta2" piece by piece, numbers as numbers.
        string[] mine = Pieces(Pre), theirs = Pieces(other.Pre);
        for (int i = 0; i < Math.Min(mine.Length, theirs.Length); i++)
        {
            bool aNum = long.TryParse(mine[i], out long a), bNum = long.TryParse(theirs[i], out long b);
            int c = aNum && bNum ? a.CompareTo(b) : aNum != bNum ? (aNum ? -1 : 1) : string.Compare(mine[i], theirs[i], StringComparison.OrdinalIgnoreCase);
            if (c != 0)
                return c;
        }
        return mine.Length.CompareTo(theirs.Length);
    }

    private static string[] Pieces(string pre) =>
        System.Text.RegularExpressions.Regex.Matches(pre, "[0-9]+|[A-Za-z]+").Select(m => m.Value).ToArray();

    public static bool operator >(ReleaseVersion a, ReleaseVersion b) => a.CompareTo(b) > 0;
    public static bool operator <(ReleaseVersion a, ReleaseVersion b) => a.CompareTo(b) < 0;

    public override string ToString() => Pre is null ? Core.ToString(3) : $"{Core.ToString(3)}-{Pre}";
}

/// <summary>A newer release on GitHub.</summary>
internal sealed record UpdateInfo(ReleaseVersion Version, string Tag, string PageUrl, string Notes, string AssetName, string DownloadUrl, string ApiAssetUrl);

/// <summary>
/// Looks for a newer stable release (not a draft or pre-release) on GitHub and installs it: downloads the release zip,
/// puts its ClaudeSwitcher.exe in place of the running one (renamed to .old, which Windows allows for a running exe)
/// and starts it.
/// </summary>
internal static class Updater
{
    public const string AfterUpdateArgument = "--after-update";
    private const string ExeName = "ClaudeSwitcher.exe";

    // Before Http: static fields are set in this order, and CreateClient uses it.
    /// <summary>The running version, from &lt;Version&gt; in the project file.</summary>
    public static ReleaseVersion CurrentVersion { get; } = ReleaseVersion.Parse(AppVersion.Informational) ?? new ReleaseVersion(new Version(0, 0, 0), null);

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ClaudeSwitcher", CurrentVersion.Core.ToString(3)));
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    /// <summary>
    /// The newest release if it is newer than this one, otherwise null. Only stable releases, unless
    /// <paramref name="includeTests"/>: then pre-releases (test versions) count too.
    /// </summary>
    public static async Task<UpdateInfo?> CheckAsync(UpdateSettings settings, bool includeTests, CancellationToken cancel)
    {
        string url = includeTests
            ? $"https://api.github.com/repos/{settings.Repository}/releases?per_page=30"
            : $"https://api.github.com/repos/{settings.Repository}/releases/latest";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        Authorize(request, settings);
        using HttpResponseMessage response = await Http.SendAsync(request, cancel).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            throw new UpdateException(settings.Token is null
                ? $"No release found on github.com/{settings.Repository}. If the repository is private, GitHub only answers with a token (see README, Updates)."
                : $"No release found on github.com/{settings.Repository}, or the token has no access to it.");
        }
        if (!response.IsSuccessStatusCode)
            throw new UpdateException($"GitHub answered HTTP {(int)response.StatusCode} for github.com/{settings.Repository}.");

        string json = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
        UpdateInfo? latest = Newest(json, includeTests);
        return latest is not null && latest.Version > CurrentVersion ? latest : null;
    }

    /// <summary>The newest usable release in a GitHub answer: one release, or a list of them.</summary>
    internal static UpdateInfo? Newest(string json, bool includeTests)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        IEnumerable<JsonElement> releases = doc.RootElement.ValueKind == JsonValueKind.Array
            ? doc.RootElement.EnumerateArray().ToList()
            : new[] { doc.RootElement };
        return releases
            .Select(release => ParseRelease(release, includeTests))
            .OfType<UpdateInfo>()
            .OrderByDescending(update => update.Version)
            .FirstOrDefault();
    }

    private static UpdateInfo? ParseRelease(JsonElement root, bool includeTests)
    {
        if (Bool(root, "draft") || (Bool(root, "prerelease") && !includeTests))
            return null;
        string? tag = Str(root, "tag_name");
        ReleaseVersion? version = ReleaseVersion.Parse(tag);
        if (version is { IsTest: true } && !includeTests)
            return null;
        if (version is null || !root.TryGetProperty("assets", out JsonElement assets) || assets.ValueKind != JsonValueKind.Array)
            return null;
        foreach (JsonElement asset in assets.EnumerateArray())
        {
            string name = Str(asset, "name") ?? "";
            if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || !name.Contains("claude-switcher", StringComparison.OrdinalIgnoreCase))
                continue;
            return new UpdateInfo(version, tag!, Str(root, "html_url") ?? "", Str(root, "body") ?? "", name,
                Str(asset, "browser_download_url") ?? "", Str(asset, "url") ?? "");
        }
        return null;
    }

    /// <summary>
    /// Downloads and installs <paramref name="update"/>, then starts the new version. Returns when the new exe is in
    /// place and started; the caller then exits.
    /// </summary>
    public static async Task InstallAsync(UpdateInfo update, UpdateSettings settings, CancellationToken cancel)
    {
        string current = Environment.ProcessPath ?? throw new UpdateException("Can't tell where ClaudeSwitcher.exe is.");
        if (!Path.GetFileName(current).Equals(ExeName, StringComparison.OrdinalIgnoreCase))
            throw new UpdateException($"Updating only works when running {ExeName} itself, not {Path.GetFileName(current)}.");

        string work = Path.Combine(Path.GetTempPath(), $"ClaudeSwitcher-update-{update.Version}");
        if (Directory.Exists(work))
            Directory.Delete(work, recursive: true);
        Directory.CreateDirectory(work);
        string zip = Path.Combine(work, update.AssetName);

        // A private repository's files need the API address and the token; a public one the plain download link.
        bool viaApi = settings.Token is not null && update.ApiAssetUrl.Length > 0;
        using (var request = new HttpRequestMessage(HttpMethod.Get, viaApi ? update.ApiAssetUrl : update.DownloadUrl))
        {
            if (viaApi)
            {
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
                Authorize(request, settings);
            }
            using HttpResponseMessage response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new UpdateException($"Downloading {update.AssetName} failed (HTTP {(int)response.StatusCode}).");
            await using FileStream file = File.Create(zip);
            await response.Content.CopyToAsync(file, cancel).ConfigureAwait(false);
        }

        string extracted = Path.Combine(work, "files");
        ZipFile.ExtractToDirectory(zip, extracted);
        string newExe = Directory.EnumerateFiles(extracted, ExeName, SearchOption.AllDirectories)
            .OrderBy(path => path.Count(c => c == Path.DirectorySeparatorChar))
            .FirstOrDefault() ?? throw new UpdateException($"{update.AssetName} has no {ExeName}.");

        string old = current + ".old";
        try
        {
            if (File.Exists(old))
                File.Delete(old);
            File.Move(current, old);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UpdateException($"Can't replace {current}: {ex.Message}\n\nDownload the zip from the release page and replace the exe by hand.");
        }
        try
        {
            File.Copy(newExe, current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            File.Move(old, current); // Put the running version back.
            throw new UpdateException($"Can't write {current}: {ex.Message}");
        }

        var psi = new ProcessStartInfo(current) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(current)! };
        psi.ArgumentList.Add(AfterUpdateArgument);
        psi.ArgumentList.Add(Environment.ProcessId.ToString());
        Process.Start(psi)?.Dispose();

        try
        {
            Directory.Delete(work, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Windows cleans up the temp folder eventually.
        }
    }

    /// <summary>
    /// At startup after an update: waits for the old version to exit (it still holds the single-instance lock), then
    /// removes ClaudeSwitcher.exe.old.
    /// </summary>
    public static void FinishUpdate(string[] args)
    {
        int index = Array.IndexOf(args, AfterUpdateArgument);
        if (index >= 0 && index + 1 < args.Length && int.TryParse(args[index + 1], out int pid))
        {
            try
            {
                using Process old = Process.GetProcessById(pid);
                old.WaitForExit(15_000);
            }
            catch (ArgumentException)
            {
                // Already gone.
            }
        }

        if (Environment.ProcessPath is not { } current)
            return;
        string oldExe = current + ".old";
        for (int attempt = 0; attempt < 10 && File.Exists(oldExe); attempt++)
        {
            try
            {
                File.Delete(oldExe);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(300);
            }
        }
    }

    private static void Authorize(HttpRequestMessage request, UpdateSettings settings)
    {
        if (settings.Token is { } token)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private static bool Bool(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

internal sealed class UpdateException(string message) : Exception(message);
