using System.Globalization;
using System.Text.Json.Nodes;

namespace MelodyStack.LiveE2E;

internal sealed record AudioProbe(
    string Codec,
    string FormatName,
    double DurationSeconds,
    long Bitrate,
    string? MelodyId,
    IReadOnlyDictionary<string, string> Tags)
{
    public string Summary =>
        $"{Codec}/{FormatName} {DurationSeconds:0.0}s {Bitrate / 1000} kbps";
}

internal static class MediaProbe
{
    public static async Task<AudioProbe> ProbeAsync(string path, CancellationToken ct = default)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Audio file not found: {path}", path);
        var (exit, stdout, stderr) = await E2E.RunAsync(
            E2E.FfprobePath,
            ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", path],
            ct);
        if (exit != 0)
            throw new InvalidDataException($"ffprobe failed for {path}: {stderr}");
        var root = E2E.Parse(stdout, $"ffprobe {Path.GetFileName(path)}");
        var format = root["format"];
        var duration = ReadDouble(format?["duration"]);
        var bitrate = ReadLong(format?["bit_rate"]);
        var formatName = E2E.ReadString(format, "format_name");
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        CollectTags(format?["tags"], tags);

        string codec = string.Empty;
        if (root["streams"] is JsonArray streams)
        {
            foreach (var stream in streams)
            {
                if (!string.Equals(E2E.ReadString(stream, "codec_type"), "audio",
                        StringComparison.OrdinalIgnoreCase))
                    continue;
                codec = E2E.ReadString(stream, "codec_name");
                if (bitrate == 0) bitrate = ReadLong(stream?["bit_rate"]);
                CollectTags(stream?["tags"], tags);
                break;
            }
        }

        var melodyId = tags.TryGetValue("MELODY_ID", out var id) ? id : null;
        return new AudioProbe(
            codec, formatName, duration, bitrate, melodyId, tags);
    }

    private static void CollectTags(JsonNode? node, IDictionary<string, string> tags)
    {
        if (node is not JsonObject obj) return;
        foreach (var (key, value) in obj)
        {
            var text = value?.ToString();
            if (!string.IsNullOrWhiteSpace(text)) tags[key] = text;
        }
    }

    private static double ReadDouble(JsonNode? node) =>
        double.TryParse(node?.ToString(), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var value)
            ? value
            : 0;

    private static long ReadLong(JsonNode? node) =>
        long.TryParse(node?.ToString(), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var value)
            ? value
            : 0;
}
