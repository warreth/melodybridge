using System.Text.Json.Nodes;

namespace MelodyStack.LiveE2E;

/// <summary>
/// The five real end-to-end scenarios. Every assertion reads the live
/// Jellyfin, MelodyBridge or MelodyBrain process, the files on disk, or the
/// SQLite state those processes wrote. Nothing is mocked.
/// </summary>
[TestFixture]
[Category("LiveE2E")]
public sealed partial class LiveStackScenarios
{
    private JellyfinService _jellyfin = null!;
    private MelodyBridgeService _bridge = null!;
    private MelodyBrainService _brain = null!;
    private BaselineMeta _meta = null!;
    private JsonNode _bundleMeta = null!;
    private string _musicRoot = string.Empty;
    private string _managedRoot = string.Empty;
    private string _logs = string.Empty;
    private string _jellyfinVersion = string.Empty;
    private DateTimeOffset _scenarioStarted;

    private readonly List<DownloadedTrack> _tracks = new();
    private readonly List<DownloadedTrack> _prefetched = new();

    private sealed record BaselineMeta(
        string JellyfinVersion,
        string ProductName,
        string UserId,
        string Username,
        string Password,
        string ApiKey);

    private sealed class DownloadedTrack
    {
        public string Artist { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string Path { get; init; } = string.Empty;
        public string MelodyId { get; init; } = string.Empty;
        public AudioProbe Probe { get; init; } = null!;
        public string ManagedPath { get; set; } = string.Empty;
        public long ManagedInode { get; set; }
        public long DownloadTrackId { get; set; }
        public JellyfinAudio Item { get; set; } = null!;

        public string Label => $"{Artist} - {Title}";
    }

