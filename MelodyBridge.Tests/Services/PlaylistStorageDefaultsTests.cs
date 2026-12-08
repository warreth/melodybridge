using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Services;

/// <summary>
/// Storage defaults for new playlists and imports. Real SQLite rows;
/// every assertion reads the stored columns back in a fresh context.
/// </summary>
[TestFixture]
[Category("PlaylistStore")]
public class PlaylistStorageDefaultsTests
{
    private string _root = null!;
    private string _dbPath = null!;
    private TestSqliteFactory _factory = null!;
    private SettingsStore _settings = null!;
    private PlaylistSnapshots _snapshots = null!;

    [SetUp]
    public async Task Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), $"mb-defaults-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "library.db");
        _factory = new TestSqliteFactory(_dbPath);
        using (var db = _factory.CreateDbContext())
            db.Database.EnsureCreated();
        _settings = new SettingsStore(_factory);
        await _settings.SetAsync("music_path", Path.Combine(_root, "music"));
        await _settings.SetAsync("playlist_folders", "true");
        _snapshots = new PlaylistSnapshots(
            _factory, Array.Empty<ISourceProvider>(), Array.Empty<IAccountSourceProvider>(),
            _settings, NullLogger.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private static ImportedFile File(params string[] names)
        => new("csv", names.Select(name => new ImportedPlaylist(
            name, null,
            new[]
            {
                new Track
                {
                    Title = "Song", Artist = "Artist",
                    Duration = TimeSpan.FromMinutes(3),
                },
            })).ToList());

    [Test]
    public async Task NewImport_StartsWithAnExplicitEmptyArchiveSelection()
    {
        await _snapshots.ImportFilesAsync(new[] { File("Imported One") });

        using var db = _factory.CreateDbContext();
        var playlist = db.Playlists.Single();
        Assert.Multiple(() =>
        {
            Assert.That(playlist.ArchiveProfileIds, Is.EqualTo("[]"),
                "an explicit empty list, not a legacy null");
            Assert.That(playlist.ArchiveEnabled, Is.False);
            Assert.That(playlist.TargetDirectory, Is.EqualTo(
                Path.Combine(_root, "music")));
            Assert.That(playlist.UsePlaylistSubfolder, Is.True);
        });
    }

    [Test]
    public async Task NewImport_AppliesTheSelectedDestinationsToEveryPlaylist()
    {
        var storage = new PlaylistStorageOptions(
            Path.Combine(_root, "custom") + "/{playlist}",
            new[] { "profile-b", "profile-a" },
            ArchiveEnabled: true);

        await _snapshots.ImportFilesAsync(
            new[] { File("Imported One", "Imported Two") }, storage: storage);

        using var db = _factory.CreateDbContext();
        var playlists = db.Playlists.OrderBy(playlist => playlist.Name).ToList();
        Assert.That(playlists, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(playlists[0].ArchiveProfileIds, Is.EqualTo("[\"profile-a\",\"profile-b\"]"));
            Assert.That(playlists[0].ArchiveEnabled, Is.True);
            Assert.That(playlists[0].TargetDirectory,
                Is.EqualTo(Path.Combine(_root, "custom") + "/{playlist}"));
            Assert.That(playlists[1].ArchiveProfileIds, Is.EqualTo("[\"profile-a\",\"profile-b\"]"));
            Assert.That(playlists[1].TargetDirectory,
                Is.EqualTo(Path.Combine(_root, "custom") + "/{playlist}"));
        });
    }

    [Test]
    public async Task Reimport_KeepsTheExistingFolderAndArchiveSettings()
    {
        await _snapshots.ImportFilesAsync(new[] { File("Imported One") });
        string playlistId;
        using (var db = _factory.CreateDbContext())
        {
            var playlist = db.Playlists.Single();
            playlistId = playlist.Id;
            playlist.TargetDirectory = Path.Combine(_root, "kept") + "/{playlist}";
            playlist.ArchiveProfileIds = "[\"profile-kept\"]";
            playlist.ArchiveEnabled = true;
            playlist.PreferredFormat = "opus:160";
            db.SaveChanges();
        }

        await _snapshots.ImportFilesAsync(
            new[] { File("Imported One") },
            storage: new PlaylistStorageOptions(
                Path.Combine(_root, "ignored") + "/{playlist}",
                new[] { "profile-new" },
                ArchiveEnabled: true));

        using var check = _factory.CreateDbContext();
        var stored = check.Playlists.Single(playlist => playlist.Id == playlistId);
        Assert.Multiple(() =>
        {
            Assert.That(stored.TargetDirectory,
                Is.EqualTo(Path.Combine(_root, "kept") + "/{playlist}"));
            Assert.That(stored.ArchiveProfileIds, Is.EqualTo("[\"profile-kept\"]"));
            Assert.That(stored.ArchiveEnabled, Is.True);
            Assert.That(stored.PreferredFormat, Is.EqualTo("opus:160"));
        });
    }

    [Test]
    public async Task LegacyRow_KeepsItsNullSelectionUntilTheUserEditsIt()
    {
        using (var db = _factory.CreateDbContext())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "legacy",
                Name = "Legacy",
                SourceUrl = "spotify:import:legacy",
                SourcePlatform = Platform.Unknown,
                ExternalId = "legacy",
                ArchiveProfileIds = null,
                ArchiveEnabled = true,
            });
            db.SaveChanges();
        }

        await _snapshots.ImportFilesAsync(
            new[] { File("Legacy") },
            storage: PlaylistStorageOptions.None(Path.Combine(_root, "new") + "/{playlist}"));

        using var check = _factory.CreateDbContext();
        var stored = check.Playlists.Single(playlist => playlist.Id == "legacy");
        Assert.Multiple(() =>
        {
            Assert.That(stored.ArchiveProfileIds, Is.Null,
                "a legacy row is not silently rewritten on load or import");
            Assert.That(stored.ArchiveEnabled, Is.True);
            Assert.That(stored.TargetDirectory, Is.Null,
                "the existing folder is kept, not the new storage choice");
        });
    }

    [Test]
    public async Task NormalLibraryFolder_AndArchiveRoot_BothJoinScanLocations()
    {
        var normal = Path.Combine(_root, "normal");
        await _snapshots.ImportFilesAsync(
            new[] { File("Normal") },
            storage: PlaylistStorageOptions.None(normal));

        var archive = Path.Combine(_root, "archive");
        await _settings.SetAsync("archive_path", archive);
        await _snapshots.ImportFilesAsync(
            new[] { File("Archive") },
            storage: PlaylistStorageOptions.None(archive));

        using var db = _factory.CreateDbContext();
        var scans = db.ScanLocations.Select(location => location.Path).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(scans, Does.Contain(normal),
                "the stable root joins scan locations");
            Assert.That(scans, Does.Not.Contain(Path.Combine(normal, "Normal")),
                "a renameable playlist child is never a scan location");
            Assert.That(scans, Does.Contain(archive),
                "a playlist saved directly into an archive root is also scanned so its tracks link properly");
            Assert.That(scans, Does.Not.Contain(Path.Combine(archive, "Archive")));
        });
    }
}
