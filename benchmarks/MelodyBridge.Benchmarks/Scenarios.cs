using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.MediaServers;
using MelodyBridge.Infrastructure.Scanning;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Infrastructure.Audio;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Benchmarks;

/// <summary>
/// The measured scenarios. Each rep builds an isolated folder tree and
/// database under the bench root, seeds it (untimed setup), then times
/// one real service pass and verifies the outcome by reading files and
/// rows back. Sub timings are measured on the same seeded state where
/// the code separates them, and are labelled as probes where they are.
/// </summary>
public static class Scenarios
{
    public static Task<List<ScenarioRun>> RunAsync(BenchEnv env, string scenario, int tracks, int rep)
        => scenario switch
        {
            "move-off" => MoveAsync(env, tracks, rep, archiveOn: false),
            "move-archive" => MoveAsync(env, tracks, rep, archiveOn: true),
            "hardlink" => HardlinkAsync(env, tracks, rep),
            "scanner" => ScannerAsync(env, tracks, rep),
            "cleanup" => CleanupAsync(env, tracks, rep),
            "renamer" => RenamerAsync(env, tracks, rep),
            "archive-opus" => ArchiveOpusAsync(env, tracks, rep),
            "cross-device" => CrossDeviceAsync(env, tracks, rep),
            _ => throw new ArgumentException($"unknown scenario {scenario}"),
        };

    private static PlaylistEntity NewPlaylist(
        string id, string name, string musicPath) => new()
        {
            Id = id,
            Name = name,
            SourceUrl = $"bench:{id}",
            SourcePlatform = Platform.Unknown,
            TargetDirectory = musicPath,
            UsePlaylistSubfolder = true,
            TrackCount = 0,
        };

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // (a) Same-filesystem move of one playlist folder through
    // PlaylistFileMover. Archive profiles off: no enabled profile rows,
    // so the post-move archive refresh still runs per track and finds
    // nothing to write. Archive on: one enabled auto (plain copy)
    // profile, no transcode, so the delta is the copy plus the profile
    // bookkeeping. The rename-only archive folder relocation inside the
    // mover is not exercised (old and new playlist names are equal).
    private static async Task<List<ScenarioRun>> MoveAsync(
        BenchEnv env, int tracks, int rep, bool archiveOn)
    {
        var name = archiveOn ? "move-archive-on" : "move-archive-off";
        await using var scope = await RepScope.CreateAsync(env, name, rep);
        var setup = System.Diagnostics.Stopwatch.StartNew();

        var oldFolder = Path.Combine(scope.MusicPath, "Old Mix");
        var newFolder = Path.Combine(scope.MusicPath, "New Mix");
        Directory.CreateDirectory(oldFolder);
        var paths = new List<string>(tracks);
        for (var i = 0; i < tracks; i++)
        {
            paths.Add(env.GenerateTrackFile(
                Path.Combine(oldFolder, $"track-{i:D4}.mp3"), i));
        }

        var movePlaylist = NewPlaylist("bench-move", "Old Mix", scope.MusicPath);
        movePlaylist.TrackCount = tracks;
        await scope.SeedAsync(db =>
        {
            db.Playlists.Add(movePlaylist);
            if (archiveOn)
            {
                db.ArchiveProfiles.Add(new ArchiveProfileEntity
                {
                    Id = "bench-archive",
                    Name = "Bench Archive",
                    RootPath = scope.ArchiveRoot,
                    Format = "auto",
                    Layout = ArchiveProfileLayouts.Playlist,
                    HardLink = false,
                    Enabled = true,
                });
            }

            for (var i = 0; i < tracks; i++)
                db.Tracks.Add(env.NewTrack(i, "bench-move", paths[i], "downloaded"));
        });
        setup.Stop();

        var settings = scope.Settings;
        var archiveCopies = new ArchiveCopyService(
            scope.Factory, settings, NullLogger<ArchiveCopyService>.Instance);
        var mover = new PlaylistFileMover(
            scope.Factory, new HardLinkService(), archiveCopies,
            new DataChangeTracker(), NullLogger<PlaylistFileMover>.Instance);

        // Separable probe: the count pass is a database read of every
        // downloaded path plus one File.Exists per path.
        var (countMs, movable) = await BenchTimer.TimeAsync(
            () => mover.CountMovableTracksAsync("bench-move", oldFolder));
        Require(movable == tracks, $"CountMovableTracksAsync returned {movable}, expected {tracks}");

        var (wallMs, result) = await BenchTimer.TimeAsync(() => mover.MovePlaylistFilesAsync(
            "bench-move", oldFolder, newFolder, "Old Mix", "Old Mix", moveFiles: true));
        Require(result.Failed == 0, $"move failed {result.Failed} time(s): {result.Errors.FirstOrDefault()}");
        Require(result.Moved == tracks, $"moved {result.Moved}, expected {tracks}");
        Require(Directory.Exists(newFolder)
            && Directory.EnumerateFiles(newFolder).Count() == tracks,
            "destination folder does not hold every moved file");

        await using (var check = await scope.Factory.CreateDbContextAsync())
        {
            var dbPaths = await check.Tracks.AsNoTracking()
                .Where(t => t.PlaylistEntityId == "bench-move")
                .Select(t => t.CurrentPath)
                .ToListAsync();
            Require(dbPaths.Count == tracks && dbPaths.All(
                p => p is not null && p.StartsWith(newFolder, StringComparison.Ordinal)),
                "database paths were not all updated to the new folder");
        }

        var archiveFiles = Directory.Exists(scope.ArchiveRoot)
            ? Directory.EnumerateFiles(scope.ArchiveRoot, "*", SearchOption.AllDirectories).LongCount()
            : 0;
        var repResult = new RepResult
        {
            Rep = rep,
            Files = tracks,
            WallMs = wallMs,
            SetupMs = setup.Elapsed.TotalMilliseconds,
            SubMs = { ["count-movable (db read + stat)"] = countMs },
            Counts =
            {
                ["moved"] = result.Moved,
                ["copied-shared"] = result.CopiedShared,
                ["skipped"] = result.Skipped,
                ["failed"] = result.Failed,
                ["archive-files-on-disk"] = archiveFiles,
            },
            Note = archiveOn
                ? "primary move plus one auto/copy archive profile refresh per track"
                : "primary move; post-move archive refresh finds no profiles",
        };
        return [new ScenarioRun(name, tracks, repResult)];
    }

