using System.Diagnostics;
using System.Text.Json;

using MelodyBridge.Core;

namespace MelodyBridge.Infrastructure.Downloaders;

/// <summary>
/// Shared yt-dlp process plumbing: binary resolution on PATH and a
/// cancellable, timeout-guarded argument-list runner used by all
/// yt-dlp-backed downloader plugins.
/// </summary>
internal static class YtDlpProcess
{
    private static readonly Lazy<string?> Binary = new(ResolveBinary);
    private static readonly Lazy<string?> JsRuntime = new(ResolveJsRuntime);

    /// <summary>Resolved yt-dlp binary path, or null when not installed.</summary>
    public static string? BinaryPath => Binary.Value;

    /// <summary>
    /// The JavaScript runtime yt-dlp should use for YouTube extraction.
    /// Recent yt-dlp releases need one for the player response; deno is
    /// the built-in default, but a host or slim image often has node.
    /// </summary>
    public static string? JsRuntimeName => JsRuntime.Value;

    /// <summary>The global arguments that enable the runtime, when one exists.</summary>
    public static IReadOnlyList<string> JsRuntimeArguments =>
        JsRuntime.Value is { } runtime ? ["--js-runtimes", runtime] : [];

    /// <summary>
    /// How long YouTube keeps refusing extraction after a bot-check.
    /// Host observation: default extraction succeeds again after about
    /// 75 seconds idle; 90 seconds leaves margin inside the plugin
    /// budget (240 seconds by default) next to the search and download.
    /// </summary>
    internal static readonly TimeSpan BotCheckCooldown = TimeSpan.FromSeconds(90);

    /// <summary>Delay before the single transient-failure retry.</summary>
    internal static readonly TimeSpan TransientRetryDelay = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Player client that keeps working while the default client is
    /// bot-checked. It only offers the transcoded format 18 (about
    /// 90 kbps), so downloads use it only after the cooldown retry at
    /// full quality has failed too; the quality gate still decides
    /// whether such a file is accepted.
    /// </summary>
    internal const string AlternatePlayerClient = "tv_simply";

    /// <summary>
    /// Download arguments shared by the yt-dlp-backed plugins. Always
    /// audio-only: yt-dlp's default format chain is
    /// bestvideo*+bestaudio, which downloads full video files (tens of
    /// megabytes) for a music library that only needs the audio stream
    /// (a few megabytes). Explicit formats add the transcode flags.
    /// </summary>
    public static List<string> BuildDownloadArgs(string template, string sourceUrl, DownloadQuality quality)
    {
        var args = new List<string>
        {
            "-f", FormatSelector(quality),
            "-o", template,
            sourceUrl,
            "--print-json",
            "--no-simulate",
            // A watch URL carrying a list parameter must download the
            // track, never the whole playlist.
            "--no-playlist",
            "--socket-timeout", "20",
            "--retries", "3",
            "--fragment-retries", "3",
        };
        if (quality.NeedsTranscode)
        {
            args.InsertRange(0, new[]
            {
                "-x",
                "--audio-format", AudioFormatArg(quality.Format),
                "--audio-quality", AudioQualityArg(quality),
                "--embed-metadata",
            });
        }
        return args;
    }

    /// <summary>An Opus floor filters the source stream, with no fallback, so an impossible floor fails before a download.</summary>
    private static string FormatSelector(DownloadQuality quality)
        => quality.Format == AudioFormat.Opus && quality.MinKbps is { } floor
            ? $"bestaudio[abr>={floor}]/best[abr>={floor}]"
            : "bestaudio/best";

    /// <summary>A cap wins; with no cap, an Opus floor is the encoder target because libopus has no VBR mapping.</summary>
    private static string AudioQualityArg(DownloadQuality quality)
        => quality.MaxKbps is > 0 ? $"{quality.MaxKbps}K"
            : quality.Format == AudioFormat.Opus && quality.MinKbps is { } floor ? $"{floor}K"
            : "0";

    /// <summary>The floor reason for a format-selection failure, or null for another yt-dlp error.</summary>
    internal static string? DescribeFloorFailure(DownloadQuality quality, string stderr)
        => quality.Format == AudioFormat.Opus && quality.MinKbps is { } floor
           && (stderr.Contains("Requested format is not available", StringComparison.Ordinal)
               || stderr.Contains("No video formats found", StringComparison.Ordinal))
            ? $"yt-dlp found no audio at or above the requested {floor} kbps minimum"
            : null;

