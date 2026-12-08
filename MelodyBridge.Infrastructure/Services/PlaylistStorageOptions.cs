namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// Storage choices for a playlist that is being created. Values apply to a
/// new row only: a refresh or re-import of a saved playlist keeps the folder
/// and archive destinations it already has.
/// </summary>
/// <param name="TargetDirectory">The stored base folder.</param>
/// <param name="ArchiveProfileIds">The named archive destinations the user ticked.</param>
/// <param name="ArchiveEnabled">True when the selection asks for copies.</param>
/// <param name="UsePlaylistSubfolder">Whether to append a subfolder named after the playlist.</param>
/// <param name="PublishToMediaServer">Whether this playlist should publish to configured media servers.</param>
/// <param name="AllowCrossDiskPublishCopy">Allow copying across filesystems into the managed Jellyfin library.</param>
public sealed record PlaylistStorageOptions(
    string? TargetDirectory,
    IReadOnlyList<string> ArchiveProfileIds,
    bool ArchiveEnabled,
    bool UsePlaylistSubfolder = true,
    bool PublishToMediaServer = true,
    bool AllowCrossDiskPublishCopy = false)
{
    /// <summary>No archive destinations and no default archive.</summary>
    public static PlaylistStorageOptions None(
        string? targetDirectory = null,
        bool usePlaylistSubfolder = true,
        bool publishToMediaServer = true)
        => new(targetDirectory, Array.Empty<string>(), false, usePlaylistSubfolder, publishToMediaServer);
}
