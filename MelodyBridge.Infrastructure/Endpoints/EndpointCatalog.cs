using System.Globalization;
using System.Text;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Endpoints;

/// <summary>
/// The live endpoint catalog: a signed manifest fetched from the
/// repository, verified against an embedded public key, persisted as the
/// last known good copy, and queried per plugin endpoint. No manifest, a
/// bad signature or an unreachable host all leave the previous values and
/// the callers' defaults in place.
/// </summary>
public sealed class EndpointCatalog : IEndpointCatalog
{
    /// <summary>
    /// The signed manifest on the repository's main branch. The payload is
    /// signed, so serving it from a CDN or a mirror is safe.
    /// </summary>
    public const string ManifestUrl =
        "https://raw.githubusercontent.com/warreth/melodybridge/main/endpoints/endpoints.signed.json";

    private const string SettingProvider = "endpoints";
    private const string SignedKey = "signed_manifest";
    private const string CheckedKey = "checked_at";
    private const string ETagKey = "etag";

    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly ILogger<EndpointCatalog> _logger;
    private readonly string _publicKeyBase64;

    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly object _statusLock = new();

    private volatile Snapshot _snapshot = Snapshot.Empty;
    private bool _loaded;
    private string? _signedJson;
    private string? _etag;
    private EndpointManifestStatus _status = new(
        EndpointManifestSource.Bundled, null, null, null, 0);

    public EndpointCatalog(
        HttpClient http,
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        ILogger<EndpointCatalog> logger)
        : this(http, dbFactory, logger, EndpointManifestVerifier.PublicKeyBase64)
    {
    }

    /// <summary>
    /// Test seam: verify with another key so a test does not need the
    /// repository's signing secret.
    /// </summary>
    internal EndpointCatalog(
        HttpClient http,
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        ILogger<EndpointCatalog> logger,
        string publicKeyBase64)
    {
        _http = http;
        _dbFactory = dbFactory;
        _logger = logger;
        _publicKeyBase64 = publicKeyBase64;
    }

    public EndpointManifestStatus Status
    {
        get
        {
            lock (_statusLock) return _status;
        }
    }

    public async Task<string> ResolveAsync(
        string pluginId, string key, string fallback, CancellationToken ct = default)
    {
        await EnsureLoadedAsync(ct);

        var snapshot = _snapshot;
        if (snapshot.Plugins.TryGetValue(pluginId, out var endpoints)
            && endpoints.TryGetValue(key, out var value))
        {
            if (IsUsable(value, key)) return value;

            _logger.LogWarning(
                "Endpoint manifest value for {Plugin}/{Key} is not a URL or path; using the default",
                pluginId, key);
        }

        return fallback;
    }

