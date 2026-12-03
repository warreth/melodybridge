using System.Net;
using System.Text;
using System.Text.Json;
using Json5Core;
using MelodyBridge.Core;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.SearchProviders;

/// <summary>
/// The lucida.to transport shared by the search provider and the
/// downloader: the challenge solver, the challenge-aware send with one
/// credential refresh, and the page-data markers every caller parses.
/// The session also owns the availability verdict, so a search that hits a
/// challenge nobody can solve marks the plugin unavailable for the card and
/// the waterfall, not just for that one query.
/// </summary>
public sealed class LucidaSession
{
    public const string DefaultBaseUrl = "https://lucida.to";
    public const string BaseUrl = DefaultBaseUrl;
    public const string DefaultServerDomain = "lucida.to";
    public const string DefaultStatsPath = "/api/stats";
    public const string BaseUrlKey = "base_url";
    public const string ServerDomainKey = "server_domain";
    public const string StatsPathKey = "stats_path";

    /// <summary>
    /// A service counts as usable only when at least one account has a real
    /// history and a success rate at or above this. Lucida exposes an
    /// exhausted or blocked account as 0%; a low but non-zero rate is still
    /// worth a try because the waterfall can fall back.
    /// </summary>
    private const double MinimumServiceSuccessRate = 0.25;

    private static readonly TimeSpan ServiceStatsTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ServiceStatsFailureTtl = TimeSpan.FromMinutes(1);

    // Page-data blob markers: the search page embeds a JSON array whose first
    // element is {"type":"data","data":...} and ends before ,"uses":{"url":1}}];
    public const string PdStart = ",{\"type\":\"data\",\"data\":";
    public const string PdEnd = ",\"uses\":{\"url\":1}}];";

    // SvelteKit's devalue output is JSON with trailing commas on some
    // releases. A comment or a trailing comma must not disable parsing.
    public static readonly JsonDocumentOptions JsonOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    private readonly HttpClient _http;
    private readonly IChallengeSolver _solver;
    private readonly IPluginConfig? _config;
    private readonly IEndpointCatalog? _endpoints;
    private readonly ILogger<LucidaSession> _logger;
    private readonly SemaphoreSlim _serviceHealthGate = new(1, 1);
    private ServiceHealth? _serviceHealth;

    public LucidaSession(
        HttpClient http,
        IChallengeSolver solver,
        ILogger<LucidaSession> logger,
        IPluginConfig? config = null,
        IEndpointCatalog? endpoints = null)
    {
        _http = http;
        _solver = solver;
        _logger = logger;
        _config = config;
        _endpoints = endpoints;
    }

    public HttpClient Http => _http;

    /// <summary>The host the next request must use.</summary>
    public string CurrentBaseUrl { get; private set; } = DefaultBaseUrl;

    /// <summary>The wildcard worker domain Lucida hands back after a load.</summary>
    public string CurrentServerDomain { get; private set; } = DefaultServerDomain;

    /// <summary>The JSON health endpoint behind lucida.to/stats.</summary>
    public string CurrentStatsPath { get; private set; } = DefaultStatsPath;

    /// <summary>Resolves the user setting, the manifest and the built-in host.</summary>
    public async Task<string> BaseUrlAsync(CancellationToken ct = default)
    {
        var baseUrl = await EndpointResolver.ResolveAsync(
            _config, _endpoints, "lucida", BaseUrlKey, DefaultBaseUrl, ct);
        var serverDomain = await EndpointResolver.ResolveAsync(
            _config, _endpoints, "lucida", ServerDomainKey, DefaultServerDomain, ct);
        var statsPath = await EndpointResolver.ResolveAsync(
            _config, _endpoints, "lucida", StatsPathKey, DefaultStatsPath, ct);

        CurrentBaseUrl = string.IsNullOrWhiteSpace(baseUrl)
            ? DefaultBaseUrl
            : baseUrl.Trim().TrimEnd('/');
        CurrentServerDomain = string.IsNullOrWhiteSpace(serverDomain)
            ? DefaultServerDomain
            : serverDomain.Trim().Trim('/');
        CurrentStatsPath = NormalizePath(statsPath);
        return CurrentBaseUrl;
    }

