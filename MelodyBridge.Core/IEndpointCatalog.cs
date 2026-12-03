namespace MelodyBridge.Core;

/// <summary>
/// The remote endpoint manifest: community service URLs and API paths that
/// can change without a release. A missing plugin or key is normal and the
/// caller's built-in default stays in charge.
/// </summary>
public interface IEndpointCatalog
{
    /// <summary>
    /// The manifest value for one plugin endpoint, or <paramref name="fallback"/>
    /// when the manifest has no usable value. Values are absolute http(s)
    /// URLs or absolute paths.
    /// </summary>
    Task<string> ResolveAsync(
        string pluginId, string key, string fallback, CancellationToken ct = default);

    /// <summary>The last known state of the manifest, for diagnostics.</summary>
    EndpointManifestStatus Status { get; }

    /// <summary>Fetches and verifies the manifest now. Never throws.</summary>
    Task<EndpointRefreshResult> RefreshAsync(CancellationToken ct = default);
}

/// <summary>Where the endpoint values in memory came from.</summary>
public enum EndpointManifestSource
{
    /// <summary>No manifest loaded; every plugin uses its built-in defaults.</summary>
    Bundled,
    /// <summary>The last verified manifest stored in the database.</summary>
    Cache,
    /// <summary>A freshly fetched and verified manifest.</summary>
    Remote,
}

/// <summary>Manifest state shown on the Plugins page.</summary>
public sealed record EndpointManifestStatus(
    EndpointManifestSource Source,
    DateTimeOffset? UpdatedAt,
    DateTimeOffset? LastCheckedAt,
    string? LastError,
    int PluginCount);

/// <summary>The outcome of one refresh attempt.</summary>
public sealed record EndpointRefreshResult(bool Changed, string? Error);

/// <summary>
/// Resolves an endpoint with the app's precedence: a user setting wins,
/// then the signed manifest, then the built-in default. Callers with their
/// own settings storage (the Spotify account store, for example) can pass
/// a null <paramref name="config"/> and check their setting first.
/// </summary>
public static class EndpointResolver
{
    public static async Task<string> ResolveAsync(
        IPluginConfig? config,
        IEndpointCatalog? catalog,
        string pluginId,
        string key,
        string fallback,
        CancellationToken ct = default)
    {
        if (config is not null)
        {
            var configured = (await config.GetAsync(pluginId, key, ct)).Trim();
            if (configured.Length > 0) return configured;
        }

        return catalog is null
            ? fallback
            : await catalog.ResolveAsync(pluginId, key, fallback, ct);
    }
}