    [OneTimeSetUp]
    public async Task StartLiveStackChecks()
    {
        if (!string.Equals(E2E.Optional("E2E_MODE"), "run", StringComparison.OrdinalIgnoreCase))
            Assert.Ignore("Live scenarios run only with E2E_MODE=run.");

        E2E.Section("Anti-fake runtime checks");

        var metaPath = E2E.Required("E2E_BASELINE_META");
        var metaNode = E2E.Parse(await File.ReadAllTextAsync(metaPath), "baseline-meta.json");
        _meta = new BaselineMeta(
            E2E.ReadString(metaNode, "jellyfin_version"),
            E2E.ReadString(metaNode, "product_name"),
            E2E.ReadString(metaNode, "user_id"),
            E2E.ReadString(metaNode, "username"),
            E2E.ReadString(metaNode, "password"),
            E2E.ReadString(metaNode, "api_key"));
        Assert.That(_meta.ApiKey, Is.Not.Empty);
        Assert.That(_meta.UserId, Is.Not.Empty);

        _musicRoot = E2E.Required("E2E_MUSIC_ROOT");
        _managedRoot = E2E.Required("E2E_MANAGED_LIBRARY");
        _logs = E2E.Required("E2E_LOGS");
        Assert.That(Directory.Exists(_managedRoot), Is.True,
            $"The managed Jellyfin library folder is missing: {_managedRoot}");

        _jellyfin = new JellyfinService(
            E2E.Url("E2E_JELLYFIN_URL"), _meta.ApiKey, _meta.UserId);
        _bridge = new MelodyBridgeService(
            E2E.Url("E2E_BRIDGE_URL"), E2E.Required("E2E_BRIDGE_API_KEY"),
            E2E.Required("E2E_BRIDGE_DB"));
        _brain = new MelodyBrainService(
            E2E.Url("E2E_BRAIN_URL"), E2E.Required("E2E_BRAIN_DB"),
            E2E.Required("E2E_MODEL_PATH"));

        // Jellyfin: a real server, not a stand-in.
        var publicInfo = await _jellyfin.PublicInfoAsync();
        _jellyfinVersion = E2E.ReadString(publicInfo, "Version");
        var productName = E2E.ReadString(publicInfo, "ProductName");
        Assert.Multiple(() =>
        {
            Assert.That(productName, Is.EqualTo("Jellyfin Server"),
                "The live server did not identify itself as Jellyfin Server.");
            Assert.That(_jellyfinVersion, Does.Match(@"^\d+\.\d+(\.\d+)?$"),
                "The live Jellyfin version is not a real release number.");
            Assert.That(_jellyfinVersion, Is.EqualTo(_meta.JellyfinVersion),
                "The running Jellyfin version differs from the cached baseline.");
        });
        var serverInfo = await _jellyfin.ServerInfoAsync();
        Assert.That(E2E.ReadString(serverInfo, "Id"),
            Is.EqualTo(E2E.ReadString(publicInfo, "Id")),
            "The authenticated Jellyfin API reports a different server id.");
        var users = await _jellyfin.UsersAsync();
        Assert.That(users.Any(user => E2E.ReadString(user, "Id") == _meta.UserId), Is.True,
            "The baseline admin user does not exist on the live Jellyfin server.");

        // MelodyBridge: the real application over its real v1 API.
        var health = await _bridge.HealthAsync();
        Assert.Multiple(() =>
        {
            Assert.That(E2E.ReadString(health, "status"), Is.EqualTo("ok"));
            Assert.That(E2E.ReadString(health, "app"), Is.EqualTo("MelodyBridge"));
            Assert.That(E2E.ReadString(health, "version"), Is.Not.Empty);
            Assert.That(E2E.ReadString(health, "downloads_playlist_id"),
                Is.EqualTo("system-downloads"));
            Assert.That(E2E.ReadString(health, "liked_playlist_id"),
                Is.EqualTo("system-liked"));
        });

        // MelodyBrain: the real Lite 1M bundle, never the dev/synthetic one.
        var model = await _brain.ModelAsync();
        var modelPath = Path.Combine(_brain.ModelPath, "bundle_meta.json");
        Assert.That(File.Exists(modelPath), Is.True,
            $"The real Lite bundle metadata is missing at {modelPath}.");
        _bundleMeta = E2E.Parse(await File.ReadAllTextAsync(modelPath), "bundle_meta.json");
        var tracks = E2E.ReadLong(model, "tracks") ?? 0;
        var artists = E2E.ReadLong(model, "artists") ?? 0;
        Assert.Multiple(() =>
        {
            Assert.That(E2E.ReadString(model, "tier"), Is.EqualTo("lite"),
                "MelodyBrain is not running the Lite model.");
            Assert.That(tracks, Is.GreaterThanOrEqualTo(1_000_000),
                "MelodyBrain's model has fewer than one million tracks.");
            Assert.That(artists, Is.GreaterThanOrEqualTo(100_000),
                "MelodyBrain's model has too few artists for the real Lite bundle.");
            Assert.That(E2E.ReadString(model, "version"),
                Is.EqualTo(E2E.ReadString(_bundleMeta, "version")));
            Assert.That(E2E.ReadLong(_bundleMeta, "tracks"), Is.EqualTo(tracks));
            Assert.That(E2E.ReadLong(_bundleMeta, "artists"), Is.EqualTo(artists));
        });
        var bundleSha = E2E.ReadString(_bundleMeta, "sha256");
        var modelSha = E2E.ReadString(model, "sha256");
        if (bundleSha.Length > 0 && modelSha.Length > 0)
            Assert.That(modelSha, Is.EqualTo(bundleSha),
                "The loaded model checksum differs from the cached bundle.");
        Assert.That(File.Exists(Path.Combine(_brain.ModelPath, "brain.sqlite")), Is.True);
        Assert.That(File.Exists(Path.Combine(_brain.ModelPath, "vectors.usearch")), Is.True);

        var realTrack = await new HttpApi("melodybrain", E2E.Url("E2E_BRAIN_URL"))
            .GetAsync("/api/tracks/resolve?artist=Daft%20Punk&title=One%20More%20Time");
        Assert.That(realTrack.Ok, Is.True, realTrack.ToString());
        Assert.That(E2E.ReadBool(realTrack.Json, "found"), Is.True,
            "The real Lite model could not resolve a well-known track.");
        Assert.That(E2E.ReadString(realTrack.Json?["track"], "title"),
            Is.EqualTo("One More Time"));

        E2E.Log($"Jellyfin Server {_jellyfinVersion} at {_jellyfin.BaseUri}");
        E2E.Log($"MelodyBridge {E2E.ReadString(health, "version")} at {_bridge.BaseUri}");
        E2E.Log($"MelodyBrain {E2E.ReadString(model, "version")} "
                 + $"({tracks:N0} tracks, {artists:N0} artists) at {_brain.BaseUri}");
        E2E.Log($"Baseline admin: {_meta.Username} ({_meta.UserId})");
    }

    [OneTimeTearDown]
    public void StopLiveStackChecks()
    {
        _jellyfin?.Dispose();
        _bridge?.Dispose();
        _brain?.Dispose();
    }

