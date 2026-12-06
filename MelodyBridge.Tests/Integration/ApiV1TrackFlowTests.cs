using System.Text.Json;
using MelodyBridge.Application.Services;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Infrastructure.Tagging;
using MelodyBridge.Server.Controllers;
using MelodyBridge.Server.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MelodyBridge.Tests.Integration;

/// <summary>
/// The v1 track flow end to end with a real SQLite database, real files
/// and a fake downloader: request, job, tag write, managed hard link,
/// scan, completed status and the idempotent second request.
/// </summary>
[TestFixture]
[Category("PlaylistStore")]
public class ApiV1TrackFlowTests
{
    private DownloadsTestRig _rig = null!;

    [SetUp]
    public void Setup() => _rig = DownloadsTestRig.Create();

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    [Test]
    public async Task Request_Downloads_Tags_ManagedLink_Status_AndIdempotency()
    {
        var source = _rig.AudioFile("api-source", "flac");
        _rig.DownloadManager.Producer = (_, directory, melodyId) =>
        {
            var fileName = (melodyId ?? "track") + ".flac";
            return DownloadsTestRig.Place(source, directory, fileName, melodyId!);
        };

        var request = new ApiTrackRequest
        {
            Isrc = "USUG11904206",
            RecordingMbid = "11111111-1111-1111-1111-111111111111",
            Artist = "The Weeknd",
            Title = "Blinding Lights",
            DurationSeconds = 3,
            Format = "flac",
            TargetPlaylist = "downloads",
        };

        var queued = await _rig.Api.RequestAsync(request);
        Assert.Multiple(() =>
        {
            Assert.That(queued.StatusCode, Is.EqualTo(202));
            Assert.That(queued.AlreadyExists, Is.False);
            Assert.That(queued.JobId, Is.Not.Null);
        });

        await _rig.Api.ProcessJobAsync(queued.JobId!);

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var job = await db.ApiJobs.AsNoTracking().SingleAsync(j => j.Id == queued.JobId);
        var row = await db.Tracks.AsNoTracking()
            .FirstAsync(t => t.PlaylistEntityId == SystemPlaylists.DownloadsId);
        Assert.Multiple(() =>
        {
            Assert.That(job.Status, Is.EqualTo("completed"));
            Assert.That(job.AlreadyExists, Is.False);
            Assert.That(job.Path, Is.Not.Null.And.EqualTo(row.CurrentPath));
            Assert.That(job.MelodyId, Is.EqualTo(row.MelodyId));
            Assert.That(job.Format, Is.EqualTo("flac").IgnoreCase);
            Assert.That(job.Bitrate, Is.GreaterThan(0));
            Assert.That(File.Exists(job.Path), Is.True);
        });

        Assert.Multiple(() =>
        {
            Assert.That(TaglibHelper.ReadMelodyId(job.Path!), Is.EqualTo(job.MelodyId));
            Assert.That(TaglibHelper.ReadExternalId(job.Path!, "ISRC"),
                Is.EqualTo("USUG11904206"));
            Assert.That(TaglibHelper.ReadExternalId(job.Path!, "MUSICBRAINZ_TRACKID"),
                Is.EqualTo("11111111-1111-1111-1111-111111111111"));
        });

        var managedCopy = await db.TrackArchiveCopies.AsNoTracking()
            .SingleAsync(copy => copy.TrackId == row.Id
                && copy.ProfileId == _rig.ManagedProfile.Id);
        Assert.That(managedCopy.Path, Is.Not.Null);
        Assert.That(File.Exists(managedCopy.Path), Is.True);
        var hardLinks = new MelodyBridge.Infrastructure.Files.HardLinkService();
        Assert.That(hardLinks.SameFile(row.CurrentPath!, managedCopy.Path!), Is.True,
            "the Jellyfin library file is a hard link to the tagged primary");
        await _rig.Reader.WaitForScanAsync();
        Assert.That(_rig.Reader.ScanCalls, Is.GreaterThan(0),
            "a finished Downloads download asks Jellyfin to scan");

        var downloadCalls = _rig.DownloadManager.DownloadCalls;
        var second = await _rig.Api.RequestAsync(request);
        Assert.Multiple(() =>
        {
            Assert.That(second.StatusCode, Is.EqualTo(200));
            Assert.That(second.AlreadyExists, Is.True);
            Assert.That(second.JobId, Is.Not.Null, "the completed answer also carries a job id");
            Assert.That(second.Path, Is.EqualTo(row.CurrentPath));
            Assert.That(second.MelodyId, Is.EqualTo(row.MelodyId));
            Assert.That(_rig.DownloadManager.DownloadCalls, Is.EqualTo(downloadCalls),
                "an existing file in matching quality must not download again");
        });
    }