    // (b) Hardlink linking of a pending playlist through TrackLinker:
    // every pending row shares its MELODY_ID with a downloaded row in
    // another playlist. Seeded bitrates keep TryLinkAsync off its
    // ffprobe fallback. No archive path is configured, so the archive
    // half of a link resolves to the disabled branch per track.
    private static async Task<List<ScenarioRun>> HardlinkAsync(BenchEnv env, int tracks, int rep)
    {
        const string name = "hardlink";
        await using var scope = await RepScope.CreateAsync(env, name, rep);
        var setup = System.Diagnostics.Stopwatch.StartNew();

        var sourceFolder = Path.Combine(scope.MusicPath, "Source Mix");
        var targetFolder = Path.Combine(scope.MusicPath, "Target Mix");
        Directory.CreateDirectory(sourceFolder);
        var sourcePaths = new List<string>(tracks);
        for (var i = 0; i < tracks; i++)
        {
            sourcePaths.Add(env.GenerateTrackFile(
                Path.Combine(sourceFolder, $"track-{i:D4}.mp3"), i));
        }

        await scope.SeedAsync(db =>
        {
            db.Playlists.Add(NewPlaylist("bench-source", "Source Mix", scope.MusicPath));
            db.Playlists.Add(NewPlaylist("bench-target", "Target Mix", scope.MusicPath));
            for (var i = 0; i < tracks; i++)
            {
                db.Tracks.Add(env.NewTrack(i, "bench-source", sourcePaths[i], "downloaded"));
                db.Tracks.Add(env.NewTrack(
                    i, "bench-target", Path.Combine(targetFolder, $"track-{i:D4}.mp3"), "pending"));
            }
        });
        setup.Stop();

        var archiveCopies = new ArchiveCopyService(
            scope.Factory, scope.Settings, NullLogger<ArchiveCopyService>.Instance);
        var linker = new TrackLinker(
            scope.Factory, scope.Settings, new HardLinkService(),
            NullLogger<TrackLinker>.Instance, new DataChangeTracker(),
            new LiveTrackClaims(), archiveCopies: archiveCopies);

        // Separable probe: one candidate query for the whole pending set.
        List<TrackEntity> pending;
        await using (var probeDb = await scope.Factory.CreateDbContextAsync())
        {
            var playlist = await probeDb.Playlists.Include(p => p.Tracks)
                .FirstAsync(p => p.Id == "bench-target");
            pending = playlist.Tracks.ToList();
        }

        var (findMs, candidates) = await BenchTimer.TimeAsync(
            () => linker.FindCandidatesAsync(pending));
        Require(candidates.Count == tracks,
            $"FindCandidatesAsync found {candidates.Count}, expected {tracks}");

        var (wallMs, linked) = await BenchTimer.TimeAsync(
            () => linker.LinkSharedTracksAsync("bench-target"));
        Require(linked == tracks, $"linked {linked}, expected {tracks}");

        var hardLinks = new HardLinkService();
        var inodeMatches = 0;
        await using (var check = await scope.Factory.CreateDbContextAsync())
        {
            var targetRows = await check.Tracks.AsNoTracking()
                .Where(t => t.PlaylistEntityId == "bench-target"
                    && t.DownloadStatus == "downloaded")
                .OrderBy(t => t.Position)
                .Select(t => t.CurrentPath)
                .ToListAsync();
            Require(targetRows.Count == tracks, "target rows are not all downloaded after linking");
            for (var i = 0; i < tracks; i++)
            {
                if (targetRows[i] is not null && hardLinks.SameFile(targetRows[i]!, sourcePaths[i]))
                    inodeMatches++;
            }
        }

        Require(inodeMatches == tracks,
            $"only {inodeMatches} of {tracks} linked files share an inode with their source");

        var repResult = new RepResult
        {
            Rep = rep,
            Files = tracks,
            WallMs = wallMs,
            SetupMs = setup.Elapsed.TotalMilliseconds,
            SubMs = { ["find-candidates (one query)"] = findMs },
            Counts =
            {
                ["linked"] = linked,
                ["inode-matches"] = inodeMatches,
                ["candidates-found"] = candidates.Count,
            },
            Note = "pending playlist linked to a downloaded source playlist; " +
                   "bitrates seeded on source rows (no ffprobe fallback in TryLinkAsync)",
        };
        return [new ScenarioRun(name, tracks, repResult)];
    }