    [Test, Order(1)]
    public async Task Scenario01_RealConnectionImportAndDownloads()
    {
        _scenarioStarted = DateTimeOffset.UtcNow;
        E2E.Section("Scenario 1: real connection, credential sharing and real downloads");

        var request = new Dictionary<string, object?>
        {
            ["name"] = "E2E Jellyfin",
            ["kind"] = "jellyfin",
            ["url"] = _jellyfin.BaseUri.ToString().TrimEnd('/'),
            ["username"] = _meta.Username,
            ["api_key"] = _meta.ApiKey,
            ["user_id"] = _meta.UserId,
            ["library_path"] = _managedRoot,
            ["update_existing"] = true,
        };
        var saved = await _bridge.SaveDefaultConnectionAsync(request);
        Assert.Multiple(() =>
        {
            Assert.That(E2E.ReadString(saved, "kind"), Is.EqualTo("jellyfin"));
            Assert.That(E2E.ReadString(saved, "url"),
                Is.EqualTo(_jellyfin.BaseUri.ToString().TrimEnd('/')));
            Assert.That(E2E.ReadBool(saved, "has_managed_library"), Is.True,
                "MelodyBridge did not create its managed Jellyfin library.");
            Assert.That(E2E.ReadString(saved, "library_path"),
                Is.EqualTo(Path.GetFullPath(_managedRoot)));
            Assert.That(saved["warning"], Is.Null,
                $"MelodyBridge warned while saving the connection: {saved["warning"]}");
        });

        var masked = await _bridge.GetDefaultConnectionAsync(includeSecrets: false);
        Assert.That(masked, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(masked!["api_key"], Is.Null,
                "A masked connection leaked the API key.");
            Assert.That(masked["token"], Is.Null,
                "A masked connection leaked the token.");
            Assert.That(E2E.ReadBool(masked, "has_api_key"), Is.True);
        });

        var secret = await _bridge.GetDefaultConnectionAsync(includeSecrets: true);
        Assert.That(secret, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(E2E.ReadString(secret!, "api_key"), Is.EqualTo(_meta.ApiKey),
                "include_secrets did not return the real Jellyfin API key.");
            Assert.That(E2E.ReadString(secret!, "user_id"), Is.EqualTo(_meta.UserId));
        });

        // MelodyBrain's own one-click import is the real consumer of that API.
        var settings = await _brain.GetSettingsAsync();
        settings["downloaderProvider"] = "melodybridge";
        settings["downloaderUrl"] = _bridge.BaseUri.ToString().TrimEnd('/');
        settings["downloaderPublicUrl"] = _bridge.BaseUri.ToString().TrimEnd('/');
        settings["downloaderApiKey"] = _bridge.ApiKey;
        settings["downloadFormat"] = "opus";
        settings["downloadTarget"] = "discovery";
        settings["downloadTargetPlaylist"] = "downloads";
        settings["modelTier"] = "lite";
        settings["updateChannel"] = "beta";
        await _brain.SaveSettingsAsync(settings);

        var imported = await _brain.ImportConnectionAsync();
        Assert.Multiple(() =>
        {
            Assert.That(E2E.ReadString(imported, "musicServerProvider"),
                Is.EqualTo("jellyfin"));
            Assert.That(E2E.ReadString(imported, "musicServerUrl"),
                Is.EqualTo(_jellyfin.BaseUri.ToString().TrimEnd('/')));
            Assert.That(E2E.ReadBool(imported, "musicServerApiKeyConfigured"), Is.True,
                "The imported Jellyfin key was not stored.");
            Assert.That(E2E.ReadString(imported, "musicServerUserId"),
                Is.EqualTo(_meta.UserId));
        });
        var tested = await _brain.TestMusicConnectionAsync(
            "jellyfin", _jellyfin.BaseUri.ToString().TrimEnd('/'),
            _meta.ApiKey, _meta.UserId);
        Assert.That(E2E.ReadBool(tested, "ok"), Is.True, tested.ToString());
        Assert.That(E2E.ReadString(tested, "version"), Is.EqualTo(_jellyfinVersion),
            "MelodyBrain reached a different Jellyfin version than the test client.");

        foreach (var (artist, title, duration) in new[]
                 {
                     ("Daft Punk", "One More Time", 320),
                     ("Daft Punk", "Around the World", 429),
                     ("Gojira", "Stranded", 268),
                 })
        {
            var download = await RequestAndWaitForDownloadAsync(artist, title, duration);
            _tracks.Add(download);
            E2E.Log($"Downloaded {download.Label}: {download.Probe.Summary}, "
                    + $"MELODY_ID {download.MelodyId}");
        }

