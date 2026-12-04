using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.MediaServers;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Infrastructure;

/// <summary>
/// Subsonic client behavior against a scripted HTTP boundary: the tests
/// assert on the exact Subsonic routes called (ping, search3, createPlaylist,
/// star), the salted-token auth parameters, and the upsert-vs-duplicate
/// playlist logic. Subsonic-level errors come back HTTP 200 with
/// status=failed: one test proves they surface as report errors.
/// </summary>
[TestFixture]
public class SubsonicSyncTests
{
    private sealed class FixedSettings : INavidromeSettings
    {
        public string BaseUrl { get; init; } = "http://navidrome:4533";
        public string Username { get; init; } = "admin";
        public string Password { get; init; } = "secret";

        public Task<string> GetBaseUrlAsync(CancellationToken ct = default) => Task.FromResult(BaseUrl);
        public Task<string> GetUsernameAsync(CancellationToken ct = default) => Task.FromResult(Username);
        public Task<string> GetPasswordAsync(CancellationToken ct = default) => Task.FromResult(Password);
    }

    private static SubsonicSync NewSync(ScriptedHandler handler, FixedSettings? settings = null)
        => new(new HttpClient(handler), NullLogger<SubsonicSync>.Instance,
            settings ?? new FixedSettings());

    private static Playlist PlaylistOf(params Track[] tracks) => new()
    {
        Name = "Evening mix",
        Tracks = tracks.ToList(),
    };

    private static Track Track(string title, string path, bool liked = false, string? artist = null) => new()
    {
        Title = title,
        Artist = artist,
        IsLiked = liked,
        CurrentTrackLocation = new FileLocation(path),
    };

    /// <summary>Wires search3 with one matching song (title+artist) and one decoy.</summary>
    private static ScriptedHandler StandardRoutes()
    {
        var handler = new ScriptedHandler();
        handler.On("/rest/search3", ScriptedHandler.Json(
            """{"subsonic-response":{"status":"ok","searchResult3":{"song":[""" +
            """{"id":"sg-decoy","title":"song","artist":"Someone Else"},""" +
            """{"id":"sg-1","title":"song","artist":"Artist"}]}}}"""));
        handler.On("/rest/getPlaylists", ScriptedHandler.Json(
            """{"subsonic-response":{"status":"ok","playlists":{"playlist":[]}}}"""));
        handler.On("/rest/createPlaylist", ScriptedHandler.Json(
            """{"subsonic-response":{"status":"ok","playlist":{"id":"pl-7","name":"Evening mix"}}}"""));
        return handler;
    }

    private static Track MatchedTrack(bool liked = false)
        => Track("song", "/media/artist/album/song.mp3", liked, artist: "Artist");

    [Test]
    public void Name_IsSubsonic()
        => Assert.That(new SubsonicSync(new HttpClient(new ScriptedHandler()),
            NullLogger<SubsonicSync>.Instance, new FixedSettings()).Name, Is.EqualTo("Subsonic"));

    [Test]
    public async Task SyncPlaylistAsync_Requests_CarrySaltedTokenAuth()
    {
        var handler = StandardRoutes();
        var sync = NewSync(handler);

        await sync.SyncPlaylistAsync(PlaylistOf(MatchedTrack()),
            new PlaylistOutputOptions("/tmp/out.m3u", false, null));

        var search = handler.Requests.First(r => r.Url.Contains("/rest/search3"));
        Assert.That(search.Url, Does.Contain("u=admin"));
        Assert.That(search.Url, Does.Contain("&t="));
        Assert.That(search.Url, Does.Contain("&s="));
        Assert.That(search.Url, Does.Contain("&v=1.16.1"));
        Assert.That(search.Url, Does.Contain("&f=json"));
        Assert.That(search.Url, Does.Not.Contain("secret"),
            "the password never travels in the clear");
    }

    [Test]
    public async Task SyncPlaylistAsync_MatchesByTitleAndArtist_SkipsDecoy()
    {
        var handler = StandardRoutes();
        var sync = NewSync(handler);

        await sync.SyncPlaylistAsync(PlaylistOf(MatchedTrack()),
            new PlaylistOutputOptions("/tmp/out.m3u", false, null));

        var create = handler.Requests.First(r => r.Url.Contains("/rest/createPlaylist"));
        Assert.That(create.Url, Does.Contain("songId=sg-1"), "the right song id");
        Assert.That(create.Url, Does.Not.Contains("sg-decoy"));
    }

