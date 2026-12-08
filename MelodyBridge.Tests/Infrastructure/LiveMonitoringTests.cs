using System.Runtime.InteropServices;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Scanning;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Infrastructure.Tagging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Infrastructure;

/// <summary>
/// The live-monitoring pipeline on real files and a real SQLite database:
/// a change inside a monitored folder (FileSystemWatcher, no fake) leads to
/// an actual library scan, so the new file with a MELODY_ID lands in the
/// Tracks table and the location's LastScannedAt is stamped. The debounce
/// window and watcher startup make this the slowest test in the suite;
/// that is the cost of not faking the pipeline.
/// </summary>
[TestFixture]
[Category("Integration")]
public class LiveMonitoringTests
{
    private string _dir = null!;
    private string _dbPath = null!;
    private TestSqliteFactory _factory = null!;

    [SetUp]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"mb-live-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(Path.GetTempPath(), $"mb-live-{Guid.NewGuid():N}.db");
        _factory = new TestSqliteFactory(_dbPath);
        using (var db = _factory.CreateDbContext())
        {
            db.Database.EnsureCreated();
            db.ScanLocations.Add(new ScanLocationEntity
            {
                Path = _dir,
                LiveMonitoring = true,
                ScheduleCron = "", // manual schedule: live monitoring is the only trigger
            });
            db.SaveChanges();
        }
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }

    /// <summary>Real mp3 via ffmpeg's internal encoder: no network.</summary>
    private string MakeTaggedMp3(string name, string melodyId)
        => MakeTaggedMp3(name, melodyId, _dir);

    /// <summary>
    /// A fully tagged file appearing at once, the way files really arrive
    /// in a watched library folder. Building it inside the monitored
    /// directory races the watcher: the Created event of the untagged
    /// ffmpeg output triggers the rescan, the scanner finds no melody id
    /// yet, and the Changed event of the tag write is eaten by the
    /// monitor's five second debounce, so the file never ingests. Writing
    /// the file and its tag outside the folder and moving it in leaves the
    /// watcher exactly one Created event for a complete file.
    /// </summary>
    private string DropTaggedMp3IntoMonitoredFolder(string name, string melodyId)
    {
        var staging = Path.Combine(Path.GetTempPath(), $"mb-stage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            var staged = MakeTaggedMp3(name, melodyId, staging);
            var target = Path.Combine(_dir, name);
            File.Move(staged, target);
            return target;
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); } catch { /* best effort */ }
        }
    }

    private string MakeTaggedMp3(string name, string melodyId, string directory)
    {
        var path = Path.Combine(directory, name);
        var ok = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "ffmpeg",
            Arguments = $"-y -v error -f lavfi -i anullsrc=r=44100:cl=mono -t 1 -c:a libmp3lame -b:a 128k {path}",
            UseShellExecute = false,
        })!.WaitForExit(15000);
        Assert.That(ok && File.Exists(path), Is.True, "ffmpeg must produce the probe file");
        TaglibHelper.WriteMelodyId(path, melodyId);
        return path;
    }

    // FileSystemWatcher's NotifyFilters.FileName, NotifyFilters.DirectoryName
    // and NotifyFilters.LastWrite on Linux, plus the self events the Linux
    // backend always registers.
    private const uint WatcherEventMask =
        0x00000002 | // IN_MODIFY
        0x00000040 | // IN_MOVED_FROM
        0x00000080 | // IN_MOVED_TO
        0x00000100 | // IN_CREATE
        0x00000200 | // IN_DELETE
        0x00000400 | // IN_DELETE_SELF
        0x00000800;  // IN_MOVE_SELF

    /// <summary>
    /// Linux FileSystemWatcher is inotify, and the kernel can refuse the
    /// watch itself: fs.inotify.max_user_watches is spent per uid across the
    /// whole host, so a container can start with the budget exhausted and no
    /// watcher can see anything. Installing and closing one real watch with
    /// the test's event mask separates that environment limit from a product
    /// regression: only a refused watch skips, a watch that is accepted and
    /// then misses the event still fails the timeout below. Windows and
    /// macOS use other backends and run the test unchanged.
    /// </summary>
    private static void SkipWhenInotifyUnavailable(string path)
    {
        if (!OperatingSystem.IsLinux()) return;

        var fd = InotifyInit1(0);
        if (fd < 0)
        {
            Skip("inotify_init1", Marshal.GetLastPInvokeError());
            return;
        }

        try
        {
            if (InotifyAddWatch(fd, path, WatcherEventMask) < 0)
                Skip($"inotify_add_watch on {path}", Marshal.GetLastPInvokeError());
        }
        finally
        {
            Close(fd);
        }
    }

    private static void Skip(string call, int errno)
    {
        var reason = errno == 28
            ? "ENOSPC, no space left on device"
            : Marshal.GetPInvokeErrorMessage(errno);
        Assert.Ignore($"inotify is unavailable in this environment: {call} failed with errno {errno} ({reason})");
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "inotify_init1")]
    private static extern int InotifyInit1(int flags);

    [DllImport("libc", SetLastError = true, EntryPoint = "inotify_add_watch")]
    private static extern int InotifyAddWatch(int fd, string pathname, uint mask);

    [DllImport("libc", SetLastError = true, EntryPoint = "close")]
    private static extern int Close(int fd);

    [Test]
    public async Task FileSystemChange_TriggersScan_AndStampsLocation()
    {
        // A kernel that refuses watches looks exactly like a broken monitor:
        // no event ever arrives. Probe first so the skip names the real
        // cause, and keep this test failing for every other reason.
        SkipWhenInotifyUnavailable(_dir);

        // The app wiring, in miniature: monitor singleton + a handler that
        // runs the same rescan the FileSystemMonitoringBackgroundService does.
        var monitor = new FileSystemMonitor(
            NullLogger<FileSystemMonitor>.Instance);

        var scanned = new TaskCompletionSource<int>();
        monitor.ChangeDetected += (_, e) =>
        {
            if (e.ScanLocationId <= 0) return;
            _ = Task.Run(async () =>
            {
                await RescanAsync(e.ScanLocationId);
                scanned.TrySetResult(e.ScanLocationId);
            });
        };

        using (var db = _factory.CreateDbContext())
        {
            var loc = db.ScanLocations.Single(l => l.Path == _dir);
            monitor.StartMonitoring(_dir, loc.Id);
        }

        DropTaggedMp3IntoMonitoredFolder("fresh.mp3", "live-1");

        // The watcher event fires within seconds; the handler completes the
        // task source when the scan is done.
        var finished = await Task.WhenAny(scanned.Task, Task.Delay(TimeSpan.FromSeconds(20)));
        monitor.StopAll();
        Assert.That(finished == scanned.Task, Is.True,
            "a real file creation in the monitored folder must trigger the rescan");

        using var verify = _factory.CreateDbContext();
        Assert.That(verify.Tracks.Any(t => t.MelodyId == "live-1"),
            Is.True, "the scanned file with its MELODY_ID must be in the library");
        Assert.That(verify.ScanLocations.Single().LastScannedAt, Is.Not.Null,
            "the live rescan stamps the location's last-scan time");
    }

    private async Task RescanAsync(int scanLocationId)
    {
        using var db = _factory.CreateDbContext();
        var loc = await db.ScanLocations.FindAsync(scanLocationId);
        if (loc is null || !loc.LiveMonitoring) return;

        var scanner = new LibraryScanner(db, NullLogger<LibraryScanner>.Instance);
        await scanner.ScanAsync(new[] { new ScanLocation(loc.Path) });

        loc.LastScannedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task Scheduler_DueLocation_GetsScannedAndStamped()
    {
        // A location whose interval elapsed: the scheduler's due check
        // (LocationSchedule.Of + IsDue) must call the scanner and stamp
        // LastScannedAt, exactly like the background service loop body.
        MakeTaggedMp3("seed.mp3", "sched-1");

        using (var db = _factory.CreateDbContext())
        {
            var loc = db.ScanLocations.Single();
            loc.ScheduleCron = "interval:10";
            loc.LastScannedAt = DateTime.UtcNow.AddHours(-2); // long overdue
            db.SaveChanges();
        }

        using (var db = _factory.CreateDbContext())
        {
            var loc = db.ScanLocations.Single();
            var lastScan = loc.LastScannedAt!.Value;
            var schedule = LocationSchedule.Of(loc);
            Assert.That(schedule.IsDue(new DateTimeOffset(lastScan, TimeSpan.Zero), DateTimeOffset.UtcNow),
                Is.True, "an interval location two hours overdue is due");

            var scanner = new LibraryScanner(db, NullLogger<LibraryScanner>.Instance);
            await scanner.ScanAsync(new[] { new ScanLocation(loc.Path) });

            loc.LastScannedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        using var verify = _factory.CreateDbContext();
        Assert.That(verify.Tracks.Any(t => t.MelodyId == "sched-1"), Is.True);
        Assert.That(verify.ScanLocations.Single().LastScannedAt!.Value, Is.GreaterThan(DateTime.UtcNow.AddMinutes(-1)));
    }

    [Test]
    public void Scheduler_ManualLocation_NeverDue()
    {
        using var db = _factory.CreateDbContext();
        var loc = db.ScanLocations.Single();
        loc.ScheduleCron = "";
        loc.LastScannedAt = DateTime.UtcNow.AddYears(-2);
        db.SaveChanges();

        var schedule = LocationSchedule.Of(db.ScanLocations.AsNoTracking().Single());
        Assert.That(schedule.IsDue(DateTimeOffset.UtcNow.AddYears(-2), DateTimeOffset.UtcNow), Is.False,
            "manual locations only scan through the Run scan button");
    }

    [Test]
    public void Scheduler_LegacyHoursColumn_StillSchedules()
    {
        using var db = _factory.CreateDbContext();
        var loc = db.ScanLocations.Single();
        loc.ScheduleCron = null;
        loc.ScanIntervalHours = 24; // pre-ScheduleCron row
        db.SaveChanges();

        var schedule = LocationSchedule.Of(db.ScanLocations.AsNoTracking().Single());
        Assert.That(schedule.Mode, Is.EqualTo(ScanScheduleMode.Interval));
        Assert.That(schedule.IntervalMinutes, Is.EqualTo(24 * 60),
            "old rows configured in hours keep scanning on the same cadence");
    }
}