    [Test]
    public async Task Request_IntoSystemLiked_WritesTheManagedLinkAndHeart()
    {
        await _rig.Liked.EnsureAsync();
        await _rig.Liked.SetConnectionAsync(
            _rig.Connection.Id, pushFavorites: true, twoWaySync: false);
        var source = _rig.AudioFile("api-liked-source", "flac");
        _rig.DownloadManager.Producer = (_, directory, melodyId) =>
            DownloadsTestRig.Place(
                source, directory, (melodyId ?? "track") + ".flac", melodyId!);

        var queued = await _rig.Api.RequestAsync(new ApiTrackRequest
        {
            Isrc = "USLIKEDAPI01",
            Artist = "Artist",
            Title = "API Favorite",
            DurationSeconds = 3,
            Format = "flac",
            TargetPlaylist = SystemPlaylists.LikedId,
        });
        Assert.That(queued.StatusCode, Is.EqualTo(202));
        await _rig.Api.ProcessJobAsync(queued.JobId!);

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var row = await db.Tracks.AsNoTracking()
            .SingleAsync(track => track.PlaylistEntityId == SystemPlaylists.LikedId);
        var copy = await db.TrackArchiveCopies.AsNoTracking()
            .SingleAsync(candidate => candidate.TrackId == row.Id
                && candidate.ProfileId == _rig.ManagedProfile.Id);
        Assert.Multiple(() =>
        {
            Assert.That(row.DownloadStatus, Is.EqualTo("downloaded"));
            Assert.That(row.CurrentPath, Is.Not.Null);
            Assert.That(File.Exists(row.CurrentPath), Is.True);
            Assert.That(copy.Path, Is.Not.Null);
            Assert.That(File.Exists(copy.Path), Is.True,
                "a Liked download gets its managed Jellyfin link");
            Assert.That(_rig.FavoriteWriter.Calls, Is.GreaterThan(0),
                "a Liked download sends its heart");
            Assert.That(_rig.JobRunner.Runs, Is.Zero,
                "the heart does not create a visible playlist");
        });
    }

    [Test]
    public async Task Request_WithUnknownTargetPlaylist_IsRejected()
    {
        var outcome = await _rig.Api.RequestAsync(new ApiTrackRequest
        {
            Artist = "Artist",
            Title = "Song",
            TargetPlaylist = "does-not-exist",
        });
        Assert.That(outcome.StatusCode, Is.EqualTo(404));
    }

