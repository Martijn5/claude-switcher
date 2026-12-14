using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;

namespace ClaudeSwitcher;

/// <summary>A newer stable release on GitHub.</summary>
internal sealed record UpdateInfo(Version Version, string Tag, string PageUrl, string Notes, string AssetName, string DownloadUrl, string ApiAssetUrl);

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
    public static Version CurrentVersion { get; } = ParseVersion(AppVersion.Informational.Split('+')[0]) ?? new Version(0, 0, 0);

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ClaudeSwitcher", CurrentVersion.ToString(3)));
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    /// <summary>"v1.6.0" or "1.6.0" to 1.6.0; null for anything else, such as "v1.6.0-beta1".</summary>
    internal static Version? ParseVersion(string? tag)
    {
        string text = (tag ?? "").Trim().TrimStart('v', 'V');
        if (text.Contains('-') || !Version.TryParse(text, out Version? version))
            return null;
        return new Version(version.Major, version.Minor, Math.Max(0, version.Build));
    }

    /// <summary>The newest stable release if it is newer than this one, otherwise null.</summary>
    public static async Task<UpdateInfo?> CheckAsync(UpdateSettings settings, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{settings.Repository}/releases/latest");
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
        UpdateInfo? latest = ParseRelease(json);
        return latest is not null && latest.Version > CurrentVersion ? latest : null;
    }

    internal static UpdateInfo? ParseRelease(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (Bool(root, "draft") || Bool(root, "prerelease"))
            return null;
        string? tag = Str(root, "tag_name");
        Version? version = ParseVersion(tag);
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
