using System.IO;
using System.Text;
using Lumina.Subtitles;
using Xunit;

namespace Lumina.Tests;

public class DialogueSearchTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "lumina-dialogue-" + Guid.NewGuid().ToString("N"));

    public DialogueSearchTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    [Fact]
    public void ParsesSrtCuesAndStripsMarkup()
    {
        var cues = DialogueSearch.Parse("""
            1
            00:00:01,000 --> 00:00:03,500
            - <i>Hey, calm down!</i>
            - Calm down!

            2
            01:02:03,250 --> 01:02:05,000
            {\an8}We &amp; they knew.
            """);
        Assert.Equal(2, cues.Count);
        Assert.Equal(1.0, cues[0].Start);
        Assert.Equal(3.5, cues[0].End);
        Assert.Equal("- Hey, calm down! - Calm down!", cues[0].Text);
        Assert.Equal(3723.25, cues[1].Start);
        Assert.Equal("We & they knew.", cues[1].Text);
    }

    [Fact]
    public void ParsesWebVttWithIdentifiersAndHeaderBlocks()
    {
        var cues = DialogueSearch.Parse("""
            WEBVTT

            NOTE
            a comment, not dialogue

            intro-line
            00:04.000 --> 00:06.000 align:center
            <v Speaker>Hello there.</v>

            00:07.500 --> 00:09.000
            General Kenobi.
            """);
        Assert.Equal(2, cues.Count);
        Assert.Equal(4.0, cues[0].Start);
        Assert.Equal("Hello there.", cues[0].Text);
        Assert.Equal(7.5, cues[1].Start);
    }

    [Fact]
    public void ParsesAssUsingTheDeclaredFormatAndKeepsCommasInText()
    {
        var cues = DialogueSearch.Parse("""
            [Script Info]
            Title: test

            [Events]
            Format: Layer, Start, End, Style, Text
            Dialogue: 0,0:00:10.50,0:00:12.00,Default,{\pos(960,900)}Wait, what?\NReally?
            Comment: 0,0:00:13.00,0:00:14.00,Default,not dialogue
            """);
        var cue = Assert.Single(cues);
        Assert.Equal(10.5, cue.Start);
        Assert.Equal(12.0, cue.End);
        Assert.Equal("Wait, what? Really?", cue.Text);
    }

    [Fact]
    public void SearchIsCaseInsensitiveAndNeedsAQuery()
    {
        var cues = DialogueSearch.Parse("""
            1
            00:00:01,000 --> 00:00:02,000
            May the Force be with you.

            2
            00:00:03,000 --> 00:00:04,000
            I have a bad feeling about this.
            """);
        Assert.Single(DialogueSearch.Search(cues, "FORCE"));
        Assert.Single(DialogueSearch.Search(cues, "bad feeling"));
        Assert.Empty(DialogueSearch.Search(cues, ""));
        Assert.Empty(DialogueSearch.Search(cues, "   "));
        Assert.Empty(DialogueSearch.Search(cues, "not in the film"));
    }

    [Fact]
    public void SearchFoldsPersianAndArabicLetterVariants()
    {
        // File written with Arabic ي/ك and a zero-width non-joiner; query typed with Persian ی/ک and a space.
        var cues = DialogueSearch.Parse("""
            1
            00:00:01,000 --> 00:00:03,000
            - هي آروم باش، مي‌خوام يه چيزي بگم
            """);
        Assert.Single(DialogueSearch.Search(cues, "می خوام"));
        Assert.Single(DialogueSearch.Search(cues, "یه چیزی"));
        Assert.Single(DialogueSearch.Search(cues, "هي"));
    }

    [Fact]
    public void ParsesLegacyWindows1256File()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var path = Path.Combine(_dir, "movie.fa.srt");
        File.WriteAllBytes(path, Encoding.GetEncoding(1256).GetBytes(
            "1\r\n00:00:05,000 --> 00:00:07,000\r\nسلام، حالت خوبه؟\r\n"));
        var cue = Assert.Single(DialogueSearch.ParseFile(path));
        Assert.Equal(5.0, cue.Start);
        Assert.Contains("سلام", cue.Text);
    }

    [Fact]
    public void EmptyAndGarbageTextParseToNoCues()
    {
        Assert.Empty(DialogueSearch.Parse(null));
        Assert.Empty(DialogueSearch.Parse(""));
        Assert.Empty(DialogueSearch.Parse("just some text\nwith no timings\n"));
    }

    [Fact]
    public void SearchFindsPhraseSplitAcrossCues()
    {
        var cues = DialogueSearch.Parse("""
            1
            00:00:01,000 --> 00:00:03,000
            I have a bad

            2
            00:00:03,200 --> 00:00:05,000
            feeling about this.

            3
            00:00:30,000 --> 00:00:32,000
            feeling about this, again.
            """);
        var hit = Assert.Single(DialogueSearch.Search(cues, "bad feeling"));
        Assert.Equal(1.0, hit.Start);
        Assert.Equal("I have a bad feeling about this.", hit.Text);
        // A phrase inside one cue is reported once, not again as a cross-cue match.
        Assert.Equal(2, DialogueSearch.Search(cues, "feeling about this").Count);
    }

    [Fact]
    public void SearchReportsTruncationAtTheLimit()
    {
        var cues = Enumerable.Range(0, 10)
            .Select(i => new DialogueSearch.Cue(i * 2, i * 2 + 1, "same line"))
            .ToList();
        var hits = DialogueSearch.Search(cues, "same", limit: 3, out bool truncated);
        Assert.Equal(3, hits.Count);
        Assert.True(truncated);
        DialogueSearch.Search(cues, "same", limit: 10, out bool exact);
        Assert.False(exact);
    }

    [Fact]
    public void SearchFoldsAccentsAndSpecialLetters()
    {
        var cues = DialogueSearch.Parse("""
            1
            00:00:01,000 --> 00:00:03,000
            Un café naïve, über Straße, İstanbul ışık.

            2
            00:00:04,000 --> 00:00:06,000
            Το καφενείο είναι ανοιχτό.
            """);
        Assert.Single(DialogueSearch.Search(cues, "cafe naive"));
        Assert.Single(DialogueSearch.Search(cues, "uber strasse"));
        Assert.Single(DialogueSearch.Search(cues, "istanbul isik"));
        Assert.Single(DialogueSearch.Search(cues, "καφενειο"));
    }

    [Fact]
    public void SearchFoldsDigitsAndArabicScriptVariants()
    {
        var cues = DialogueSearch.Parse("""
            1
            00:00:01,000 --> 00:00:03,000
            ساعت ۲۳ و ٤٥ دقیقه، آروم باش

            2
            00:00:04,000 --> 00:00:06,000
            שָׁלוֹם עוֹלָם
            """);
        Assert.Single(DialogueSearch.Search(cues, "23"));
        Assert.Single(DialogueSearch.Search(cues, "45"));
        Assert.Single(DialogueSearch.Search(cues, "اروم"));
        Assert.Single(DialogueSearch.Search(cues, "שלום"));
    }

    [Fact]
    public void SearchFoldsPunctuationVariants()
    {
        var cues = DialogueSearch.Parse("""
            1
            00:00:01,000 --> 00:00:03,000
            “Don’t go…” — he said، really؟
            """);
        Assert.Single(DialogueSearch.Search(cues, "\"don't go...\" - he said, really?"));
    }

    [Fact]
    public void FindMatchSpanPointsIntoTheOriginalText()
    {
        Assert.Equal((3, 4), DialogueSearch.FindMatchSpan("Un café noir", "cafe"));
        Assert.Equal((0, 6), DialogueSearch.FindMatchSpan("Straße ist lang", "strasse"));
        Assert.Equal((0, 7), DialogueSearch.FindMatchSpan("مي‌خوام برم", "می خوام"));
        Assert.Null(DialogueSearch.FindMatchSpan("nothing here", "absent"));
    }

    [Fact]
    public void ParsesMicroDvdFramesWithDeclaredAndGivenRates()
    {
        var declared = DialogueSearch.Parse("""
            {1}{1}25.000
            {25}{75}هی، آروم باش!|آرومم!
            {100}{150}{y:i}Second line
            """);
        Assert.Equal(2, declared.Count);
        Assert.Equal(1.0, declared[0].Start);
        Assert.Equal(3.0, declared[0].End);
        Assert.Equal("هی، آروم باش! آرومم!", declared[0].Text);
        Assert.Equal("Second line", declared[1].Text);

        var given = DialogueSearch.Parse("{240}{480}At ten seconds", fps: 24);
        Assert.Equal(10.0, Assert.Single(given).Start);
    }

    [Fact]
    public void ParsesSubViewerAndSbv()
    {
        var sub = DialogueSearch.Parse("""
            [SUBTITLE]
            [TITLE]Movie
            [COLF]&HFFFFFF,[STYLE]bd,[SIZE]18,[FONT]Arial

            00:00:01.00,00:00:03.50
            آروم باش[br]همه چی درست میشه

            00:00:05.00,00:00:07.00
            Second line
            """);
        Assert.Equal(2, sub.Count);
        Assert.Equal(1.0, sub[0].Start);
        Assert.Equal("آروم باش همه چی درست میشه", sub[0].Text);

        var sbv = DialogueSearch.Parse("""
            0:00:01.000,0:00:03.500
            Hello there.

            0:00:05.000,0:00:07.000
            General Kenobi.
            """);
        Assert.Equal(2, sbv.Count);
        Assert.Equal(3.5, sbv[0].End);
        Assert.Equal("General Kenobi.", sbv[1].Text);
    }

    [Fact]
    public void ParsesSamiKeepingTheMainLanguageClass()
    {
        var cues = DialogueSearch.Parse("""
            <SAMI><HEAD><TITLE>Movie</TITLE></HEAD><BODY>
            <SYNC Start=1000><P Class=ENCC>Calm down!
            <SYNC Start=1000><P Class=FACC>آروم باش!
            <SYNC Start=3500><P Class=ENCC>&nbsp;
            <SYNC Start=3500><P Class=FACC>&nbsp;
            <SYNC Start=5000><P Class=FACC>همه چی درست میشه
            <SYNC Start=8000><P Class=FACC>&nbsp;
            </BODY></SAMI>
            """);
        // FACC has more dialogue lines than ENCC, so only the Persian class is searched.
        Assert.Equal(2, cues.Count);
        Assert.Equal(1.0, cues[0].Start);
        Assert.Equal(3.5, cues[0].End);
        Assert.Equal("آروم باش!", cues[0].Text);
        Assert.Equal(5.0, cues[1].Start);
    }

    [Fact]
    public void ParsesTtmlClockAndOffsetTimes()
    {
        var cues = DialogueSearch.Parse("""
            <?xml version="1.0" encoding="UTF-8"?>
            <tt xmlns="http://www.w3.org/ns/ttml" xmlns:ttp="http://www.w3.org/ns/ttml#parameter" ttp:frameRate="25">
              <body><div>
                <p begin="00:00:01.000" end="00:00:03.500">آروم <span>باش</span>!<br/>آرومم!</p>
                <p begin="5s" dur="2s">Second line</p>
                <p begin="00:00:10:12" end="12.5s">Frames line</p>
              </div></body>
            </tt>
            """);
        Assert.Equal(3, cues.Count);
        Assert.Equal("آروم باش! آرومم!", cues[0].Text);
        Assert.Equal(5.0, cues[1].Start);
        Assert.Equal(7.0, cues[1].End);
        Assert.Equal(10.48, cues[2].Start, 2);
        Assert.Empty(DialogueSearch.Parse("<tt xmlns=\"http://www.w3.org/ns/ttml\"><body><p begin="));
    }

    [Fact]
    public void PicksBestTrackWhenNoneIsSelected()
    {
        var tracks = new[]
        {
            new DialogueSearch.TrackCandidate("hdmv_pgs_subtitle", "fa", null, false, true, false),
            new DialogueSearch.TrackCandidate("subrip", "en", null, false, true, false),
            new DialogueSearch.TrackCandidate("subrip", "fa", null, false, false, false),
            new DialogueSearch.TrackCandidate("ass", "en", "English forced", true, false, true),
        };
        // Persian text beats English default, image Persian, and forced external.
        Assert.Equal(2, DialogueSearch.PickBestTrack(tracks));
        Assert.Equal(-1, DialogueSearch.PickBestTrack(Array.Empty<DialogueSearch.TrackCandidate>()));
    }

    [Fact]
    public void FuzzySearchSuggestsClosestLinesOnly()
    {
        var cues = DialogueSearch.Parse("""
            1
            00:00:01,000 --> 00:00:03,000
            See you tomorrow morning at the station.

            2
            00:00:05,000 --> 00:00:07,000
            هی، آروم باش! همه چی درست میشه

            3
            00:00:09,000 --> 00:00:11,000
            The train leaves at dawn.
            """);
        var typo = DialogueSearch.FuzzySearch(cues, "see you tomorow");
        Assert.Equal(1.0, Assert.Single(typo).Cue.Start);
        var persian = DialogueSearch.FuzzySearch(cues, "ارومم باش");
        Assert.Equal(5.0, Assert.Single(persian).Cue.Start);
        Assert.Empty(DialogueSearch.FuzzySearch(cues, "xyzzy plover"));
        Assert.Empty(DialogueSearch.FuzzySearch(cues, "go"));
    }

    [Fact]
    public void SearchHitsCarryIndexAndSpanForContext()
    {
        var cues = new[]
        {
            new DialogueSearch.Cue(0, 1, "before"),
            new DialogueSearch.Cue(2, 3, "I have a bad"),
            new DialogueSearch.Cue(3.2, 5, "feeling about this."),
            new DialogueSearch.Cue(6, 7, "after"),
        };
        var hit = Assert.Single(DialogueSearch.SearchHits(cues, "bad feeling", 200, out _));
        Assert.Equal(1, hit.Index);
        Assert.Equal(2, hit.Span);
    }
}
