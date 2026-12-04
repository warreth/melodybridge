using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.MediaServers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>A default connection as an external tool reads and writes it.</summary>
public sealed class DefaultConnectionRequest
{
    [System.Text.Json.Serialization.JsonPropertyName("id")]
    public string? Id { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("name")]
    public string? Name { get; set; }
    /// <summary>jellyfin, subsonic or plex.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("kind")]
    public string? Kind { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("url")]
    public string? Url { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("username")]
    public string? Username { get; set; }
    /// <summary>The API key (Jellyfin/Plex) or password (Subsonic).</summary>
    [System.Text.Json.Serialization.JsonPropertyName("api_key")]
    public string? ApiKey { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("token")]
    public string? Token { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("user_id")]
    public string? UserId { get; set; }
    /// <summary>Folder for the managed Jellyfin library; a sensible default
    /// below the music path is created when it is omitted.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("library_path")]
    public string? LibraryPath { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("library_path_in_server")]
    public string? LibraryPathInServer { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("allow_copies")]
    public bool AllowCopies { get; set; }
    /// <summary>False makes POST a read-only "create if missing".</summary>
    [System.Text.Json.Serialization.JsonPropertyName("update_existing")]
    public bool UpdateExisting { get; set; }
}

/// <summary>What GET and POST /connections/default answer.</summary>
public sealed record DefaultConnectionView(
    string Id,
    string Name,
    string Kind,
    string Url,
    string? Username,
    string ApiKey,
    string? UserId,
    bool HasManagedLibrary,
    string? LibraryPath,
    string? Warning);

/// <summary>
/// The app-default media connection behind the v1 API: resolve the one
/// profile a trusted tool may take over, and save a connection including
/// the managed Jellyfin library setup.
/// </summary>
public sealed class DefaultConnectionService
{
    private readonly MediaServerProfileStore _profiles;
    private readonly DownloadsPlaylistService _downloads;
    private readonly ArchiveProfileStore _archiveProfiles;
    private readonly JellyfinLibraryService _jellyfinLibrary;
    private readonly SettingsStore _settings;
    private readonly ILogger<DefaultConnectionService> _logger;
    private readonly LikedPlaylistService? _liked;

    public DefaultConnectionService(
        MediaServerProfileStore profiles,
        DownloadsPlaylistService downloads,
        ArchiveProfileStore archiveProfiles,
        JellyfinLibraryService jellyfinLibrary,
        SettingsStore settings,
        ILogger<DefaultConnectionService> logger,
        LikedPlaylistService? liked = null)
    {
        _profiles = profiles;
        _downloads = downloads;
        _archiveProfiles = archiveProfiles;
        _jellyfinLibrary = jellyfinLibrary;
        _settings = settings;
        _logger = logger;
        _liked = liked;
    }

    public async Task<DefaultConnectionView?> GetAsync(CancellationToken ct = default)
    {
        var id = await _downloads.ResolveDefaultConnectionIdAsync(ct);
        if (id is null) return null;
        var profile = await _profiles.FindAsync(id, ct);
        return profile is null ? null : await ToViewAsync(profile, warning: null, ct);
    }

