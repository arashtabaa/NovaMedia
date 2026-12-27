using Lumina.Subtitles;
using Xunit;

namespace Lumina.Tests;

public class DualSubtitleTests
{
    static readonly SubTrackChoice[] Tracks =
    {
        new(1, "fa", "Persian", null),
        new(2, "en", "English", null),
        new(3, "en", "English SDH", @"C:\Films\Movie.en.srt"),
    };

    [Fact]
    public void SecondTrackListOffersEveryTextTrackExceptThePrimary()
    {
        var tracks = new[]
        {
            new SubTrackChoice(1, "fa", "ZarFilm", null, "subrip"),
            new SubTrackChoice(2, "en", "English", null, "ass"),
            new SubTrackChoice(3, "en", "External", @"C:\Films\Movie.en.srt", "subrip"),
            new SubTrackChoice(4, "en", "PGS", null, "hdmv_pgs_subtitle"),
        };
        Assert.Equal(new[] { 2, 3 }, DualSubtitles.SecondaryCandidates(tracks, primaryId: 1).Select(t => t.Id));
        Assert.False(DualSubtitles.NeedsExternalHint(tracks, primaryId: 1));
        // The one-track file from the report: no candidates, so the panel shows the add hint.
        var single = new[] { tracks[0] };
        Assert.Empty(DualSubtitles.SecondaryCandidates(single, primaryId: 1));
        Assert.True(DualSubtitles.NeedsExternalHint(single, primaryId: 1));
        // No primary selected: every text track can be second.
        Assert.Equal(new[] { 1, 2, 3 }, DualSubtitles.SecondaryCandidates(tracks, primaryId: null).Select(t => t.Id));
    }

    [Fact]
    public void RememberedExternalFileWinsOverLanguage()
    {
        var remembered = new SubTrackChoice(9, "en", null, @"c:\films\movie.en.srt");
        Assert.Equal(3, DualSubtitles.ChooseSecondary(Tracks, primaryId: 1, remembered));
    }

    [Fact]
    public void RememberedExternalNowPrimaryPicksNoSameLanguageStandIn()
    {
        // The remembered file became the main track: track 2 is also English, but it is not it.
        var remembered = new SubTrackChoice(3, "en", "English SDH", @"C:\Films\Movie.en.srt");
        Assert.Null(DualSubtitles.ChooseSecondary(Tracks, primaryId: 3, remembered));
    }

    [Fact]
    public void ExactIdNeedsLanguageAndTitleAgreement()
    {
        Assert.Equal(2, DualSubtitles.ChooseSecondary(Tracks, 1, new SubTrackChoice(2, "eng", "English", null)));
        // The id now belongs to another language: never taken on faith, and English is ambiguous.
        Assert.Null(DualSubtitles.ChooseSecondary(Tracks, 1, new SubTrackChoice(1, "en", null, null)));
        // Title disagrees with the id, but title plus language finds the real track.
        Assert.Equal(3, DualSubtitles.ChooseSecondary(Tracks, 1, new SubTrackChoice(2, "en", "English SDH", null)));
    }

    [Fact]
    public void TitleWithNormalizedLanguageBeatsAmbiguousLanguage()
    {
        Assert.Equal(3, DualSubtitles.ChooseSecondary(Tracks, 1, new SubTrackChoice(9, "eng-US", "english sdh", null)));
        Assert.Equal(1, DualSubtitles.ChooseSecondary(Tracks, 2, new SubTrackChoice(9, "fas", "Persian", null)));
    }

    [Fact]
    public void LanguageAloneOnlyWhenUnambiguous()
    {
        // Two English tracks: a remembered language alone cannot say which one.
        Assert.Null(DualSubtitles.ChooseSecondary(Tracks, 1, new SubTrackChoice(9, "en", null, null)));
        // One Persian track, normalized from its three-letter tag.
        Assert.Equal(1, DualSubtitles.ChooseSecondary(Tracks, 2, new SubTrackChoice(9, "per", null, null)));
    }