    /// <summary>Loads the last verified manifest from the database once.</summary>
    private async Task EnsureLoadedAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _loaded)) return;

        await _loadGate.WaitAsync(ct);
        try
        {
            if (Volatile.Read(ref _loaded)) return;

            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(ct);
                var rows = await db.DownloaderSettings.AsNoTracking()
                    .Where(s => s.ProviderId == SettingProvider
                                && (s.Key == SignedKey || s.Key == CheckedKey || s.Key == ETagKey))
                    .ToDictionaryAsync(s => s.Key, s => s.Value, ct);

                _etag = rows.GetValueOrDefault(ETagKey);
                var checkedAt = ParseTimestamp(rows.GetValueOrDefault(CheckedKey));

                var signed = rows.GetValueOrDefault(SignedKey);
                if (!string.IsNullOrWhiteSpace(signed))
                {
                    var bytes = Encoding.UTF8.GetBytes(signed);
                    if (EndpointManifestVerifier.TryVerify(bytes, _publicKeyBase64, out var manifest, out var error)
                        && manifest is not null)
                    {
                        _signedJson = signed;
                        _snapshot = new Snapshot(manifest.Plugins);
                        SetStatus(new EndpointManifestStatus(
                            EndpointManifestSource.Cache,
                            manifest.Updated,
                            checkedAt,
                            null,
                            manifest.Plugins.Count));
                    }
                    else
                    {
                        _logger.LogWarning(
                            "Cached endpoint manifest ignored: {Error}", error);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not read the cached endpoint manifest");
            }

            // A failed read is not worth retrying on every plugin call; the
            // app keeps working on its built-in defaults until a refresh.
            Volatile.Write(ref _loaded, true);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    public async Task<EndpointRefreshResult> RefreshAsync(CancellationToken ct = default)
    {
        try
        {
            await EnsureLoadedAsync(ct);
            await _refreshGate.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return new EndpointRefreshResult(false, null);
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(FetchTimeout);

            using var request = new HttpRequestMessage(HttpMethod.Get, ManifestUrl);
            request.Headers.UserAgent.ParseAdd(
                "MelodyBridge/1.0 (+https://melodybridge.app)");
            if (!string.IsNullOrWhiteSpace(_etag))
                request.Headers.TryAddWithoutValidation("If-None-Match", _etag);

            using var response = await _http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

            if (response.StatusCode == System.Net.HttpStatusCode.NotModified)
            {
                var checkedAt = DateTimeOffset.UtcNow;
                await SaveCheckedAsync(checkedAt, _etag, ct);
                SetStatus(Status with { LastCheckedAt = checkedAt, LastError = null });
                return new EndpointRefreshResult(false, null);
            }

            if (!response.IsSuccessStatusCode)
            {
                var error = $"the endpoint manifest answered HTTP {(int)response.StatusCode}";
                SetStatus(Status with { LastCheckedAt = DateTimeOffset.UtcNow, LastError = error });
                return new EndpointRefreshResult(false, error);
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            var signed = Encoding.UTF8.GetString(bytes);
            if (!EndpointManifestVerifier.TryVerify(bytes, _publicKeyBase64, out var manifest, out var verifyError)
                || manifest is null)
            {
                // A bad signature is a hard no: keep the last known good
                // values instead of letting an altered file redirect requests.
                SetStatus(Status with
                {
                    LastCheckedAt = DateTimeOffset.UtcNow,
                    LastError = verifyError ?? "the endpoint manifest could not be verified",
                });
                _logger.LogWarning("Endpoint manifest rejected: {Error}", verifyError);
                return new EndpointRefreshResult(false, verifyError);
            }

            var checkedNow = DateTimeOffset.UtcNow;
            var etag = response.Headers.ETag?.ToString();
            var changed = !string.Equals(_signedJson, signed, StringComparison.Ordinal);

            _signedJson = signed;
            _etag = etag;
            _snapshot = new Snapshot(manifest.Plugins);
            SetStatus(new EndpointManifestStatus(
                EndpointManifestSource.Remote,
                manifest.Updated,
                checkedNow,
                null,
                manifest.Plugins.Count));

            await SaveManifestAsync(signed, checkedNow, etag, ct);
            if (changed)
                _logger.LogInformation(
                    "Endpoint manifest updated ({Plugins} plugins, dated {Updated})",
                    manifest.Plugins.Count, manifest.Updated);

            return new EndpointRefreshResult(changed, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new EndpointRefreshResult(false, null);
        }
        catch (Exception ex)
        {
            var error = ex is OperationCanceledException
                ? "the endpoint manifest request timed out"
                : ex.Message;
            SetStatus(Status with { LastCheckedAt = DateTimeOffset.UtcNow, LastError = error });
            _logger.LogWarning(ex, "Endpoint manifest refresh failed");
            return new EndpointRefreshResult(false, error);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private void SetStatus(EndpointManifestStatus status)
    {
        lock (_statusLock) _status = status;
    }

    private async Task SaveManifestAsync(
        string signed, DateTimeOffset checkedAt, string? etag, CancellationToken ct)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            await UpsertAsync(db, SignedKey, signed, ct);
            await UpsertAsync(db, CheckedKey, checkedAt.ToString("O", CultureInfo.InvariantCulture), ct);
            await UpsertAsync(db, ETagKey, etag ?? "", ct);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A cache write must never undo a verified refresh: the values
            // are already live in memory and the next successful fetch
            // writes them again.
            _logger.LogWarning(ex, "Could not persist the endpoint manifest");
        }
    }

    private async Task SaveCheckedAsync(
        DateTimeOffset checkedAt, string? etag, CancellationToken ct)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            await UpsertAsync(db, CheckedKey, checkedAt.ToString("O", CultureInfo.InvariantCulture), ct);
            await UpsertAsync(db, ETagKey, etag ?? "", ct);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not store the endpoint manifest check time");
        }
    }

    private static async Task UpsertAsync(
        MelodyBridgeDbContext db, string key, string value, CancellationToken ct)
    {
        var row = await db.DownloaderSettings
            .FirstOrDefaultAsync(s => s.ProviderId == SettingProvider && s.Key == key, ct);
        var stored = value ?? "";
        if (row is null)
        {
            db.DownloaderSettings.Add(new DownloaderSettingEntity
            {
                ProviderId = SettingProvider,
                Key = key,
                Value = stored,
            });
        }
        else
        {
            row.Value = stored;
        }
    }

    private static DateTimeOffset? ParseTimestamp(string? value)
        => DateTimeOffset.TryParse(
            value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;

    /// <summary>
    /// A manifest may carry an absolute URL or an absolute path, never a
    /// scheme-relative or non-http URL. Plain host names are allowed for
    /// keys such as a worker server domain.
    /// </summary>
    internal static bool IsUsable(string value, string key)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;

        if (value.StartsWith('/') && !value.StartsWith("//", StringComparison.Ordinal))
            return true;

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
            return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;

        // A domain such as "lucida.to" is only meaningful for a key that
        // is not itself a URL or a path.
        if (key.Contains("url", StringComparison.OrdinalIgnoreCase)
            || key.Contains("path", StringComparison.OrdinalIgnoreCase)
            || key.Equals("base_url", StringComparison.OrdinalIgnoreCase))
            return false;

        return value.All(c => char.IsLetterOrDigit(c) || c is '.' or '-');
    }

    private sealed record Snapshot(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Plugins)
    {
        public static readonly Snapshot Empty = new(
            new Dictionary<string, IReadOnlyDictionary<string, string>>(
                StringComparer.OrdinalIgnoreCase));
    }
}