        Assert.That(_tracks, Has.Count.EqualTo(3));
        foreach (var track in _tracks)
        {
            Assert.That(File.Exists(track.Path), Is.True,
                $"{track.Label} has no real audio file on disk.");
            Assert.Multiple(() =>
            {
                Assert.That(track.Probe.DurationSeconds, Is.GreaterThan(30),
                    $"{track.Label} is shorter than 30 seconds.");
                Assert.That(track.Probe.Bitrate, Is.GreaterThan(64_000),
                    $"{track.Label} has a suspiciously low bitrate.");
                Assert.That(track.Probe.Codec, Is.Not.Empty);
                Assert.That(track.MelodyId, Is.Not.Empty,
                    $"{track.Label} has no MELODY_ID tag.");
                Assert.That(track.DownloadTrackId, Is.GreaterThan(0));
                Assert.That(FindManagedLinkAsync(track.Path).GetAwaiter().GetResult().Inode,
                    Is.EqualTo(track.ManagedInode),
                    $"{track.Label} has no real managed hardlink.");
            });
            E2E.Log($"{track.Label} hardlinked at {track.ManagedPath} "
                    + $"(inode {track.ManagedInode})");
        }

        var attention = _bridge.DownloadTracks()
            .Where(row => !string.IsNullOrWhiteSpace(Sqlite.Text(row, "Warning"))
                          || !string.IsNullOrWhiteSpace(Sqlite.Text(row, "ReviewKind")))
            .ToList();
        Assert.That(attention, Is.Empty,
            "Downloads has unexpected Needs attention rows: "
            + string.Join(", ", attention.Select(row => Sqlite.Text(row, "Title"))));

        await _jellyfin.TriggerScanAsync();
        var items = await WaitForAudioTracksAsync(
            _tracks.Select(track => track.Title).ToArray(), TimeSpan.FromMinutes(5));
        foreach (var track in _tracks)
        {
            var item = MatchItem(items, track);
            Assert.That(item, Is.Not.Null,
                $"Jellyfin does not list {track.Label} after its scan.");
            Assert.That(item!.Path, Is.Not.Empty,
                "Jellyfin returned an audio item without a file path.");
            var stat = await E2E.StatAsync(item.Path);
            Assert.That(stat.Inode, Is.EqualTo(track.ManagedInode),
                $"Jellyfin's item for {track.Label} does not point at the managed hardlink.");
            Assert.That(item.DurationSeconds,
                Is.EqualTo(track.Probe.DurationSeconds).Within(5.0),
                $"Jellyfin's duration for {track.Label} does not match ffprobe.");
            Assert.That(item.Id, Is.Not.Empty);
            track.Item = item;
            E2E.Log($"Jellyfin item {item.Id} {item.Name} ({item.DurationSeconds:0.0}s) "
                    + $"path {item.Path}");
        }