    private static string NormalizePath(string value)
    {
        var trimmed = value.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return uri.AbsolutePath;
        return trimmed.StartsWith('/') ? trimmed : "/" + trimmed;
    }

    public string? LastUnavailableReason { get; private set; }

    public void SetUnavailable(string? reason) => LastUnavailableReason = reason;

    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        // Without a solver every request hits the challenge page and fails;
        // being honest about it keeps the waterfall clean. The solver in
        // turn checks its endpoint health, so a wrong explicit URL cannot
        // present this plugin as ready.
        var solverReady = await _solver.IsAvailableAsync(ct);
        SetUnavailable(solverReady
            ? null
            : "A working FlareSolverr is required (see Settings > Network)");
        return solverReady;
    }

    /// <summary>One challenge solve up front; the solver caches the clearance.</summary>
    public async Task<CloudflareCredentials?> SolveAsync(CancellationToken ct = default)
    {
        await BaseUrlAsync(ct);
        return await _solver.SolveAsync(CurrentBaseUrl, ct);
    }

    /// <summary>
    /// The services Lucida itself reports as usable right now. Returns null
    /// when the stats endpoint cannot be read, so callers keep their normal
    /// behavior instead of blocking every source on a stats outage.
    /// </summary>
    public async Task<IReadOnlySet<string>?> WorkingServicesAsync(CancellationToken ct = default)
    {
        var cached = _serviceHealth;
        if (cached is not null && cached.ExpiresAt > DateTimeOffset.UtcNow)
            return cached.Known ? cached.Working : null;

        await _serviceHealthGate.WaitAsync(ct);
        try
        {
            cached = _serviceHealth;
            if (cached is not null && cached.ExpiresAt > DateTimeOffset.UtcNow)
                return cached.Known ? cached.Working : null;

            try
            {
                var credentials = await SolveAsync(ct);
                if (credentials is null)
                {
                    CacheUnknown();
                    return null;
                }

                using var request = new HttpRequestMessage(
                    HttpMethod.Get, CurrentBaseUrl + CurrentStatsPath);
                request.Headers.UserAgent.ParseAdd(credentials.UserAgent);
                request.Headers.AcceptLanguage.ParseAdd("en-US,en;q=0.8");
                if (!string.IsNullOrWhiteSpace(credentials.CookieHeader))
                    request.Headers.Add("Cookie", credentials.CookieHeader);

                var reply = await SendWithRefreshAsync(request, credentials, ct);
                if (!reply.Ok || string.IsNullOrWhiteSpace(reply.Body))
                {
                    _logger.LogDebug(
                        "Lucida stats answered HTTP {Status}; keeping every service available",
                        reply.Status);
                    CacheUnknown();
                    return null;
                }

                var working = ParseWorkingServices(reply.Body);
                if (working is null)
                {
                    _logger.LogDebug("Lucida stats did not have the expected account table");
                    CacheUnknown();
                    return null;
                }

                _serviceHealth = new ServiceHealth(
                    working, true, DateTimeOffset.UtcNow.Add(ServiceStatsTtl));
                return working;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Lucida service stats could not be read");
                CacheUnknown();
                return null;
            }
        }
        finally
        {
            _serviceHealthGate.Release();
        }
    }

    private void CacheUnknown()
        => _serviceHealth = new ServiceHealth(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            false,
            DateTimeOffset.UtcNow.Add(ServiceStatsFailureTtl));

    /// <summary>
    /// Reads <c>all.accounts</c> from the stats JSON. A service is usable
    /// when at least one account has a real history and at least a quarter
    /// of its attempts succeeded. Lucida lists an exhausted account as 0%.
    /// </summary>
    internal static IReadOnlySet<string>? ParseWorkingServices(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("all", out var all)
                || all.ValueKind != JsonValueKind.Object
                || !all.TryGetProperty("accounts", out var accounts)
                || accounts.ValueKind != JsonValueKind.Object)
                return null;

            var working = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var service in accounts.EnumerateObject())
            {
                if (service.Value.ValueKind != JsonValueKind.Object) continue;

                foreach (var account in service.Value.EnumerateObject())
                {
                    if (account.Value.ValueKind != JsonValueKind.Object) continue;
                    if (!account.Value.TryGetProperty("total", out var totalElement)
                        || !totalElement.TryGetInt64(out var total)
                        || total <= 0)
                        continue;

                    var percent = account.Value.TryGetProperty("percent", out var percentElement)
                                  && percentElement.ValueKind == JsonValueKind.Number
                                  && percentElement.TryGetDouble(out var parsed)
                        ? parsed
                        : 0;
                    if (percent >= MinimumServiceSuccessRate)
                    {
                        working.Add(service.Name);
                        break;
                    }
                }
            }

            return working;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record ServiceHealth(
        IReadOnlySet<string> Working, bool Known, DateTimeOffset ExpiresAt);

    public sealed record Reply(bool Ok, int Status, string? Body);

    /// <summary>
    /// Sends a request and, on a 401/403/429 challenge, asks the solver for
    /// fresh credentials and tries exactly once more (the browser-refresh
    /// pattern from lucida's own client). Other statuses come back as a
    /// reply so the caller can report the body instead of a generic miss.
    /// </summary>
    public async Task<Reply> SendWithRefreshAsync(
        HttpRequestMessage request, CloudflareCredentials credentials, CancellationToken ct,
        string? bodySnapshot = null)
    {
        using var response = await _http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (response.IsSuccessStatusCode)
            return new Reply(true, (int)response.StatusCode, body);

        if (!IsChallengeStatus(response.StatusCode))
            return new Reply(false, (int)response.StatusCode, body);

        var fresh = await _solver.SolveFreshAsync(CurrentBaseUrl, ct);
        if (fresh is null) return new Reply(false, (int)response.StatusCode, body);

        using var retry = await _http.SendAsync(Clone(request, fresh, bodySnapshot), ct);
        var retryBody = await retry.Content.ReadAsStringAsync(ct);
        return new Reply(retry.IsSuccessStatusCode, (int)retry.StatusCode, retryBody);
    }

    private static bool IsChallengeStatus(HttpStatusCode status)
        => status is HttpStatusCode.Unauthorized
            or HttpStatusCode.Forbidden
            or HttpStatusCode.TooManyRequests;

    private static HttpRequestMessage Clone(
        HttpRequestMessage original, CloudflareCredentials credentials,
        string? bodySnapshot)
    {
        // The first send disposes the original content (default
        // CompletionOption buffers then releases it), so aliasing it in
        // the retry throws ObjectDisposedException. The body snapshot is
        // captured at request construction and rebuilt here instead.
        var clone = new HttpRequestMessage(original.Method, original.RequestUri);
        if (bodySnapshot is not null)
            clone.Content = new StringContent(bodySnapshot, Encoding.UTF8, "application/json");
        clone.Headers.UserAgent.ParseAdd(credentials.UserAgent);
        clone.Headers.AcceptLanguage.ParseAdd("en-US,en;q=0.8");
        if (!string.IsNullOrWhiteSpace(credentials.CookieHeader))
            clone.Headers.Add("Cookie", credentials.CookieHeader);
        return clone;
    }

    /// <summary>
    /// Parses the SvelteKit page-data blob. The site serializes it as JSON5:
    /// unquoted keys, single-quoted strings and trailing commas. A strict
    /// JSON reader rejects every real page, which looked exactly like a page
    /// with no token.
    /// </summary>
    public static JsonDocument ParsePageData(string blob)
    {
        var value = Json5.ToObject<Dictionary<string, object>>(blob)
            ?? throw new InvalidDataException("lucida page data is empty");
        return JsonDocument.Parse(JsonSerializer.Serialize(value));
    }

    /// <summary>Reads a string property from a JSON body, or null.</summary>
    public static string? ReadString(string json, string property)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, JsonOptions);
            return doc.RootElement.TryGetProperty(property, out var value)
                && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The text between two markers, or null when either is missing.</summary>
    public static string? Between(string s, string start, string end)
    {
        var from = s.IndexOf(start, StringComparison.Ordinal);
        if (from < 0) return null;
        from += start.Length;
        var to = s.IndexOf(end, from, StringComparison.Ordinal);
        return to < 0 ? null : s[from..to];
    }
}
