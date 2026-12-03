using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Services;

/// <summary>
/// The managed Jellyfin library against a real SQLite file and real folders:
/// the folder check, the managed profile, the source switch, the path remap,
/// adoption of an older album archive, and removal that keeps the files.
/// </summary>
[TestFixture]
public class JellyfinLibraryServiceTests
{
    private string _root = null!;
    private string _musicPath = null!;
    private string _dbPath = null!;
    private TestSqliteFactory _factory = null!;
    private SettingsStore _settings = null!;
    private ArchiveProfileStore _archiveProfiles = null!;
    private SyncRuleProfileStore _publishProfiles = null!;
    private ArchiveBackfillService _backfill = null!;
    private FakeHardLinks _links = null!;
    private JellyfinLibraryService _service = null!;

    [SetUp]
    public async Task Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), $"mb-jellyfin-library-{Guid.NewGuid():N}");
        _musicPath = Path.Combine(_root, "music");
        Directory.CreateDirectory(_musicPath);
        _dbPath = Path.Combine(_root, "state", "melodybridge.db");
        Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);
        _factory = new TestSqliteFactory(_dbPath);
        await using (var db = _factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
            db.DownloaderSettings.Add(new DownloaderSettingEntity
            {
                Key = "music_path",
                Value = _musicPath,
            });
            db.ScanLocations.Add(new ScanLocationEntity { Path = _musicPath });
            db.SyncRuleProfiles.Add(new SyncRuleProfileEntity
            {
                Id = "pub1",
                Name = "Jellyfin",
                Kind = "JellyfinApi",
                MediaServerProfileId = "jf1",
                SourceArchiveProfileId = null,
                M3uOutputFolder = "/app/playlists",
            });
            await db.SaveChangesAsync();
        }

        _settings = new SettingsStore(_factory);
        _archiveProfiles = new ArchiveProfileStore(_factory);
        _publishProfiles = new SyncRuleProfileStore(_factory);
        _backfill = new ArchiveBackfillService(
            new ArchiveCopyService(_factory, _settings, NullLogger<ArchiveCopyService>.Instance),
            NullLogger<ArchiveBackfillService>.Instance);
        _links = new FakeHardLinks();
        _service = new JellyfinLibraryService(
            _archiveProfiles, _publishProfiles, _backfill, _settings,
            _links, _factory, NullLogger<JellyfinLibraryService>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        _backfill.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private MediaServerProfile Profile(string? serverPath = null) => new()
    {
        Id = "jf1",
        Name = "Jellyfin",
        Kind = "Jellyfin",
        BaseUrl = "http://jellyfin:8096",
        JellyfinLibraryPath = Path.Combine(_root, "jellyfin"),
        JellyfinLibraryPathInServer = serverPath,
    };

    private async Task<List<ArchiveProfileEntity>> ManagedAsync()
    {
        await using var db = _factory.CreateDbContext();
        return await db.ArchiveProfiles.AsNoTracking()
            .Where(profile => profile.ManagedBy == "jellyfin:jf1")
            .ToListAsync();
    }

    [Test]
    public async Task Check_EmptyFolder_IsRejected()
    {
        var check = await _service.CheckAsync(new MediaServerProfile { Id = "x", Kind = "Jellyfin" });

        Assert.Multiple(() =>
        {
            Assert.That(check.Ok, Is.False);
            Assert.That(check.Error, Does.Contain("folder"));
        });
    }

    [Test]
    public async Task Check_MusicRootItself_IsRejected()
    {
        var profile = Profile();
        profile.JellyfinLibraryPath = _musicPath;

        var check = await _service.CheckAsync(profile);

        Assert.Multiple(() =>
        {
            Assert.That(check.Ok, Is.False);
            Assert.That(check.Error, Does.Contain("not the root itself"));
        });
    }

    [Test]
    public async Task Check_FolderInsideMusicRoot_IsAllowed()
    {
        var profile = Profile();
        profile.JellyfinLibraryPath = Path.Combine(_musicPath, "jellyfin");

        var check = await _service.CheckAsync(profile);

        Assert.Multiple(() =>
        {
            Assert.That(check.Ok, Is.True, check.Error);
            Assert.That(check.SameFileSystem, Is.True);
            Assert.That(check.CanCreate, Is.True);
        });
    }

    [Test]
    public async Task Check_ParentOfMusicRoot_IsRejected()
    {
        var profile = Profile();
        profile.JellyfinLibraryPath = _root;

        var check = await _service.CheckAsync(profile);

        Assert.Multiple(() =>
        {
            Assert.That(check.Ok, Is.False);
            Assert.That(check.Error, Does.Contain("contains it"));
        });
    }

    [Test]
    public async Task Check_ExistingPlaylistFolder_IsRejected()
    {
        var playlistFolder = Path.Combine(_musicPath, "Chill");
        await using (var db = _factory.CreateDbContext())
        {
            db.ScanLocations.Add(new ScanLocationEntity { Path = playlistFolder });
            await db.SaveChangesAsync();
        }
        var profile = Profile();
        profile.JellyfinLibraryPath = playlistFolder;

        var check = await _service.CheckAsync(profile);

        Assert.Multiple(() =>
        {
            Assert.That(check.Ok, Is.False);
            Assert.That(check.Error, Does.Contain("hide existing music"));
        });
    }

    [Test]
    public async Task Check_OwnManagedFolder_IsAllowedOnResave()
    {
        var profile = Profile();
        await _service.ApplyAsync(profile);

        var check = await _service.CheckAsync(profile);

        Assert.That(check.Ok, Is.True, check.Error);
    }

    [Test]
    public async Task Check_SiblingFolder_ReportsCreateableAndHardlinkable()
    {
        var check = await _service.CheckAsync(Profile());

        Assert.Multiple(() =>
        {
            Assert.That(check.Ok, Is.True, check.Error);
            Assert.That(check.FolderExists, Is.False);
            Assert.That(check.CanCreate, Is.True);
            Assert.That(check.SameFileSystem, Is.True);
        });
    }

    [Test]
    public async Task Check_ServerPathOfAnotherOs_IsAllowed()
    {
        var profile = Profile(@"D:\Music\Jellyfin");

        var check = await _service.CheckAsync(profile);

        Assert.That(check.Ok, Is.True, check.Error);
        Assert.That(check.ServerPath, Is.EqualTo(@"D:\Music\Jellyfin"));
    }

    [Test]
    public async Task Check_RelativeServerPath_IsRejected()
    {
        var profile = Profile("media/music/jellyfin");

        var check = await _service.CheckAsync(profile);

        Assert.Multiple(() =>
        {
            Assert.That(check.Ok, Is.False);
            Assert.That(check.Error, Does.Contain("must be absolute"));
        });
    }

    [Test]
    public async Task Apply_CreatesManagedProfileAndUpdatesTheJellyfinSource()
    {
        var profile = Profile("/media/music/jellyfin");

        var result = await _service.ApplyAsync(profile);

        var managed = (await ManagedAsync()).Single();
        var publish = (await _publishProfiles.GetAllAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(managed.Id, Is.EqualTo(result.ManagedProfile.Id));
            Assert.That(managed.ManagedBy, Is.EqualTo("jellyfin:jf1"));
            Assert.That(managed.AlwaysInclude, Is.True);
            Assert.That(managed.Layout, Is.EqualTo(ArchiveProfileLayouts.Album));
            Assert.That(managed.Format, Is.EqualTo("auto"));
            Assert.That(managed.HardLink, Is.True);
            Assert.That(managed.RootPath, Is.EqualTo(Path.Combine(_root, "jellyfin")));
            Assert.That(Directory.Exists(managed.RootPath), Is.True,
                "Apply creates the folder it was given");

            Assert.That(publish.SourceArchiveProfileId, Is.EqualTo(managed.Id));
            Assert.That(publish.PathRemapRules, Does.ContainKey(managed.RootPath));
            Assert.That(publish.PathRemapRules[managed.RootPath],
                Is.EqualTo("/media/music/jellyfin"));
            Assert.That(result.BackfillStarted, Is.True);
        });
    }

    [Test]
    public async Task Check_DefaultArchiveSource_IsReported()
    {
        var archiveRoot = Path.Combine(_root, "archive-opus");
        Directory.CreateDirectory(archiveRoot);
        await _settings.SetAsync("archive_path", archiveRoot);
        await _settings.SetAsync("archive_format", "opus:128");
        var profile = Profile();
        profile.JellyfinLibrarySource = SyncSourceVariants.DefaultArchive;

        var check = await _service.CheckAsync(profile);

        Assert.Multiple(() =>
        {
            Assert.That(check.Ok, Is.True, check.Error);
            Assert.That(check.SourceProfileId, Is.EqualTo(SyncSourceVariants.DefaultArchive));
            Assert.That(check.SourceLabel, Does.Contain("Opus 128"));
        });
    }

    [Test]
    public async Task Check_MissingArchiveSource_IsRejected()
    {
        var profile = Profile();
        profile.JellyfinLibrarySource = "missing-archive";

        var check = await _service.CheckAsync(profile);

        Assert.Multiple(() =>
        {
            Assert.That(check.Ok, Is.False);
            Assert.That(check.Error, Does.Contain("no longer exists"));
        });
    }

    [Test]
    public async Task Check_MissingDefaultSourceFolder_IsRejected()
    {
        await _settings.SetAsync("archive_path", Path.Combine(_root, "missing-archive"));
        var profile = Profile();
        profile.JellyfinLibrarySource = SyncSourceVariants.DefaultArchive;

        var check = await _service.CheckAsync(profile);

        Assert.Multiple(() =>
        {
            Assert.That(check.Ok, Is.False);
            Assert.That(check.Error, Does.Contain("does not exist"));
        });
    }

    [Test]
    public async Task Check_SourceOverlap_IsRejected()
    {
        Directory.CreateDirectory(Path.Combine(_root, "jellyfin", "source"));
        var equal = await _archiveProfiles.SaveAsync(new ArchiveProfileEntity
        {
            Name = "Equal",
            RootPath = Path.Combine(_root, "jellyfin"),
            Format = "auto",
            Enabled = true,
        });
        var containing = await _archiveProfiles.SaveAsync(new ArchiveProfileEntity
        {
            Name = "Containing",
            RootPath = _root,
            Format = "auto",
            Enabled = true,
        });
        var inside = await _archiveProfiles.SaveAsync(new ArchiveProfileEntity
        {
            Name = "Inside",
            RootPath = Path.Combine(_root, "jellyfin", "source"),
            Format = "auto",
            Enabled = true,
        });
        foreach (var source in new[] { equal, containing, inside })
        {
            var profile = Profile();
            profile.JellyfinLibrarySource = source.Id;

            var check = await _service.CheckAsync(profile);

            Assert.Multiple(() =>
            {
                Assert.That(check.Ok, Is.False, source.Name);
                Assert.That(check.Error, Does.Contain("outside the selected source"));
            });
        }
    }

    [Test]
    public async Task Check_MissingNamedSourceFolder_IsRejected()
    {
        var archive = await _archiveProfiles.SaveAsync(new ArchiveProfileEntity
        {
            Name = "Missing Opus",
            RootPath = Path.Combine(_root, "missing-archive"),
            Format = "opus:128",
            Enabled = true,
        });
        var profile = Profile();
        profile.JellyfinLibrarySource = archive.Id;

        var check = await _service.CheckAsync(profile);

        Assert.Multiple(() =>
        {
            Assert.That(check.Ok, Is.False);
            Assert.That(check.Error, Does.Contain("does not exist"));
        });
    }

    [Test]
    public async Task Check_MissingPrimarySourceFolder_IsRejected()
    {
        await _settings.SetAsync("music_path", Path.Combine(_root, "missing-music"));

        var check = await _service.CheckAsync(Profile());

        Assert.Multiple(() =>
        {
            Assert.That(check.Ok, Is.False);
            Assert.That(check.Error, Does.Contain("music folder"));
            Assert.That(check.Error, Does.Contain("does not exist"));
        });
    }

    [Test]
    public async Task Check_EmptyPrimarySourceFolder_IsRejected()
    {
        await _settings.SetAsync("music_path", "");

        var check = await _service.CheckAsync(Profile());

        Assert.Multiple(() =>
        {
            Assert.That(check.Ok, Is.False);
            Assert.That(check.Error, Does.Contain("not set"));
        });
    }

    [Test]
    public async Task Apply_UsesTheSelectedArchiveSource()
    {
        var archiveRoot = Path.Combine(_root, "archive-opus");
        Directory.CreateDirectory(archiveRoot);
        var archive = await _archiveProfiles.SaveAsync(new ArchiveProfileEntity
        {
            Name = "Opus",
            RootPath = archiveRoot,
            Format = "opus:128",
            Enabled = true,
        });
        var profile = Profile();
        profile.JellyfinLibrarySource = archive.Id;

        await _service.ApplyAsync(profile);

        var managed = (await ManagedAsync()).Single();
        Assert.That(managed.SourceProfileId, Is.EqualTo(archive.Id));
    }

    [Test]
    public async Task Apply_FolderInsideMusicRoot_CreatesTheManagedProfile()
    {
        var profile = Profile();
        profile.JellyfinLibraryPath = Path.Combine(_musicPath, "jellyfin");

        await _service.ApplyAsync(profile);

        var managed = (await ManagedAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(managed.RootPath, Is.EqualTo(Path.Combine(_musicPath, "jellyfin")));
            Assert.That(_service.CheckAsync(profile).GetAwaiter().GetResult().Ok, Is.True,
                "the folder can be saved again");
        });
    }

    [Test]
    public async Task Apply_ClearingServerPath_RemovesTheRemap()
    {
        var profile = Profile("/media/music/jellyfin");
        await _service.ApplyAsync(profile);
        var managed = (await ManagedAsync()).Single();

        profile.JellyfinLibraryPathInServer = null;
        await _service.ApplyAsync(profile);

        var publish = (await _publishProfiles.GetAllAsync()).Single();
        Assert.That(publish.PathRemapRules.Keys.Any(
                key => PlaylistRules.PathEquals(key, managed.RootPath)), Is.False,
            "same path on both sides must not keep the old remap");
    }

    [Test]
    public async Task Apply_TwoConnections_GetDistinctManagedNames()
    {
        await _service.ApplyAsync(Profile());
        var second = Profile();
        second.Id = "jf2";
        second.Name = "Jellyfin";
        second.JellyfinLibraryPath = Path.Combine(_root, "jellyfin-bedroom");

        await _service.ApplyAsync(second);

        var managed = await _archiveProfiles.GetAllIncludingManagedAsync();
        Assert.Multiple(() =>
        {
            Assert.That(managed, Has.Count.EqualTo(2));
            Assert.That(managed.Select(profile => profile.Name).Distinct().Count(),
                Is.EqualTo(2), "warning text is keyed by profile name");
        });
    }

    [Test]
    public async Task Apply_HidesManagedProfileFromTheNormalArchiveList()
    {
        await _service.ApplyAsync(Profile());

        Assert.Multiple(() =>
        {
            Assert.That(_archiveProfiles.GetAllAsync().GetAwaiter().GetResult(), Is.Empty);
            Assert.That(_archiveProfiles.GetAllIncludingManagedAsync().GetAwaiter().GetResult(),
                Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task Apply_DifferentDiskWithoutCopies_IsBlocked()
    {
        _links.SameFileSystemValue = false;

        var error = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _service.ApplyAsync(Profile()));

        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.Contain("different disk"));
            Assert.That(ManagedAsync().GetAwaiter().GetResult(), Is.Empty);
        });
    }

    [Test]
    public async Task Apply_DifferentDiskWithCopiesAllowed_CreatesTheManagedProfile()
    {
        _links.SameFileSystemValue = false;
        var profile = Profile();
        profile.JellyfinLibraryAllowCopies = true;

        await _service.ApplyAsync(profile);

        Assert.That(await ManagedAsync(), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task Remove_KeepsFilesAndClearsThePublishSource()
    {
        var profile = Profile();
        await _service.ApplyAsync(profile);
        var keep = Path.Combine(_root, "jellyfin", "keep.txt");
        await File.WriteAllTextAsync(keep, "keep");

        await _service.RemoveAsync(profile.Id);

        var publish = (await _publishProfiles.GetAllAsync()).Single();
        var managed = await ManagedAsync();
        var retired = (await _archiveProfiles.GetAllIncludingManagedAsync())
            .Single(profile => profile.ManagedBy == ArchiveProfileStore.RetiredOwner);
        Assert.Multiple(() =>
        {
            Assert.That(managed, Is.Empty);
            Assert.That(retired.RootPath, Is.EqualTo(Path.Combine(_root, "jellyfin")),
                "the old folder stays an archive root so scans keep skipping it");
            Assert.That(retired.Enabled, Is.False);
            Assert.That(publish.SourceArchiveProfileId, Is.Null);
            Assert.That(File.Exists(keep), Is.True, "removing the profile never deletes files");
        });

        var check = await _service.CheckAsync(profile);
        Assert.That(check.Ok, Is.True, check.Error);
    }

    [Test]
    public async Task Apply_MovingTheFolder_KeepsTheOldRootExcludedAndTheSource()
    {
        var profile = Profile();
        await _service.ApplyAsync(profile);
        var managed = (await ManagedAsync()).Single();
        var oldRoot = managed.RootPath;
        var newRoot = Path.Combine(_root, "jellyfin-new");
        profile.JellyfinLibraryPath = newRoot;

        var result = await _service.ApplyAsync(profile);

        var rows = await _archiveProfiles.GetAllIncludingManagedAsync();
        var moved = rows.Single(row => row.ManagedBy == "jellyfin:jf1");
        var publish = (await _publishProfiles.GetAllAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(moved.Id, Is.EqualTo(managed.Id),
                "the id stays the same, so the publish source does not become custom");
            Assert.That(moved.RootPath, Is.EqualTo(newRoot));
            Assert.That(rows.Any(row => row.ManagedBy == ArchiveProfileStore.RetiredOwner
                    && row.RootPath == oldRoot), Is.True,
                "the old folder stays out of the scan");
            Assert.That(publish.SourceArchiveProfileId, Is.EqualTo(managed.Id));
            Assert.That(result.PreviousPath, Is.EqualTo(oldRoot),
                "the editor can tell the user which folder stays on disk");
        });
    }

    [Test]
    public async Task Apply_RenamingTheConnection_KeepsTheWarningKeyClearable()
    {
        var profile = Profile();
        profile.Name = "Living room";
        await _service.ApplyAsync(profile);
        var managed = (await ManagedAsync()).Single();
        await using (var db = _factory.CreateDbContext())
        {
            db.Tracks.Add(new TrackEntity
            {
                Id = 901,
                MelodyId = "warning",
                Title = "Song",
                DownloadStatus = "downloaded",
                Warning = $"archive copy failed ({managed.Name}): disk full",
            });
            await db.SaveChangesAsync();
        }

        profile.Name = "Bedroom";
        await _service.ApplyAsync(profile);

        var renamed = (await ManagedAsync()).Single();
        Assert.That(renamed.Name, Is.EqualTo(managed.Name),
            "renaming the connection must not change the warning key");

        await _service.RemoveAsync(profile.Id);
        await using (var db = _factory.CreateDbContext())
        {
            Assert.That((await db.Tracks.SingleAsync(track => track.Id == 901)).Warning,
                Is.Null, "the stable key lets a later retry or removal clear the warning");
        }
    }

    [Test]
    public async Task Apply_OldGenericManagedName_ClearsOldWarnings()
    {
        var root = Path.Combine(_root, "jellyfin");
        await using (var db = _factory.CreateDbContext())
        {
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "jellyfin:jf1",
                Name = "Jellyfin library",
                RootPath = root,
                Format = "auto",
                Layout = ArchiveProfileLayouts.Album,
                HardLink = true,
                ManagedBy = "jellyfin:jf1",
                AlwaysInclude = true,
            });
            db.Tracks.Add(new TrackEntity
            {
                Id = 902,
                MelodyId = "old-warning",
                Title = "Song",
                DownloadStatus = "downloaded",
                Warning = "archive copy failed (Jellyfin library): disk full",
            });
            await db.SaveChangesAsync();
        }

        var profile = Profile();
        profile.Name = "Living room";
        await _service.ApplyAsync(profile);

        var managed = (await ManagedAsync()).Single();
        await using (var db = _factory.CreateDbContext())
        {
            Assert.Multiple(() =>
            {
                Assert.That(managed.Name, Is.EqualTo("Jellyfin library (Living room)"));
                Assert.That((db.Tracks.Single(track => track.Id == 902)).Warning, Is.Null,
                    "the old generic warning is cleared when the profile gets a unique name");
            });
        }
    }

    [Test]
    public async Task Apply_AppPathWithTrailingSeparator_NormalizesTheRemap()
    {
        var profile = Profile("/media/music/jellyfin");
        profile.JellyfinLibraryPath =
            Path.Combine(_root, "jellyfin") + Path.DirectorySeparatorChar;

        await _service.ApplyAsync(profile);

        var managed = (await ManagedAsync()).Single();
        var publish = (await _publishProfiles.GetAllAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(managed.RootPath, Is.EqualTo(Path.Combine(_root, "jellyfin")));
            Assert.That(publish.PathRemapRules.Keys.Any(
                    key => PlaylistRules.PathEquals(key, managed.RootPath)), Is.True,
                "the remap key matches the managed root");
            Assert.That(publish.PathRemapRules[managed.RootPath],
                Is.EqualTo("/media/music/jellyfin"));
            var mapped = PlaylistPathMapper.Apply(
                Path.Combine(managed.RootPath, "Artist", "Album", "song.mp3"),
                new PlaylistOutputOptions("", false, publish.PathRemapRules));
            Assert.That(mapped, Is.EqualTo("/media/music/jellyfin/Artist/Album/song.mp3"),
                "the remap keeps the directory boundary");
        });
    }

    [Test]
    public async Task Apply_ServerPathWithTrailingSeparator_NormalizesTheRemap()
    {
        var profile = Profile("/media/music/jellyfin/");

        await _service.ApplyAsync(profile);

        var managed = (await ManagedAsync()).Single();
        var publish = (await _publishProfiles.GetAllAsync()).Single();
        Assert.That(publish.PathRemapRules[managed.RootPath],
            Is.EqualTo("/media/music/jellyfin"),
            "the remap value has no trailing separator");
    }

    [Test]
    public async Task Apply_LegacyGenericNames_MigrateWithoutClearingEachOther()
    {
        await using (var db = _factory.CreateDbContext())
        {
            foreach (var (id, root) in new[]
                     {
                         ("jellyfin:jf1", Path.Combine(_root, "jellyfin")),
                         ("jellyfin:jf2", Path.Combine(_root, "jellyfin-two")),
                     })
            {
                db.ArchiveProfiles.Add(new ArchiveProfileEntity
                {
                    Id = id,
                    Name = "Jellyfin library",
                    RootPath = root,
                    Format = "auto",
                    Layout = ArchiveProfileLayouts.Album,
                    HardLink = true,
                    ManagedBy = id,
                    AlwaysInclude = true,
                });
            }
            db.Tracks.Add(new TrackEntity
            {
                Id = 903,
                MelodyId = "legacy-warning",
                Title = "Song",
                DownloadStatus = "downloaded",
                Warning = "archive copy failed (Jellyfin library): disk full",
            });
            await db.SaveChangesAsync();
        }

        var first = Profile();
        first.Name = "Same";
        await _service.ApplyAsync(first);

        var afterFirst = await _archiveProfiles.GetAllIncludingManagedAsync();
        await using (var db = _factory.CreateDbContext())
        {
            Assert.Multiple(() =>
            {
                Assert.That(afterFirst.Single(profile => profile.ManagedBy == "jellyfin:jf1").Name,
                    Is.EqualTo("Jellyfin library (Same)"));
                Assert.That(afterFirst.Single(profile => profile.ManagedBy == "jellyfin:jf2").Name,
                    Is.EqualTo("Jellyfin library"),
                    "the other legacy profile keeps its name");
                Assert.That(db.Tracks.Single(track => track.Id == 903).Warning,
                    Is.Not.Null, "the shared generic warning is not cleared yet");
            });
        }

        var second = Profile();
        second.Id = "jf2";
        second.Name = "Same";
        second.JellyfinLibraryPath = Path.Combine(_root, "jellyfin-two");
        await _service.ApplyAsync(second);

        var afterSecond = await _archiveProfiles.GetAllIncludingManagedAsync();
        await using (var db = _factory.CreateDbContext())
        {
            var names = afterSecond
                .Where(profile => profile.ManagedBy is not null
                    && profile.ManagedBy != ArchiveProfileStore.RetiredOwner)
                .Select(profile => profile.Name)
                .ToList();
            Assert.Multiple(() =>
            {
                Assert.That(names.Distinct().Count(), Is.EqualTo(2),
                    "the migrated profile gets a suffix when the name collides");
                Assert.That(db.Tracks.Single(track => track.Id == 903).Warning,
                    Is.Null, "the last legacy profile clears the shared generic warning");
            });
        }
    }

    [Test]
    public async Task Apply_AdoptsAnExistingAlbumArchiveAtTheSameFolder()
    {
        var root = Path.Combine(_root, "jellyfin");
        await using (var db = _factory.CreateDbContext())
        {
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "old-album",
                Name = "Old album archive",
                RootPath = root,
                Format = "auto",
                Layout = ArchiveProfileLayouts.Album,
                HardLink = true,
                Enabled = true,
            });
            await db.SaveChangesAsync();
        }

        await _service.ApplyAsync(Profile());

        var managed = (await ManagedAsync()).Single();
        var publish = (await _publishProfiles.GetAllAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(managed.Id, Is.EqualTo("old-album"),
                "the old hardlink tree is adopted, not duplicated");
            Assert.That(managed.ManagedBy, Is.EqualTo("jellyfin:jf1"));
            Assert.That(managed.AlwaysInclude, Is.True);
            Assert.That(publish.SourceArchiveProfileId, Is.EqualTo("old-album"));
        });
    }

    [Test]
    public async Task Apply_RejectsAnotherArchiveAtTheSameFolder()
    {
        await using (var db = _factory.CreateDbContext())
        {
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "other",
                Name = "Other archive",
                RootPath = Path.Combine(_root, "jellyfin"),
                Format = "auto",
                Layout = ArchiveProfileLayouts.Playlist,
                HardLink = false,
                Enabled = true,
            });
            await db.SaveChangesAsync();
        }

        var error = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _service.ApplyAsync(Profile()));
        Assert.That(error!.Message, Does.Contain("already uses this folder"));
    }

    private sealed class FakeHardLinks : IHardLinkService
    {
        public bool SameFileSystemValue { get; set; } = true;
        public bool SameFileValue { get; set; }

        public bool IsSupported => true;

        public bool SameFileSystem(string pathA, string pathB) => SameFileSystemValue;

        public void Create(string linkPath, string targetPath)
            => throw new InvalidOperationException("the test does not create real links");

        public bool SameFile(string pathA, string pathB) => SameFileValue;

        public int? LinkCount(string path) => null;
    }
}
