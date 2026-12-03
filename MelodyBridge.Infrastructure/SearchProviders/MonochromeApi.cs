using MelodyBridge.Core;

namespace MelodyBridge.Infrastructure.SearchProviders;

/// <summary>
/// The Monochrome API host resolution shared by the provider and the
/// downloader. One setting, one manifest endpoint, one default, one trim
/// rule.
/// </summary>
public static class MonochromeApi
{
    public const string DefaultBaseUrl = "https://tracks.monochrome.st";
    public const string BaseUrlKey = "base_url";

    /// <summary>
    /// The configured API host, the signed manifest's host, or the official
    /// one. The user setting wins when it is set.
    /// </summary>
    public static async Task<string> BaseUrlAsync(
        IPluginConfig config,
        string pluginId,
        CancellationToken ct,
        IEndpointCatalog? endpoints = null)
    {
        var value = await EndpointResolver.ResolveAsync(
            config, endpoints, pluginId, BaseUrlKey, DefaultBaseUrl, ct);
        return string.IsNullOrWhiteSpace(value) ? DefaultBaseUrl : value.Trim().TrimEnd('/');
    }
}
