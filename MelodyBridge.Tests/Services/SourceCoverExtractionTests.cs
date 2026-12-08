using System.Text.Json;
using MelodyBridge.Infrastructure.Qobuz;
using MelodyBridge.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Services;

[TestFixture]
[Category("PlaylistStore")]
public class SourceCoverExtractionTests
{
    [Test]
    public void SpotifyEmbed_PicksLargestCoverSource_AndVisibleHtmlReadsOgImage()
    {
        const string embedHtml = """
            <html><head></head><body>
            <script id="__NEXT_DATA__" type="application/json">
            {
              "props": {
                "pageProps": {
                  "state": {
                    "data": {
                      "entity": {
                        "id": "37i9dQZF1DXcBWIGoYBM5M",
                        "name": "Today's Top Hits",
                        "coverArt": {
                          "sources": [
                            { "url": "https://i.scdn.co/small.jpg", "width": 64, "height": 64 },
                            { "url": "https://i.scdn.co/large.jpg", "width": 640, "height": 640 },
                            { "url": "https://i.scdn.co/medium.jpg", "width": 300, "height": 300 }
                          ]
                        },
                        "trackList": [
                          { "uri": "spotify:track:4uLU6hMCjMI75M1A2tKUQC", "title": "Song", "subtitle": "Artist", "duration": 180000 }
                        ]
                      }
                    }
                  }
                }
              }
            }
            </script></body></html>
            """;

        var embed = SpotifySourceProvider.ParseEmbedPlaylistHtml(
            embedHtml, "37i9dQZF1DXcBWIGoYBM5M", "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M");
        Assert.That(embed?.CoverImageUrl, Is.EqualTo("https://i.scdn.co/large.jpg"));

        const string visibleHtml = """
            <html>
              <head>
                <meta property="og:image" content="https://i.scdn.co/visible-og.jpg" />
              </head>
              <body>
                <h1>Visible Mix</h1>
                <ul>
                  <li data-testid="tracklist-row-0">
                    <h3>Track One</h3>
                    <h4>Artist One</h4>
                    <div data-testid="duration-cell">3:20</div>
                  </li>
                </ul>
              </body>
            </html>
            """;

        var visible = SpotifySourceProvider.ParseVisiblePlaylistHtml(
            visibleHtml, "37i9dQZF1DXcBWIGoYBM5M", "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M");
        Assert.That(visible?.CoverImageUrl, Is.EqualTo("https://i.scdn.co/visible-og.jpg"));
    }

    [Test]
    public void YouTubePickThumbnail_PrefersHighResLastUnsizedAndEntryThumbnailsArray()
    {
        using var unsizedDoc = JsonDocument.Parse("""
            {
              "thumbnails": [
                { "url": "https://i.ytimg.com/vi/abc/default.jpg" },
                { "url": "https://i.ytimg.com/vi/abc/hqdefault.jpg" },
                { "url": "https://i.ytimg.com/vi/abc/maxresdefault.jpg" }
              ]
            }
            """);
        Assert.That(YouTubeSourceProvider.PickThumbnail(unsizedDoc.RootElement),
            Is.EqualTo("https://i.ytimg.com/vi/abc/maxresdefault.jpg"));

        using var entryArrayDoc = JsonDocument.Parse("""
            {
              "entries": [
                {
                  "thumbnails": [
                    { "url": "https://i.ytimg.com/vi/xyz/small.jpg", "width": 120, "height": 90 },
                    { "url": "https://i.ytimg.com/vi/xyz/big.jpg", "width": 480, "height": 360 }
                  ]
                }
              ]
            }
            """);
        Assert.That(YouTubeSourceProvider.PickThumbnail(entryArrayDoc.RootElement),
            Is.EqualTo("https://i.ytimg.com/vi/xyz/big.jpg"));
    }
}