    /// <summary>
    /// Creates or updates the default connection. A Jellyfin profile gets
    /// its managed library folder configured; a Downloads playlist without
    /// a target adopts this connection.
    /// </summary>
    public async Task<DefaultConnectionView> SaveAsync(
        DefaultConnectionRequest request, CancellationToken ct = default)
    {
        var kind = NormalizeKind(request.Kind);
        if (kind is null)
            throw new ArgumentException("kind must be jellyfin, subsonic or plex.");

        var existingDefault = await _downloads.ResolveDefaultConnectionIdAsync(ct);
        var profile = !string.IsNullOrWhiteSpace(request.Id)
            ? await _profiles.FindAsync(request.Id!, ct)
            : existingDefault is { Length: > 0 } id
                ? await _profiles.FindAsync(id, ct)
                : null;

        ValidateUrl(request.Url, profile is null);
        if (!string.IsNullOrWhiteSpace(request.LibraryPath))
            await ValidateLibraryPathAsync(request.LibraryPath, ct);

        if (profile is not null && !request.UpdateExisting)
            return await ToViewAsync(profile, warning: null, ct);

        profile ??= new MediaServerProfile { Id = Guid.NewGuid().ToString("N") };
        profile.Kind = kind;
        profile.Name = string.IsNullOrWhiteSpace(request.Name)
            ? profile.Name is { Length: > 0 } existingName
                ? existingName
                : $"Default {kind}"
            : request.Name.Trim();
        if (!string.IsNullOrWhiteSpace(request.Url)) profile.BaseUrl = request.Url.Trim();
        if (!string.IsNullOrWhiteSpace(request.Username)) profile.Username = request.Username.Trim();
        if (!string.IsNullOrWhiteSpace(request.UserId)) profile.UserId = request.UserId.Trim();
        var secret = !string.IsNullOrWhiteSpace(request.ApiKey)
            ? request.ApiKey
            : request.Token;
        if (!string.IsNullOrWhiteSpace(secret)) profile.ApiKey = secret;
        if (!string.IsNullOrWhiteSpace(request.LibraryPath))
            profile.JellyfinLibraryPath = request.LibraryPath.Trim();
        if (!string.IsNullOrWhiteSpace(request.LibraryPathInServer))
            profile.JellyfinLibraryPathInServer = request.LibraryPathInServer.Trim();
        if (request.AllowCopies) profile.JellyfinLibraryAllowCopies = true;

        string? warning = null;
        if (string.Equals(kind, MediaServerKinds.Jellyfin, StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(profile.JellyfinLibraryPath))
            {
                var music = await _settings.GetAsync("music_path", "/music", ct);
                profile.JellyfinLibraryPath = Path.Combine(music, "Jellyfin");
            }
        }

        profile = await _profiles.SaveAsync(profile, ct);
        await _settings.SetAsync("default_media_server_profile_id", profile.Id, ct);
        await SetLegacyDefaultsAsync(profile, request.UserId, ct);

        if (string.Equals(MediaServerKinds.Canonical(profile.Kind),
                MediaServerKinds.Jellyfin, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                await _jellyfinLibrary.ApplyAsync(profile, ct);
            }
            catch (Exception ex)
            {
                warning = "The connection is saved, but the managed Jellyfin library "
                          + "could not be configured.";
                _logger.LogInformation(ex,
                    "Managed Jellyfin library for default connection {Name} failed", profile.Name);
            }
        }

        var downloads = await _downloads.GetAsync(ct);
        if (string.Equals(MediaServerKinds.Canonical(profile.Kind),
                MediaServerKinds.Jellyfin, StringComparison.OrdinalIgnoreCase))
        {
            if (downloads is not null
                && string.IsNullOrWhiteSpace(downloads.DownloadsManagedConnectionId))
            {
                await _downloads.UpdateSettingsAsync(managedConnectionId: profile.Id, ct: ct);
            }
            if (_liked is not null)
                await _liked.AdoptDefaultConnectionAsync(profile.Id, ct);
        }

        return await ToViewAsync(profile, warning, ct);
    }

    private async Task<DefaultConnectionView> ToViewAsync(
        MediaServerProfile profile, string? warning, CancellationToken ct)
    {
        var managed = await _archiveProfiles.GetManagedAsync(profile.Id, ct);
        var userId = MediaServerKinds.IsSubsonic(profile.Kind)
            ? profile.Username
            : !string.IsNullOrWhiteSpace(profile.UserId)
                ? profile.UserId
                : await _settings.GetAsync("jellyfin_user", "", ct);
        return new DefaultConnectionView(
            profile.Id, profile.Name, profile.Kind, profile.BaseUrl, profile.Username,
            profile.ApiKey, string.IsNullOrWhiteSpace(userId) ? null : userId,
            managed is not null, managed?.RootPath ?? profile.JellyfinLibraryPath, warning);
    }

    private async Task SetLegacyDefaultsAsync(
        MediaServerProfile profile, string? userId, CancellationToken ct)
    {
        var (urlKey, secretKey) = MediaServerKinds.Canonical(profile.Kind) switch
        {
            MediaServerKinds.Plex => ("plex_url", "plex_key"),
            MediaServerKinds.Subsonic => ("navidrome_url", "navidrome_password"),
            _ => ("jellyfin_url", "jellyfin_key"),
        };
        await _settings.SetAsync(urlKey, profile.BaseUrl, ct);
        await _settings.SetAsync(secretKey, profile.ApiKey, ct);
        if (MediaServerKinds.IsSubsonic(profile.Kind))
        {
            await _settings.SetAsync("navidrome_user", profile.Username ?? "", ct);
        }
        else if (!string.IsNullOrWhiteSpace(userId))
        {
            await _settings.SetAsync("jellyfin_user", userId, ct);
        }
    }

    private static void ValidateUrl(string? url, bool required)
    {
        var value = url?.Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            if (required)
                throw new ArgumentException("url is required for a new connection.");
            return;
        }
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            throw new ArgumentException("url must be an absolute http:// or https:// URL.");
        }
    }

    private async Task ValidateLibraryPathAsync(string path, CancellationToken ct)
    {
        var music = await _settings.GetAsync("music_path", "/music", ct);
        string full;
        try
        {
            full = Path.GetFullPath(path.Trim());
        }
        catch (Exception)
        {
            throw new ArgumentException("library_path is not a valid folder path.");
        }
        if (!Path.IsPathFullyQualified(path.Trim())
            || !PlaylistRules.PathIsUnder(full, new[] { music }))
        {
            throw new ArgumentException("library_path must be a folder inside music_path.");
        }
    }

    private static string? NormalizeKind(string? kind)
        => (kind ?? "jellyfin").Trim().ToLowerInvariant() switch
        {
            "jellyfin" => MediaServerKinds.Jellyfin,
            "subsonic" or "navidrome" or "opensubsonic" => MediaServerKinds.Subsonic,
            "plex" => MediaServerKinds.Plex,
            _ => null,
        };
}
