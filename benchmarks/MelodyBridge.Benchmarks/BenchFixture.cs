using System.Diagnostics;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Infrastructure.Tagging;
using Microsoft.EntityFrameworkCore;

namespace MelodyBridge.Benchmarks;

public sealed class BenchOptions
{
    public int Tracks { get; set; } = 500;
    public int Reps { get; set; } = 3;
    public int Seconds { get; set; } = 10;
    public int BitrateKbps { get; set; } = 128;
    public int WarmupTracks { get; set; } = 20;
    public IReadOnlyList<string> Scenarios { get; set; } = Array.Empty<string>();
    public string Root { get; set; } = string.Empty;
    public string JsonPath { get; set; } = "benchmark-results.json";
    public bool Keep { get; set; }

    public static readonly string[] AllScenarios =
    [
        "move-off", "move-archive", "hardlink", "scanner", "cleanup", "renamer",
        "archive-opus", "cross-device",
    ];

    public static BenchOptions Parse(string[] args)
    {
        var options = new BenchOptions
        {
            Root = Path.Combine(Path.GetTempPath(), $"mb-bench-{Guid.NewGuid():N}"),
        };
        var scenarios = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            string Value()
                => i + 1 < args.Length
                    ? args[++i]
                    : throw new ArgumentException($"missing value for {args[i]}");
            switch (args[i])
            {
                case "--tracks": options.Tracks = int.Parse(Value()); break;
                case "--reps": options.Reps = int.Parse(Value()); break;
                case "--seconds": options.Seconds = int.Parse(Value()); break;
                case "--bitrate-kbps": options.BitrateKbps = int.Parse(Value()); break;
                case "--warmup": options.WarmupTracks = int.Parse(Value()); break;
                case "--scenario":
                    scenarios.AddRange(Value().Split(',', StringSplitOptions.RemoveEmptyEntries));
                    break;
                case "--root": options.Root = Value(); break;
                case "--json": options.JsonPath = Value(); break;
                case "--keep": options.Keep = true; break;
                case "--help":
                case "-h":
                    throw new HelpRequestedException();
                default:
                    throw new ArgumentException($"unknown argument {args[i]}");
            }
        }

        if (options.Tracks < 1) throw new ArgumentException("--tracks must be at least 1");
        if (options.Reps < 1) throw new ArgumentException("--reps must be at least 1");
        if (options.Seconds < 1) throw new ArgumentException("--seconds must be at least 1");
        if (options.BitrateKbps < 1) throw new ArgumentException("--bitrate-kbps must be at least 1");
        if (options.WarmupTracks < 0) throw new ArgumentException("--warmup must be 0 or more");
        foreach (var scenario in scenarios)
        {
            if (!AllScenarios.Contains(scenario))
                throw new ArgumentException(
                    $"unknown scenario {scenario}; known: {string.Join(", ", AllScenarios)}");
        }
        options.Scenarios = scenarios.Count > 0 ? scenarios : AllScenarios;
        return options;
    }

    public static void PrintUsage()
    {
        Console.WriteLine(
            "usage: dotnet run --project benchmarks/MelodyBridge.Benchmarks -c Release -- [options]\n" +
            "  --tracks N         tracks per scenario rep (default 500)\n" +
            "  --reps N           timed reps per scenario (default 3)\n" +
            "  --seconds N        length of each generated audio file (default 10)\n" +
            "  --bitrate-kbps N   audio bitrate of generated files (default 128)\n" +
            "  --warmup N         untimed warmup tracks per scenario, 0 disables (default 20)\n" +
            "  --scenario a,b     subset of: " + string.Join(", ", AllScenarios) + " (default all)\n" +
            "  --root PATH        temp root for databases and audio (default under the system temp folder)\n" +
            "  --json PATH        machine readable result file (default benchmark-results.json)\n" +
            "  --keep             keep the temp root after the run (default: delete it)");
    }
}

public sealed class HelpRequestedException : Exception
{
}

