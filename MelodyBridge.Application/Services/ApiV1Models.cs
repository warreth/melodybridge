using System.Text.Json.Serialization;
using MelodyBridge.Core;

namespace MelodyBridge.Application.Services;

/// <summary>One track request from an external discovery tool.</summary>
public sealed class ApiTrackRequest
{
    [JsonPropertyName("isrc")]
    public string? Isrc { get; set; }
    [JsonPropertyName("recording_mbid")]
    public string? RecordingMbid { get; set; }
    [JsonPropertyName("artist")]
    public string? Artist { get; set; }
    [JsonPropertyName("title")]
    public string? Title { get; set; }
    [JsonPropertyName("duration_seconds")]
    public int? DurationSeconds { get; set; }
    /// <summary>default, opus or flac. Default follows the target playlist.</summary>
    [JsonPropertyName("format")]
    public string? Format { get; set; }
    /// <summary>"downloads", a playlist id or a playlist name.</summary>
    [JsonPropertyName("target_playlist")]
    public string? TargetPlaylist { get; set; }
    /// <summary>high, normal or low (background alias). Manual downloads preempt background prefetches.</summary>
    [JsonPropertyName("priority")]
    public string? Priority { get; set; }
}

/// <summary>What a request did: an immediate completed answer or a queued job.</summary>
public sealed record ApiTrackOutcome(
    int StatusCode,
    bool AlreadyExists,
    string? JobId,
    string? Status,
    string? Path,
    string? MelodyId,
    string? Error = null);

/// <summary>The status fields the v1 API exposes for one job.</summary>
public sealed record ApiJobStatus(
    string JobId,
    string Status,
    bool AlreadyExists,
    string? Path,
    string? MelodyId,
    string? Format,
    int? Bitrate,
    string? Error,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? CompletedAt);

/// <summary>Quality mapping shared by the API and its tests.</summary>
public static class ApiTrackFormats
{
    public static bool IsKnown(string? format)
        => string.IsNullOrWhiteSpace(format)
           || format.Trim().ToLowerInvariant() is "default" or "opus" or "flac" or "mp3";

    /// <summary>The request's explicit quality, or null to follow the playlist.</summary>
    public static DownloadQuality? ToQuality(string? format)
        => (format ?? "").Trim().ToLowerInvariant() switch
        {
            "flac" => new DownloadQuality(AudioFormat.Flac),
            "opus" => new DownloadQuality(AudioFormat.Opus),
            "mp3" => new DownloadQuality(AudioFormat.Mp3),
            _ => null,
        };

    /// <summary>The stored quality name a playlist reports in the API.</summary>
    public static string QualityName(string? preferredFormat) => QualityPresets.LabelFor(preferredFormat);
}
