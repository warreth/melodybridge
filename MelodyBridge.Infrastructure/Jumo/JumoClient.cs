using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Jumo;

/// <summary>
/// Protocol client for the Jumo-DL backend (jumo-dl.pages.dev), which
/// serves Qobuz catalog and stream descriptors without an account. The
/// service guards its API with request-context headers (session, nonce,
/// sequence, an interaction payload) and encrypts the sensitive responses
/// with an ephemeral ECDH P-256 exchange, HKDF-SHA256 and AES-GCM; search
/// and descriptor responses arrive gzip-compressed inside the encryption.
/// This client reproduces exactly what the site's own bundle sends.
///
/// The heavy bytes (the audio segments) do not come from this backend:
/// the descriptor carries a signed Qobuz CDN template that the caller
/// fetches directly.
/// </summary>
public sealed class JumoClient
{
    public const string Origin = "https://jumo-dl.pages.dev";

    // The service rotates these opaque paths between releases. The signed
    // endpoint manifest can replace them without shipping a new app; these
    // values are the bootstrap defaults and the offline fallback.
    public const string SearchPath = "/vsyhquegcdmjivbfyqnl";
    public const string FetchPath = "/ozkawvklxavyyqcr";
    public const string AlbumPath = "/snfqdjymywipitfjz";
    public const string RegionsPath = "/vdbptqeyrubtfxv";
    public const string DownloadPath = "/oaubdfwhkbnftlgn";
    public const string ImagePath = "/litdsrxzvcni";
    public const string LyricsPath = "/ginlixbomkheyoyss";
    public const string TokenPath = "/rpimbnvfldagaq";

    /// <summary>The endpoints a session resolved for this call.</summary>
    public sealed record Endpoints(
        string BaseUrl,
        string SearchPath,
        string FetchPath,
        string AlbumPath,
        string RegionsPath);

    private string _searchPath = SearchPath;
    private string _fetchPath = FetchPath;

    /// <summary>
    /// Points the request-context headers at the paths the caller is about
    /// to use. Only search and fetch carry the public key and gzip hint, so
    /// a manifest change must reach this method before the first request.
    /// </summary>
    internal void UseEndpoints(Endpoints endpoints)
    {
        _searchPath = endpoints.SearchPath;
        _fetchPath = endpoints.FetchPath;
    }

    private const int MaxAttempts = 6;
    private const int MinRetrySeconds = 1;
    private const int MaxRetrySeconds = 20;

    /// <summary>
    /// The service rejects an interaction whose page is younger than a few
    /// seconds (live-probed: 2s is refused, 30s accepted). The client
    /// reports at least this page age so a freshly launched app is not
    /// indistinguishable from a script with no page.
    /// </summary>
    private const int MinInteractionPageAgeMs = 30_000;

    /// <summary>Status plus decoded body of one API call.</summary>
    public sealed record ApiResponse(int Status, string Body);

    private readonly HttpClient _http;
    private readonly ILogger _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _retryDelay;
    private readonly ECDiffieHellman _ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    private readonly object _ecdhLock = new();
    private readonly string _session = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    private readonly long _bootedAt = Environment.TickCount64;
    private int _sequence;
    private string? _publicKey;

    public JumoClient(HttpClient http, ILogger logger)
        : this(http, logger, Task.Delay)
    {
    }

    /// <summary>
    /// Test seam: replaces the real wait between retries so a persistent
    /// failure test does not wait out the production backoff. Production
    /// code uses the public constructor and waits for real.
    /// </summary>
    internal JumoClient(HttpClient http, ILogger logger, Func<TimeSpan, CancellationToken, Task> retryDelay)
    {
        _http = http;
        _logger = logger;
        _retryDelay = retryDelay ?? throw new ArgumentNullException(nameof(retryDelay));
    }

    /// <summary>
    /// GET through the guarded API with decoding, throttle retries
    /// (429 and 503) and transient gateway retries (502 and 504).
    /// </summary>
    public Task<ApiResponse> ApiGetAsync(string url, CancellationToken ct)
        => SendAsync(url, ct);

