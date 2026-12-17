using MelodyBridge.Infrastructure.Data;

namespace MelodyBridge.Server.Components.Shared;

/// <summary>How cards and headers reach a cached cover. The browser never
/// gets the source URL or a filesystem path.</summary>
public static class PlaylistCoverDisplay
{
    public static string? CoverUrl(PlaylistEntity playlist)
    {
        if (string.IsNullOrWhiteSpace(playlist.CoverImagePath)) return null;
        var version = playlist.CoverUpdatedAt?.ToUniversalTime().Ticks.ToString(
            System.Globalization.CultureInfo.InvariantCulture) ?? "0";
        return $"/api/playlists/{Uri.EscapeDataString(playlist.Id)}/cover?v={version}";
    }

    /// <summary>Two initials at most, from words, for the placeholder. The
    /// same text is the accessible name through the parent's aria-label.</summary>
    public static string Initials(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "MB";
        var cleanedName = System.Text.RegularExpressions.Regex.Replace(
            name.Trim(), @"\s*\([^)]*\)\s*$", string.Empty).Trim();
        var words = cleanedName
            .Split(new[] { ' ', '-', '_', '/', '\\', '.' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new string(w.Where(char.IsLetterOrDigit).ToArray()))
            .Where(w => w.Length > 0)
            .ToList();
        if (words.Count == 0)
        {
            var fallback = new string(name.Where(char.IsLetterOrDigit).ToArray());
            if (fallback.Length == 0) return "MB";
            return fallback.Length >= 2
                ? fallback[..2].ToUpperInvariant()
                : fallback.ToUpperInvariant();
        }
        if (words.Count == 1)
            return words[0].Length >= 2
                ? words[0][..2].ToUpperInvariant()
                : words[0].ToUpperInvariant();
        return (char.ToUpperInvariant(words[0][0]).ToString()
                + char.ToUpperInvariant(words[^1][0])).Trim();
    }
}