/// <summary>One timed rep of one scenario, plus separable sub timings.</summary>
public sealed class RepResult
{
    public int Rep { get; set; }
    /// <summary>Files the wall time covers (subset scenarios cover fewer).</summary>
    public int Files { get; set; }
    public double WallMs { get; set; }
    public double SetupMs { get; set; }
    public Dictionary<string, double> SubMs { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, long> Counts { get; set; } = new(StringComparer.Ordinal);
    public string Note { get; set; } = string.Empty;
}

public sealed record ScenarioRun(string Name, int Files, RepResult Rep);

/// <summary>
/// Shared fixture: one ffmpeg template file, cloned and tagged through
/// TaglibHelper for every generated track. Cloning one template keeps
/// setup identical across reps and scenarios; the template itself is a
/// real ffmpeg encode.
/// </summary>
public sealed class BenchEnv
{
    public BenchOptions Options { get; }
    public string Root { get; }
    public string TemplatePath { get; }
    public long TemplateBytes { get; }

    private BenchEnv(BenchOptions options, string templatePath, long templateBytes)
    {
        Options = options;
        Root = options.Root;
        TemplatePath = templatePath;
        TemplateBytes = templateBytes;
    }

    public static BenchEnv Create(BenchOptions options)
    {
        Directory.CreateDirectory(options.Root);
        var templatePath = Path.Combine(options.Root, "template.mp3");
        var ffmpeg = ResolveTool("ffmpeg")
            ?? throw new InvalidOperationException(
                "ffmpeg not found on PATH; the harness generates its audio with ffmpeg");
        var start = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[]
                 {
                     "-y", "-v", "error", "-f", "lavfi", "-i",
                     "sine=frequency=440:sample_rate=44100",
                     "-t", options.Seconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                     "-c:a", "libmp3lame", "-b:a", $"{options.BitrateKbps}k", templatePath,
                 })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("ffmpeg did not start");
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit(120_000);
        if (process.ExitCode != 0 || !File.Exists(templatePath))
            throw new InvalidOperationException($"ffmpeg template encode failed: {error.Trim()}");

        var bytes = new FileInfo(templatePath).Length;
        // Guard the disk budget: the largest scenario holds about three
        // copies of the corpus at once (cleanup) plus archive copies.
        var worstCase = bytes * options.Tracks * 3L;
        if (worstCase > 1_900_000_000L)
        {
            throw new InvalidOperationException(
                $"refusing to run: {options.Tracks} tracks of {bytes} bytes would put about " +
                $"{worstCase / 1_000_000} MB in temp data per rep (budget 1900 MB); " +
                "lower --tracks, --seconds or --bitrate-kbps");
        }

        return new BenchEnv(options, templatePath, bytes);
    }

    public static string? ResolveTool(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, name);
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    public static string MelodyIdFor(int index, string prefix = "bench") => $"{prefix}-{index:D4}";
    public static string TitleFor(int index) => $"Track {index:D4}";
    public static string ArtistFor(int index) => $"Bench Artist {index % 20:D2}";
    public static string AlbumFor(int index) => $"Bench Album {index % 10:D2}";

    /// <summary>Copies the template to its destination and tags it through
    /// TaglibHelper, MELODY_ID included, then reads the id back.</summary>
    public string GenerateTrackFile(
        string destination, int index, string melodyPrefix = "bench",
        string? title = null, string? artist = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(TemplatePath, destination, overwrite: false);
        TaglibHelper.WriteTags(destination,
            title: title ?? TitleFor(index),
            artist: artist ?? ArtistFor(index),
            album: AlbumFor(index));
        var melodyId = MelodyIdFor(index, melodyPrefix);
        TaglibHelper.WriteMelodyId(destination, melodyId);
        var readBack = TaglibHelper.ReadMelodyId(destination);
        if (!string.Equals(readBack, melodyId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"generated file {destination} does not carry its MELODY_ID ({readBack ?? "none"})");
        }

        return destination;
    }

