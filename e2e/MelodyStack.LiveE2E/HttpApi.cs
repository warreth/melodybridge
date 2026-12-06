using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace MelodyStack.LiveE2E;

internal sealed record ApiResponse(HttpStatusCode Status, string Body, JsonNode? Json)
{
    public bool Ok => (int)Status is >= 200 and < 300;

    public override string ToString() => $"{(int)Status} {Body}";
}

/// <summary>Small JSON client with the one log line needed to debug a run.</summary>
internal sealed class HttpApi : IDisposable
{
    private readonly HttpClient _http;

    public HttpApi(string name, Uri baseUri, string? defaultHeader = null,
        string? defaultHeaderValue = null, TimeSpan? timeout = null)
    {
        Name = name;
        BaseUri = baseUri;
        _http = new HttpClient { Timeout = timeout ?? TimeSpan.FromMinutes(5) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "MelodyStack-LiveE2E/1.0");
        if (defaultHeader is not null && defaultHeaderValue is not null)
            _http.DefaultRequestHeaders.TryAddWithoutValidation(defaultHeader, defaultHeaderValue);
    }

    public string Name { get; }
    public Uri BaseUri { get; }

    public async Task<ApiResponse> SendAsync(
        HttpMethod method,
        string path,
        object? body = null,
        IEnumerable<KeyValuePair<string, string>>? headers = null,
        CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(method, new Uri(BaseUri, path));
        if (body is not null)
            request.Content = JsonContent.Create(body, options: E2E.Json);
        if (headers is not null)
            foreach (var (key, value) in headers)
                request.Headers.TryAddWithoutValidation(key, value);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct);
        }
        catch (Exception exception)
        {
            throw new HttpRequestException(
                $"{Name} {method} {path} failed: {exception.Message}", exception);
        }
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            JsonNode? json = null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                try { json = JsonNode.Parse(text); }
                catch (System.Text.Json.JsonException) { }
            }
            if (!response.IsSuccessStatusCode)
                E2E.Log($"{Name} {method} {path} -> {(int)response.StatusCode} {Trim(text)}");
            return new ApiResponse(response.StatusCode, text, json);
        }
    }

    public Task<ApiResponse> GetAsync(string path, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Get, path, ct: ct);

    public Task<ApiResponse> PostAsync(string path, object? body = null,
        CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, path, body, ct: ct);

    public Task<ApiResponse> PutAsync(string path, object? body = null,
        CancellationToken ct = default) =>
        SendAsync(HttpMethod.Put, path, body, ct: ct);

    public Task<ApiResponse> DeleteAsync(string path, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, path, ct: ct);

    public void Dispose() => _http.Dispose();

    private static string Trim(string text) =>
        text.Length <= 400 ? text : text[..400] + "...";
}
