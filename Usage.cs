using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ClaudeSwitcher;

/// <summary>
/// What the tray shows about one profile's usage: <paramref name="Percent"/> goes in the icon (null: nothing to show
/// as a percentage), <paramref name="Short"/> in the tooltip (e.g. "42% of 5-hour limit"), <paramref name="Details"/>
/// in the menu.
/// </summary>
internal sealed record UsageReading(
    double? Percent,
    string Short,
    IReadOnlyList<string> Details,
    DateTimeOffset At,
    bool IsError = false)
{
    public static UsageReading Error(string message) => new(null, message, new[] { message }, DateTimeOffset.Now, IsError: true);
}

/// <summary>
/// Plan usage of a Claude Pro/Max login: reads the access token Claude Code keeps in
/// <c>&lt;claudeConfigDir&gt;\.credentials.json</c> and asks Anthropic's usage endpoint, the same one Claude Code's
/// /usage uses. The token is only read and sent to api.anthropic.com; it is never refreshed or written.
/// </summary>
internal static class SubscriptionUsage
{
    private const string UsageUrl = "https://api.anthropic.com/api/oauth/usage";
    private const string CredentialsFile = ".credentials.json";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ClaudeSwitcher", AppVersion.Informational.Split('+')[0]));
        client.DefaultRequestHeaders.Add("anthropic-beta", "oauth-2025-04-20");
        return client;
    }

    /// <summary>True when the profile's Claude Code is logged in with a claude.ai account (Pro/Max).</summary>
    public static bool HasLogin(Profile profile) => ReadToken(profile, out _, out _) is not null;

    /// <summary>The access token, or null. <paramref name="expiresAt"/> is when it stops working, if known.</summary>
    private static string? ReadToken(Profile profile, out DateTimeOffset? expiresAt, out string? subscription)
    {
        expiresAt = null;
        subscription = null;
        try
        {
            string path = Path.Combine(UsageMonitor.ConfigDir(profile), CredentialsFile);
            if (!File.Exists(path))
                return null;
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("claudeAiOauth", out JsonElement oauth) || oauth.ValueKind != JsonValueKind.Object)
                return null;
            if (oauth.TryGetProperty("expiresAt", out JsonElement expires) && expires.TryGetInt64(out long ms))
                expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(ms);
            if (oauth.TryGetProperty("subscriptionType", out JsonElement sub) && sub.ValueKind == JsonValueKind.String)
                subscription = sub.GetString();
            return oauth.TryGetProperty("accessToken", out JsonElement token) && token.ValueKind == JsonValueKind.String
                ? token.GetString()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static async Task<UsageReading> FetchAsync(Profile profile, string window, CancellationToken cancel)
    {
        string? token = ReadToken(profile, out DateTimeOffset? expiresAt, out string? subscription);
        if (token is null)
            return UsageReading.Error("Not logged in to Claude Code with a Pro/Max account");
        if (expiresAt is { } expires && expires <= DateTimeOffset.UtcNow)
            return UsageReading.Error("Login token expired: start Claude Code once in this profile");

        using var request = new HttpRequestMessage(HttpMethod.Get, UsageUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using HttpResponseMessage response = await Http.SendAsync(request, cancel).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new RateLimitedException(response.Headers.RetryAfter?.Delta);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return UsageReading.Error("Login not accepted: start Claude Code once in this profile");
        if (!response.IsSuccessStatusCode)
            return UsageReading.Error($"Usage not available (HTTP {(int)response.StatusCode})");

        string json = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
        return Parse(json, window, subscription, DateTimeOffset.Now);
    }

    internal static UsageReading Parse(string json, string window, string? subscription, DateTimeOffset now)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        (double? session, DateTimeOffset? sessionReset) = ReadWindow(doc.RootElement, "five_hour");
        (double? week, DateTimeOffset? weekReset) = ReadWindow(doc.RootElement, "seven_day");

        var details = new List<string>();
        string plan = string.IsNullOrEmpty(subscription) ? "Plan" : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(subscription);
        if (session is double s)
            details.Add($"{plan}: {Pct(s)} of 5-hour limit{Resets(sessionReset, now)}");
        if (week is double w)
            details.Add($"{plan}: {Pct(w)} of weekly limit{Resets(weekReset, now)}");
        if (details.Count == 0)
            return UsageReading.Error("Usage not available (no limits in the answer)");

        bool useWeek = window == "week" && week is not null || session is null;
        double? percent = useWeek ? week : session;
        string label = useWeek ? "weekly limit" : "5-hour limit";
        return new UsageReading(percent, $"{Pct(percent ?? 0)} of {label}", details, now);
    }

    private static (double?, DateTimeOffset?) ReadWindow(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement window) || window.ValueKind != JsonValueKind.Object)
            return (null, null);
        double? utilization = window.TryGetProperty("utilization", out JsonElement u) && u.ValueKind == JsonValueKind.Number ? u.GetDouble() : null;
        DateTimeOffset? reset = null;
        if (window.TryGetProperty("resets_at", out JsonElement r) && r.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(r.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed))
            reset = parsed;
        return (utilization, reset);
    }

    private static string Resets(DateTimeOffset? reset, DateTimeOffset now)
    {
        if (reset is not { } at)
            return "";
        DateTimeOffset local = at.ToLocalTime();
        string when = local.Date == now.ToLocalTime().Date ? local.ToString("HH:mm") : local.ToString("ddd HH:mm", CultureInfo.CurrentCulture);
        return $", resets {when}";
    }

    internal static string Pct(double value) => $"{Math.Round(value, MidpointRounding.AwayFromZero):0}%";
}