    // (c) Full LibraryScanner pass over tagged files with an empty
    // track table (cold: rows are created from tags), then a second
    // pass over the same folder with rows present (warm: tag reads plus
    // the per-chunk lookup). The post-scan reconcile runs inside
    // ScanAsync; scanner-created rows have no playlist, so the
    // reconcile has no playlists to link there.
    private static async Task<List<ScenarioRun>> ScannerAsync(BenchEnv env, int tracks, int rep)
    {
        await using var scope = await RepScope.CreateAsync(env, "scanner", rep);
        var setup = System.Diagnostics.Stopwatch.StartNew();
        var scanDir = Path.Combine(scope.Dir, "scan");
        Directory.CreateDirectory(scanDir);
        for (var i = 0; i < tracks; i++)
            env.GenerateTrackFile(Path.Combine(scanDir, $"track-{i:D4}.mp3"), i);
        setup.Stop();

        var archiveCopies = new ArchiveCopyService(
            scope.Factory, scope.Settings, NullLogger<ArchiveCopyService>.Instance);
        var linker = new TrackLinker(
            scope.Factory, scope.Settings, new HardLinkService(),
            NullLogger<TrackLinker>.Instance, new DataChangeTracker(),
            new LiveTrackClaims(), archiveCopies: archiveCopies);
        var reconciler = new LibraryReconciler(
            scope.Factory, NullLogger<LibraryReconciler>.Instance,
            scope.Settings, linker, new DataChangeTracker());

        await using var db = await scope.Factory.CreateDbContextAsync();
        var scanner = new LibraryScanner(
            db, NullLogger<LibraryScanner>.Instance, reconciler);
        var locations = new[] { new ScanLocation(scanDir) };

        var (coldMs, cold) = await BenchTimer.TimeAsync(() => scanner.ScanAsync(locations));
        Require(cold.TaggedFiles == tracks,
            $"cold scan tagged {cold.TaggedFiles}, expected {tracks}");

        var (warmMs, warm) = await BenchTimer.TimeAsync(() => scanner.ScanAsync(locations));
        Require(warm.TaggedFiles == tracks,
            $"warm scan tagged {warm.TaggedFiles}, expected {tracks}");

        await using (var check = await scope.Factory.CreateDbContextAsync())
        {
            var rows = await check.Tracks.AsNoTracking().CountAsync();
            Require(rows == tracks, $"scan left {rows} track rows, expected {tracks}");
        }

        var coldRep = new RepResult
        {
            Rep = rep,
            Files = tracks,
            WallMs = coldMs,
            SetupMs = setup.Elapsed.TotalMilliseconds,
            Counts = { ["tagged"] = cold.TaggedFiles, ["untagged"] = cold.UntaggedFiles },
            Note = "empty track table; rows created from file tags",
        };
        var warmRep = new RepResult
        {
            Rep = rep,
            Files = tracks,
            WallMs = warmMs,
            SetupMs = setup.Elapsed.TotalMilliseconds,
            Counts = { ["tagged"] = warm.TaggedFiles, ["untagged"] = warm.UntaggedFiles },
            Note = "same folder scanned again with rows present; reconcile skipped " +
                   "inside its 30s window when nothing was touched",
        };
        return
        [
            new ScenarioRun("scanner-cold", tracks, coldRep),
            new ScenarioRun("scanner-warm", tracks, warmRep),
        ];
    }

