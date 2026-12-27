using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Services;

[TestFixture]
public class StartupPreflightServiceTests
{
    private string _root = null!;
    private string _musicDir = null!;
    private string _archiveDir = null!;
    private string _dbPath = null!;
    private TestDbFactory _dbFactory = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), $"mb-preflight-{Guid.NewGuid():N}");
        _musicDir = Path.Combine(_root, "music");
        _archiveDir = Path.Combine(_root, "archive");
        Directory.CreateDirectory(_musicDir);
        Directory.CreateDirectory(_archiveDir);
        _dbPath = Path.Combine(_root, "test.db");

        var options = new DbContextOptionsBuilder<MelodyBridgeDbContext>()
            .UseSqlite($"Data Source={_dbPath}")
            .Options;
        _dbFactory = new TestDbFactory(options);
        using var db = _dbFactory.CreateDbContext();
        db.Database.EnsureCreated();
    }

    [TearDown]
    public void TearDown()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Test]
    public async Task RunAsync_SameDiskWritableFolders_ReturnsNoWarnings_AndCleansUpProbeFiles()
    {
        var settings = new SettingsStore(_dbFactory);
        await settings.SetAsync("music_path", _musicDir);
        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "arch-1",
                Name = "Opus Archive",
                RootPath = _archiveDir,
                HardLink = true,
                Enabled = true,
            });
            await db.SaveChangesAsync();
        }

        var service = new StartupPreflightService(
            _dbFactory, settings, new HardLinkService(), NullLogger<StartupPreflightService>.Instance);

        var report = await service.RunAsync();

        Assert.That(report.HasWarnings, Is.False, string.Join("; ", report.Warnings.Select(w => w.Message)));
        Assert.That(Directory.GetFiles(_musicDir, ".mb-*"), Is.Empty);
        Assert.That(Directory.GetFiles(_archiveDir, ".mb-*"), Is.Empty);
    }

    [Test]
    public async Task RunAsync_UnwritablePath_ReportsPathNotWritableWithPuidGuidance()
    {
        var settings = new SettingsStore(_dbFactory);
        var blockedPath = Path.Combine(_root, "blocked-file");
        await File.WriteAllTextAsync(blockedPath, "not a directory");
        await settings.SetAsync("music_path", blockedPath);

        var service = new StartupPreflightService(
            _dbFactory, settings, new HardLinkService(), NullLogger<StartupPreflightService>.Instance);

        var report = await service.RunAsync();

        Assert.That(report.Warnings, Has.Count.EqualTo(1));
        var warning = report.Warnings[0];
        Assert.Multiple(() =>
        {
            Assert.That(warning.Code, Is.EqualTo(StartupPreflightService.PathNotWritableCode));
            Assert.That(warning.Message, Does.Contain("PUID"));
            Assert.That(warning.Message, Does.Contain("PGID"));
        });
    }

    [Test]
    public async Task RunAsync_CrossDeviceHardlinkFailure_ReportsHardlinkUnavailableWithSharedMountFix()
    {
        var settings = new SettingsStore(_dbFactory);
        await settings.SetAsync("music_path", _musicDir);
        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "arch-cross",
                Name = "Jellyfin Managed",
                RootPath = _archiveDir,
                ManagedBy = "jellyfin:conn-1",
                HardLink = false,
                Enabled = true,
            });
            await db.SaveChangesAsync();
        }

        var service = new StartupPreflightService(
            _dbFactory,
            settings,
            new HardLinkService(),
            NullLogger<StartupPreflightService>.Instance,
            writeProbe: _ => null,
            hardLinkProbe: (_, _) => (false, "cross-device link"));

        var report = await service.RunAsync();

        Assert.That(report.Warnings, Has.Count.EqualTo(1));
        var warning = report.Warnings[0];
        Assert.Multiple(() =>
        {
            Assert.That(warning.Code, Is.EqualTo(StartupPreflightService.HardLinkUnavailableCode));
            Assert.That(warning.Message, Does.Contain("shared /music volume"));
            Assert.That(Directory.GetFiles(_musicDir, ".mb-*"), Is.Empty);
            Assert.That(Directory.GetFiles(_archiveDir, ".mb-*"), Is.Empty);
        });
    }

    private sealed class TestDbFactory(DbContextOptions<MelodyBridgeDbContext> options)
        : IDbContextFactory<MelodyBridgeDbContext>
    {
        public MelodyBridgeDbContext CreateDbContext() => new(options);
        public Task<MelodyBridgeDbContext> CreateDbContextAsync(CancellationToken ct = default)
            => Task.FromResult(new MelodyBridgeDbContext(options));
    }
}