internal sealed class RateLimitedException(TimeSpan? retryAfter) : Exception("Rate limited")
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>
/// Spend of an API-key profile this calendar month, estimated from the token counts Claude Code writes to its local
/// history (<c>&lt;claudeConfigDir&gt;\projects\**\*.jsonl</c>) and Anthropic's list prices. It only sees Claude Code
/// used with this profile's config folder, on this PC, and a company gateway may charge differently.
/// </summary>
internal sealed class ApiSpendUsage
{
    private sealed record Entry(string? Key, DateTimeOffset Time, decimal Cost);
    private sealed record FileScan(long Length, DateTime WriteTime, List<Entry> Entries);

    private readonly Dictionary<string, FileScan> _files = new(StringComparer.OrdinalIgnoreCase);

    public UsageReading Compute(Profile profile, decimal? monthlyBudget, DateTimeOffset now)
    {
        string projects = Path.Combine(UsageMonitor.ConfigDir(profile), "projects");
        DateTimeOffset local = now.ToLocalTime();
        var monthStart = new DateTimeOffset(local.Year, local.Month, 1, 0, 0, 0, local.Offset);

        decimal total = 0;
        if (Directory.Exists(projects))
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.EnumerateFiles(projects, "*.jsonl", SearchOption.AllDirectories))
            {
                FileInfo info;
                try
                {
                    info = new FileInfo(file);
                    if (info.LastWriteTime < monthStart.LocalDateTime)
                        continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                present.Add(file);
                if (!_files.TryGetValue(file, out FileScan? scan) || scan.Length != info.Length || scan.WriteTime != info.LastWriteTimeUtc)
                {
                    List<Entry>? entries = ReadFile(file);
                    if (entries is null)
                        continue;
                    scan = new FileScan(info.Length, info.LastWriteTimeUtc, entries);
                    _files[file] = scan;
                }
                foreach (Entry entry in scan.Entries)
                {
                    if (entry.Time < monthStart)
                        continue;
                    // Resumed and forked sessions repeat earlier messages; count each answer once.
                    if (entry.Key is not null && !seen.Add(entry.Key))
                        continue;
                    total += entry.Cost;
                }
            }
            foreach (string gone in _files.Keys.Where(f => !present.Contains(f)).ToList())
                _files.Remove(gone);
        }