    /// <summary>yt-dlp's --audio-format name for the requested container.</summary>
    private static string AudioFormatArg(AudioFormat format) => format switch
    {
        AudioFormat.Aac => "m4a", // yt-dlp names the AAC container m4a
        AudioFormat.Opus => "opus",
        AudioFormat.Flac => "flac",
        _ => "mp3",
    };

    /// <summary>
    /// Reads the exact audio facts of one candidate without downloading:
    /// one simulate-only extraction with the same format selection a real
    /// download would use, then parse the selected format.
    /// </summary>
    public static async Task<CandidateAudioQuality?> ProbeAudioQualityAsync(
        string sourceUrl, CancellationToken ct = default)
    {
        if (BinaryPath is null || string.IsNullOrWhiteSpace(sourceUrl)) return null;
        try
        {
            var (exit, stdout, _) = await RunWithBotCheckRecoveryAsync(new[]
            {
                "-f", "bestaudio/best",
                "--simulate",
                "--no-download",
                "--dump-single-json",
                "--no-warnings",
                "--no-playlist",
                "--socket-timeout", "20",
                sourceUrl,
            }, TimeSpan.FromSeconds(30), ct);
            if (exit != 0) return null;
            return ParseAudioQualityJson(stdout);
        }
        catch
        {
            // A probe is best effort: an unknown candidate shows no facts.
            return null;
        }
    }

    /// <summary>
    /// Reads the artist, title and length of one link without downloading
    /// it: one simulate-only extraction. The manual download page uses
    /// this to name and tag a pasted link; null means the link could not
    /// be inspected, not that it cannot be downloaded.
    /// </summary>
    public static async Task<UrlTrackMetadata?> ResolveTrackMetadataAsync(
        string url, CancellationToken ct = default)
    {
        if (BinaryPath is null || string.IsNullOrWhiteSpace(url)) return null;
        try
        {
            var (exit, stdout, _) = await RunWithBotCheckRecoveryAsync(new[]
            {
                "--simulate",
                "--no-download",
                "--dump-single-json",
                "--no-warnings",
                "--no-playlist",
                "--socket-timeout", "20",
                url,
            }, TimeSpan.FromSeconds(30), ct);
            if (exit != 0) return null;
            return ParseTrackMetadataJson(stdout);
        }
        catch
        {
            // Naming metadata is a convenience; the download can still run.
            return null;
        }
    }

