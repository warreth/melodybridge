using MelodyBridge.Application.Services;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Audio;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Infrastructure.Tagging;
using MelodyBridge.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.ApplicationServices;

/// <summary>
/// The manual download service: one search box becomes a real plugin
/// query, a picked candidate is tagged and renamed on disk, and a pasted
/// link is named from its resolved metadata or the link itself. The tests
/// use real files and a real manager so the filename, tags and MELODY_ID
/// are read back from the result.
/// </summary>
[TestFixture]
public class ManualDownloadServiceTests
{
    private string _dir = null!;

    [SetUp]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"mb-manual-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>A plugin that records the query and writes a real MP3.</summary>
    private sealed class StubPlugin : IDownloader
    {
        public string Id => "stub";
        public string Name => "Stub Source";
        public PluginCapabilities Capabilities { get; init; } = PluginCapabilities.Any;
        public bool Available { get; init; } = true;
        public bool Succeeds { get; init; } = true;
        public string? Error { get; init; }
        public DownloaderSearchHit? Hit { get; init; }
        /// <summary>Container the stub writes. ".webm" encodes a real one
        /// that TagLib cannot tag, which is the identity-warning case.</summary>
        public string OutputExtension { get; init; } = ".mp3";
        /// <summary>Album tag the stub writes into the file, when set.</summary>
        public string? Album { get; init; }
        /// <summary>Track number tag the stub writes into the file, when set.</summary>
        public int? TrackNumber { get; init; }
        public string? LastOutputPath { get; private set; }
        /// <summary>Blocks the plugin until released, for concurrency tests.</summary>
        public TaskCompletionSource? Gate { get; init; }
        public int Entries => _entries;
        public int MaxConcurrent => _maxConcurrent;
        private int _entries;
        private int _concurrent;
        private int _maxConcurrent;
        private readonly object _concurrentLock = new();
        public TrackQuery? LastQuery { get; private set; }
        public string? LastSourceUrl { get; private set; }
        public DownloadQuality? LastQuality { get; private set; }

        public Task<bool> IsAvailableAsync(CancellationToken ct = default)
            => Task.FromResult(Available);

        public Task<DownloaderSearchHit?> SearchAsync(TrackQuery query, CancellationToken ct = default)
        {
            LastQuery = query;
            return Task.FromResult(Hit);
        }

        public Task<IReadOnlyList<DownloaderSearchHit>> SearchAllAsync(
            TrackQuery query, CancellationToken ct = default)
        {
            LastQuery = query;
            return Task.FromResult<IReadOnlyList<DownloaderSearchHit>>(
                Hit is null ? Array.Empty<DownloaderSearchHit>() : new[] { Hit });
        }

        public Task<CandidateAudioQuality?> ProbeQualityAsync(
            string sourceUrl, CancellationToken ct = default)
            => Task.FromResult<CandidateAudioQuality?>(null);

        public async Task<DownloaderDownloadResult> DownloadAsync(
            string sourceUrl, string outputDirectory, string? melodyId,
            DownloadQuality? quality = null, CancellationToken ct = default)
        {
            LastSourceUrl = sourceUrl;
            LastQuality = quality;
            Interlocked.Increment(ref _entries);
            var running = Interlocked.Increment(ref _concurrent);
            lock (_concurrentLock)
            {
                if (running > _maxConcurrent) _maxConcurrent = running;
            }
            try
            {
                if (!Succeeds)
                    return new DownloaderDownloadResult(false, null, Error ?? "the source failed");
                if (Gate is not null) await Gate.Task.WaitAsync(ct);

                Directory.CreateDirectory(outputDirectory);
                var path = Path.Combine(outputDirectory, $"{melodyId ?? "x"}{OutputExtension}");
                if (OutputExtension == ".webm") WriteWebm(path);
                else File.WriteAllBytes(path, TestAudio.MinimalMp3());
                LastOutputPath = path;
                if (Album is not null || TrackNumber is not null)
                {
                    TaglibHelper.WriteTags(path, album: Album,
                        track: TrackNumber is > 0 ? (uint)TrackNumber.Value : null);
                }
                return new DownloaderDownloadResult(true, path, null);
            }
            finally
            {
                Interlocked.Decrement(ref _concurrent);
            }
        }
    }

    private sealed class StubMetadataResolver(UrlTrackMetadata? result) : IUrlMetadataResolver
    {
        public int Calls { get; private set; }
        public string? LastUrl { get; private set; }

