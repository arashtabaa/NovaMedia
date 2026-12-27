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
    public void RememberedExternalFileWinsOverLanguage()
    {
        var remembered = new SubTrackChoice(9, "en", null, @"c:\films\movie.en.srt");
        Assert.Equal(3, DualSubtitles.ChooseSecondary(Tracks, primaryId: 1, remembered));
    }

    [Fact]
    public void RememberedLanguageIsNext()
    {
        Assert.Equal(2, DualSubtitles.ChooseSecondary(Tracks, 1, new SubTrackChoice(9, "en", null, null)));
        Assert.Equal(1, DualSubtitles.ChooseSecondary(Tracks, 2, new SubTrackChoice(9, "fa", null, null)));
    }

    [Fact]
    public void SecondaryIsNeverThePrimaryTrack()
    {
        // Persian remembered, but Persian is already the main track: nothing to restore.
        Assert.Null(DualSubtitles.ChooseSecondary(Tracks, 1, new SubTrackChoice(1, "fa", null, null)));
        Assert.Null(DualSubtitles.ChooseSecondary(Tracks, 1, null));
    }

    [Fact]
    public void SwapExchangesSlotsOnlyWhenBothAreSet()
    {
        Assert.Equal((2, 1), DualSubtitles.Swap(1, 2));
        Assert.Equal((1, null), DualSubtitles.Swap(1, null));
        Assert.Equal((1, 1), DualSubtitles.Swap(1, 1));
    }

    [Fact]
    public void ChoiceRoundTripsThroughJson()
    {
        var choice = new SubTrackChoice(3, "en", "English SDH", @"C:\Films\Movie.en.srt");
        Assert.Equal(choice, DualSubtitles.FromJson(DualSubtitles.ToJson(choice)));
        Assert.Null(DualSubtitles.FromJson(null));
        Assert.Null(DualSubtitles.FromJson("not json"));
    }
}
