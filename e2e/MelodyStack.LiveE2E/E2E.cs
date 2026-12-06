using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MelodyStack.LiveE2E;

/// <summary>
/// Configuration for one live run. Every path and port is supplied by
/// scripts/run-live-e2e.sh so the suite itself never guesses where the
/// real servers, model or database live.
/// </summary>
internal static class E2E
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    public static string Required(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException(
                $"The live E2E harness needs {name}. Run through scripts/run-live-e2e.sh.");
        return value.Trim();
    }

    public static string? Optional(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public static Uri Url(string name)
    {
        var raw = Required(name).TrimEnd('/');
        return new Uri(raw, UriKind.Absolute);
    }

    public static string Mode => Required("E2E_MODE");

    private static readonly object LogGate = new();

    public static void Log(string message)
    {
        var line = $"[{DateTimeOffset.Now:HH:mm:ss}] {message}";
        TestContext.Progress.WriteLine(line);
        var evidence = Optional("E2E_EVIDENCE");
        if (evidence is null) return;
        lock (LogGate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(evidence)!);
            File.AppendAllText(evidence, line + Environment.NewLine);
        }
    }

    public static void Section(string title)
    {
        Log("");
        Log($"=== {title} ===");
    }

    public static async Task WaitUntilAsync(
        Func<Task<bool>> condition,
        TimeSpan timeout,
        string what,
        TimeSpan? interval = null,
        CancellationToken ct = default)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        Exception? last = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                if (await condition()) return;
                last = null;
            }
            catch (Exception exception)
            {
                last = exception;
            }
            await Task.Delay(interval ?? TimeSpan.FromSeconds(1), ct);
        }
        throw new TimeoutException(
            $"Timed out after {timeout.TotalSeconds:0}s waiting for {what}."
            + (last is null ? "" : $" Last error: {last.Message}"));
    }

    /// <summary>Runs a short local command and returns stdout.</summary>
    public static async Task<(int Exit, string StdOut, string StdErr)> RunAsync(
        string file, IEnumerable<string> args, CancellationToken ct = default)
    {
        var info = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)
            ?? throw new InvalidOperationException($"Could not start {file}.");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return (process.ExitCode, await stdout, await stderr);
    }

    public static JsonNode Parse(string body, string what)
    {
        try
        {
            return JsonNode.Parse(body)
                ?? throw new InvalidDataException($"{what} returned an empty body.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                $"{what} returned invalid JSON: {body[..Math.Min(body.Length, 500)]}", exception);
        }
    }

    public static string Describe(JsonNode? node) =>
        node is null ? "null" : node.ToJsonString(Json);

    public static string FormatDuration(TimeSpan value) =>
        value.TotalMinutes >= 1
            ? $"{value.TotalMinutes:0.0} min"
            : $"{value.TotalSeconds:0.0}s";

    public static string FfprobePath => Optional("E2E_FFPROBE") ?? "ffprobe";

    public static async Task<(long Inode, long Links, long Size)> StatAsync(
        string path, CancellationToken ct = default)
    {
        var (exit, stdout, stderr) = await RunAsync(
            "stat", ["--format=%i|%h|%s", path], ct);
        if (exit != 0)
            throw new IOException($"stat failed for {path}: {stderr}");
        var parts = stdout.Trim().Split('|');
        return (long.Parse(parts[0], CultureInfo.InvariantCulture),
            long.Parse(parts[1], CultureInfo.InvariantCulture),
            long.Parse(parts[2], CultureInfo.InvariantCulture));
    }

    public static string ReadString(JsonNode? node, string name)
    {
        var value = node?[name];
        return value is null ? string.Empty : value.ToString();
    }

    public static long? ReadLong(JsonNode? node, string name)
    {
        var value = node?[name];
        if (value is null) return null;
        if (value.GetValueKind() == JsonValueKind.Number)
            return value.GetValue<long>();
        return long.TryParse(value.ToString(), out var parsed) ? parsed : null;
    }

    public static bool ReadBool(JsonNode? node, string name)
    {
        var value = node?[name];
        return value is not null
               && (value.GetValueKind() == JsonValueKind.True
                   || bool.TryParse(value.ToString(), out var parsed) && parsed);
    }

    public static string Tail(string path, int lines = 80)
    {
        try
        {
            if (!File.Exists(path)) return $"(missing log {path})";
            var all = File.ReadAllLines(path);
            return string.Join(Environment.NewLine, all.TakeLast(lines));
        }
        catch (Exception exception)
        {
            return $"(could not read {path}: {exception.Message})";
        }
    }
}