    // (d) Downloads cleanup over expired rows. The Downloads playlist
    // holds the same number of expired, downloaded rows as the scanner
    // scenarios; a second playlist holds the same number of live,
    // file-backed rows with distinct recordings, so the owner search
    // walks a same-size table the way it does in a real library. No
    // managed media server connection is configured, so the cleanup
    // runs without a managed library copy or a scan trigger; the
    // reader factory is the real empty registry.
    private static async Task<List<ScenarioRun>> CleanupAsync(BenchEnv env, int tracks, int rep)
    {
        const string name = "downloads-cleanup";
        await using var scope = await RepScope.CreateAsync(env, name, rep);
        var setup = System.Diagnostics.Stopwatch.StartNew();

        var profiles = new MediaServerProfileStore(scope.Settings);
        var archiveProfiles = new ArchiveProfileStore(scope.Factory);
        var downloads = new DownloadsPlaylistService(
            scope.Factory, profiles, scope.Settings,
            NullLogger<DownloadsPlaylistService>.Instance);
        await downloads.EnsureAsync();
        await downloads.UpdateSettingsAsync(retentionDays: 1, maxBytes: 0);

        var downloadsFolder = Path.Combine(scope.MusicPath, "Downloads");
        var otherFolder = Path.Combine(scope.MusicPath, "Other Mix");
        Directory.CreateDirectory(downloadsFolder);
        Directory.CreateDirectory(otherFolder);
        var downloadPaths = new List<string>(tracks);
        var otherPaths = new List<string>(tracks);
        for (var i = 0; i < tracks; i++)
        {
            downloadPaths.Add(env.GenerateTrackFile(
                Path.Combine(downloadsFolder, $"track-{i:D4}.mp3"), i));
            otherPaths.Add(env.GenerateTrackFile(
                Path.Combine(otherFolder, $"track-{i:D4}.mp3"), i,
                melodyPrefix: "other", title: $"Other Track {i:D4}", artist: "Other Artist"));
        }

        var expired = DateTime.UtcNow.AddDays(-30);
        await scope.SeedAsync(db =>
        {
            db.Playlists.Add(NewPlaylist("bench-other", "Other Mix", scope.MusicPath));
            for (var i = 0; i < tracks; i++)
            {
                db.Tracks.Add(env.NewTrack(
                    i, SystemPlaylists.DownloadsId, downloadPaths[i], "downloaded",
                    addedAt: expired));
                db.Tracks.Add(env.NewTrack(
                    i, "bench-other", otherPaths[i], "downloaded",
                    melodyPrefix: "other", title: $"Other Track {i:D4}", artist: "Other Artist"));
            }
        });
        setup.Stop();

        var cleanup = new DownloadsCleanupService(
            scope.Factory, downloads, archiveProfiles, profiles,
            new MediaServerLibraryReaderFactory(Array.Empty<IMediaServerLibraryReader>()),
            scope.Settings, NullLogger<DownloadsCleanupService>.Instance,
            new LiveTrackClaims(), new DataChangeTracker(),
            new ArchiveCopyService(
                scope.Factory, scope.Settings, NullLogger<ArchiveCopyService>.Instance));

        // Separable probe: the initial load RunAsync performs (its own
        // rows, every other track row, every archive copy row).
        var (loadMs, loaded) = await BenchTimer.TimeAsync(async () =>
        {
            await using var probeDb = await scope.Factory.CreateDbContextAsync();
            var own = await probeDb.Tracks.AsNoTracking()
                .Where(t => t.PlaylistEntityId == SystemPlaylists.DownloadsId)
                .ToListAsync();
            var others = await probeDb.Tracks.AsNoTracking()
                .Where(t => t.PlaylistEntityId != SystemPlaylists.DownloadsId)
                .ToListAsync();
            var copies = await probeDb.TrackArchiveCopies.AsNoTracking().ToListAsync();
            return own.Count + others.Count + copies.Count;
        });
        Require(loaded == tracks * 2, $"initial load probe read {loaded} rows, expected {tracks * 2}");

        var (wallMs, result) = await BenchTimer.TimeAsync(() => cleanup.RunAsync());
        Require(result.TracksRemoved == tracks,
            $"cleanup removed {result.TracksRemoved} tracks, expected {tracks}");

        var remainingDownloads = Directory.EnumerateFiles(downloadsFolder).Count();
        Require(remainingDownloads == 0,
            $"{remainingDownloads} files left in the Downloads folder after cleanup");
        await using (var check = await scope.Factory.CreateDbContextAsync())
        {
            var downloadsLeft = await check.Tracks.AsNoTracking()
                .CountAsync(t => t.PlaylistEntityId == SystemPlaylists.DownloadsId);
            var othersLeft = await check.Tracks.AsNoTracking()
                .CountAsync(t => t.PlaylistEntityId == "bench-other");
            Require(downloadsLeft == 0 && othersLeft == tracks,
                $"after cleanup: {downloadsLeft} Downloads rows and {othersLeft} other rows");
        }

        var repResult = new RepResult
        {
            Rep = rep,
            Files = tracks,
            WallMs = wallMs,
            SetupMs = setup.Elapsed.TotalMilliseconds,
            SubMs = { ["initial-db-load (probe)"] = loadMs },
            Counts =
            {
                ["tracks-removed"] = result.TracksRemoved,
                ["files-removed"] = result.FilesRemoved,
                ["bytes-freed"] = result.BytesFreed,
                ["kept-used-elsewhere"] = result.KeptUsedElsewhere,
            },
            Note = "expired Downloads rows removed; a same-size second playlist " +
                   "stays untouched; no managed media server configured",
        };
        return [new ScenarioRun(name, tracks, repResult)];
    }