    public TrackEntity NewTrack(
        int index, string playlistId, string path, string status,
        string melodyPrefix = "bench", string? title = null, string? artist = null,
        DateTime? addedAt = null)
        => new()
        {
            MelodyId = MelodyIdFor(index, melodyPrefix),
            Title = title ?? TitleFor(index),
            Artist = artist ?? ArtistFor(index),
            Album = AlbumFor(index),
            DownloadStatus = status,
            CurrentPath = path,
            MediaType = "mp3",
            Bitrate = Options.BitrateKbps,
            FileSizeBytes = TemplateBytes,
            DurationMs = Options.Seconds * 1000L,
            Position = index,
            PlaylistEntityId = playlistId,
            AddedAt = addedAt ?? DateTime.UtcNow,
            LastSeenAt = DateTime.UtcNow,
        };

    public string NewRepDir(string scenario, int rep)
    {
        var dir = Path.Combine(Root, $"{scenario}-rep{rep}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public void DeleteRepDir(string dir)
    {
        if (Options.Keep) return;
        try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        SqliteDatabase.DeleteSidecars(Path.Combine(dir, "bench.db"));
    }
}

/// <summary>SQLite factory over a real database file, pooling off and the
/// same busy timeout as the server (Program.cs registers the context the
/// same way). Each rep gets its own file.</summary>
public sealed class BenchSqliteFactory(string dbPath) : IDbContextFactory<MelodyBridgeDbContext>
{
    public MelodyBridgeDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<MelodyBridgeDbContext>()
            .UseSqlite(
                $"Data Source={dbPath};Pooling=False;" +
                $"Default Timeout={SqliteDatabase.BusyTimeoutSeconds}")
            .Options;
        return new MelodyBridgeDbContext(options);
    }

    public Task<MelodyBridgeDbContext> CreateDbContextAsync(CancellationToken ct = default)
        => Task.FromResult(CreateDbContext());
}

/// <summary>One rep worth of isolated state: temp folders, a fresh
/// database with the repo schema in WAL mode, and the settings rows the
/// measured services read.</summary>
public sealed class RepScope : IAsyncDisposable
{
    public string Dir { get; }
    public string MusicPath { get; }
    public string ArchiveRoot { get; }
    public BenchSqliteFactory Factory { get; }
    public SettingsStore Settings { get; }

    private readonly BenchEnv _env;

    private RepScope(BenchEnv env, string dir, BenchSqliteFactory factory)
    {
        _env = env;
        Dir = dir;
        MusicPath = Path.Combine(dir, "music");
        ArchiveRoot = Path.Combine(dir, "archive");
        Factory = factory;
        Settings = new SettingsStore(factory);
    }

    public static async Task<RepScope> CreateAsync(BenchEnv env, string scenario, int rep)
    {
        var dir = env.NewRepDir(scenario, rep);
        Directory.CreateDirectory(Path.Combine(dir, "music"));
        Directory.CreateDirectory(Path.Combine(dir, "archive"));
        var factory = new BenchSqliteFactory(Path.Combine(dir, "bench.db"));
        var scope = new RepScope(env, dir, factory);
        await using (var db = await factory.CreateDbContextAsync())
            await db.Database.EnsureCreatedAsync();
        await SqliteDatabase.EnableWalAsync(Path.Combine(dir, "bench.db"));
        await scope.Settings.SetAsync("music_path", scope.MusicPath);
        await scope.Settings.SetAsync("playlist_folders", "true");
        await scope.Settings.SetAsync("dedup_enabled", "true");
        return scope;
    }

    public async Task SeedAsync(Action<MelodyBridgeDbContext> seed)
    {
        await using var db = await Factory.CreateDbContextAsync();
        seed(db);
        await db.SaveChangesAsync();
    }

    public ValueTask DisposeAsync()
    {
        _env.DeleteRepDir(Dir);
        return ValueTask.CompletedTask;
    }
}

public static class BenchTimer
{
    public static async Task<(double Ms, T Result)> TimeAsync<T>(Func<Task<T>> work)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = await work();
        stopwatch.Stop();
        return (stopwatch.Elapsed.TotalMilliseconds, result);
    }
}