        public Task<UrlTrackMetadata?> ResolveAsync(string url, CancellationToken ct = default)
        {
            Calls++;
            LastUrl = url;
            return Task.FromResult(result);
        }
    }

    private static ManualDownloadService Service(
        IDownloader plugin, IUrlMetadataResolver? metadata = null)
        => Create(plugin, metadata).Service;

    private static (ManualDownloadService Service, DownloadManager Manager) Create(
        IDownloader plugin, IUrlMetadataResolver? metadata = null,
        DownloadThrottle? throttle = null)
    {
        var registry = new ListDownloaderRegistry(plugin);
        var manager = new DownloadManager(registry, NullLogger<DownloadManager>.Instance);
        return (new ManualDownloadService(
            manager, registry,
            metadata ?? new StubMetadataResolver(null),
            NullLogger<ManualDownloadService>.Instance, throttle), manager);
    }

    /// <summary>The same service over a real settings row, so the file
    /// name pattern under test is the library pattern from the database,
    /// read the same way the playlist pipeline reads it.</summary>
    private async Task<ManualDownloadService> ServiceWithPatternAsync(
        IDownloader plugin, string pattern)
    {
        var dbPath = Path.Combine(_dir, $"settings-{Guid.NewGuid():N}.db");
        var factory = new TestSqliteFactory(dbPath);
        using (var db = factory.CreateDbContext())
            await db.Database.EnsureCreatedAsync();
        var settings = new SettingsStore(factory);
        await settings.SetAsync(FileNamePattern.SettingKey, pattern);

        var registry = new ListDownloaderRegistry(plugin);
        var manager = new DownloadManager(registry, NullLogger<DownloadManager>.Instance);
        return new ManualDownloadService(
            manager, registry, new StubMetadataResolver(null),
            NullLogger<ManualDownloadService>.Instance, settings: settings);
    }

    /// <summary>A real one second opus-in-webm, a container TagLib cannot tag.</summary>
    private static void WriteWebm(string path) => TestAudio.WriteWebm(path);

    [TestCase("The Artist - The Song", "The Artist", "The Song")]
    [TestCase("  The Artist - The Song  ", "The Artist", "The Song")]
    [TestCase("A - B - C", "A", "B - C")]
    [TestCase("Just a title", "", "Just a title")]
    [TestCase("", "", "")]
    public void ParseQuery_SplitsArtistAndTitle(string raw, string artist, string title)
    {
        var parsed = ManualDownloadService.ParseQuery(raw);
        Assert.That(parsed.Artist, Is.EqualTo(artist));
        Assert.That(parsed.Title, Is.EqualTo(title));
    }

    [TestCase("https://www.youtube.com/watch?v=abc", true)]
    [TestCase("http://example.com/song", true)]
    [TestCase("ftp://example.com/song", false)]
    [TestCase("example.com/song", false)]
    [TestCase("", false)]
    public void TryParseLink_OnlyAcceptsHttpLinks(string value, bool expected)
    {
        Assert.That(ManualDownloadService.TryParseLink(value, out _), Is.EqualTo(expected));
    }