    // (e) FileNameRenamer pass: rows carry plugin-style names and the
    // pattern is the default artist/title pattern, so every row has a
    // planned move. The preview count is timed separately; the rename
    // pass rebuilds the same plan and then moves files and rows.
    private static async Task<List<ScenarioRun>> RenamerAsync(BenchEnv env, int tracks, int rep)
    {
        const string name = "filename-renamer";
        await using var scope = await RepScope.CreateAsync(env, name, rep);
        var setup = System.Diagnostics.Stopwatch.StartNew();
        await scope.Settings.SetAsync("file_name_pattern", "{artist} - {title}");

        var folder = Path.Combine(scope.MusicPath, "Rename Mix");
        Directory.CreateDirectory(folder);
        var paths = new List<string>(tracks);
        for (var i = 0; i < tracks; i++)
        {
            paths.Add(env.GenerateTrackFile(
                Path.Combine(folder, $"mel-{i:D4}.mp3"), i));
        }

        await scope.SeedAsync(db =>
        {
            db.Playlists.Add(NewPlaylist("bench-rename", "Rename Mix", scope.MusicPath));
            for (var i = 0; i < tracks; i++)
                db.Tracks.Add(env.NewTrack(i, "bench-rename", paths[i], "downloaded"));
        });
        setup.Stop();

        var renamer = new FileNameRenamer(
            scope.Factory, scope.Settings, NullLogger<FileNameRenamer>.Instance,
            archiveCopies: new ArchiveCopyService(
                scope.Factory, scope.Settings, NullLogger<ArchiveCopyService>.Instance));

        var (countMs, plan) = await BenchTimer.TimeAsync(() => renamer.CountAsync());
        Require(plan.ToRename == tracks,
            $"rename preview planned {plan.ToRename} moves, expected {tracks}");

        var (wallMs, report) = await BenchTimer.TimeAsync(() => renamer.RenameAsync());
        Require(report.Renamed == tracks && report.Failed == 0,
            $"rename pass renamed {report.Renamed}, failed {report.Failed}; expected {tracks} and 0");
        Require(Directory.EnumerateFiles(folder).Count() == tracks,
            "folder does not hold every renamed file");
        var sampleIndex = Math.Min(7, tracks - 1);
        var sample = Path.Combine(folder,
            $"{BenchEnv.ArtistFor(sampleIndex)} - {BenchEnv.TitleFor(sampleIndex)}.mp3");
        Require(File.Exists(sample), $"expected renamed sample {sample} is missing");

        await using (var check = await scope.Factory.CreateDbContextAsync())
        {
            var dbPaths = await check.Tracks.AsNoTracking()
                .Where(t => t.PlaylistEntityId == "bench-rename")
                .Select(t => t.CurrentPath)
                .ToListAsync();
            Require(dbPaths.All(p => p is not null && !p.Contains("mel-", StringComparison.Ordinal)),
                "database still holds plugin-style names after the rename pass");
        }

        var repResult = new RepResult
        {
            Rep = rep,
            Files = tracks,
            WallMs = wallMs,
            SetupMs = setup.Elapsed.TotalMilliseconds,
            SubMs = { ["count-preview (plan build)"] = countMs },
            Counts =
            {
                ["renamed"] = report.Renamed,
                ["skipped"] = report.Skipped,
                ["failed"] = report.Failed,
                ["archive-skipped"] = report.ArchiveSkipped,
            },
            Note = "default artist/title pattern applied to every row; " +
                   "rename wall includes rebuilding the plan",
        };
        return [new ScenarioRun(name, tracks, repResult)];
    }