    [Test]
    public async Task JobList_AndStatus_ReadBackThePersistedRow()
    {
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            db.ApiJobs.Add(new ApiJobEntity
            {
                Id = "job-1",
                Status = "completed",
                Path = "/music/Downloads/Song.flac",
                MelodyId = "isrc:USUG11904206",
                Format = "flac",
                AlreadyExists = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var controller = NewController();
        var status = await controller.TrackStatus("job-1", CancellationToken.None);
        var list = await controller.TrackJobs(50, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(status, Is.InstanceOf<OkObjectResult>());
            Assert.That(list, Is.InstanceOf<OkObjectResult>());
        });
        var statusJson = JsonSerializer.Serialize(((OkObjectResult)status).Value);
        using var document = JsonDocument.Parse(statusJson);
        Assert.That(document.RootElement.GetProperty("status").GetString(), Is.EqualTo("completed"));
        Assert.That(document.RootElement.GetProperty("already_exists").GetBoolean(), Is.True);
    }

    [Test]
    public async Task Request_WithFailedTargetRow_LinksTheExistingFileInsteadOfReportingIt()
    {
        var keep = await _rig.AddPlaylistAsync("Keep", quality: "preset:lossless");
        var source = _rig.AudioFile("api-existing-source", "flac");
        var keepPath = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Keep"), "Blinding Lights.flac",
            "isrc:USUG11904206", "USUG11904206");
        await _rig.AddTrackAsync(
            keep.Id, "The Weeknd", "Blinding Lights", "isrc:USUG11904206", keepPath,
            isrc: "USUG11904206");
        var failed = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "The Weeknd", "Blinding Lights",
            "isrc:USUG11904206", Path.Combine(_rig.Root, "missing.flac"),
            isrc: "USUG11904206", downloadStatus: "failed");