    [Test]
    public async Task SyncPlaylistAsync_ArchiveSource_RequiresTheExactPath()
    {
        var handler = new ScriptedHandler();
        handler.On("/rest/search3", ScriptedHandler.Json(
            """{"subsonic-response":{"status":"ok","searchResult3":{"song":[""" +
            """{"id":"sg-primary","title":"song","artist":"Artist","path":"/media/artist/song.mp3"},""" +
            """{"id":"sg-archive","title":"song","artist":"Artist","path":"/archive/artist/song.flac"}]}}}"""));
        handler.On("/rest/getPlaylists", ScriptedHandler.Json(
            """{"subsonic-response":{"status":"ok","playlists":{"playlist":[]}}}"""));
        handler.On("/rest/createPlaylist", ScriptedHandler.Json(
            """{"subsonic-response":{"status":"ok","playlist":{"id":"pl-7","name":"Evening mix"}}}"""));

        var sync = NewSync(handler);
        await sync.SyncPlaylistAsync(
            PlaylistOf(Track("song", "/archive/artist/song.flac", artist: "Artist")),
            new PlaylistOutputOptions("/tmp/out.m3u", false, null,
                AllowMetadataFallback: false));

        var create = handler.Requests.First(r => r.Url.Contains("/rest/createPlaylist"));
        Assert.Multiple(() =>
        {
            Assert.That(create.Url, Does.Contain("songId=sg-archive"));
            Assert.That(create.Url, Does.Not.Contain("sg-primary"),
                "the primary song must not satisfy an archive target");
        });
    }

    [Test]
    public async Task SyncPlaylistAsync_ArchiveSource_RelativePrimaryPath_DoesNotMatchAbsoluteArchive()
    {
        var handler = new ScriptedHandler();
        handler.On("/rest/search3", ScriptedHandler.Json(
            """{"subsonic-response":{"status":"ok","searchResult3":{"song":[""" +
            """{"id":"sg-primary","title":"song","artist":"Artist","path":"Artist/song.flac"}]}}}"""));
        handler.On("/rest/getPlaylists", ScriptedHandler.Json(
            """{"subsonic-response":{"status":"ok","playlists":{"playlist":[]}}}"""));
        handler.On("/rest/createPlaylist", ScriptedHandler.Json(
            """{"subsonic-response":{"status":"ok","playlist":{"id":"pl-7","name":"Evening mix"}}}"""));

        var sync = NewSync(handler);
        await sync.SyncPlaylistAsync(
            PlaylistOf(Track("song", "/archive/Artist/song.flac", artist: "Artist")),
            new PlaylistOutputOptions("/tmp/out.m3u", false, null,
                AllowMetadataFallback: false));

        Assert.Multiple(() =>
        {
            Assert.That(sync.LastReport!.ResolvedCount, Is.Zero,
                "a relative primary path is a suffix of the archive path, not the archive");
            Assert.That(sync.LastReport.UnresolvedPaths, Has.Length.EqualTo(1));
            Assert.That(handler.Requests.Any(r => r.Url.Contains("/rest/createPlaylist")),
                Is.False, "no empty playlist is created");
        });
    }

    [Test]
    public async Task SyncPlaylistAsync_ArchiveSource_TwoRelativePaths_RequireExactMatch()
    {
        var handler = new ScriptedHandler();
        handler.On("/rest/search3", ScriptedHandler.Json(
            """{"subsonic-response":{"status":"ok","searchResult3":{"song":[""" +
            """{"id":"sg-primary","title":"song","artist":"Artist","path":"Artist/song.flac"}]}}}"""));
        handler.On("/rest/getPlaylists", ScriptedHandler.Json(
            """{"subsonic-response":{"status":"ok","playlists":{"playlist":[]}}}"""));
        handler.On("/rest/createPlaylist", ScriptedHandler.Json(
            """{"subsonic-response":{"status":"ok","playlist":{"id":"pl-7","name":"Evening mix"}}}"""));

        var sync = NewSync(handler);
        await sync.SyncPlaylistAsync(
            PlaylistOf(Track("song", "archive/Artist/song.flac", artist: "Artist")),
            new PlaylistOutputOptions("/tmp/out.m3u", false, null,
                AllowMetadataFallback: false));

        Assert.Multiple(() =>
        {
            Assert.That(sync.LastReport!.ResolvedCount, Is.Zero,
                "a relative primary path is not the relative archive path");
            Assert.That(sync.LastReport.UnresolvedPaths, Has.Length.EqualTo(1));
            Assert.That(handler.Requests.Any(r => r.Url.Contains("/rest/createPlaylist")),
                Is.False, "no empty playlist is created");
        });
    }

