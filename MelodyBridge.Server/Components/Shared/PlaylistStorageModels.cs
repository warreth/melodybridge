namespace MelodyBridge.Server.Components.Shared;

/// <summary>
/// One configured archive root as the storage editor sees it. The format is
/// the stored format string ("auto", "opus:160", ...), and Managed marks the
/// always-included Jellyfin library that is not a playlist choice.
/// </summary>
public sealed record PlaylistArchiveRoot(
    string Root,
    string Format,
    bool Managed,
    string Id = "",
    string Name = "Archive");
