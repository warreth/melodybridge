using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;

namespace MelodyBridge.Tests.Integration;

[TestFixture]
public sealed class RegressionFixesTests
{
    [Test]
    public void FuzzyMatcher_RejectsSameBandWithDifferentSongTitle()
    {
        var ok = FuzzyMatcher.IsAcceptableMatch(
            "Red Hot Chili Peppers",
            "Californication",
            "Red Hot Chili Peppers",
            "Red Hot Chili Peppers - Snow");
        Assert.That(ok, Is.False);

        var valid = FuzzyMatcher.IsAcceptableMatch(
            "Red Hot Chili Peppers",
            "Californication",
            "Topic",
            "Red Hot Chili Peppers - Californication (Official Audio)");
        Assert.That(valid, Is.True);
    }

    [Test]
    public void CanonicalizeSourceUrl_NormalizesSpotifyAndYouTubeVariants()
    {
        Assert.That(
            PlaylistSourcesService.CanonicalizeSourceUrl("spotify:playlist:37i9dQZF1DXcBWIGoYBM5M"),
            Is.EqualTo(PlaylistSourcesService.CanonicalizeSourceUrl("https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M?si=abc123")));

        Assert.That(
            PlaylistSourcesService.CanonicalizeSourceUrl("https://www.youtube.com/playlist?list=PL12345&si=xyz"),
            Is.EqualTo(PlaylistSourcesService.CanonicalizeSourceUrl("https://music.youtube.com/playlist?list=PL12345&utm_source=share")));
    }

    [Test]
    public void LikedSongsFindMatch_HandlesDiacriticsPrefixMultiArtistAndModifiers()
    {
        var byMelody = new Dictionary<string, TrackEntity>(StringComparer.Ordinal);
        var byIsrc = new Dictionary<string, TrackEntity>(StringComparer.Ordinal);
        var byMbid = new Dictionary<string, TrackEntity>(StringComparer.Ordinal);
        var byTitleArtist = new Dictionary<string, List<TrackEntity>>(StringComparer.Ordinal);

        var existing = new TrackEntity
        {
            Id = 1,
            MelodyId = "mel-1",
            Artist = "Beyonc\u00e9 & Jay-Z",
            Title = "Crazy in Love",
            DurationMs = 236000,
        };
        LikedSongsService.AddIndex(existing, byMelody, byIsrc, byMbid, byTitleArtist);

        var ytIncoming = new TrackEntity
        {
            Id = 2,
            MelodyId = "mel-2",
            Artist = "Beyonce",
            Title = "Beyonce - Crazy in Love (Official Video)",
            DurationMs = 245000,
        };
        Assert.That(LikedSongsService.FindMatch(ytIncoming, byMelody, byIsrc, byMbid, byTitleArtist), Is.SameAs(existing));

        var liveVersion = new TrackEntity
        {
            Id = 3,
            MelodyId = "mel-3",
            Artist = "Beyonce",
            Title = "Crazy in Love (Live)",
            DurationMs = 236000,
        };
        Assert.That(LikedSongsService.FindMatch(liveVersion, byMelody, byIsrc, byMbid, byTitleArtist), Is.Null);
    }
}
