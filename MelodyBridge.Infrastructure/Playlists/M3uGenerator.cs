using System.Text;
using MelodyBridge.Core;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Playlists;

/// <summary>
/// Writes standard M3U playlists with #EXTINF metadata lines
/// (duration, artist - title) so media players show proper labels.
/// </summary>
public class M3uGenerator
{
    private readonly ILogger<M3uGenerator> _logger;

    public M3uGenerator(ILogger<M3uGenerator> logger)
    {
        _logger = logger;
    }

    public Task<string> GenerateM3uAsync(
        MelodyBridge.Core.Playlist playlist,
        IEnumerable<ScanLocation> searchLocations,
        PlaylistOutputOptions options,
        CancellationToken ct = default)
    {
        if (playlist?.Tracks == null)
            throw new ArgumentException("Playlist has no tracks");
        if (string.IsNullOrWhiteSpace(options.OutputPath))
            throw new ArgumentException("OutputPath required");

        var lines = new List<string> { "#EXTM3U" };
        var skipped = 0;

        foreach (var track in playlist.Tracks)
        {
            ct.ThrowIfCancellationRequested();

            var path = track.CurrentTrackLocation?.Path;
            if (string.IsNullOrEmpty(path))
            {
                skipped++;
                continue;
            }

            // Path and extension remap: media servers often see files
            // under a different mount or extension. The mapper only
            // returns null for a null input, which the check above rules
            // out, but proving it keeps the nullable analysis happy.
            path = PlaylistPathMapper.Apply(path, options);
            if (path is null)
            {
                skipped++;
                continue;
            }

            if (options.UseRelativePaths)
            {
                try
                {
                    path = Path.GetRelativePath(
                        Path.GetDirectoryName(options.OutputPath) ?? ".", path);
                    // A relative M3U is often read on another OS; forward
                    // slashes are the portable spelling and every common
                    // player accepts them. A player that insists on the
                    // Windows spelling gets backslashes on request.
                    path = options.M3uText?.Backslashes == true
                        ? path.Replace('/', '\\')
                        : path.Replace('\\', '/');
                }
                catch { /* keep absolute */ }
            }

            // #EXTINF:<seconds>,<artist> - <title>
            var seconds = (int)Math.Round(track.Duration?.TotalSeconds ?? -1);
            var label = string.IsNullOrEmpty(track.Artist)
                ? (track.Title ?? "Unknown")
                : $"{track.Artist} - {track.Title}";
            lines.Add($"#EXTINF:{seconds},{label}");
            lines.Add(path);
        }

        if (skipped > 0)
            _logger.LogWarning("M3U {Output}: skipped {Skipped} {TrackWord} without a file",
                options.OutputPath, skipped, skipped == 1 ? "track" : "tracks");

        Directory.CreateDirectory(Path.GetDirectoryName(options.OutputPath) ?? ".");

        // Some players want a Windows-style file: CRLF, and optionally a
        // UTF-8 BOM. The default follows the host's newline like before.
        var newline = options.M3uText?.Crlf == true ? "\r\n" : Environment.NewLine;
        var text = string.Join(newline, lines) + newline;
        var encoding = new UTF8Encoding(options.M3uText?.Bom == true);
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(text)).ToArray();
        if (File.Exists(options.OutputPath))
        {
            var existing = File.ReadAllBytes(options.OutputPath);
            if (existing.AsSpan().SequenceEqual(bytes))
            {
                _logger.LogDebug("M3U {Output}: unchanged, skipping write", options.OutputPath);
                return Task.FromResult(options.OutputPath);
            }
        }
        File.WriteAllBytes(options.OutputPath, bytes);

        if (skipped > 0 || lines.Count <= 1)
            _logger.LogInformation("M3U {Output}: {Tracks} {TrackWord}, {Skipped} skipped",
                options.OutputPath, lines.Count / 2, lines.Count / 2 == 1 ? "track" : "tracks", skipped);

        return Task.FromResult(options.OutputPath);
    }
}
