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
            "isrc:USSOURCE02", "USSOURCE02");
        await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Source Song", "isrc:USSOURCE02",
            sourcePath, isrc: "USSOURCE02");
        var sourceRow = await _rig.AddTrackAsync(
            keep.Id, "Artist", "Source Song", "isrc:USSOURCE02",
            Path.Combine(_rig.Root, "missing-source.flac"), isrc: "USSOURCE02",
            origin: TrackOrigins.Source, pinned: false, downloadStatus: "failed");

        var outcome = await _rig.Api.RequestAsync(new ApiTrackRequest
        {
            Isrc = "USSOURCE02",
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
    public async Task DefaultConnection_GetAndPostSubsonic()
    {
        var controller = NewController();
        var get = await controller.DefaultConnection(CancellationToken.None);
        Assert.That(get, Is.InstanceOf<OkObjectResult>());

        var post = await controller.SaveDefaultConnection(
            new DefaultConnectionRequest
            {
                Kind = "subsonic",
                Name = "Navidrome",
                Url = "http://navidrome.test:4533",
                Username = "listener",
                ApiKey = "nav-password",
            }, CancellationToken.None);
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
            _rig.Api, _rig.Store, _rig.Downloads, connections, _rig.Profiles, _rig.DbFactory)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext(),
            },
        };
    }
}
