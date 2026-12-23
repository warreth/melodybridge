using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Services;

[TestFixture]
public sealed class LibraryHygieneAuditServiceTests
{
    private string _tempDir = null!;
    private string _dbPath = null!;
    private TestSqliteFactory _dbFactory = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"mb-hygiene-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test.db");
        _dbFactory = new TestSqliteFactory(_dbPath);
        using var db = _dbFactory.CreateDbContext();
        db.Database.EnsureCreated();
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [TestCase("song.opus.part", true)]
    [TestCase("download.ytdl", true)]
    [TestCase("track.tmp", true)]
    [TestCase("song.flac.mb-old-abc123def456", true)]
    [TestCase("Live .mb-old- Mix.mp3", false)]
    [TestCase("song.flac", false)]
    public void IsStaleTempFileName_MatchesOnlyExpectedPatterns(string fileName, bool expected)
    {
        Assert.That(LibraryHygieneAuditService.IsStaleTempFileName(fileName), Is.EqualTo(expected));
    }

    [Test]
    public async Task ScanAndDelete_FlagsOldTempFiles_SkipsFreshAndProtectsRoots()
    {
        var musicRoot = Path.Combine(_tempDir, "music");
        Directory.CreateDirectory(musicRoot);
        var oldPart = Path.Combine(musicRoot, "old.opus.part");
        var freshPart = Path.Combine(musicRoot, "fresh.opus.part");
        var oldBackup = Path.Combine(musicRoot, "track.flac.mb-old-0123abcd");
        var decoyAudio = Path.Combine(musicRoot, "Live .mb-old- Mix.mp3");
        await File.WriteAllTextAsync(oldPart, "partial");
        await File.WriteAllTextAsync(freshPart, "partial");
        await File.WriteAllTextAsync(oldBackup, "backup");
        await File.WriteAllTextAsync(decoyAudio, "audio");
        File.SetLastWriteTimeUtc(oldPart, DateTime.UtcNow.AddHours(-30));
        File.SetLastWriteTimeUtc(oldBackup, DateTime.UtcNow.AddHours(-30));
        File.SetLastWriteTimeUtc(decoyAudio, DateTime.UtcNow.AddHours(-30));

        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            db.DownloaderSettings.Add(new DownloaderSettingEntity { ProviderId = "", Key = "music_path", Value = musicRoot });
            await db.SaveChangesAsync();
        }

        var service = new LibraryHygieneAuditService(
            _dbFactory, new SettingsStore(_dbFactory), NullLogger<LibraryHygieneAuditService>.Instance);

        var report = await service.ScanAsync();
        Assert.Multiple(() =>
        {
            Assert.That(report.StaleTempFiles, Is.EqualTo(2));
            Assert.That(report.Items.Any(i => i.Category == "stale_temp" && i.Path == oldPart && i.SafeToDelete), Is.True);
            Assert.That(report.Items.Any(i => i.Category == "stale_temp" && i.Path == oldBackup && i.SafeToDelete), Is.True);
            Assert.That(report.Items.Any(i => i.Path == freshPart), Is.False);
            Assert.That(report.Items.Any(i => i.Path == decoyAudio), Is.False);
        });

        var emptyRoot = Path.Combine(_tempDir, "empty-scan-root");
        Directory.CreateDirectory(emptyRoot);
        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            db.ScanLocations.Add(new ScanLocationEntity { Path = emptyRoot });
            await db.SaveChangesAsync();
        }

        var (deleted, skipped, errors) = await service.DeleteConfirmedAsync([oldPart, oldBackup, freshPart, emptyRoot]);
        Assert.Multiple(() =>
        {
            Assert.That(errors, Is.Empty);
            Assert.That(deleted, Is.EqualTo(2));
            Assert.That(skipped, Is.EqualTo(2));
            Assert.That(File.Exists(oldPart), Is.False);
            Assert.That(File.Exists(oldBackup), Is.False);
            Assert.That(File.Exists(freshPart), Is.True);
            Assert.That(Directory.Exists(emptyRoot), Is.True);
        });
    }

    [Test]
    public async Task DeleteConfirmedAsync_TwoHardlinksInOneBatch_PreservesFinalCopy()
    {
        var musicRoot = Path.Combine(_tempDir, "music");
        Directory.CreateDirectory(musicRoot);
        var linkA = Path.Combine(musicRoot, "Track A.flac");
        var linkB = Path.Combine(musicRoot, "Track B.flac");
        await File.WriteAllTextAsync(linkA, "audio-bytes");

        var linker = new HardLinkService();
        try
        {
            linker.Create(linkB, linkA);
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
        {
            Assert.Ignore($"Filesystem does not support hardlinks in temp folder: {ex.Message}");
        }

        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            db.DownloaderSettings.Add(new DownloaderSettingEntity { ProviderId = "", Key = "music_path", Value = musicRoot });
            await db.SaveChangesAsync();
        }

        var service = new LibraryHygieneAuditService(
            _dbFactory, new SettingsStore(_dbFactory), NullLogger<LibraryHygieneAuditService>.Instance);

        var (deleted, skipped, errors) = await service.DeleteConfirmedAsync([linkA, linkB]);

        Assert.Multiple(() =>
        {
            Assert.That(errors, Is.Empty);
            Assert.That(deleted, Is.EqualTo(1));
            Assert.That(skipped, Is.EqualTo(1));
            Assert.That(File.Exists(linkA), Is.False);
            Assert.That(File.Exists(linkB), Is.True);
        });
    }
}