    /// <summary>
    /// Plain download without the API guard, for the signed Qobuz CDN
    /// URLs the descriptor hands out. These are absolute URLs to another
    /// host and take no Jumo headers.
    /// </summary>
    public async Task<byte[]> DownloadBytesAsync(string url, CancellationToken ct)
    {
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        return bytes;
    }

    private async Task<ApiResponse> SendAsync(string url, CancellationToken ct)
    {
        var uri = new Uri(url, UriKind.Absolute);
        var pathname = uri.AbsolutePath;

        for (var attempt = 0; ; attempt++)
        {
            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
            var sequence = Interlocked.Increment(ref _sequence);

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            AddContextHeaders(request, pathname, nonce, sequence);

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var raw = await response.Content.ReadAsByteArrayAsync(ct);

            // Throttle responses (429, 503) arrive encrypted like every
            // other payload when they carry a body; the Retry-After header
            // stays plain.
            if ((int)response.StatusCode is 429 or 503 && raw.Length > 0)
            {
                try
                {
                    raw = DecodePayload(response, raw, uri.AbsoluteUri, nonce);
                }
                catch (Exception ex)
                {
                    // A throttled response still hit the limiter: its body is
                    // only useful for messages, and an undecodable one is not
                    // worth failing the retry over.
                    _logger.LogDebug(ex, "Jumo retry response could not be decoded");
                    raw = Array.Empty<byte>();
                }
            }
            else if (raw.Length > 0 && response.Headers.TryGetValues("X-Jumo-Payload", out var payloadFlag)
                     && payloadFlag.FirstOrDefault() == "1")
            {
                raw = DecodePayload(response, raw, uri.AbsoluteUri, nonce);
            }

            // Retry throttling (429, 503) and transient gateway failures
            // (502, 504) with the same bounded backoff. Gateway bodies are
            // plain error pages, not encrypted throttle payloads, so the
            // decode branch above stays limited to 429 and 503. Client
            // errors (4xx other than 429) are never retried.
            if ((int)response.StatusCode is 429 or 502 or 503 or 504 && attempt < MaxAttempts - 1)
            {
                // Use the announced wait when there is one. A bare 503 or
                // gateway failure has no Retry-After, so back off
                // exponentially instead: one second is far too short for a
                // busy limiter or a recovering gateway.
                var retryAfter = (int?)response.Headers.RetryAfter?.Delta?.TotalSeconds;
                var waitSeconds = retryAfter ?? Math.Min(MaxRetrySeconds, 1 << attempt);
                var wait = TimeSpan.FromSeconds(Math.Clamp(waitSeconds, MinRetrySeconds, MaxRetrySeconds));
                _logger.LogDebug("Jumo returned {Status}, waiting {Seconds:0}s before retry {Attempt}",
                    (int)response.StatusCode, wait.TotalSeconds, attempt + 1);
                await _retryDelay(wait, ct);
                continue;
            }

            var body = raw.Length == 0 ? string.Empty : Encoding.UTF8.GetString(raw);
            return new ApiResponse((int)response.StatusCode, body);
        }
    }

    /// <summary>The service refuses requests without a browser-like User-Agent (live-probed).</summary>
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/149.0.0.0 Safari/537.36";