    // Subset micro scenario: the static ArchiveCopier transcode path on
    // its own (one ffmpeg process per file plus its verification), for
    // up to 50 files so a rep stays small on a tight machine.
    private static async Task<List<ScenarioRun>> ArchiveOpusAsync(BenchEnv env, int tracks, int rep)
    {
        const string name = "archive-opus-direct";
        var subset = Math.Min(tracks, 50);
        await using var scope = await RepScope.CreateAsync(env, name, rep);
        var setup = System.Diagnostics.Stopwatch.StartNew();
        var sourceDir = Path.Combine(scope.Dir, "opus-src");
        var outDir = Path.Combine(scope.Dir, "opus-out");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(outDir);
        var sources = new List<string>(subset);
        for (var i = 0; i < subset; i++)
        {
            sources.Add(env.GenerateTrackFile(
                Path.Combine(sourceDir, $"track-{i:D4}.mp3"), i));
        }

        setup.Stop();

        var (wallMs, ok) = await BenchTimer.TimeAsync(async () =>
        {
            var written = 0;
            for (var i = 0; i < subset; i++)
            {
                var result = await Task.Run(() => ArchiveCopier.Copy(
                    sources[i], outDir, "opus:128",
                    melodyId: BenchEnv.MelodyIdFor(i),
                    title: BenchEnv.TitleFor(i),
                    artist: BenchEnv.ArtistFor(i),
                    album: BenchEnv.AlbumFor(i),
                    trackNumber: (uint)(i + 1),
                    expectedDuration: TimeSpan.FromSeconds(env.Options.Seconds)));
                if (result.Ok) written++;
            }

            return written;
        });
        Require(ok == subset, $"opus transcode wrote {ok} of {subset} files");
        Require(Directory.EnumerateFiles(outDir).Count() == subset,
            "opus output folder does not hold every transcoded file");

        var repResult = new RepResult
        {
            Rep = rep,
            Files = subset,
            WallMs = wallMs,
            SetupMs = setup.Elapsed.TotalMilliseconds,
            Counts = { ["transcoded-ok"] = ok },
            Note = $"subset of {subset} files; direct ArchiveCopier.Copy calls " +
                   "(ffmpeg spawn, encode and verify per file), not through ArchiveCopyService",
        };
        return [new ScenarioRun(name, subset, repResult)];
    }

