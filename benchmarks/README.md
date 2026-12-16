# MelodyBridge benchmarks

A small manual harness for the file-heavy background paths: playlist
file moves, hardlink linking, library scanning, Downloads cleanup,
the file name rename pass, archive transcoding and cross-device
moves. It is a console app, not a test project, and it is not part of
`MelodyBridge.sln`, so it never joins the fast test suite.

## Run

From the repo root, with the .NET 8 SDK and ffmpeg on PATH:

```bash
dotnet run --project benchmarks/MelodyBridge.Benchmarks -c Release -- \
  --tracks 500 --reps 3 --seconds 10 --bitrate-kbps 128
```

Defaults are sized for a small machine: 500 tracks of 10 seconds at
128 kbps is about 80 MB per corpus copy. The harness refuses a run
whose worst-case temp data would pass about 1.9 GB, deletes every
rep folder it creates (pass `--keep` to inspect failures instead),
and cleans the temp root at the end.

Options:

- `--tracks N` tracks per rep (default 500)
- `--reps N` timed reps per scenario (default 3)
- `--seconds N` length of each generated file (default 10)
- `--bitrate-kbps N` bitrate of each generated file (default 128)
- `--warmup N` untimed warmup tracks per scenario, 0 disables (default 20)
- `--scenario a,b` subset of `move-off`, `move-archive`, `hardlink`,
  `scanner`, `cleanup`, `renamer`, `archive-opus`, `cross-device`
  (default all)
- `--root PATH` temp root for databases and audio
- `--json PATH` machine readable result file (default
  `benchmark-results.json`)
- `--keep` keep the temp root after the run

## What it measures

Every scenario uses the real services, a real SQLite file created
from the repo EF model (WAL on, server busy timeout), and real audio
files: one ffmpeg encode cloned per track and tagged through
`TaglibHelper` with a MELODY_ID. Setup (file generation and seeding)
is timed separately and never counted in the wall time. Each rep
verifies its outcome by reading files and rows back, and the run
fails if a scenario did not do the work it claims.

Reported per scenario: median, mean and minimum wall time across
reps, files per second, MB/s over the generated corpus, and counts
that prove the work happened (moved rows, inode matches for
hardlinks, rows removed, files renamed, transcodes written). Where a
pass separates cleanly, a sub timing is reported too: the
`CountMovableTracksAsync` read before a move, one candidate query
before linking, the second scanner pass with rows present, the
initial database load of a cleanup pass, and the rename plan build
before the rename pass.

Two scenarios are subsets by design and say so in their labels:
`archive-opus-direct` transcodes at most 50 files per rep through
`ArchiveCopier.Copy` directly, and `cross-device-move` moves at most
25 files through the copy-and-verify path to `/dev/shm` when that is
a different filesystem (skipped and reported as skipped otherwise).

## What it does not measure

- Downloads, network sources and media server HTTP calls. The
  cleanup scenario runs without a managed media server connection,
  so no managed library copy or scan trigger is timed.
- The playlist rename archive-folder relocation inside
  `PlaylistFileMover` (the move scenarios keep the playlist name).
- Shared-file cloning in the mover (`LinkOrVerifiedCopy`).
- The post-scan reconcile linking playlists in the scanner scenario
  (scanner-created rows have no playlist to link).
- Archive copies carried by renamer rows (rows have no archive path).
- Anything on a second physical disk, a network share or a Docker
  volume. All main scenarios run on one filesystem in the temp root.

## Reading the numbers

Files per second is tracks divided by median wall seconds, so the
archive and cross-device subsets are not comparable to the
full-corpus scenarios by that column alone; compare their per-file
milliseconds in the JSON reps. Sub timings marked as probes are
measured on the seeded state just before the timed pass and are not
part of the wall time.