    /// <summary>
    /// Adds the request-context headers the site sends. The public key and
    /// the gzip hint go only to the search and descriptor endpoints, the
    /// two that answer with an encrypted, compressed payload.
    /// </summary>
    private void AddContextHeaders(HttpRequestMessage request, string pathname, string nonce, int sequence)
    {
        request.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
        request.Headers.TryAddWithoutValidation("X-Jumo-Client", "browser");
        request.Headers.TryAddWithoutValidation("X-Jumo-Session", _session);
        request.Headers.TryAddWithoutValidation("X-Jumo-Request-Nonce", nonce);
        request.Headers.TryAddWithoutValidation("X-Jumo-Sequence", sequence.ToString(CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation("X-Jumo-Interaction", InteractionHeader(nonce, pathname));

        if (string.Equals(pathname, _searchPath, StringComparison.Ordinal)
            || string.Equals(pathname, _fetchPath, StringComparison.Ordinal))
        {
            request.Headers.TryAddWithoutValidation("X-Jumo-Public-Key", PublicKey());
            if (string.Equals(pathname, _searchPath, StringComparison.Ordinal))
                request.Headers.TryAddWithoutValidation("X-Jumo-Accept-Encoding", "gzip");
        }
    }

    /// <summary>
    /// The interaction header: the site's per-request "human context"
    /// record, base64url of a JSON object. The field set and order match
    /// what the bundle serializes.
    /// </summary>
    private string InteractionHeader(string nonce, string pathname)
    {
        var pageAge = Math.Max(MinInteractionPageAgeMs, Environment.TickCount64 - _bootedAt);
        var json = string.Create(CultureInfo.InvariantCulture,
            $"{{\"v\":1,\"nonce\":\"{nonce}\",\"method\":\"GET\",\"path\":\"{pathname}\",\"pageAgeMs\":{pageAge},\"lastInputAgeMs\":null,\"pointer\":0,\"key\":0,\"scroll\":0,\"touch\":0,\"focused\":true,\"visibility\":\"visible\",\"botSignals\":[]}}");
        return Base64Url(Encoding.UTF8.GetBytes(json));
    }

    /// <summary>Our ephemeral ECDH public key: raw P-256 point, base64url.</summary>
    private string PublicKey()
    {
        if (_publicKey is not null) return _publicKey;
        lock (_ecdhLock)
        {
            var parameters = _ecdh.ExportParameters(false);
            var raw = new byte[65];
            raw[0] = 0x04;
            parameters.Q.X!.CopyTo(raw, 1);
            parameters.Q.Y!.CopyTo(raw, 33);
            _publicKey = Base64Url(raw);
            return _publicKey;
        }
    }

    /// <summary>
    /// Decrypts one payload: ECDH shared secret, HKDF-SHA256 (salt
    /// "jumo-response-v1", info "fetch-json"), AES-GCM with the first
    /// twelve bytes as the nonce, the request URL and nonce as additional
    /// data, then gunzip when the response says so.
    /// </summary>
    private byte[] DecodePayload(HttpResponseMessage response, byte[] body, string href, string nonce)
    {
        var serverKey = response.Headers.TryGetValues("X-Jumo-Public-Key", out var values)
            ? values.FirstOrDefault()
            : null;
        if (string.IsNullOrEmpty(serverKey))
            throw new InvalidDataException("Jumo response is marked encrypted but carries no public key");

        var raw = Base64UrlDecode(serverKey);
        if (raw.Length != 65 || raw[0] != 0x04)
            throw new InvalidDataException("Jumo server public key has an unexpected shape");

        var parameters = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = raw[1..33], Y = raw[33..65] },
        };
        using var serverEcdh = ECDiffieHellman.Create(parameters);

        byte[] secret;
        lock (_ecdhLock)
        {
            secret = _ecdh.DeriveRawSecretAgreement(serverEcdh.PublicKey);
        }

        var key = HKDF.DeriveKey(
            HashAlgorithmName.SHA256, secret, 32,
            salt: Encoding.ASCII.GetBytes("jumo-response-v1"),
            info: Encoding.ASCII.GetBytes("fetch-json"));

        if (body.Length < 12 + 16)
            throw new InvalidDataException("Jumo encrypted payload is too short");

        var plain = new byte[body.Length - 12 - 16];
        using (var gcm = new AesGcm(key, 16))
        {
            gcm.Decrypt(
                body.AsSpan(0, 12),
                body.AsSpan(12, body.Length - 28),
                body.AsSpan(body.Length - 16, 16),
                plain,
                Encoding.UTF8.GetBytes(href + "\n" + nonce));
        }

        if (response.Headers.TryGetValues("X-Jumo-Encoding", out var encoding) &&
            encoding.FirstOrDefault() == "gzip")
        {
            using var input = new MemoryStream(plain);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            gzip.CopyTo(output);
            plain = output.ToArray();
        }

        return plain;
    }

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded = (padded.Length % 4) switch
        {
            2 => padded + "==",
            3 => padded + "=",
            _ => padded,
        };
        return Convert.FromBase64String(padded);
    }
}