    [Test]
    public async Task Search_PassesTheSplitQueryToThePlugins()
    {
        var plugin = new StubPlugin
        {
            Hit = new DownloaderSearchHit(
                "The Song", "The Artist", "https://stub/1", TimeSpan.FromSeconds(2)),
        };
        var service = Service(plugin);

        var outcome = await service.SearchAsync("The Artist - The Song", DownloadQuality.Any);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Candidates, Has.Count.EqualTo(1));
            Assert.That(plugin.LastQuery, Is.Not.Null);
            Assert.That(plugin.LastQuery!.Artist, Is.EqualTo("The Artist"));
            Assert.That(plugin.LastQuery.Title, Is.EqualTo("The Song"));
        });
    }

    [Test]
    public async Task DownloadCandidate_WritesTagsMelodyIdAndACleanFileName()
    {
        var plugin = new StubPlugin
        {
            Hit = new DownloaderSearchHit(
                "The Song", "The Artist", "https://stub/1", TimeSpan.FromSeconds(2)),
        };
        var service = Service(plugin);
        var outcome = await service.SearchAsync("The Artist - The Song", DownloadQuality.Any);
        var candidate = outcome.Candidates.Single();

        var result = await service.DownloadCandidateAsync(
            "The Artist - The Song", candidate, _dir, DownloadQuality.Any);

        var expected = Path.Combine(_dir, "The Artist - The Song.mp3");
        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True, result.Error);
            Assert.That(result.FilePath, Is.EqualTo(expected));
            Assert.That(File.Exists(expected), Is.True, "the file is on disk");
            Assert.That(result.PluginName, Is.EqualTo("Stub Source"));
        });

        using var tags = TagLib.File.Create(expected);
        var melodyId = TaglibHelper.ReadMelodyId(expected);
        Assert.Multiple(() =>
        {
            Assert.That(tags.Tag.Title, Is.EqualTo("The Song"));
            Assert.That(tags.Tag.Performers, Does.Contain("The Artist"));
            Assert.That(melodyId, Does.StartWith("manual-"),
                "a manual file carries the identity the scanner uses");
            Assert.That(result.Warning, Is.Null, "a matching file needs no warning");
        });
    }

    [Test]
    public async Task DownloadCandidate_WithoutAnArtist_KeepsTheTitleAsTheFileName()
    {
        var plugin = new StubPlugin
        {
            Hit = new DownloaderSearchHit(
                "Only a title", null, "https://stub/1", TimeSpan.FromSeconds(2)),
        };
        var service = Service(plugin);

        var result = await service.DownloadCandidateAsync(
            "Only a title",
            new DownloadCandidate(
                plugin.Id, plugin.Name, "Only a title", null, TimeSpan.FromSeconds(2),
                null, "https://stub/1", MatchConfidence.High),
            _dir, DownloadQuality.Any);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True, result.Error);
            Assert.That(Path.GetFileName(result.FilePath), Is.EqualTo("Only a title.mp3"));
        });
    }

    [Test]
    public async Task DownloadCandidate_ReportsThePluginsRealFailure()
    {
        var plugin = new StubPlugin
        {
            Succeeds = false,
            Error = "the source is geo-blocked",
        };
        var (service, manager) = Create(plugin);
        var candidate = new DownloadCandidate(
            plugin.Id, plugin.Name, "The Song", "The Artist", null,
            null, "https://stub/1", MatchConfidence.High);

        var result = await service.DownloadCandidateAsync(
            "The Artist - The Song", candidate, _dir, DownloadQuality.Any);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Error, Does.Contain("geo-blocked"));

            var progress = manager.SnapshotProgress().Single();
            Assert.That(progress.Status, Is.EqualTo("failed"),
                "a failed pick must not leave the overview on downloading");
            Assert.That(progress.Plugin, Is.EqualTo(plugin.Name));
            Assert.That(progress.Warning, Does.Contain("geo-blocked"));
        });
    }

    [Test]
    public async Task DownloadUrl_ReportsTheRenamedFileAsDone()
    {
        var plugin = new StubPlugin();
        var metadata = new StubMetadataResolver(new UrlTrackMetadata(
            "Resolved Artist", "Resolved Title", TimeSpan.FromSeconds(2)));
        var (service, manager) = Create(plugin, metadata);

        var result = await service.DownloadUrlAsync(
            "https://example.com/song", null, null, _dir);

        Assert.That(result.Success, Is.True, result.Error);
        var progress = manager.SnapshotProgress().Single();
        Assert.Multiple(() =>
        {
            Assert.That(progress.Status, Is.EqualTo("done"));
            Assert.That(progress.Title, Is.EqualTo("Resolved Title"));
            Assert.That(progress.Plugin, Is.EqualTo(plugin.Name));
            Assert.That(progress.FilePath, Is.EqualTo(result.FilePath),
                "the overview must point at the renamed file, not the temporary one");
        });
    }

    [Test]
    public async Task DownloadUrl_ReportsTheSourcesFailureAsFailed()
    {
        var plugin = new StubPlugin
        {
            Succeeds = false,
            Error = "the source is geo-blocked",
        };
        var (service, manager) = Create(plugin);

        var result = await service.DownloadUrlAsync(
            "https://example.com/song", "Given Artist", "Given Title", _dir);

        Assert.That(result.Success, Is.False);
        Assert.That(result.Error, Does.Contain("geo-blocked"));
        var progress = manager.SnapshotProgress().Single();
        Assert.Multiple(() =>
        {
            Assert.That(progress.Status, Is.EqualTo("failed"));
            Assert.That(progress.Warning, Does.Contain("geo-blocked"));
        });
    }

    [Test]
    public async Task DownloadUrl_ResolvesMetadataWhenFieldsAreEmpty()
    {
        var plugin = new StubPlugin();
        var metadata = new StubMetadataResolver(new UrlTrackMetadata(
            "Resolved Artist", "Resolved Title", TimeSpan.FromSeconds(2)));
        var service = Service(plugin, metadata);

        var result = await service.DownloadUrlAsync(
            "https://example.com/song", null, null, _dir);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True, result.Error);
            Assert.That(metadata.Calls, Is.EqualTo(1));
            Assert.That(metadata.LastUrl, Is.EqualTo("https://example.com/song"));
            Assert.That(Path.GetFileName(result.FilePath),
                Is.EqualTo("Resolved Artist - Resolved Title.mp3"));
            Assert.That(plugin.LastSourceUrl, Is.EqualTo("https://example.com/song"));
        });

        using var tags = TagLib.File.Create(result.FilePath!);
        Assert.Multiple(() =>
        {
            Assert.That(tags.Tag.Title, Is.EqualTo("Resolved Title"));
            Assert.That(tags.Tag.Performers, Does.Contain("Resolved Artist"));
            Assert.That(TaglibHelper.ReadMelodyId(result.FilePath!), Does.StartWith("manual-"),
                "a direct link download is scannable too");
        });
    }

    [Test]
    public async Task DownloadUrl_DoesNotRepeatTheArtistFromTheSourceTitle()
    {
        var plugin = new StubPlugin();
        var metadata = new StubMetadataResolver(new UrlTrackMetadata(
            "Daft Punk", "Daft Punk - Get Lucky", TimeSpan.FromSeconds(2)));
        var service = Service(plugin, metadata);

        var result = await service.DownloadUrlAsync(
            "https://example.com/get-lucky", null, null, _dir);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True, result.Error);
            Assert.That(Path.GetFileName(result.FilePath),
                Is.EqualTo("Daft Punk - Get Lucky.mp3"));
        });

        using var tags = TagLib.File.Create(result.FilePath!);
        Assert.That(tags.Tag.Title, Is.EqualTo("Get Lucky"));
    }

    [Test]
    public async Task DownloadUrl_KeepsTheUsersOwnFieldsAndSkipsResolution()
    {
        var plugin = new StubPlugin();
        var metadata = new StubMetadataResolver(null);
        var service = Service(plugin, metadata);

        var result = await service.DownloadUrlAsync(
            "https://example.com/song", "Given Artist", "Given Title", _dir);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True, result.Error);
            Assert.That(metadata.Calls, Is.Zero,
                "both fields are already known; the link does not need a lookup");
            Assert.That(Path.GetFileName(result.FilePath),
                Is.EqualTo("Given Artist - Given Title.mp3"));
        });
    }

    [Test]
    public async Task DownloadUrl_WithoutMetadata_UsesTheLinkSlug()
    {
        var plugin = new StubPlugin();
        var service = Service(plugin); // the resolver returns null

        var result = await service.DownloadUrlAsync(
            "https://example.com/the-greatest_song", null, null, _dir);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True, result.Error);
            Assert.That(Path.GetFileName(result.FilePath), Is.EqualTo("the greatest song.mp3"));
        });
    }

    [Test]
    public async Task DownloadUrl_RejectsSomethingThatIsNotALink()
    {
        var plugin = new StubPlugin();
        var service = Service(plugin);

        var result = await service.DownloadUrlAsync("not a link", null, null, _dir);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Error, Does.Contain("http"));
            Assert.That(plugin.LastSourceUrl, Is.Null, "nothing was downloaded");
        });
    }

    [Test]
    public async Task DownloadUrl_ContainerWithoutTagSupport_WarnsThatTheScannerWillSkipIt()
    {
        // A real opus-in-webm: the audio is fine, but the container cannot
        // carry a MELODY_ID, so the scanner would skip it. The result must
        // say so and flag the id, so the page can drop its promise.
        var plugin = new StubPlugin { OutputExtension = ".webm" };
        var service = Service(plugin);

        var result = await service.DownloadUrlAsync(
            "https://example.com/webm-song", "The Artist", "The Song", _dir);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True, result.Error);
            Assert.That(result.FilePath, Is.Not.Null);
            Assert.That(Path.GetExtension(result.FilePath!), Is.EqualTo(".webm"));
            Assert.That(result.LibraryIdMissing, Is.True,
                "the page hides the library promise only for this flag");
            Assert.That(result.Warning, Does.Contain("library id"));
            Assert.That(TaglibHelper.ReadMelodyId(result.FilePath!), Is.Null,
                "the warning tells the truth: the file carries no id");
        });
    }

    [Test]
    public async Task ConcurrentManualDownloads_ShareOneGlobalSlot()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new StubPlugin { Gate = gate };
        var (service, _) = Create(plugin, throttle: new DownloadThrottle(1));

        var first = service.DownloadUrlAsync(
            "https://example.com/one", "Artist A", "One", _dir);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (plugin.Entries == 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.That(plugin.Entries, Is.EqualTo(1), "the first download reached the plugin");

        var second = service.DownloadUrlAsync(
            "https://example.com/two", "Artist B", "Two", _dir);
        await Task.Delay(300);
        Assert.That(plugin.Entries, Is.EqualTo(1),
            "a second manual download waits for the one global slot");

        gate.SetResult();
        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Multiple(() =>
        {
            Assert.That(results.All(r => r.Success), Is.True,
                string.Join("; ", results.Select(r => r.Error)));
            Assert.That(plugin.MaxConcurrent, Is.EqualTo(1),
                "the two downloads never overlapped");
        });
    }

    [Test]
    public async Task DownloadCandidate_FlagsARealLengthMismatchButKeepsTheFile()
    {
        // The candidate says four minutes; the stub writes a one-second
        // MP3. ffprobe sees the difference, and the file survives because
        // the human made the pick. This is the honest warning path.
        var plugin = new StubPlugin
        {
            Hit = new DownloaderSearchHit(
                "Long Song", "The Artist", "https://stub/1", TimeSpan.FromMinutes(4)),
        };
        var service = Service(plugin);
        var outcome = await service.SearchAsync("The Artist - Long Song", DownloadQuality.Any);

        var result = await service.DownloadCandidateAsync(
            "The Artist - Long Song", outcome.Candidates.Single(), _dir, DownloadQuality.Any);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True, result.Error);
            Assert.That(File.Exists(result.FilePath), Is.True);
            Assert.That(result.Warning, Is.Not.Null.And.Contain("differs"));
        });
    }

    [Test]
    public async Task DownloadQuery_UsesWaterfallDefaultsAndTagsResult()
    {
        var plugin = new StubPlugin
        {
            Hit = new DownloaderSearchHit(
                "Waterfall Song", "Waterfall Artist", "https://stub/wf-1", TimeSpan.FromSeconds(1)),
        };
        var service = Service(plugin);

        var result = await service.DownloadQueryAsync(
            "Waterfall Artist - Waterfall Song", _dir, DownloadQuality.Any);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True, result.Error);
            Assert.That(plugin.LastQuery?.Artist, Is.EqualTo("Waterfall Artist"));
            Assert.That(plugin.LastQuery?.Title, Is.EqualTo("Waterfall Song"));
            Assert.That(result.FilePath, Is.Not.Null);
            Assert.That(File.Exists(result.FilePath!), Is.True);
            Assert.That(TaglibHelper.ReadMelodyId(result.FilePath!), Does.StartWith("manual-"));
        });
    }

    [Test]
    public async Task DownloadCandidate_CustomPattern_UsesAlbumAndTrackFromTheFileTags()
    {
        // The library pattern names playlist files with every token,
        // album and track included. A manual download has no track row,
        // so the tokens come from the tags the plugin left in the file.
        var plugin = new StubPlugin
        {
            Album = "Random Access Memories",
            TrackNumber = 3,
            Hit = new DownloaderSearchHit(
                "Get Lucky", "Daft Punk", "https://stub/1", TimeSpan.FromSeconds(2)),
        };
        var service = await ServiceWithPatternAsync(
            plugin, "{track} - {artist} - {title} ({album})");
        var outcome = await service.SearchAsync("Daft Punk - Get Lucky", DownloadQuality.Any);

        var result = await service.DownloadCandidateAsync(
            "Daft Punk - Get Lucky", outcome.Candidates.Single(), _dir, DownloadQuality.Any);

        var expected = Path.Combine(
            _dir, "03 - Daft Punk - Get Lucky (Random Access Memories).mp3");
        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True, result.Error);
            Assert.That(result.FilePath, Is.EqualTo(expected));
            Assert.That(Path.GetDirectoryName(result.FilePath!), Is.EqualTo(_dir));
            Assert.That(File.Exists(expected), Is.True, "the file is on disk under the pattern name");
        });
    }

    [Test]
    public async Task DownloadUrl_SourcePattern_KeepsThePluginFileName()
    {
        // {source} is the explicit keep-the-plugin-name choice. The
        // playlist pipeline leaves that file alone, and a manual
        // download must not rename it to "Artist - Title" either.
        var plugin = new StubPlugin();
        var service = await ServiceWithPatternAsync(plugin, FileNamePattern.SourceToken);

        var result = await service.DownloadUrlAsync(
            "https://example.com/song", "Given Artist", "Given Title", _dir);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True, result.Error);
            Assert.That(result.FilePath, Is.EqualTo(plugin.LastOutputPath),
                "the plugin name is kept untouched");
            Assert.That(Path.GetDirectoryName(result.FilePath!), Is.EqualTo(_dir));
            Assert.That(Path.GetFileName(result.FilePath!), Does.StartWith("manual-"));
            Assert.That(File.Exists(Path.Combine(_dir, "Given Artist - Given Title.mp3")), Is.False,
                "no pattern name is invented over the source name");
        });
    }

    [Test]
    public async Task DownloadUrl_DefaultPattern_SanitizesForbiddenCharacters()
    {
        // Artist and title text reaches the file name verbatim through
        // the pattern, so characters that are separators or reserved
        // on some platform must become underscores, never a new folder
        // or a file that Windows refuses.
        var plugin = new StubPlugin();
        var service = Service(plugin);

        var result = await service.DownloadUrlAsync(
            "https://example.com/song", "AC/DC: Live*", "Song? <One> \"Quote\" | Pipe", _dir);

        var expected = Path.Combine(_dir, "AC_DC_ Live_ - Song_ _One_ _Quote_ _ Pipe.mp3");
        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True, result.Error);
            Assert.That(result.FilePath, Is.EqualTo(expected));
            Assert.That(Path.GetDirectoryName(result.FilePath!), Is.EqualTo(_dir),
                "a slash in the artist must not escape into a subfolder");
            Assert.That(File.Exists(expected), Is.True);
        });
    }

    [Test]
    public async Task DownloadCandidate_TakenPlainName_GetsNumberedSuffixAndKeepsTheOtherFile()
    {
        // The plain pattern name is already taken in the folder. Like
        // the playlist pipeline, the manual download takes the numbered
        // name and the file that was there keeps its bytes.
        var plugin = new StubPlugin
        {
            Hit = new DownloaderSearchHit(
                "The Song", "The Artist", "https://stub/1", TimeSpan.FromSeconds(2)),
        };
        var service = Service(plugin);
        var outcome = await service.SearchAsync("The Artist - The Song", DownloadQuality.Any);
        var plain = Path.Combine(_dir, "The Artist - The Song.mp3");
        await File.WriteAllTextAsync(plain, "do not touch");

        var result = await service.DownloadCandidateAsync(
            "The Artist - The Song", outcome.Candidates.Single(), _dir, DownloadQuality.Any);

        var expected = Path.Combine(_dir, "The Artist - The Song (2).mp3");
        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True, result.Error);
            Assert.That(result.FilePath, Is.EqualTo(expected));
            Assert.That(Path.GetDirectoryName(result.FilePath!), Is.EqualTo(_dir));
            Assert.That(File.Exists(expected), Is.True);
            Assert.That(File.ReadAllText(plain), Is.EqualTo("do not touch"),
                "the file already holding the plain name is never overwritten");
        });
    }

    private sealed class CapturingDownloadManager : IDownloadManager
    {
        public DownloadFallback? LastFallback { get; private set; }
        public TrackQuery? LastQuery { get; private set; }

        public Task<IReadOnlyList<DownloadCandidate>> SearchCandidatesAsync(
            TrackQuery query, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<DownloadCandidate>>(Array.Empty<DownloadCandidate>());

        public Task<IReadOnlyList<DownloadCandidate>> SearchCandidatesAsync(
            TrackQuery query, Action<DownloadCandidate>? onCandidate, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<DownloadCandidate>>(Array.Empty<DownloadCandidate>());

        public Task<SourceSearchOutcome> SearchCandidatesDetailedAsync(
            TrackQuery query, Action<DownloadCandidate>? onCandidate, CancellationToken ct = default)
            => Task.FromResult(new SourceSearchOutcome(
                Array.Empty<DownloadCandidate>(), Array.Empty<SourceSearchProblem>()));

        public Task<CandidateAudioQuality?> ProbeQualityAsync(
            string pluginId, string sourceUrl, CancellationToken ct = default)
            => Task.FromResult<CandidateAudioQuality?>(null);

        public Task<string?> DownloadTrackAsync(
            TrackQuery query, string outputDirectory, string melodyId,
            DownloadFallback? fallback = null, string? avoidPluginId = null,
            CancellationToken ct = default, DownloadJournal? journal = null)
        {
            LastQuery = query;
            LastFallback = fallback;
            var path = Path.Combine(outputDirectory, $"{melodyId}.mp3");
            File.WriteAllBytes(path, TestAudio.MinimalMp3());
            return Task.FromResult<string?>(path);
        }

        public Task<string?> DownloadAsync(
            string sourceUrl, string outputDirectory, string melodyId, CancellationToken ct = default)
            => Task.FromResult<string?>(null);

        public Task<string?> DownloadCandidateAsync(
            DownloadCandidate candidate, TrackQuery query, string outputDirectory,
            string melodyId, CancellationToken ct = default)
            => Task.FromResult<string?>(null);

        public IReadOnlyList<DownloadProgress> SnapshotProgress() => Array.Empty<DownloadProgress>();
        public string? LastPluginId(string melodyId) => "stub";
        public string? LastAttemptedPluginId(string melodyId) => "stub";
        public string? LastFailure(string melodyId) => null;
        public void ReportProgress(DownloadProgress progress) { }
    }

    [Test]
    public async Task DownloadQuery_DerivesFallbackPolicyFromTargetPlaylist()
    {
        var dbPath = Path.Combine(_dir, "state", "manual-fallback.db");
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        var factory = new TestSqliteFactory(dbPath);
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
            db.Playlists.AddRange(
                new PlaylistEntity
                {
                    Id = SystemPlaylists.DownloadsId,
                    Name = "Downloads",
                    SourceUrl = "system:downloads",
                    IsSystemDownloads = true,
                    PreferredFormat = SystemPlaylists.DownloadsQuality,
                    StrictQuality = false,
                    AllowContainerChange = true,
                },
                new PlaylistEntity
                {
                    Id = "pl-loose-same-container",
                    Name = "Same Container",
                    SourceUrl = "test:1",
                    StrictQuality = false,
                    AllowContainerChange = false,
                },
                new PlaylistEntity
                {
                    Id = "pl-strict",
                    Name = "Strict",
                    SourceUrl = "test:2",
                    StrictQuality = true,
                    AllowContainerChange = true,
                });
            await db.SaveChangesAsync();
        }

        var sc = new ServiceCollection();
        sc.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(factory);
        sc.AddSingleton(new PlaylistStore(
            factory, Array.Empty<ISourceProvider>(), new CapturingDownloadManager(),
            NullLogger<PlaylistStore>.Instance));
        using var provider = sc.BuildServiceProvider();

        var capturing = new CapturingDownloadManager();
        var plugin = new StubPlugin();
        var service = new ManualDownloadService(
            capturing,
            new ListDownloaderRegistry(plugin),
            new StubMetadataResolver(null),
            NullLogger<ManualDownloadService>.Instance,
            scopes: provider.GetRequiredService<IServiceScopeFactory>());

        var r1 = await service.DownloadQueryAsync(
            "Artist - Track One", _dir, DownloadQuality.Any, SystemPlaylists.DownloadsId);
        Assert.That(r1.Success, Is.True, r1.Error);
        Assert.That(capturing.LastFallback, Is.EqualTo(new DownloadFallback(AllowContainerChange: true)));

        var r2 = await service.DownloadQueryAsync(
            "Artist - Track Two", _dir, DownloadQuality.Any, "pl-loose-same-container");
        Assert.That(r2.Success, Is.True, r2.Error);
        Assert.That(capturing.LastFallback, Is.EqualTo(new DownloadFallback(AllowContainerChange: false)));

        var r3 = await service.DownloadQueryAsync(
            "Artist - Track Three", _dir, DownloadQuality.Any, "pl-strict");
        Assert.That(r3.Success, Is.True, r3.Error);
        Assert.That(capturing.LastFallback, Is.Null);
    }
}