    // Subset micro scenario: FileMove.MoveVerifiedAcrossDevices when
    // the rename fails with EXDEV, which is the path that copies the
    // bytes and verifies length plus SHA-256 before deleting the
    // source. Uses /dev/shm as the second filesystem when the host has
    // one on a different device; skipped (reported, not faked) when not.
    private static async Task<List<ScenarioRun>> CrossDeviceAsync(BenchEnv env, int tracks, int rep)
    {
        const string name = "cross-device-move";
        var subset = Math.Min(tracks, 25);
        var hardLinks = new HardLinkService();
        var shm = "/dev/shm";
        if (!Directory.Exists(shm) || hardLinks.SameFileSystem(env.Root, shm))
        {
            var skipped = new RepResult
            {
                Rep = rep,
                Files = 0,
                WallMs = 0,
                Note = "skipped: no second filesystem at /dev/shm on this host",
                Counts = { ["skipped"] = 1 },
            };
            return [new ScenarioRun(name, 0, skipped)];
        }

        await using var scope = await RepScope.CreateAsync(env, name, rep);
        var setup = System.Diagnostics.Stopwatch.StartNew();
        var sourceDir = Path.Combine(scope.Dir, "xd-src");
        Directory.CreateDirectory(sourceDir);
        var sources = new List<string>(subset);
        for (var i = 0; i < subset; i++)
        {
            sources.Add(env.GenerateTrackFile(
                Path.Combine(sourceDir, $"track-{i:D4}.mp3"), i));
        }

        setup.Stop();

        var destRoot = Path.Combine(shm, $"mb-bench-xd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(destRoot);
        try
        {
            var (wallMs, _) = await BenchTimer.TimeAsync(async () =>
            {
                await Task.Run(() =>
                {
                    foreach (var source in sources)
                        FileMove.MoveVerifiedAcrossDevices(
                            source, Path.Combine(destRoot, Path.GetFileName(source)));
                });
                return 0;
            });
            var atDest = Directory.EnumerateFiles(destRoot).Count();
            var leftBehind = sources.Count(File.Exists);
            Require(atDest == subset && leftBehind == 0,
                $"cross-device move left {atDest} files at the destination and {leftBehind} sources behind");

            var repResult = new RepResult
            {
                Rep = rep,
                Files = subset,
                WallMs = wallMs,
                SetupMs = setup.Elapsed.TotalMilliseconds,
                Counts = { ["moved-verified"] = atDest },
                Note = "EXDEV path: copy, length check, SHA-256 of source and copy, " +
                       "temp move, source delete; destination is tmpfs on this host",
            };
            return [new ScenarioRun(name, subset, repResult)];
        }
        finally
        {
            try { Directory.Delete(destRoot, recursive: true); } catch { /* best effort */ }
        }
    }
}
