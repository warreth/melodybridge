namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// Removes suffixes YouTube appends to channel names (for example
/// "Artist - Topic", "ArtistVEVO", "Artist Official") so imported tracks
/// and search hits keep the artist name itself.
/// </summary>
public static class YouTubeChannelCleaner
{
    private static readonly string[] Suffixes =
    [
        " - Topic",
        "VEVO",
        " Official",
        "Official",
    ];

    /// <summary>
    /// Trims whitespace and strips known trailing YouTube channel decorations.
    /// Never strips a string down to empty: a channel literally named "Topic"
    /// or "Official" is kept as-is.
    /// </summary>
    public static string Clean(string? channelName)
    {
        if (string.IsNullOrWhiteSpace(channelName))
            return string.Empty;

        var current = channelName.Trim();
        bool strippedAny;
        do
        {
            strippedAny = false;
            foreach (var suffix in Suffixes)
            {
                if (current.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    var candidate = current[..^suffix.Length].Trim();
                    if (candidate.Length > 0)
                    {
                        current = candidate;
                        strippedAny = true;
                        break;
                    }
                }
            }
        } while (strippedAny);

        return current;
    }
}
