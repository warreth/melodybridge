using System.Text.Json;
using System.Text.Json.Serialization;
using MelodyBridge.Infrastructure.Data;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// A named media-server connection (Jellyfin, Plex, Navidrome) stored in
/// the settings table so the Settings page can manage the app-wide
/// connections in one place. Mutable class on purpose: the settings form
/// binds directly to it.
/// </summary>
public sealed class MediaServerProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public string Kind { get; set; } = "Jellyfin";
    /// <summary>Navidrome username (other kinds keep this empty). Old
    /// profiles deserialize without it; no migration needed.</summary>
    public string? Username { get; set; }

    /// <summary>Jellyfin user id this connection reads favorites for. Empty
    /// falls back to the global jellyfin_user setting. Old profiles
    /// deserialize without it.</summary>
    public string? UserId { get; set; }

    /// <summary>Optional folder MelodyBridge keeps in Artist/Album/Track
    /// order for Jellyfin. The path is the app container's view.</summary>
    public string? JellyfinLibraryPath { get; set; }

    /// <summary>The same folder as the Jellyfin container sees it. Empty
    /// means the two containers see the same path.</summary>
    public string? JellyfinLibraryPathInServer { get; set; }

    /// <summary>True when the user explicitly accepts real copies on a
    /// different filesystem instead of hardlinks.</summary>
    public bool JellyfinLibraryAllowCopies { get; set; }

    /// <summary>Which files the managed Jellyfin library mirrors: null for
    /// the primary download, "default" for the default archive, or a named
    /// archive profile id.</summary>
    public string? JellyfinLibrarySource { get; set; }

    /// <summary>Editable copy so Cancel can drop unsaved changes.</summary>
    public MediaServerProfile Clone() => new()
    {
        Id = Id,
        Name = Name,
        BaseUrl = BaseUrl,
        ApiKey = ApiKey,
        Kind = Kind,
        Username = Username,
        UserId = UserId,
        JellyfinLibraryPath = JellyfinLibraryPath,
        JellyfinLibraryPathInServer = JellyfinLibraryPathInServer,
        JellyfinLibraryAllowCopies = JellyfinLibraryAllowCopies,
        JellyfinLibrarySource = JellyfinLibrarySource,
    };
}

/// <summary>
/// CRUD over the media_server_profiles settings key. One JSON list is the
/// whole storage: no schema change, no migration, nothing to break a
/// concurrent session's migrations.
/// </summary>
public sealed class MediaServerProfileStore(SettingsStore settings)
{
    private const string StorageKey = "media_server_profiles";
    private static readonly SemaphoreSlim WriteGate = new(1, 1);

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public async Task<IReadOnlyList<MediaServerProfile>> GetAllAsync(CancellationToken ct = default)
    {
        var raw = await settings.GetAsync(StorageKey, "[]", ct);
        try
        {
            return JsonSerializer.Deserialize<List<MediaServerProfile>>(raw, Json) ?? [];
        }
        catch
        {
            // A corrupted blob must never take the settings page down.
            return [];
        }
    }

    public async Task<MediaServerProfile?> FindAsync(string id, CancellationToken ct = default)
        => (await GetAllAsync(ct)).FirstOrDefault(p => p.Id == id);

    /// <summary>Inserts or updates by Id. Returns the stored profile.</summary>
    public async Task<MediaServerProfile> SaveAsync(MediaServerProfile profile, CancellationToken ct = default)
    {
        await WriteGate.WaitAsync(ct);
        try
        {
            var all = (await GetAllAsync(ct)).ToList();
            var existing = all.FindIndex(p => p.Id == profile.Id);
            if (existing >= 0) all[existing] = profile;
            else all.Add(profile);
            await WriteAsync(all, ct);
            return profile;
        }
        finally
        {
            WriteGate.Release();
        }
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        await WriteGate.WaitAsync(ct);
        try
        {
            var all = (await GetAllAsync(ct)).ToList();
            var removed = all.RemoveAll(p => p.Id == id);
            if (removed == 0) return false;
            await WriteAsync(all, ct);
            return true;
        }
        finally
        {
            WriteGate.Release();
        }
    }

    private Task WriteAsync(List<MediaServerProfile> profiles, CancellationToken ct)
        => SqliteDatabase.RetryBusyAsync(async () =>
        {
            await settings.SetAsync(StorageKey, JsonSerializer.Serialize(profiles, Json), ct);
            return true;
        }, ct: ct);
}