        string month = local.ToString("MMMM", CultureInfo.CurrentCulture);
        string spent = total.ToString("$0.00", CultureInfo.InvariantCulture);
        if (monthlyBudget is decimal budget)
        {
            double percent = (double)(total / budget * 100);
            string line = $"API: {spent} of {budget.ToString("$0.##", CultureInfo.InvariantCulture)} in {month} ({SubscriptionUsage.Pct(percent)}, estimated)";
            return new UsageReading(percent, $"{SubscriptionUsage.Pct(percent)} of {month} budget", new[] { line }, now);
        }
        return new UsageReading(null, $"{spent} in {month}", new[] { $"API: {spent} in {month} (estimated, no monthlyBudget set)" }, now);
    }

    private static List<Entry>? ReadFile(string file)
    {
        var entries = new List<Entry>();
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (ParseLine(line) is Entry entry)
                    entries.Add(entry);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        return entries;
    }

    private static Entry? ParseLine(string line)
    {
        // Cheap filter before parsing: only answers carry token counts.
        if (!line.Contains("\"usage\"", StringComparison.Ordinal) || !line.Contains("\"assistant\"", StringComparison.Ordinal))
            return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("type", out JsonElement type) || type.GetString() != "assistant")
                return null;
            if (!root.TryGetProperty("message", out JsonElement message) || !message.TryGetProperty("usage", out JsonElement usage))
                return null;
            if (!root.TryGetProperty("timestamp", out JsonElement ts) || !DateTimeOffset.TryParse(ts.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset time))
                return null;
            string? model = message.TryGetProperty("model", out JsonElement m) ? m.GetString() : null;
            if (model is null || model.StartsWith('<'))
                return null; // "<synthetic>": messages Claude Code makes up itself, not billed.

            long input = Tokens(usage, "input_tokens");
            long output = Tokens(usage, "output_tokens");
            long cacheRead = Tokens(usage, "cache_read_input_tokens");
            long cacheWrite = Tokens(usage, "cache_creation_input_tokens");
            long cacheWrite1h = 0;
            if (usage.TryGetProperty("cache_creation", out JsonElement creation) && creation.ValueKind == JsonValueKind.Object)
            {
                cacheWrite1h = Tokens(creation, "ephemeral_1h_input_tokens");
                long cacheWrite5m = Tokens(creation, "ephemeral_5m_input_tokens");
                if (cacheWrite5m + cacheWrite1h > 0)
                    cacheWrite = cacheWrite5m;
            }

            string? id = message.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString() : null;
            string? requestId = root.TryGetProperty("requestId", out JsonElement req) ? req.GetString() : null;
            string? key = id is null ? null : $"{id}:{requestId}";
            return new Entry(key, time, ModelPrices.Cost(model, input, output, cacheWrite, cacheWrite1h, cacheRead));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static long Tokens(JsonElement usage, string name) =>
        usage.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long n) ? n : 0;
}

/// <summary>Anthropic API list prices in US dollars per million tokens (December 2026).</summary>
internal static class ModelPrices
{
    private sealed record Price(decimal Input, decimal Output, decimal CacheRead);

    // Most specific first: matched as a substring, so ids like "us.anthropic.claude-sonnet-4-5-..." work too.
    private static readonly (string Id, Price Price)[] Table =
    {
        ("fable-5-2", new(8m, 40m, 0.20m)),
        ("mythos-5-2", new(8m, 40m, 0.20m)),
        ("fable-5", new(10m, 50m, 1.00m)),
        ("mythos-5", new(10m, 50m, 1.00m)),
        ("opus-5-5", new(4m, 20m, 0.20m)),
        ("opus-5", new(5m, 25m, 0.50m)),
        ("opus-4-8", new(5m, 25m, 0.50m)),
        ("opus-4-7", new(5m, 25m, 0.50m)),
        ("opus-4-6", new(5m, 25m, 0.50m)),
        ("opus-4-5", new(5m, 25m, 0.50m)),
        ("opus-4", new(15m, 75m, 1.50m)),
        ("sonnet-5-5", new(2m, 10m, 0.10m)),
        ("sonnet-5", new(2m, 10m, 0.20m)),
        ("sonnet-4", new(3m, 15m, 0.30m)),
        ("haiku-5-5", new(0.10m, 0.50m, 0.01m)),
        ("haiku-4-5", new(1m, 5m, 0.10m)),
        ("haiku", new(0.80m, 4m, 0.08m)),
        ("opus", new(5m, 25m, 0.50m)),
        ("sonnet", new(3m, 15m, 0.30m)),
    };

    // Unknown models are counted at Sonnet prices rather than ignored.
    private static readonly Price Fallback = new(3m, 15m, 0.30m);

    public static decimal Cost(string model, long input, long output, long cacheWrite5m, long cacheWrite1h, long cacheRead)
    {
        Price price = Table.FirstOrDefault(row => model.Contains(row.Id, StringComparison.OrdinalIgnoreCase)).Price ?? Fallback;
        decimal perToken(decimal perMillion) => perMillion / 1_000_000m;
        return input * perToken(price.Input)
             + output * perToken(price.Output)
             + cacheWrite5m * perToken(price.Input * 1.25m)
             + cacheWrite1h * perToken(price.Input * 2m)
             + cacheRead * perToken(price.CacheRead);
    }
}

/// <summary>Keeps the latest usage of each profile up to date in the background.</summary>
internal sealed class UsageMonitor : IDisposable
{
    private static readonly TimeSpan SubscriptionInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SpendInterval = TimeSpan.FromMinutes(1);

