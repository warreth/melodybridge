namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// Storage choices for a playlist that is being created. Values apply to a
/// new row only: a refresh or re-import of a saved playlist keeps the folder
/// and archive destinations it already has.
/// </summary>
/// <param name="TargetDirectory">The stored folder, token included.</param>
/// <param name="ArchiveProfileIds">The named archive destinations the user ticked.</param>
/// <param name="ArchiveEnabled">True when the selection asks for copies.</param>
public sealed record PlaylistStorageOptions(
    string? TargetDirectory,
    IReadOnlyList<string> ArchiveProfileIds,
    bool ArchiveEnabled)
{
    /// <summary>No archive destinations and no default archive.</summary>
    public static PlaylistStorageOptions None(string? targetDirectory = null)
        => new(targetDirectory, Array.Empty<string>(), false);
}