    [Test]
    public async Task SyncPlaylistAsync_NewPlaylist_CreatesWithNameAndSongIds()
    {
        var handler = StandardRoutes();
        var sync = NewSync(handler);

        await sync.SyncPlaylistAsync(PlaylistOf(MatchedTrack(), MatchedTrack()),
            new PlaylistOutputOptions("/tmp/out.m3u", false, null));

        var create = handler.Requests.First(r => r.Url.Contains("/rest/createPlaylist"));
        Assert.That(create.Url, Does.Contain("name=Evening%20mix"));
        Assert.That(Regex.Matches(create.Url, "songId=sg-1").Count, Is.EqualTo(2),
            "repeated songId parameters, one per track");
        Assert.That(sync.LastReport!.Message, Is.EqualTo("Created playlist"));
        Assert.That(sync.LastReport.PlaylistId, Is.EqualTo("pl-7"));
    }

    [Test]
    public async Task SyncPlaylistAsync_ExistingPlaylist_UpdatesInsteadOfDuplicating()
    {
        var handler = StandardRoutes();
        handler.On("/rest/getPlaylists", ScriptedHandler.Json(
            """{"subsonic-response":{"status":"ok","playlists":{"playlist":[{"id":"pl-2","name":"Evening mix"}]}}}"""));
        var sync = NewSync(handler);

        await sync.SyncPlaylistAsync(PlaylistOf(MatchedTrack()),
            new PlaylistOutputOptions("/tmp/out.m3u", false, null));

        var create = handler.Requests.First(r => r.Url.Contains("/rest/createPlaylist"));
        Assert.That(create.Url, Does.Contain("playlistId=pl-2"),
            "createPlaylist with playlistId replaces the track list");
        Assert.That(create.Url, Does.Contain("songId=sg-1"));
        Assert.That(sync.LastReport!.Message, Is.EqualTo("Updated existing playlist"));
    }

    [Test]
    public async Task SyncPlaylistAsync_NothingResolved_LeavesTheRemotePlaylistAlone()
    {
        // Remap rules pointed at a folder the server does not hold: the
        // track resolves to nothing. Rewriting the existing playlist with
        // an empty song list would wipe it on the server, so the update
        // must not happen and the run has to say so.
        var handler = new ScriptedHandler();
        handler.On("/rest/search3", ScriptedHandler.Json(
            """{"subsonic-response":{"status":"ok","searchResult3":{"song":[]}}}"""));
        handler.On("/rest/getPlaylists", ScriptedHandler.Json(
            """{"subsonic-response":{"status":"ok","playlists":{"playlist":[{"id":"pl-2","name":"Evening mix"}]}}}"""));
        handler.On("/rest/createPlaylist", ScriptedHandler.Json(
            """{"subsonic-response":{"status":"ok","playlist":{"id":"pl-2","name":"Evening mix"}}}"""));
        var sync = NewSync(handler);

        await sync.SyncPlaylistAsync(
            PlaylistOf(Track("untitled", "/other/machine/album/song.flac")),
            new PlaylistOutputOptions("/tmp/out.m3u", false, null));

        Assert.Multiple(() =>
        {
            Assert.That(handler.Requests.Any(r => r.Url.Contains("/rest/createPlaylist")), Is.False,
                "an empty replacement must never reach the server");
            Assert.That(sync.LastReport!.Succeeded, Is.False,
                "the run says no track resolved");
            Assert.That(sync.LastReport.Message, Does.Contain("no track resolved"));
            Assert.That(sync.LastReport.UnresolvedPaths, Has.Length.EqualTo(1));
        });
    }

    [Test]
    public async Task SyncPlaylistAsync_LikedTrack_GetsStarred()
    {
        var handler = StandardRoutes();
        handler.On("/rest/star", ScriptedHandler.Json(
            """{"subsonic-response":{"status":"ok"}}"""));
        var sync = NewSync(handler);

        await sync.SyncPlaylistAsync(PlaylistOf(MatchedTrack(liked: true)),
            new PlaylistOutputOptions("/tmp/out.m3u", false, null));

        var star = handler.Requests.FirstOrDefault(r => r.Url.Contains("/rest/star"));
        Assert.That(star.Method, Is.Not.Null.Or.Empty, "a star call happened");
        Assert.That(star.Url, Does.Contain("id=sg-1"));
    }

