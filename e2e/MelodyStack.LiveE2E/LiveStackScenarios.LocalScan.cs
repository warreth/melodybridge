using System.Text.Json.Nodes;

namespace MelodyStack.LiveE2E;

public sealed partial class LiveStackScenarios
{
    [Test, Order(9)]
    public async Task Scenario09_RealMovedFileRelinkAndLosslessInLossyPlaylist()
    {
        E2E.Section("Scenario 9: moved file relinking and lossless file in a lossy playlist");
        EnsureTracks();

        // Part 1: a downloaded file moved to a new folder is relinked by
        // the live MelodyBridge scheduled scan. The scan location row and
        // its every-minute cron are the same rows the Library page writes;
        // the scan, the relink and the warning cleanup all run inside the
        // live MelodyBridge process.
        var moved = _tracks.Single(track => track.Title == "Stranded");
        var movedRow = DownloadRow(moved.DownloadTrackId);
        Assert.That(Sqlite.Text(movedRow, "CurrentPath"), Is.EqualTo(moved.Path));
        Assert.That(File.Exists(moved.Path), Is.True,
            "The file to move does not exist before the move.");
        var movedInode = (await E2E.StatAsync(moved.Path)).Inode;
        Assert.That(movedInode, Is.EqualTo(moved.ManagedInode));

        var movedFolder = Path.Combine(_musicRoot, "e2e-moved");
        Directory.CreateDirectory(movedFolder);
        var movedPath = Path.Combine(movedFolder, Path.GetFileName(moved.Path));
        File.Move(moved.Path, movedPath);
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(moved.Path), Is.False,
                "The moved file still exists at its old path.");
            Assert.That(File.Exists(movedPath), Is.True,
                "The moved file is missing at its new path.");
        });
        EnsureDueScanLocation(movedFolder);

        // The live scan relinks the row by MELODY_ID. The reconciler then
        // relocates loose files found under a scan root back into their
        // playlist folder, so the final path is the app's choice: assert
        // the relinked end state at the path the row ends up with, not
        // at the folder this scenario moved the file into.
        Dictionary<string, object?>? movedAfter = null;
        await E2E.WaitUntilAsync(() =>
        {
            var row = DownloadRow(moved.DownloadTrackId);
            var current = Sqlite.Text(row, "CurrentPath");
            movedAfter = row;
            return Task.FromResult(
                current is { Length: > 0 }
                && File.Exists(current)
                && string.Equals(Sqlite.Text(row, "DownloadStatus"), "downloaded",
                    StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(Sqlite.Text(row, "Warning")));
        }, TimeSpan.FromMinutes(4), "the live scan to relink the moved file",
            TimeSpan.FromSeconds(3));

        var movedFinalPath = Sqlite.Text(movedAfter!, "CurrentPath")!;
        var movedProbe = await MediaProbe.ProbeAsync(movedFinalPath);
        var movedStat = await E2E.StatAsync(movedFinalPath);
        Assert.Multiple(() =>
        {
            Assert.That(movedFinalPath,
                Does.StartWith(Path.GetFullPath(_musicRoot)),
                "The relinked file ended up outside the music root.");
            Assert.That(Sqlite.Text(movedAfter!, "DownloadStatus"), Is.EqualTo("downloaded"));
            Assert.That(Sqlite.Text(movedAfter!, "Warning"), Is.Null.Or.Empty);
            Assert.That(Sqlite.Text(movedAfter!, "ReviewKind"), Is.Null.Or.Empty);
            Assert.That(movedProbe.DurationSeconds, Is.GreaterThan(30));
            Assert.That(movedProbe.MelodyId, Is.EqualTo(moved.MelodyId));
            Assert.That(movedStat.Inode, Is.EqualTo(movedInode),
                "Moving and relocating the file changed its inode; the managed hardlink no longer shares the bytes.");
        });
        E2E.Log($"Moved file relinked by the live scan from {movedPath} "
                + $"to {movedFinalPath} ({movedProbe.Summary})");

        // Part 2: a real FLAC download linked into a playlist whose target
        // quality is opus must come back as downloaded with no lower
        // quality warning. The pending row below is the state a playlist
        // import leaves behind before a scan (the same arrangement the
        // unit tests use); the linking and the quality call are made by
        // the live MelodyBridge scan.
        var downloadsSettings = await _bridge.SetDownloadsSettingsAsync(quality: "opus");
        Assert.That(E2E.ReadString(downloadsSettings, "quality"), Is.EqualTo("opus"),
            "The Downloads playlist did not accept the opus quality target.");

        var lossless = await RequestAndWaitForDownloadAsync(
            "Queen", "Bohemian Rhapsody", 354, format: "flac");
        Assert.That(lossless.Probe.Codec, Is.EqualTo("flac"),
            $"The FLAC download request did not produce a FLAC file: {lossless.Probe.Summary}");
        Assert.That(lossless.Probe.DurationSeconds, Is.GreaterThan(30));
        Assert.That(lossless.MelodyId, Is.Not.Empty);

        using (var db = new Sqlite(_bridge.DatabasePath, writable: true))
        {
            var updated = db.Execute(
                """
                UPDATE Tracks
                SET DownloadStatus = 'pending',
                    Warning = 'file missing on disk, will re-download',
                    ReviewKind = NULL
                WHERE Id = $id AND PlaylistEntityId = 'system-downloads'
                """,
                ("$id", lossless.DownloadTrackId));
            Assert.That(updated, Is.EqualTo(1),
                "The FLAC Downloads row could not be put into the pre-scan pending state.");
        }

        var losslessFolder = Path.Combine(_musicRoot, "e2e-lossless");
        Directory.CreateDirectory(losslessFolder);
        var losslessPath = Path.Combine(losslessFolder, Path.GetFileName(lossless.Path));
        File.Move(lossless.Path, losslessPath);
        EnsureDueScanLocation(losslessFolder);

        Dictionary<string, object?>? losslessAfter = null;
        await E2E.WaitUntilAsync(() =>
        {
            var row = DownloadRow(lossless.DownloadTrackId);
            var current = Sqlite.Text(row, "CurrentPath");
            losslessAfter = row;
            return Task.FromResult(
                current is { Length: > 0 }
                && File.Exists(current)
                && string.Equals(Sqlite.Text(row, "DownloadStatus"), "downloaded",
                    StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(Sqlite.Text(row, "Warning")));
        }, TimeSpan.FromMinutes(4), "the live scan to link the FLAC file without a quality warning",
            TimeSpan.FromSeconds(3));

        var losslessFinalPath = Sqlite.Text(losslessAfter!, "CurrentPath")!;
        var losslessProbe = await MediaProbe.ProbeAsync(losslessFinalPath);
        var losslessStat = await E2E.StatAsync(losslessFinalPath);
        Assert.Multiple(() =>
        {
            Assert.That(losslessFinalPath,
                Does.StartWith(Path.GetFullPath(_musicRoot)),
                "The linked FLAC file ended up outside the music root.");
            Assert.That(Sqlite.Text(losslessAfter!, "DownloadStatus"), Is.EqualTo("downloaded"),
                "The FLAC file in the opus playlist was not linked as downloaded.");
            Assert.That(Sqlite.Text(losslessAfter!, "Warning"), Is.Null.Or.Empty,
                "The FLAC file in the opus playlist produced a lower-quality warning.");
            Assert.That(Sqlite.Text(losslessAfter!, "ReviewKind"), Is.Null.Or.Empty);
            Assert.That(losslessProbe.Codec, Is.EqualTo("flac"));
            Assert.That(losslessProbe.DurationSeconds, Is.GreaterThan(30));
            Assert.That(losslessProbe.MelodyId, Is.EqualTo(lossless.MelodyId));
            Assert.That(losslessStat.Inode, Is.EqualTo(lossless.ManagedInode),
                "Moving and relocating the FLAC file changed its inode; the managed hardlink no longer shares the bytes.");
        });
        E2E.Log($"Lossless file in opus playlist linked clean at {losslessFinalPath} "
                + $"({losslessProbe.Summary})");
    }

    private Dictionary<string, object?> DownloadRow(long trackId)
    {
        var row = _bridge.DownloadTracks()
            .FirstOrDefault(candidate => Sqlite.Number(candidate, "Id") == trackId);
        Assert.That(row, Is.Not.Null, $"Downloads row {trackId} no longer exists.");
        return row!;
    }

    private void EnsureDueScanLocation(string folder)
    {
        using var db = new Sqlite(_bridge.DatabasePath, writable: true);
        db.Execute("DELETE FROM ScanLocations WHERE Path = $path", ("$path", folder));
        db.Execute(
            """
            INSERT INTO ScanLocations (Path, ScheduleCron, LiveMonitoring, LastScannedAt)
            VALUES ($path, '* * * * *', 0, NULL)
            """,
            ("$path", folder));
    }
}
