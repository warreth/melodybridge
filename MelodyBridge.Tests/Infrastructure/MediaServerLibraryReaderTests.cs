using System.Net;
using System.Text;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.MediaServers;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Infrastructure;

/// <summary>
/// The Jellyfin reader must page, fall back to Artist, report incomplete
/// reads and wait for a path after a scan. These are the facts the 2-way
/// poller relies on before it removes a local row.
/// </summary>
[TestFixture]
public class MediaServerLibraryReaderTests
{
    [Test]
    public async Task ReadFavorites_PagesAndFallsBackToArtist()
    {
        var handler = new RecordingHandler(request =>
        {
            var query = request.RequestUri!.Query;
            if (query.Contains("StartIndex=0", StringComparison.Ordinal))
            {
                return Json("""
                    {"Items":[{"Id":"one","Name":"First","Artist":"Track Artist","RunTimeTicks":10000000}],"TotalRecordCount":2}
                    """);
            }
            return Json("""
                {"Items":[{"Id":"two","Name":"Second","Artist":"Track Artist","RunTimeTicks":10000000}],"TotalRecordCount":2}
                """);
        });
        var reader = new JellyfinLibraryReader(
            new HttpClient(handler), NullLogger<JellyfinLibraryReader>.Instance);
        var connection = new MediaServerConnection("http://jellyfin.test", "key", "user-1");

        var read = await reader.ReadFavoritesAsync(connection);

        Assert.Multiple(() =>
        {
            Assert.That(read.Complete, Is.True);
            Assert.That(read.Tracks, Has.Count.EqualTo(2));
            Assert.That(read.Tracks[0].Artist, Is.EqualTo("Track Artist"));
            Assert.That(handler.Calls.Any(call => call.Contains("StartIndex=1", StringComparison.Ordinal)),
                Is.True, "the second page is requested explicitly");
        });
    }

    [Test]
    public async Task ReadFavorites_IncompletePage_IsNotComplete()
    {
        var handler = new RecordingHandler(request =>
        {
            var query = request.RequestUri!.Query;
            if (query.Contains("StartIndex=0", StringComparison.Ordinal))
            {
                return Json("""
                    {"Items":[{"Id":"one","Name":"First","Artist":"Artist"}],"TotalRecordCount":2}
                    """);
            }
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });
        var reader = new JellyfinLibraryReader(
            new HttpClient(handler), NullLogger<JellyfinLibraryReader>.Instance);

        var read = await reader.ReadFavoritesAsync(
            new MediaServerConnection("http://jellyfin.test", "key", "user-1"));

        Assert.Multiple(() =>
        {
            Assert.That(read.Complete, Is.False);
            Assert.That(read.Tracks, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task ReadPlaylist_MissingPlaylist_IsNotACompleteEmptyList()
    {
        var handler = new RecordingHandler(_ => Json("""{"Items":[]}"""));
        var reader = new JellyfinLibraryReader(
            new HttpClient(handler), NullLogger<JellyfinLibraryReader>.Instance);

        var read = await reader.ReadPlaylistAsync(
            new MediaServerConnection("http://jellyfin.test", "key", "user-1"),
            "Never published");

        Assert.That(read.Complete, Is.False);
    }

    [Test]
    public async Task ReadPlaylist_ListsPlaylistsAsItems()
    {
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/Items")
            {
                return Json("""{"Items":[{"Id":"p1","Name":"Mix"}],"TotalRecordCount":1}""");
            }
            return Json("""
                {"Items":[{"Id":"track-1","Name":"Song","Artist":"Artist","RunTimeTicks":10000000}],
                 "TotalRecordCount":1}
                """);
        });
        var reader = new JellyfinLibraryReader(
            new HttpClient(handler), NullLogger<JellyfinLibraryReader>.Instance);

        var read = await reader.ReadPlaylistAsync(
            new MediaServerConnection("http://jellyfin.test", "key", "user-1"), "Mix");

        Assert.Multiple(() =>
        {
            Assert.That(read.Complete, Is.True);
            Assert.That(read.Tracks, Has.Count.EqualTo(1));
            Assert.That(handler.Calls.Any(call => call.Contains("/Playlists?userId=",
                StringComparison.Ordinal)), Is.False,
                "Jellyfin 12 removed GET /Playlists");
            Assert.That(handler.Calls.Any(call => call.Contains("IncludeItemTypes=Playlist",
                StringComparison.Ordinal)), Is.True);
            Assert.That(handler.Calls.Any(call => call.Contains("/Playlists/p1/Items",
                StringComparison.Ordinal)), Is.True);
        });
    }

    [Test]
    public async Task MissingUser_ResolvesARealUserAndSkipsSystem()
    {
        var handler = new RecordingHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/Users", StringComparison.Ordinal))
            {
                return Json("""
                    [{"Id":"system-id","Name":"system"},{"Id":"real-id","Name":"Listener"}]
                    """);
            }
            return Json("""{"Items":[],"TotalRecordCount":0}""");
        });
        var reader = new JellyfinLibraryReader(
            new HttpClient(handler), NullLogger<JellyfinLibraryReader>.Instance);

        var read = await reader.ReadFavoritesAsync(
            new MediaServerConnection("http://jellyfin.test", "key", null));

        Assert.Multiple(() =>
        {
            Assert.That(read.Complete, Is.True);
            Assert.That(handler.Calls.Any(call => call.Contains("/Users/real-id/Items",
                StringComparison.Ordinal)), Is.True);
            Assert.That(handler.Calls.Any(call => call.Contains("system-id",
                StringComparison.Ordinal)), Is.False);
        });
    }

    [Test]
    public async Task WaitForPath_RetriesUntilTheScanIndexesIt()
    {
        var calls = 0;
        var handler = new RecordingHandler(_ =>
        {
            calls++;
            return calls < 2
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : Json("""
                    {"Items":[{"Id":"item-1","Name":"Song",
                      "Path":"/music/Jellyfin/Artist/Album/Song.flac"}],
                     "TotalRecordCount":1}
                    """);
        });
        var reader = new JellyfinLibraryReader(
            new HttpClient(handler), NullLogger<JellyfinLibraryReader>.Instance);
        var previous = JellyfinLibraryReader.WaitPollInterval;
        JellyfinLibraryReader.WaitPollInterval = TimeSpan.FromMilliseconds(1);
        try
        {
            var ready = await reader.WaitForPathAsync(
                new MediaServerConnection("http://jellyfin.test", "key", "user-1"),
                "/music/Jellyfin/Artist/Album/Song.flac", TimeSpan.FromSeconds(1));
            Assert.That(ready, Is.True);
            Assert.That(handler.Calls.Any(call =>
                    call.Contains("Items/ByPath", StringComparison.Ordinal)),
                Is.False, "Jellyfin 12 rejects Items/ByPath; the reader must not rely on it.");
            Assert.That(handler.Calls.Any(call =>
                    call.Contains("IncludeItemTypes=Audio", StringComparison.Ordinal)),
                Is.True, "the reader must walk the audio library for the path");
        }
        finally
        {
            JellyfinLibraryReader.WaitPollInterval = previous;
        }
    }

    private static HttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        public List<string> Calls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add(request.RequestUri?.ToString() ?? "");
            return Task.FromResult(respond(request));
        }
    }
}