    [Test]
    public async Task SyncPlaylistAsync_NoTitle_SkipsLookupAndReportsUnresolved()
    {
        var handler = StandardRoutes();
        var sync = NewSync(handler);

        // Path-only track: Subsonic servers cannot be searched by path (fake paths),
        // so a title-less track is unresolved by design.
        await sync.SyncPlaylistAsync(PlaylistOf(Track(null!, "/media/unknown.mp3")),
            new PlaylistOutputOptions("/tmp/out.m3u", false, null));

        Assert.That(sync.LastReport!.ResolvedCount, Is.EqualTo(0));
        Assert.That(sync.LastReport.UnresolvedPaths, Has.Length.EqualTo(1));
    }

    [Test]
    public async Task SyncPlaylistAsync_SubsonicError_SurfacesInReport()
    {
        var handler = new ScriptedHandler();
        handler.On("/rest/getPlaylists", ScriptedHandler.Json(
            """{"subsonic-response":{"status":"failed","error":{"code":40,"message":"Wrong username or password"}}}"""));
        var sync = NewSync(handler);

        await sync.SyncPlaylistAsync(PlaylistOf(MatchedTrack()),
            new PlaylistOutputOptions("/tmp/out.m3u", false, null));

        Assert.That(sync.LastReport!.Message, Does.Contain("Wrong username or password"),
            "subsonic-level errors are not swallowed");
    }

    [Test]
    public async Task SyncPlaylistAsync_ConnectionOverride_UsernameFromUserId()
    {
        var handler = StandardRoutes();
        var sync = NewSync(handler);

        await sync.SyncPlaylistAsync(PlaylistOf(MatchedTrack()),
            new PlaylistOutputOptions("/tmp/out.m3u", false, null,
                new MediaServerConnection("http://nd2:4533", "pw2", "alice")));

        var search = handler.Requests.First(r => r.Url.Contains("/rest/search3"));
        Assert.That(search.Url, Does.Contain("u=alice"), "override username wins");
    }

    [Test]
    public async Task SyncPlaylistAsync_TokenIsMd5OfPasswordPlusSalt()
    {
        var handler = StandardRoutes();
        var sync = NewSync(handler);

        await sync.SyncPlaylistAsync(PlaylistOf(MatchedTrack()),
            new PlaylistOutputOptions("/tmp/out.m3u", false, null));

        var search = handler.Requests.First(r => r.Url.Contains("/rest/search3"));
        var salt = ExtractParam(search.Url, "s=");
        var token = ExtractParam(search.Url, "t=");
        var expected = Convert.ToHexString(MD5.HashData(
            Encoding.UTF8.GetBytes("secret" + salt))).ToLowerInvariant();
        Assert.That(token, Is.EqualTo(expected),
            "t must be md5(password + salt) with the same salt sent as s");
    }

    [Test]
    public async Task SetFavoriteAsync_StarFailure_ReturnsFalse()
    {
        var handler = new ScriptedHandler();
        handler.On("/rest/search3", ScriptedHandler.Json(
            """{"subsonic-response":{"status":"ok","searchResult3":{"song":[""" +
            """{"id":"sg-1","title":"song","artist":"Artist"}]}}}"""));
        handler.On("/rest/star", ScriptedHandler.Json(
            """{"subsonic-response":{"status":"failed","error":{"message":"star refused"}}}"""));
        var sync = NewSync(handler);

        var ok = await sync.SetFavoriteAsync(
            new MediaServerConnection("http://navidrome:4533", "secret", "admin"),
            "/media/artist/album/song.mp3",
            Track("song", "/media/artist/album/song.mp3", artist: "Artist"),
            new Dictionary<string, string>());

        Assert.That(ok, Is.False,
            "a failed star response is not reported as a successful favorite");
    }

    private static string ExtractParam(string url, string prefix)
    {
        var at = url.IndexOf("&" + prefix, StringComparison.Ordinal) + 1;
        var rest = url[(at + prefix.Length)..];
        var end = rest.IndexOf('&');
        return end < 0 ? rest : rest[..end];
    }
}