    /// <summary>
    /// Reads the first entry of a yt-dlp JSON document. A title that still
    /// carries the usual "Artist - Title" video shape gives up its artist
    /// when no artist field exists.
    /// </summary>
    internal static UrlTrackMetadata? ParseTrackMetadataJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("entries", out var entries)
                && entries.ValueKind == JsonValueKind.Array
                && entries.GetArrayLength() > 0)
            {
                root = entries[0];
            }

            var title = JsonString(root, "track") ?? JsonString(root, "title");
            var artist = JsonString(root, "artist")
                ?? JsonString(root, "creator")
                ?? JsonString(root, "uploader")
                ?? JsonString(root, "channel");

            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(artist))
                return null;

            if (string.IsNullOrWhiteSpace(artist) && title is { Length: > 0 })
            {
                var separator = title.IndexOf(" - ", StringComparison.Ordinal);
                if (separator > 0 && separator < title.Length - 3)
                {
                    artist = title[..separator].Trim();
                    title = title[(separator + 3)..].Trim();
                }
            }

            var duration = JsonInt(root, "duration");
            return new UrlTrackMetadata(
                string.IsNullOrWhiteSpace(artist) ? null : CleanChannelName(artist),
                string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
                duration is > 0 ? TimeSpan.FromSeconds(duration.Value) : null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Drops the channel decorations YouTube puts around an artist.</summary>
    public static string CleanChannelName(string artist)
    {
        var trimmed = artist.Trim();
        foreach (var suffix in new[] { " - Topic", "VEVO", " Official", "Official" })
        {
            if (trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                var stripped = trimmed[..^suffix.Length].Trim();
                if (stripped.Length > 0) trimmed = stripped;
            }
        }
        return trimmed;
    }

    /// <summary>
    /// Parses yt-dlp's simulate JSON into the selected format's facts. When
    /// the root is a playlist (a search URL), the first entry is read. A
    /// null result means the JSON carried no usable audio fields.
    /// </summary>
    internal static CandidateAudioQuality? ParseAudioQualityJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("entries", out var entries)
                && entries.ValueKind == JsonValueKind.Array
                && entries.GetArrayLength() > 0)
            {
                root = entries[0];
            }

            var codec = JsonString(root, "acodec");
            if (string.IsNullOrWhiteSpace(codec) || codec == "none") return null;

            var bitrate = JsonInt(root, "abr") ?? JsonInt(root, "tbr");
            var sampleRate = JsonInt(root, "asr");
            var note = JsonString(root, "format_note");

            return new CandidateAudioQuality(
                Codec: codec,
                BitrateKbps: bitrate,
                SampleRateHz: sampleRate,
                BitDepth: null,
                Lossless: IsLosslessCodec(codec),
                Note: string.IsNullOrWhiteSpace(note) ? null : note);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>True for the codecs yt-dlp can hand back losslessly.</summary>
    internal static bool IsLosslessCodec(string? codec)
        => codec?.ToLowerInvariant() is { } c
           && (c.StartsWith("flac", StringComparison.Ordinal)
               || c.StartsWith("alac", StringComparison.Ordinal)
               || c.StartsWith("pcm_", StringComparison.Ordinal)
               || c == "wav");

    private static string? JsonString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? JsonInt(JsonElement element, string property)
        => element.TryGetProperty(property, out var value)
           && value.ValueKind == JsonValueKind.Number
           && value.TryGetDouble(out var number) && number > 0
            ? (int)Math.Round(number)
            : null;

    /// <summary>
    /// Runs a download with bounded recovery. A transient failure (403s
    /// and timeouts under parallel downloads) retries once after a short
    /// delay, as before. A YouTube bot-check retries once after the
    /// cooldown at full quality, and only then falls back to the
    /// alternate player client. Caller cancellation and real errors
    /// propagate immediately.
    /// </summary>
    public static Task<(int exit, string stdout, string stderr)> RunDownloadAsync(
        IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct,
        Action<string>? log = null)
        => RunWithBotCheckRecoveryAsync(arguments, timeout, ct, RunAsync,
            (delay, token) => Task.Delay(delay, token),
            allowAlternateClient: true, log);

    /// <summary>
    /// Runs one yt-dlp call with the bot-check cooldown retry. Search,
    /// probe and metadata reads use this variant: their facts must stay
    /// truthful, so they never fall back to the degraded player client.
    /// </summary>
    internal static Task<(int exit, string stdout, string stderr)> RunWithBotCheckRecoveryAsync(
        IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct,
        bool allowAlternateClient = false)
        => RunWithBotCheckRecoveryAsync(arguments, timeout, ct, RunAsync,
            (delay, token) => Task.Delay(delay, token),
            allowAlternateClient, log: null);

    /// <summary>
    /// The shared recovery loop. Injectable runner and delay keep the
    /// unit tests free of real processes and real sleeps. Worst case is
    /// four runs (initial, transient retry, cooldown retry, alternate
    /// client) with at most one cooldown and one short delay, so the
    /// plugin budget token bounds the total.
    /// </summary>
    internal static async Task<(int exit, string stdout, string stderr)>
        RunWithBotCheckRecoveryAsync(
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken ct,
            Func<IReadOnlyList<string>, TimeSpan, CancellationToken, string?,
                Task<(int exit, string stdout, string stderr)>> runner,
            Func<TimeSpan, CancellationToken, Task> delay,
            bool allowAlternateClient,
            Action<string>? log)
    {
        var transientRetried = false;
        var cooldownUsed = false;
        var alternateUsed = false;
        string? playerClient = null;

        var result = await runner(arguments, timeout, ct, playerClient);
        while (result.exit != 0)
        {
            if (IsBotCheckFailure(result.stderr))
            {
                if (!cooldownUsed)
                {
                    cooldownUsed = true;
                    log?.Invoke(
                        $"YouTube bot-check during yt-dlp extraction; waiting " +
                        $"{BotCheckCooldown.TotalSeconds:0} seconds before retrying at full quality");
                    await delay(BotCheckCooldown, ct);
                    result = await runner(arguments, timeout, ct, playerClient);
                    continue;
                }

                if (allowAlternateClient && !alternateUsed)
                {
                    alternateUsed = true;
                    playerClient = AlternatePlayerClient;
                    log?.Invoke(
                        "YouTube bot-check persists after the cooldown; retrying with " +
                        $"player_client={AlternatePlayerClient} as a last resort");
                    result = await runner(arguments, timeout, ct, playerClient);
                    continue;
                }

                break;
            }

            if (!transientRetried && IsTransientFailure(result.stderr))
            {
                transientRetried = true;
                await delay(TransientRetryDelay, ct);
                result = await runner(arguments, timeout, ct, playerClient);
                continue;
            }

            break;
        }
        return result;
    }

    /// <summary>Media-URL 403/429/5xx and connection timeouts are worth a second try.</summary>
    internal static bool IsTransientFailure(string stderr)
        => stderr.Contains("HTTP Error 403", StringComparison.Ordinal)
        || stderr.Contains("HTTP Error 429", StringComparison.Ordinal)
        || stderr.Contains("HTTP Error 5", StringComparison.Ordinal)
        || stderr.Contains("timed out", StringComparison.OrdinalIgnoreCase)
        || stderr.Contains("Connection reset", StringComparison.OrdinalIgnoreCase)
        || stderr.Contains("Temporary failure", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// YouTube's bot-check refusal. The apostrophe in "you're" arrives
    /// curly or straight depending on the yt-dlp build, so detection
    /// matches the two stable phrases around it. A private video also
    /// says "Sign in", but without "to confirm" or "not a bot".
    /// </summary>
    internal static bool IsBotCheckFailure(string stderr)
        => stderr.Contains("Sign in to confirm", StringComparison.OrdinalIgnoreCase)
        || stderr.Contains("not a bot", StringComparison.OrdinalIgnoreCase);

    public static async Task<(int exit, string stdout, string stderr)> RunAsync(
        IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct,
        string? playerClient = null)
    {
        var path = BinaryPath
            ?? throw new InvalidOperationException("yt-dlp binary not found");

        var psi = new ProcessStartInfo
        {
            FileName = path,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in BuildProcessArguments(arguments, playerClient))
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start yt-dlp");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        try
        {
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);
            return (proc.ExitCode, await stdoutTask, await stderrTask);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Our timeout, not the caller's cancellation.
            throw new TimeoutException($"yt-dlp did not finish within {timeout.TotalSeconds}s");
        }
        finally
        {
            // Either way the child must not outlive the call: a caller
            // that walks away (a closed picker, a cancelled sync) would
            // otherwise leave a download writing into the folder.
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // Already gone, or the handle is closed: nothing to stop.
            }
        }
    }

    /// <summary>
    /// The full yt-dlp command line: the JS runtime every call needs,
    /// then the optional player client, then the call's own arguments.
    /// Global flags go first so they can never be read as a URL.
    /// </summary>
    internal static List<string> BuildProcessArguments(
        IReadOnlyList<string> arguments, string? playerClient)
    {
        var all = new List<string>();
        all.AddRange(JsRuntimeArguments);
        if (playerClient is not null)
        {
            all.Add("--extractor-args");
            all.Add($"youtube:player_client={playerClient}");
        }
        all.AddRange(arguments);
        return all;
    }

    private static string? ResolveBinary()
    {
        foreach (var name in new[] { "yt-dlp", "yt-dlp_linux", "youtube-dl" })
        {
            var found = FindOnPath(name);
            if (found is not null) return found;
        }
        return null;
    }

    /// <summary>
    /// The first supported runtime on PATH. yt-dlp expects the runtime
    /// name, not a full path, when it can resolve it from PATH itself.
    /// </summary>
    private static string? ResolveJsRuntime()
    {
        foreach (var name in new[] { "deno", "node", "bun", "qjs" })
        {
            if (FindOnPath(name) is not null) return name;
        }
        return null;
    }

    private static string? FindOnPath(string name)
    {
        // Windows appends .exe implicitly; on Linux the plain name resolves.
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var separators = OperatingSystem.IsWindows() ? new[] { ';' } : new[] { ':', ';' };
        foreach (var dir in pathEnv.Split(separators, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), name);
                var fullPath = OperatingSystem.IsWindows() ? candidate + ".exe" : candidate;
                if (File.Exists(fullPath)) return fullPath;
                if (!OperatingSystem.IsWindows() && File.Exists(candidate)) return candidate;
            }
            catch { /* unreadable PATH entry */ }
        }
        return null;
    }
}