        var outcome = await _rig.Api.RequestAsync(new ApiTrackRequest
        {
            Isrc = "USUG11904206",
            Artist = "The Weeknd",
            Title = "Blinding Lights",
            DurationSeconds = 3,
            Format = "flac",
            TargetPlaylist = "downloads",
        });

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var row = await db.Tracks.AsNoTracking().SingleAsync(t => t.Id == failed.Id);
        Assert.Multiple(() =>
        {
            Assert.That(outcome.StatusCode, Is.EqualTo(200));
            Assert.That(outcome.AlreadyExists, Is.True);
            Assert.That(outcome.Path, Is.EqualTo(row.CurrentPath));
            Assert.That(row.DownloadStatus, Is.EqualTo("downloaded"));
            Assert.That(row.CurrentPath, Is.Not.Null);
            Assert.That(File.Exists(row.CurrentPath), Is.True);
            Assert.That(new MelodyBridge.Infrastructure.Files.HardLinkService()
                .SameFile(keepPath, row.CurrentPath!), Is.True,
                "the failed target row adopts the file that already existed");
            Assert.That(_rig.DownloadManager.DownloadCalls, Is.Zero);
        });
    }

    [Test]
    public async Task Request_IntoAFailedSourceRow_DoesNotPinIt()
    {
        var keep = await _rig.AddPlaylistAsync("Keep", quality: "preset:lossless");
        var source = _rig.AudioFile("api-source-row", "flac");
        var sourcePath = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Downloads"), "Source Song.flac",
            "isrc:USSOURCE0002", "USSOURCE0002");
        await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Source Song", "isrc:USSOURCE0002",
            sourcePath, isrc: "USSOURCE0002");
        var sourceRow = await _rig.AddTrackAsync(
            keep.Id, "Artist", "Source Song", "isrc:USSOURCE0002",
            Path.Combine(_rig.Root, "missing-source.flac"), isrc: "USSOURCE0002",
            origin: TrackOrigins.Source, pinned: false, downloadStatus: "failed");

        var outcome = await _rig.Api.RequestAsync(new ApiTrackRequest
        {
            Isrc = "USSOURCE0002",
            Artist = "Artist",
            Title = "Source Song",
            DurationSeconds = 3,
            Format = "flac",
            TargetPlaylist = "Keep",
        });

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var row = await db.Tracks.AsNoTracking().SingleAsync(t => t.Id == sourceRow.Id);
        Assert.Multiple(() =>
        {
            Assert.That(outcome.StatusCode, Is.EqualTo(200));
            Assert.That(row.DownloadStatus, Is.EqualTo("downloaded"));
            Assert.That(row.PinnedLocal, Is.False,
                "an API request into a source row must not turn it into a pinned row");
            Assert.That(row.Origin, Is.EqualTo(TrackOrigins.Source));
        });
    }

    [Test]
    [NonParallelizable]
    public async Task DefaultConnection_MasksSecrets_UnlessOptedIn()
    {
        var previous = Environment.GetEnvironmentVariable(ApiCredentialExport.EnvironmentVariable);
        Environment.SetEnvironmentVariable(ApiCredentialExport.EnvironmentVariable, null);
        try
        {
            await _rig.Settings.SetAsync(ApiCredentialExport.SettingKey, "");
            var controller = NewController();

            var masked = await controller.DefaultConnection(
                includeSecrets: false, CancellationToken.None);
            using var maskedJson = JsonDocument.Parse(
                JsonSerializer.Serialize(((OkObjectResult)masked).Value));
            Assert.Multiple(() =>
            {
                Assert.That(maskedJson.RootElement.GetProperty("api_key").ValueKind,
                    Is.EqualTo(JsonValueKind.Null));
                Assert.That(maskedJson.RootElement.GetProperty("token").ValueKind,
                    Is.EqualTo(JsonValueKind.Null));
                Assert.That(maskedJson.RootElement.GetProperty("has_api_key").GetBoolean(),
                    Is.True);
                Assert.That(maskedJson.RootElement.GetProperty("has_token").GetBoolean(),
                    Is.True);
            });

            var blocked = await controller.DefaultConnection(
                includeSecrets: true, CancellationToken.None);
            Assert.That(blocked, Is.InstanceOf<ObjectResult>());
            Assert.That(((ObjectResult)blocked).StatusCode, Is.EqualTo(403));

            await _rig.Settings.SetAsync(ApiCredentialExport.SettingKey, "true");
            var full = await controller.DefaultConnection(
                includeSecrets: true, CancellationToken.None);
            using var fullJson = JsonDocument.Parse(
                JsonSerializer.Serialize(((OkObjectResult)full).Value));
            Assert.That(fullJson.RootElement.GetProperty("api_key").GetString(),
                Is.EqualTo(_rig.Connection.ApiKey));
        }
        finally
        {
            await _rig.Settings.SetAsync(ApiCredentialExport.SettingKey, "");
            Environment.SetEnvironmentVariable(
                ApiCredentialExport.EnvironmentVariable, previous);
        }
    }

    [Test]
    public async Task DefaultConnection_PostValidatesAndRequiresExplicitUpdate()
    {
        var controller = NewController();
        var original = _rig.Connection.Name;

        var badUrl = await controller.SaveDefaultConnection(
            new DefaultConnectionRequest
            {
                Id = _rig.Connection.Id,
                Kind = "jellyfin",
                Url = "file:///tmp/not-a-server",
                UpdateExisting = true,
            }, includeSecrets: false, CancellationToken.None);
        Assert.That(badUrl, Is.InstanceOf<BadRequestObjectResult>());

        var badPath = await controller.SaveDefaultConnection(
            new DefaultConnectionRequest
            {
                Id = _rig.Connection.Id,
                Kind = "jellyfin",
                Url = _rig.Connection.BaseUrl,
                LibraryPath = "/etc",
                UpdateExisting = true,
            }, includeSecrets: false, CancellationToken.None);
        Assert.That(badPath, Is.InstanceOf<BadRequestObjectResult>());

        var readOnly = await controller.SaveDefaultConnection(
            new DefaultConnectionRequest
            {
                Id = _rig.Connection.Id,
                Kind = "jellyfin",
                Name = "Changed without opt-in",
                UpdateExisting = false,
            }, includeSecrets: false, CancellationToken.None);
        Assert.That(readOnly, Is.InstanceOf<OkObjectResult>());
        Assert.That((await _rig.Profiles.FindAsync(_rig.Connection.Id))!.Name,
            Is.EqualTo(original), "a read-only POST must not update the connection");

        var updated = await controller.SaveDefaultConnection(
            new DefaultConnectionRequest
            {
                Id = _rig.Connection.Id,
                Kind = "jellyfin",
                Name = "Changed with opt-in",
                Url = _rig.Connection.BaseUrl,
                UpdateExisting = true,
            }, includeSecrets: false, CancellationToken.None);
        Assert.That(updated, Is.InstanceOf<OkObjectResult>());
        Assert.That((await _rig.Profiles.FindAsync(_rig.Connection.Id))!.Name,
            Is.EqualTo("Changed with opt-in"));
    }

    [Test]
    public async Task Request_RejectsOverlongAndInjectedMetadata()
    {
        var longTitle = await _rig.Api.RequestAsync(new ApiTrackRequest
        {
            Artist = "Artist",
            Title = new string('x', 600),
        });
        var injected = await _rig.Api.RequestAsync(new ApiTrackRequest
        {
            Artist = "Artist",
            Title = "Song",
            Isrc = "USRC12345678\nMELODY_ID=fake",
        });
        var shortIsrc = await _rig.Api.RequestAsync(new ApiTrackRequest
        {
            Artist = "Artist",
            Title = "Song",
            Isrc = "USRC123",
        });

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(longTitle.StatusCode, Is.EqualTo(400));
            Assert.That(injected.StatusCode, Is.EqualTo(400));
            Assert.That(shortIsrc.StatusCode, Is.EqualTo(400));
            Assert.That(db.ApiJobs.CountAsync().Result, Is.Zero);
        });
    }

    [Test]
    public async Task Request_TwoConcurrentIdenticalJobs_AreDeduplicated()
    {
        var request = new ApiTrackRequest
        {
            Artist = "Artist",
            Title = "Concurrent Song",
            Isrc = "USCONC000001",
            TargetPlaylist = "downloads",
        };
        var first = _rig.Api.RequestAsync(request);
        var second = _rig.Api.RequestAsync(request);
        var results = await Task.WhenAll(first, second);

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(results.All(result => result.StatusCode == 202), Is.True);
            Assert.That(results[0].JobId, Is.EqualTo(results[1].JobId));
            Assert.That(db.ApiJobs.CountAsync(job => job.Status == "queued").Result,
                Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Request_IntoAPendingTargetRow_WithAFailedLink_DoesNotReturn200()
    {
        var playlist = await _rig.AddPlaylistAsync("Keep", quality: "preset:lossless");
        var badFolder = Path.Combine(_rig.Root, "not-a-folder");
        await File.WriteAllTextAsync(badFolder, "x");
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            var stored = await db.Playlists.FirstAsync(p => p.Id == playlist.Id);
            stored.TargetDirectory = badFolder;
            await db.SaveChangesAsync();
        }
        var source = _rig.AudioFile("failed-link-source", "flac");
        var sourcePath = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Downloads"), "Source.flac",
            "isrc:USPEND000001", "USPEND000001");
        await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Source", "isrc:USPEND000001",
            sourcePath, isrc: "USPEND000001");

        var outcome = await _rig.Api.RequestAsync(new ApiTrackRequest
        {
            Artist = "Artist",
            Title = "Source",
            Isrc = "USPEND000001",
            Format = "flac",
            TargetPlaylist = "Keep",
        });

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        var row = await check.Tracks.AsNoTracking()
            .FirstOrDefaultAsync(t => t.PlaylistEntityId == playlist.Id);
        Assert.Multiple(() =>
        {
            Assert.That(outcome.StatusCode, Is.Not.EqualTo(200),
                "a failed link must not claim the file is already in the target");
            Assert.That(row, Is.Not.Null);
            Assert.That(row!.CurrentPath, Is.Null,
                "the source path is not claimed until the link succeeds");
        });
    }

    [Test]
    public async Task Request_DefaultFormat_RespectsStrictQuality()
    {
        var playlist = await _rig.AddPlaylistAsync("Strict", quality: "preset:lossless");
        _rig.DownloadManager.FailWithoutFallback = true;
        var outcome = await _rig.Api.RequestAsync(new ApiTrackRequest
        {
            Artist = "Artist",
            Title = "Strict Song",
            Isrc = "USSTRICT0001",
            TargetPlaylist = "Strict",
        });
        await _rig.Api.ProcessJobAsync(outcome.JobId!);

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var job = await db.ApiJobs.AsNoTracking().SingleAsync(j => j.Id == outcome.JobId);
        Assert.Multiple(() =>
        {
            Assert.That(outcome.StatusCode, Is.EqualTo(202));
            Assert.That(job.Status, Is.EqualTo("failed"),
                "the playlist's StrictQuality must survive an omitted format");
        });
    }

    [Test]
    public async Task ProcessJob_InitialStatusUpdate_RecoversFromADatabaseLock()
    {
        await _rig.Downloads.EnsureAsync();
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            db.ApiJobs.Add(new ApiJobEntity
            {
                Id = "locked-job",
                Status = "queued",
                Artist = "Artist",
                Title = "Locked",
                TargetPlaylistId = SystemPlaylists.DownloadsId,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        await using var blocker = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={_rig.DbPath};Pooling=False");
        await blocker.OpenAsync();
        await using (var begin = blocker.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE;";
            await begin.ExecuteNonQueryAsync();
        }

        var processing = _rig.Api.ProcessJobAsync("locked-job");
        await Task.Delay(300);
        await using (var commit = blocker.CreateCommand())
        {
            commit.CommandText = "COMMIT;";
            await commit.ExecuteNonQueryAsync();
        }
        await processing;

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        var job = await check.ApiJobs.AsNoTracking().SingleAsync(j => j.Id == "locked-job");
        Assert.That(job.Status, Is.Not.EqualTo("queued"),
            "a blocked first status update must not leave the job queued forever");
    }

    [Test]
    public async Task Cleanup_PrunesOldAndExcessFinishedJobs()
    {
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            db.ApiJobs.Add(new ApiJobEntity
            {
                Id = "old-finished",
                Status = "completed",
                TargetPlaylistId = SystemPlaylists.DownloadsId,
                CreatedAt = DateTime.UtcNow.AddDays(-40),
                UpdatedAt = DateTime.UtcNow.AddDays(-31),
            });
            db.ApiJobs.AddRange(Enumerable.Range(0, 5001).Select(index => new ApiJobEntity
            {
                Id = $"recent-{index}",
                Status = "completed",
                TargetPlaylistId = SystemPlaylists.DownloadsId,
                CreatedAt = DateTime.UtcNow.AddSeconds(-index),
                UpdatedAt = DateTime.UtcNow.AddSeconds(-index),
            }));
            db.ApiJobs.Add(new ApiJobEntity
            {
                Id = "interrupted",
                Status = "queued",
                TargetPlaylistId = SystemPlaylists.DownloadsId,
            });
            await db.SaveChangesAsync();
        }

        var stale = await ApiTrackService.CleanupStaleAsync(_rig.DbFactory);

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(stale, Is.EqualTo(1));
            Assert.That(check.ApiJobs.CountAsync(job => job.Id == "old-finished").Result,
                Is.Zero, "finished jobs older than 30 days are removed");
            Assert.That(check.ApiJobs.CountAsync(job =>
                    job.Status == "completed" || job.Status == "failed").Result,
                Is.EqualTo(5000), "finished history keeps the newest 5000 rows");
            Assert.That(check.ApiJobs.CountAsync(job => job.Id == "recent-0").Result,
                Is.EqualTo(1), "the newest finished job stays");
            Assert.That(check.ApiJobs.SingleAsync(job => job.Id == "interrupted").Result.Status,
                Is.EqualTo("failed"), "an open job is failed, never pruned as history");
        });
    }

    [Test]
    public async Task DownloadsSettings_ReadAndUpdate()
    {
        await _rig.Downloads.EnsureAsync();
        var controller = NewController();

        var read = await controller.DownloadsSettings(CancellationToken.None);
        Assert.That(read, Is.InstanceOf<OkObjectResult>());
        var readJson = JsonSerializer.Serialize(((OkObjectResult)read).Value);
        using (var document = JsonDocument.Parse(readJson))
        {
            Assert.That(document.RootElement.GetProperty("retention_days").GetInt32(),
                Is.EqualTo(14));
            Assert.That(document.RootElement.GetProperty("quality").GetString(),
                Is.EqualTo("preset:saver"));
        }

        var update = await controller.UpdateDownloadsSettings(new DownloadsSettingsRequest
        {
            RetentionDays = 3,
            MaxGb = 2.5,
            Quality = "preset:high",
            ManagedConnectionId = _rig.Connection.Id,
        }, CancellationToken.None);
        Assert.That(update, Is.InstanceOf<OkObjectResult>());

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var row = await db.Playlists.AsNoTracking()
            .SingleAsync(p => p.Id == SystemPlaylists.DownloadsId);
        Assert.Multiple(() =>
        {
            Assert.That(row.DownloadsRetentionDays, Is.EqualTo(3));
            Assert.That(row.DownloadsMaxSizeBytes,
                Is.EqualTo((long)(2.5 * 1024 * 1024 * 1024)));
            Assert.That(row.PreferredFormat, Is.EqualTo("preset:high"));
            Assert.That(row.DownloadsManagedConnectionId, Is.EqualTo(_rig.Connection.Id));
        });
    }

    [Test]
    public async Task HealthAndPlaylists_ExposeTheBuiltInLikedPlaylist()
    {
        var controller = NewController();

        var health = await controller.Health(CancellationToken.None);
        using var healthJson = JsonDocument.Parse(
            JsonSerializer.Serialize(((OkObjectResult)health).Value));
        Assert.Multiple(() =>
        {
            Assert.That(healthJson.RootElement.GetProperty("liked_playlist_id").GetString(),
                Is.EqualTo(SystemPlaylists.LikedId));
            Assert.That(healthJson.RootElement.GetProperty("features").EnumerateArray()
                .Select(feature => feature.GetString()), Does.Contain("liked_songs"));
        });

        var playlists = await controller.Playlists(CancellationToken.None);
        using var playlistsJson = JsonDocument.Parse(
            JsonSerializer.Serialize(((OkObjectResult)playlists).Value));
        var liked = playlistsJson.RootElement.EnumerateArray()
            .First(entry => entry.GetProperty("id").GetString() == SystemPlaylists.LikedId);
        Assert.Multiple(() =>
        {
            Assert.That(liked.GetProperty("is_system_liked").GetBoolean(), Is.True);
            Assert.That(liked.GetProperty("is_system_downloads").GetBoolean(), Is.False);
            Assert.That(liked.GetProperty("name").GetString(), Is.EqualTo("Liked Songs"));
        });
    }

    [Test]
    public async Task Playlists_ReportTheLiveTrackCountNotTheStaleColumn()
    {
        await _rig.Liked.EnsureAsync();
        var source = _rig.AudioFile("api-count", "flac");
        var path = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Liked Songs"), "Api Count.flac",
            "isrc:USAPICOUNT1", "USAPICOUNT1");
        await _rig.AddTrackAsync(
            SystemPlaylists.LikedId, "Artist", "Api Count", "isrc:USAPICOUNT1", path,
            isrc: "USAPICOUNT1");
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            var row = await db.Playlists.FirstAsync(p => p.Id == SystemPlaylists.LikedId);
            row.TrackCount = 0;
            await db.SaveChangesAsync();
        }

        var controller = NewController();
        var playlists = await controller.Playlists(CancellationToken.None);
        using var json = JsonDocument.Parse(
            JsonSerializer.Serialize(((OkObjectResult)playlists).Value));
        var liked = json.RootElement.EnumerateArray()
            .First(entry => entry.GetProperty("id").GetString() == SystemPlaylists.LikedId);
        Assert.That(liked.GetProperty("track_count").GetInt32(), Is.EqualTo(1),
            "the API reports the rows, not the stale stored count");
    }

    [Test]
    public async Task DefaultConnection_GetAndPostSubsonic()
    {
        var controller = NewController();
        var get = await controller.DefaultConnection(
            includeSecrets: false, CancellationToken.None);
        Assert.That(get, Is.InstanceOf<OkObjectResult>());

        var post = await controller.SaveDefaultConnection(
            new DefaultConnectionRequest
            {
                Id = "nav-test",
                Kind = "subsonic",
                Name = "Navidrome",
                Url = "http://navidrome.test:4533",
                Username = "listener",
                ApiKey = "nav-password",
            }, includeSecrets: false, CancellationToken.None);
        Assert.That(post, Is.InstanceOf<OkObjectResult>());

        var stored = await _rig.Profiles.GetAllAsync();
        var navidrome = stored.Single(profile => profile.Name == "Navidrome");
        var defaultId = await _rig.Settings.GetAsync("default_media_server_profile_id", "");
        Assert.Multiple(() =>
        {
            Assert.That(navidrome.Kind, Is.EqualTo("Subsonic"));
            Assert.That(navidrome.BaseUrl, Is.EqualTo("http://navidrome.test:4533"));
            Assert.That(navidrome.Username, Is.EqualTo("listener"));
            Assert.That(defaultId, Is.EqualTo(navidrome.Id));
        });
    }

    [Test]
    public async Task DownloadsSettings_UpdatesAndValidatesTargetDirectory()
    {
        var controller = NewController();
        var customFolder = Path.Combine(_rig.MusicPath, "ApiDownloads");

        var okResult = await controller.UpdateDownloadsSettings(
            new MelodyBridge.Server.Controllers.DownloadsSettingsRequest
            {
                TargetDirectory = customFolder,
            },
            CancellationToken.None);
        Assert.That(okResult, Is.InstanceOf<OkObjectResult>());

        var stored = await _rig.Downloads.GetAsync();
        Assert.That(stored!.TargetDirectory, Is.EqualTo(Path.GetFullPath(customFolder)));

        var badResult = await controller.UpdateDownloadsSettings(
            new MelodyBridge.Server.Controllers.DownloadsSettingsRequest
            {
                TargetDirectory = Path.Combine(_rig.Root, "outside-music"),
            },
            CancellationToken.None);
        Assert.That(badResult, Is.InstanceOf<BadRequestObjectResult>());
    }

    private ApiV1Controller NewController()
    {
        var backfill = new ArchiveBackfillService(
            _rig.ArchiveCopies,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ArchiveBackfillService>.Instance);
        var publishProfiles = new SyncRuleProfileStore(_rig.DbFactory);
        var jellyfinLibrary = new JellyfinLibraryService(
            _rig.ArchiveProfiles, publishProfiles, backfill, _rig.Settings,
            new MelodyBridge.Infrastructure.Files.HardLinkService(), _rig.DbFactory,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<JellyfinLibraryService>.Instance);
        var connections = new DefaultConnectionService(
            _rig.Profiles, _rig.Downloads, _rig.ArchiveProfiles, jellyfinLibrary, _rig.Settings,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DefaultConnectionService>.Instance);
        return new ApiV1Controller(
            _rig.Api, _rig.Store, _rig.Downloads, connections, _rig.Profiles,
            _rig.Settings, _rig.DbFactory,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ApiV1Controller>.Instance,
            _rig.Liked)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext(),
            },
        };
    }
}
