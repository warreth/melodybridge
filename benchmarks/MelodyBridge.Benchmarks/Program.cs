using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using MelodyBridge.Benchmarks;

BenchOptions options;
try
{
    options = BenchOptions.Parse(args);
}
catch (HelpRequestedException)
{
    BenchOptions.PrintUsage();
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"error: {ex.Message}");
    BenchOptions.PrintUsage();
    return 2;
}

Console.WriteLine(
    $"MelodyBridge benchmarks: {options.Tracks} tracks x {options.Seconds}s " +
    $"@ {options.BitrateKbps} kbps, {options.Reps} rep(s), " +
    $"scenarios: {string.Join(", ", options.Scenarios)}");

var failures = new List<string>();
var grouped = new Dictionary<string, List<RepResult>>(StringComparer.Ordinal);
var order = new List<string>();
void Record(ScenarioRun run)
{
    if (!grouped.TryGetValue(run.Name, out var list))
    {
        list = [];
        grouped[run.Name] = list;
        order.Add(run.Name);
    }

    list.Add(run.Rep);
}

try
{
    var env = BenchEnv.Create(options);
    Console.WriteLine($"template: {env.TemplateBytes} bytes; root: {env.Root}");
    try
    {
        if (options.WarmupTracks > 0)
        {
            foreach (var scenario in options.Scenarios)
            {
                Console.WriteLine($"warmup {scenario} ({options.WarmupTracks} tracks)...");
                await Scenarios.RunAsync(env, scenario, options.WarmupTracks, rep: 0);
            }
        }

        foreach (var scenario in options.Scenarios)
        {
            try
            {
                for (var rep = 1; rep <= options.Reps; rep++)
                {
                    var runs = await Scenarios.RunAsync(env, scenario, options.Tracks, rep);
                    foreach (var run in runs)
                    {
                        Record(run);
                        var fps = run.Rep.WallMs > 0
                            ? run.Rep.Files / (run.Rep.WallMs / 1000.0)
                            : 0;
                        Console.WriteLine(
                            $"{run.Name} rep {rep}: {run.Rep.WallMs:F1} ms, " +
                            $"{fps:F1} files/s, setup {run.Rep.SetupMs:F1} ms (untimed)");
                    }
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{scenario}: {ex.GetType().Name}: {ex.Message}");
                Console.Error.WriteLine($"scenario {scenario} failed: {ex}");
            }
        }
    }
    finally
    {
        if (options.Keep)
        {
            Console.WriteLine($"temp root kept: {env.Root}");
        }
        else
        {
            try { Directory.Delete(env.Root, recursive: true); }
            catch (Exception ex) { Console.Error.WriteLine($"cleanup of {env.Root} failed: {ex.Message}"); }
        }
    }

    var summary = BuildSummary(options, env.TemplateBytes, order, grouped, failures);
    var json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
    var jsonPath = Path.GetFullPath(options.JsonPath);
    Directory.CreateDirectory(Path.GetDirectoryName(jsonPath)!);
    await File.WriteAllTextAsync(jsonPath, json);
    Console.WriteLine();
    Console.WriteLine(FormatTable(summary));
    Console.WriteLine($"machine readable results: {jsonPath}");
}
catch (Exception ex)
{
    Console.Error.WriteLine($"fatal: {ex}");
    return 2;
}

if (failures.Count > 0)
{
    Console.Error.WriteLine($"failed scenarios: {string.Join("; ", failures)}");
    return 2;
}

return 0;

static object BuildSummary(
    BenchOptions options, long templateBytes,
    List<string> order, Dictionary<string, List<RepResult>> grouped, List<string> failures)
{
    var results = new List<object>();
    foreach (var name in order)
    {
        var reps = grouped[name];
        var walls = reps.Select(r => r.WallMs).OrderBy(v => v).ToList();
        var medianMs = Median(walls);
        var files = reps.Select(r => r.Files).DefaultIfEmpty(0).Max();
        var medianSeconds = medianMs / 1000.0;
        var subTimings = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var key in reps.SelectMany(r => r.SubMs.Keys).Distinct(StringComparer.Ordinal))
        {
            subTimings[key] = Median(reps
                .Where(r => r.SubMs.ContainsKey(key))
                .Select(r => r.SubMs[key])
                .OrderBy(v => v)
                .ToList());
        }

        results.Add(new Dictionary<string, object?>
        {
            ["scenario"] = name,
            ["files"] = files,
            ["medianMs"] = Round(medianMs),
            ["meanMs"] = Round(walls.Average()),
            ["minMs"] = Round(walls.Min()),
            ["filesPerSecond"] = medianSeconds > 0 ? Round(files / medianSeconds) : 0,
            ["megaBytesPerSecond"] = medianSeconds > 0
                ? Round(files * (double)templateBytes / medianSeconds / 1_000_000.0)
                : 0,
            ["subTimingsMsMedian"] = subTimings.ToDictionary(
                pair => pair.Key, pair => (object?)Round(pair.Value), StringComparer.Ordinal),
            ["note"] = reps.FirstOrDefault()?.Note ?? string.Empty,
            ["reps"] = reps.Select(r => new Dictionary<string, object?>
            {
                ["rep"] = r.Rep,
                ["files"] = r.Files,
                ["wallMs"] = Round(r.WallMs),
                ["setupMsUntimed"] = Round(r.SetupMs),
                ["subTimingsMs"] = r.SubMs.ToDictionary(
                    pair => pair.Key, pair => (object?)Round(pair.Value), StringComparer.Ordinal),
                ["counts"] = r.Counts,
                ["note"] = r.Note,
            }).ToList(),
        });
    }

    return new Dictionary<string, object?>
    {
        ["generatedAtUtc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
        ["machine"] = Environment.MachineName,
        ["os"] = RuntimeInformation.OSDescription,
        ["runtime"] = RuntimeInformation.FrameworkDescription,
        ["processorCount"] = Environment.ProcessorCount,
        ["options"] = new Dictionary<string, object?>
        {
            ["tracks"] = options.Tracks,
            ["reps"] = options.Reps,
            ["secondsPerFile"] = options.Seconds,
            ["bitrateKbps"] = options.BitrateKbps,
            ["warmupTracks"] = options.WarmupTracks,
            ["scenarios"] = options.Scenarios,
            ["keepTempRoot"] = options.Keep,
        },
        ["templateFileBytes"] = templateBytes,
        ["results"] = results,
        ["failures"] = failures,
    };
}

static double Median(List<double> sorted)
{
    if (sorted.Count == 0) return 0;
    var mid = sorted.Count / 2;
    return sorted.Count % 2 == 1
        ? sorted[mid]
        : (sorted[mid - 1] + sorted[mid]) / 2.0;
}

static double Round(double value) => Math.Round(value, 3);

static string FormatTable(object summary)
{
    var results = (List<object>)((Dictionary<string, object?>)summary)["results"]!;
    var builder = new StringBuilder();
    builder.AppendLine("scenario                files    median ms     mean ms       min ms    files/s   MB/s");
    builder.AppendLine(new string('-', 92));
    var subs = new List<string>();
    foreach (var item in results)
    {
        var row = (Dictionary<string, object?>)item;
        var files = (int)row["files"]!;
        builder.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"{(string)row["scenario"]!,-22} {files,7} {((double)row["medianMs"]!),12:F1} " +
            $"{((double)row["meanMs"]!),12:F1} {((double)row["minMs"]!),12:F1} " +
            $"{((double)row["filesPerSecond"]!),10:F1} {((double)row["megaBytesPerSecond"]!),7:F2}"));
        var note = (string)row["note"]!;
        if (note.Length > 0) subs.Add($"  {row["scenario"]}: {note}");
        var subTimings = (Dictionary<string, object?>)row["subTimingsMsMedian"]!;
        foreach (var pair in subTimings)
        {
            subs.Add($"  {row["scenario"]} sub: {pair.Key} = {((double)pair.Value!):F1} ms median");
        }
    }

    if (subs.Count > 0)
    {
        builder.AppendLine();
        foreach (var line in subs) builder.AppendLine(line);
    }

    return builder.ToString().TrimEnd();
}
