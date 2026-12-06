using NUnit.Framework;

// The scenarios share one live stack and run in order. A second test run in
// parallel would fight over ports, the SQLite files and the Jellyfin session.
[assembly: NonParallelizable]
[assembly: LevelOfParallelism(1)]