    private readonly Dictionary<string, UsageReading> _readings = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _nextFetch = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ApiSpendUsage> _spend = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _busy = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 30_000 };
    private readonly CancellationTokenSource _stop = new();
    private Func<IReadOnlyList<Profile>> _profiles = () => Array.Empty<Profile>();

    /// <summary>Raised on the UI thread when a reading changed.</summary>
    public event Action? Changed;

    public static string ConfigDir(Profile profile) =>
        PathUtil.Expand(profile.ClaudeConfigDir) ?? Path.Combine(PathUtil.Home, ".claude");

    /// <summary>"subscription", "apispend" or "off" for this profile.</summary>
    public static string SourceOf(Profile profile)
    {
        string source = profile.Usage?.Source ?? "auto";
        if (source != "auto")
            return source;
        return SubscriptionUsage.HasLogin(profile) ? "subscription" : "apispend";
    }

    /// <summary>Starts polling the profiles <paramref name="profiles"/> returns (asked again at every round).</summary>
    public void Start(Func<IReadOnlyList<Profile>> profiles)
    {
        _profiles = profiles;
        _timer.Tick += (_, _) => Poll();
        _timer.Start();
        Poll();
    }

    public UsageReading? Get(Profile profile) =>
        _readings.TryGetValue(profile.Name, out UsageReading? reading) && SourceOf(profile) != "off" ? reading : null;

    /// <summary>Checks soon, e.g. when the menu opens. Subscriptions are still asked at most once a minute.</summary>
    public void Refresh()
    {
        DateTimeOffset soon = DateTimeOffset.Now;
        foreach (string name in _nextFetch.Keys.ToList())
        {
            if (_readings.TryGetValue(name, out UsageReading? last) && soon - last.At < TimeSpan.FromMinutes(1))
                continue;
            if (_nextFetch[name] - soon < SubscriptionInterval)
                _nextFetch[name] = soon;
        }
        Poll();
    }

    private void Poll()
    {
        DateTimeOffset now = DateTimeOffset.Now;
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Profile profile in _profiles())
        {
            string source = SourceOf(profile);
            if (source == "off")
                continue;
            wanted.Add(profile.Name);
            if (_busy.Contains(profile.Name) || (_nextFetch.TryGetValue(profile.Name, out DateTimeOffset next) && next > now))
                continue;
            _ = UpdateAsync(profile, source);
        }
        // Forget profiles that are hidden or gone, so nothing of them stays visible.
        foreach (string name in _readings.Keys.Where(n => !wanted.Contains(n)).ToList())
        {
            _readings.Remove(name);
            _nextFetch.Remove(name);
            Changed?.Invoke();
        }
    }

    private async Task UpdateAsync(Profile profile, string source)
    {
        string name = profile.Name;
        _busy.Add(name);
        UsageReading reading;
        TimeSpan interval = source == "subscription" ? SubscriptionInterval : SpendInterval;
        try
        {
            if (source == "subscription")
            {
                reading = await SubscriptionUsage.FetchAsync(profile, profile.Usage?.Window ?? "session", _stop.Token);
            }
            else
            {
                ApiSpendUsage spend = _spend.TryGetValue(name, out ApiSpendUsage? s) ? s : _spend[name] = new ApiSpendUsage();
                decimal? budget = profile.Usage?.MonthlyBudget;
                reading = await Task.Run(() => spend.Compute(profile, budget, DateTimeOffset.Now), _stop.Token);
            }
        }
        catch (RateLimitedException ex)
        {
            // Keep the last reading and ask again later.
            interval = ex.RetryAfter is { } after && after > interval ? after : interval * 2;
            _nextFetch[name] = DateTimeOffset.Now + interval;
            _busy.Remove(name);
            return;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException or UnauthorizedAccessException)
        {
            reading = UsageReading.Error(ex is HttpRequestException or TaskCanceledException
                ? "Usage not available (no connection to api.anthropic.com)"
                : $"Usage not available ({ex.Message})");
        }
        finally
        {
            _busy.Remove(name);
        }

        _nextFetch[name] = DateTimeOffset.Now + interval;
        // A profile that got hidden (Work only) while this ran stays forgotten.
        if (!_profiles().Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
            return;
        // Keep showing the last good number through a short outage.
        if (reading.IsError && _readings.TryGetValue(name, out UsageReading? last) && !last.IsError && DateTimeOffset.Now - last.At < TimeSpan.FromMinutes(30))
            return;
        _readings[name] = reading;
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _timer.Dispose();
        _stop.Dispose();
    }
}