        var jobFailures = (await _bridge.JobsAsync())
            .Where(job => job.Status == "failed").ToList();
        Assert.That(jobFailures, Is.Empty,
            "MelodyBridge reported failed jobs: "
            + string.Join(", ", jobFailures.Select(job => $"{job.JobId}: {job.Error}")));
    }

    [Test, Order(2)]
    public async Task Scenario02_RealLibrarySyncRadioAndFeedback()
    {
        E2E.Section("Scenario 2: real library sync, song radio and personalized reranking");
        EnsureTracks();
        _scenarioStarted = DateTimeOffset.UtcNow;

        var sync = await _brain.SyncLibraryAsync();
        var total = E2E.ReadLong(sync, "total") ?? 0;
        var matched = E2E.ReadLong(sync, "matched") ?? 0;
        E2E.Log($"Library sync: {matched}/{total} matched");
        Assert.That(total, Is.GreaterThanOrEqualTo(3),
            "MelodyBrain did not see the downloaded Jellyfin tracks.");
        Assert.That(matched, Is.EqualTo(total),
            "MelodyBrain matched only part of the real Jellyfin library against the 1M model.");

        var map = _brain.LibraryTracks();
        var byServerId = map
            .Where(row => !string.IsNullOrWhiteSpace(Sqlite.Text(row, "server_track_id")))
            .ToDictionary(
                row => Sqlite.Text(row, "server_track_id")!,
                row => Sqlite.Number(row, "track_id"),
                StringComparer.Ordinal);
        foreach (var track in _tracks)
        {
            Assert.That(byServerId.ContainsKey(track.Item.Id), Is.True,
                $"MelodyBrain's library map is missing Jellyfin item {track.Item.Id}.");
            Assert.That(byServerId[track.Item.Id], Is.Not.Null,
                $"MelodyBrain did not resolve {track.Label} in the 1M model.");
        }

        var seed = _tracks.Single(track => track.Title == "One More Time");
        var seedTrackId = byServerId[seed.Item.Id]!.Value;
        var radio = await _brain.RadioAsync(seedTrackId, limit: 50);
        Assert.That(radio.ModelVersion, Is.Not.Empty);
        Assert.That(radio.Items, Has.Count.GreaterThanOrEqualTo(15));
        Assert.That(radio.Items.Select(item => item.Score).Distinct().Count(),
            Is.GreaterThan(1), "Every recommendation had the same clamped score.");
        Assert.That(radio.Items.Any(item => item.Score < 0.9999), Is.True,
            "Every recommendation score was clamped to 1.000.");
        Assert.That(radio.Items.Any(item => item.InLibrary), Is.True,
            "No recommendation was marked inLibrary despite real downloaded tracks.");
        Assert.That(radio.Items.Any(item => !item.InLibrary), Is.True,
            "No recommendation was marked missing; the library map did not reach the reranker.");
        var inLibraryNames = radio.Items.Where(item => item.InLibrary)
            .Select(item => $"{item.Artist} - {item.Title}").ToList();
        E2E.Log("Radio seed: " + seed.Label);
        E2E.Log("In-library recommendations: " + string.Join(", ", inLibraryNames));
        E2E.Log("Top 5: " + string.Join(" | ", radio.Items.Take(5)
            .Select(item => $"{item.Score:0.000} {item.Artist} - {item.Title}")));

        var target = radio.Items.FirstOrDefault(item =>
            !item.InLibrary && item.TrackId != seedTrackId && item.Score > 0.2);
        Assert.That(target, Is.Not.Null,
            "No missing recommendation was strong enough to test feedback against.");
        E2E.Log($"Less-like target: {target!.Artist} - {target.Title} "
                + $"(score {target.Score:0.000})");

        var feedback = await _brain.AddFeedbackAsync(target.TrackId, "less_like_this");
        var feedbackId = E2E.ReadLong(feedback, "id") ?? 0;
        Assert.That(feedbackId, Is.GreaterThan(0));
        Assert.That(E2E.ReadString(feedback, "action"), Is.EqualTo("less_like_this"));

        var afterFeedback = await _brain.RadioAsync(seedTrackId, limit: 50);
        var suppressed = afterFeedback.Items.FirstOrDefault(item => item.TrackId == target.TrackId);
        if (suppressed is null)
        {
            E2E.Log("The reranker removed the disliked track from the result entirely.");
        }
        else
        {
            E2E.Log($"The reranker suppressed the disliked track: "
                    + $"{target.Score:0.000} -> {suppressed.Score:0.000} ({suppressed.Reason})");
            Assert.That(suppressed.Score, Is.LessThan(target.Score - 0.9),
                "The reranker did not suppress the disliked track.");
            Assert.That(suppressed.Reason, Is.EqualTo("Less like this"));
        }

        await _brain.DeleteFeedbackAsync(feedbackId);
        var afterUndo = await _brain.RadioAsync(seedTrackId, limit: 50);
        var restored = afterUndo.Items.FirstOrDefault(item => item.TrackId == target.TrackId);
        Assert.That(restored, Is.Not.Null,
            "The undone dislike did not bring the track back into the radio.");
        Assert.That(restored!.Reason, Is.Not.EqualTo("Less like this"));
        Assert.That(restored.Score, Is.GreaterThanOrEqualTo(target.Score - 0.05),
            "The undone dislike did not restore the original score.");
        E2E.Log($"Undo restored {restored.Artist} - {restored.Title} "
                + $"at score {restored.Score:0.000}");
    }

    // ---- shared scenario helpers -------------------------------------

    private void EnsureTracks()
    {
        if (_tracks.Count != 3 || _tracks.Any(track => track.Item is null))
            Assert.Ignore("Scenario 1 did not finish the real downloads and Jellyfin scan.");
    }

    private async Task<DownloadedTrack> RequestAndWaitForDownloadAsync(
        string artist, string title, int durationSeconds)
    {
        var request = await _bridge.RequestTrackAsync(artist, title, durationSeconds);
        var status = E2E.ReadString(request, "status");
        var jobId = E2E.ReadString(request, "job_id");
        string? path = E2E.ReadString(request, "path");
        string? melodyId = E2E.ReadString(request, "melody_id");
        if (status != "completed")
        {
            Assert.That(jobId, Is.Not.Empty, $"No job id for {artist} - {title}.");
            var job = await _bridge.WaitForJobAsync(jobId, TimeSpan.FromMinutes(25));
            Assert.That(job.Status, Is.EqualTo("completed"),
                $"MelodyBridge job for {artist} - {title} ended as {job.Status}: {job.Error}");
            path = job.Path;
            melodyId = job.MelodyId;
        }
        Assert.That(path, Is.Not.Null.And.Not.Empty,
            $"MelodyBridge completed {artist} - {title} without a file path.");
        var probe = await MediaProbe.ProbeAsync(path!);
        var link = await FindManagedLinkAsync(path!);
        var rows = _bridge.DownloadTracks();
        var row = rows.FirstOrDefault(candidate =>
            string.Equals(Sqlite.Text(candidate, "CurrentPath"), path, StringComparison.Ordinal));
        Assert.That(row, Is.Not.Null,
            $"No Downloads row points at the downloaded file {path}.");
        Assert.That(Sqlite.Text(row!, "DownloadStatus"), Is.EqualTo("downloaded"));
        Assert.That(Sqlite.Text(row!, "Warning"), Is.Null.Or.Empty,
            $"{artist} - {title} has a warning after download.");
        Assert.That(Sqlite.Text(row!, "ReviewKind"), Is.Null.Or.Empty,
            $"{artist} - {title} needs quality review after download.");
        return new DownloadedTrack
        {
            Artist = artist,
            Title = title,
            Path = path!,
            MelodyId = melodyId ?? probe.MelodyId ?? string.Empty,
            Probe = probe,
            ManagedPath = link.Path,
            ManagedInode = link.Inode,
            DownloadTrackId = Sqlite.Number(row!, "Id") ?? 0,
        };
    }

    private sealed record ManagedLink(string Path, long Inode, long Links);

    private async Task<ManagedLink> FindManagedLinkAsync(string sourcePath)
    {
        var source = await E2E.StatAsync(sourcePath);
        var fullSource = Path.GetFullPath(sourcePath);
        foreach (var candidate in Directory.EnumerateFiles(
                     _managedRoot, "*", SearchOption.AllDirectories))
        {
            if (string.Equals(Path.GetFullPath(candidate), fullSource, StringComparison.Ordinal))
                continue;
            var stat = await E2E.StatAsync(candidate);
            if (stat.Inode == source.Inode)
                return new ManagedLink(candidate, stat.Inode, source.Links);
        }
        throw new AssertionException(
            $"{sourcePath} has no hardlink inside the managed Jellyfin library {_managedRoot}.");
    }

    private async Task<IReadOnlyList<JellyfinAudio>> WaitForAudioTracksAsync(
        IReadOnlyCollection<string> titles, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        var lastCount = 0;
        IReadOnlyList<JellyfinAudio> items = Array.Empty<JellyfinAudio>();
        while (DateTimeOffset.UtcNow < deadline)
        {
            items = await _jellyfin.AudioItemsAsync();
            lastCount = items.Count;
            var present = titles.All(title => items.Any(item =>
                string.Equals(item.Name, title, StringComparison.OrdinalIgnoreCase)));
            if (present) return items;
            await Task.Delay(TimeSpan.FromSeconds(3));
            if (DateTimeOffset.UtcNow > deadline - timeout + TimeSpan.FromSeconds(45))
            {
                try { await _jellyfin.TriggerScanAsync(); }
                catch (Exception exception) { E2E.Log($"Jellyfin rescan failed: {exception.Message}"); }
            }
        }
        throw new TimeoutException(
            $"Jellyfin only listed {lastCount} audio item(s) after {timeout.TotalMinutes:0} minutes; "
            + $"wanted {string.Join(", ", titles)}.");
    }

    private static JellyfinAudio? MatchItem(
        IReadOnlyList<JellyfinAudio> items, DownloadedTrack track)
    {
        var byPath = items.FirstOrDefault(item =>
            string.Equals(item.Path, track.ManagedPath, StringComparison.Ordinal));
        return byPath ?? items.FirstOrDefault(item =>
            string.Equals(item.Name, track.Title, StringComparison.OrdinalIgnoreCase));
    }
}
