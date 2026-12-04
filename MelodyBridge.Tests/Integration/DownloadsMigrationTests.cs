using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Integration;

/// <summary>
/// A filled v1.14.0 database has no Downloads columns and no two-way
/// columns. Two starts must add them once, leave the user's playlist
/// intact under a distinct name, and keep two-way polling off.
/// </summary>
[TestFixture]
[NonParallelizable]
public class DownloadsMigrationTests
{
    [Test]
    public async Task FilledLegacyDatabase_MigratesTwice_WithoutDuplicatesOrUnexpectedPolling()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mb-migration-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var dbPath = Path.Combine(root, "legacy.db");
        try
        {
            var services = new ServiceCollection();
            services.AddDbContextFactory<MelodyBridgeDbContext>(options =>
                options.UseSqlite($"Data Source={dbPath};Pooling=False"));
            await using var provider = services.BuildServiceProvider();
            var factory = provider.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>();

            await using (var db = await factory.CreateDbContextAsync())
            {
                await db.Database.EnsureCreatedAsync();
                db.Playlists.AddRange(
                    new PlaylistEntity
                    {
                        Id = "user-downloads",
                        Name = "Downloads",
                        SourceUrl = "local:user-list",
                        SourcePlatform = Platform.Unknown,
                        PreferredFormat = "auto",
                        TwoWaySyncEnabled = true,
                    },
                    new PlaylistEntity
                    {
                        Id = "mirror-list",
                        Name = "Mirror List",
                        SourceUrl = "test:mirror",
                        SourcePlatform = Platform.Unknown,
                        PreferredFormat = "auto",
                        SyncMode = "Mirror",
                        TwoWaySyncEnabled = true,
                    },
                    new PlaylistEntity
                    {
                        Id = "liked",
                        Name = "Liked Songs",
                        SourceUrl = "spotify:liked",
                        SourcePlatform = Platform.Spotify,
                        PreferredFormat = "auto",
                        TwoWaySyncEnabled = true,
                    });
                db.Tracks.Add(new TrackEntity
                {
                    MelodyId = "legacy:track",
                    Title = "Old Song",
                    Artist = "Old Artist",
                    PlaylistEntityId = "user-downloads",
                    CurrentPath = "/music/old.flac",
                    DownloadStatus = "downloaded",
                });
                await db.SaveChangesAsync();
            }

            // Remove the columns and tables a real v1.14.0 database does
            // not have. The rows stay; the patches have to add them back.
            await using (var db = await factory.CreateDbContextAsync())
            {
                foreach (var column in new[]
                         {
                             "IsSystemDownloads", "DownloadsRetentionDays",
                             "DownloadsMaxSizeBytes", "DownloadsManagedConnectionId",
                             "TwoWaySyncEnabled",
                         })
                {
                    await db.Database.ExecuteSqlRawAsync(
                        $"ALTER TABLE Playlists DROP COLUMN {column}");
                }
                foreach (var column in new[]
                         {
                             "RecordingMbid", "Origin", "PinnedLocal",
                             "AutoUpgradeAttempted", "AddedAt",
                         })
                {
                    await db.Database.ExecuteSqlRawAsync(
                        $"ALTER TABLE Tracks DROP COLUMN {column}");
                }
                await db.Database.ExecuteSqlRawAsync("DROP TABLE IF EXISTS ApiJobs");
                await db.Database.ExecuteSqlRawAsync("DROP TABLE IF EXISTS SyncTombstones");
            }

            var settings = new SettingsStore(factory);
            var profiles = new MediaServerProfileStore(settings);
            var downloads = new DownloadsPlaylistService(
                factory, profiles, settings,
                NullLogger<DownloadsPlaylistService>.Instance);

            for (var start = 1; start <= 2; start++)
            {
                await using (var db = await factory.CreateDbContextAsync())
                    await SchemaPatcher.PatchAsync(db);
                await DownloadsPlaylistService.ApplyUpgradeDefaultsAsync(
                    settings, databaseExistedAtStartup: true);
                await downloads.EnsureAsync();
            }

            await using var check = await factory.CreateDbContextAsync();
            var user = await check.Playlists.AsNoTracking()
                .FirstAsync(p => p.Id == "user-downloads");
            var mirror = await check.Playlists.AsNoTracking()
                .FirstAsync(p => p.Id == "mirror-list");
            var system = await check.Playlists.AsNoTracking()
                .FirstAsync(p => p.Id == SystemPlaylists.DownloadsId);

            Assert.Multiple(() =>
            {
                Assert.That(check.Playlists.CountAsync(p =>
                        p.Id == SystemPlaylists.DownloadsId).Result, Is.EqualTo(1));
                Assert.That(user.Name, Is.EqualTo("Downloads (user)"),
                    "the user playlist keeps its tracks but gives up the system name");
                Assert.That(check.Tracks.CountAsync(t => t.PlaylistEntityId == "user-downloads")
                    .Result, Is.EqualTo(1));
                Assert.That(mirror.TwoWaySyncEnabled, Is.False,
                    "old playlists must not start polling after an upgrade");
                Assert.That(system.TwoWaySyncEnabled, Is.False);
                Assert.That(check.Tracks.CountAsync().Result, Is.EqualTo(1));
                Assert.That(check.ApiJobs.CountAsync().Result, Is.Zero);
                Assert.That(check.SyncTombstones.CountAsync().Result, Is.Zero);
                Assert.That(settings.GetAsync("two_way_sync_enabled", "").Result,
                    Is.EqualTo("false"), "an upgraded database starts with the poller off");
            });
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }
}
