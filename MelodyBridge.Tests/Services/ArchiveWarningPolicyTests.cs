using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace MelodyBridge.Tests.Services;

[TestFixture]
public class ArchiveWarningPolicyTests
{
    private string _root = null!;
    private TestSqliteFactory _factory = null!;

    [SetUp]
    public async Task Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), $"mb-archwarn-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        var dbPath = Path.Combine(_root, "melodybridge.db");
        _factory = new TestSqliteFactory(dbPath);
        await using var db = _factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Test]
    public async Task CountActiveArchiveIssuesAsync_SuppressesStaleWarningsOnDisabledArchivePlaylists()
    {
        var globalArchive = Path.Combine(_root, "archive");
        await using (var db = _factory.CreateDbContext())
        {
            db.Playlists.AddRange(
                new PlaylistEntity
                {
                    Id = SystemPlaylists.DownloadsId,
                    Name = "Downloads",
                    SourceUrl = "system:downloads",
                    IsSystemDownloads = true,
                    ArchiveEnabled = false,
                },
                new PlaylistEntity
                {
                    Id = "pl-disabled",
                    Name = "Archive Off",
                    SourceUrl = "custom:1",
                    ArchiveEnabled = false,
                },
                new PlaylistEntity
                {
                    Id = "pl-enabled",
                    Name = "Archive On",
                    SourceUrl = "custom:2",
                    ArchiveEnabled = true,
                });

            db.Tracks.AddRange(
                new TrackEntity
                {
                    MelodyId = "m-dl-stale",
                    PlaylistEntityId = SystemPlaylists.DownloadsId,
                    Artist = "Artist",
                    Title = "Stale Downloads Track",
                    DownloadStatus = "downloaded",
                    Warning = "archive copy failed: disk full",
                },
                new TrackEntity
                {
                    MelodyId = "m-off-stale",
                    PlaylistEntityId = "pl-disabled",
                    Artist = "Artist",
                    Title = "Stale Disabled Playlist Track",
                    DownloadStatus = "downloaded",
                    Warning = "archive copy failed: disk full",
                });
            await db.SaveChangesAsync();
        }

        await using (var db = _factory.CreateDbContext())
        {
            var zeroCount = await ArchiveWarningPolicy.CountActiveArchiveIssuesAsync(db, globalArchive);
            Assert.That(zeroCount, Is.EqualTo(0));

            db.Tracks.Add(new TrackEntity
            {
                MelodyId = "m-on-real",
                PlaylistEntityId = "pl-enabled",
                Artist = "Artist",
                Title = "Active Archive Issue Track",
                DownloadStatus = "downloaded",
                Warning = "archive copy failed: permission denied",
            });
            await db.SaveChangesAsync();

            var activeCount = await ArchiveWarningPolicy.CountActiveArchiveIssuesAsync(db, globalArchive);
            Assert.That(activeCount, Is.EqualTo(1));
        }
    }
}