    [Fact]
    public void SecondaryIsNeverThePrimaryTrack()
    {
        Assert.Null(DualSubtitles.ChooseSecondary(Tracks, 1, new SubTrackChoice(1, "fa", "Persian", null)));
        Assert.Null(DualSubtitles.ChooseSecondary(Tracks, 1, null));
    }

    [Fact]
    public void ImageTracksAreNeverSecondaryButMayBePrimary()
    {
        var tracks = new[]
        {
            new SubTrackChoice(1, "fa", "Persian", null, "subrip"),
            new SubTrackChoice(2, "en", "English PGS", null, "hdmv_pgs_subtitle"),
        };
        Assert.Null(DualSubtitles.ChooseSecondary(tracks, 1, new SubTrackChoice(2, "en", "English PGS", null)));
        Assert.Equal(2, DualSubtitles.ChoosePrimary(tracks, 1, new SubTrackChoice(2, "en", "English PGS", null)));
    }

    [Fact]
    public void SwapExchangesSlotsOnlyWhenBothAreSet()
    {
        Assert.Equal((2, 1), DualSubtitles.Swap(1, 2));
        Assert.Equal((1, null), DualSubtitles.Swap(1, null));
        Assert.Equal((1, 1), DualSubtitles.Swap(1, 1));
    }

    [Fact]
    public void ApplySequenceClearsSecondaryBeforeSettingSid()
    {
        // mpv rejects sid set to the current secondary, so a swap clears that slot first.
        Assert.Equal(
            new[] { ("secondary-sid", "no"), ("sid", "2"), ("secondary-sid", "1"), ("secondary-sub-visibility", "yes") },
            DualSubtitles.ApplySequence(2, 1));
        Assert.Equal(new[] { ("secondary-sid", "no") }, DualSubtitles.ApplySequence(null, null));
        Assert.Equal(
            new[] { ("secondary-sid", "no"), ("secondary-sid", "3"), ("secondary-sub-visibility", "yes") },
            DualSubtitles.ApplySequence(null, 3));
    }

    [Fact]
    public void DownloadedFileRoutesToSecondNeverPrimary()
    {
        // A file downloaded online for the second track joins as its own external track;
        // routing picks that track for the secondary slot and leaves the primary alone.
        var tracks = Tracks.Append(
            new SubTrackChoice(4, "en", null, @"C:\Cache\subs\downloaded.en.srt")).ToArray();
        var (route, id) = DualSubtitles.RouteFileToSecond(tracks, primaryId: 1, @"C:\Cache\subs\downloaded.en.srt");
        Assert.Equal(DualSubtitles.SecondRoute.Ready, route);
        Assert.Equal(4, id);

        // The file that already is the main subtitle is refused, not duplicated into second.
        var (route2, _) = DualSubtitles.RouteFileToSecond(tracks, primaryId: 3, @"C:\Films\Movie.en.srt");
        Assert.Equal(DualSubtitles.SecondRoute.AlreadyPrimary, route2);

        // Not loaded yet: the caller adds it and routes again.
        var (route3, id3) = DualSubtitles.RouteFileToSecond(Tracks, primaryId: 1, @"C:\Cache\subs\downloaded.en.srt");
        Assert.Equal(DualSubtitles.SecondRoute.NotLoaded, route3);
        Assert.Null(id3);
    }

    [Fact]
    public void ChoiceAndPairRoundTripThroughJson()
    {
        var choice = new SubTrackChoice(3, "en", "English SDH", @"C:\Films\Movie.en.srt");
        Assert.Equal(choice, DualSubtitles.FromJson(DualSubtitles.ToJson(choice)));
        Assert.Null(DualSubtitles.FromJson(null));
        Assert.Null(DualSubtitles.FromJson("not json"));

        var pair = new DualPair(Tracks[0], Tracks[2]);
        Assert.Equal(pair, DualSubtitles.PairFromJson(DualSubtitles.PairToJson(pair)));
        Assert.Null(DualSubtitles.PairToJson(null));
        Assert.Null(DualSubtitles.PairToJson(new DualPair(null, null)));
        // The older single-track memory reads as a secondary with no remembered primary.
        Assert.Equal(new DualPair(null, choice), DualSubtitles.PairFromJson(DualSubtitles.ToJson(choice)));
    }
}
