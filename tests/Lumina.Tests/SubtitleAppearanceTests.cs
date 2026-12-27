using System.IO;
using Lumina.Settings;
using Lumina.Subtitles;
using Xunit;

namespace Lumina.Tests;

public class SubtitleAppearanceTests
{
    static SubtitleAppearance Appearance(bool background = false, double opacity = 60, string bgColor = "000000") => new(
        Font: "Segoe UI Semibold", Size: 46, Bold: false, Color: "FFFFFF",
        Outline: 2.2, OutlineColor: "000000", Shadow: true, Position: 100,
        Background: background, BackgroundOpacity: opacity, BackgroundColor: bgColor);

    [Theory]
    [InlineData(0, "00")]
    [InlineData(50, "80")]
    [InlineData(60, "99")]
    [InlineData(100, "FF")]
    [InlineData(-20, "00")]   // clamped, a hand-edited config cannot feed mpv nonsense
    [InlineData(140, "FF")]
    public void OpacityBecomesTheAlphaByte(double opacity, string alpha) =>
        Assert.Equal(alpha, SubtitleAppearance.AlphaHex(opacity));

    [Fact]
    public void BackgroundOffEmitsNoStartupLines()
    {
        // The shipped mpv.conf baseline (outline and shadow, no box) must stand untouched.
        Assert.Empty(Appearance(background: false).BackgroundLines());
        Assert.Empty(Appearance(background: false, opacity: 90, bgColor: "112233").BackgroundLines());
    }

    [Fact]
    public void BackgroundOnEmitsStyleAndColourWithAlphaTogether()
    {
        Assert.Equal(
            new[] { "sub-border-style=background-box", "sub-back-color=#99000000" },
            Appearance(background: true).BackgroundLines());
        Assert.Equal(
            new[] { "sub-border-style=background-box", "sub-back-color=#FF112233" },
            Appearance(background: true, opacity: 100, bgColor: "#112233").BackgroundLines());
    }

    [Fact]
    public void ABadBackgroundColourFallsBackToBlack()
    {
        Assert.Equal("#99000000", Appearance(background: true, bgColor: "not-a-colour").BackColorValue);
        Assert.Equal("#99AABBCC", Appearance(background: true, bgColor: "aabbcc").BackColorValue);
    }

    [Fact]
    public void LiveBackgroundChangesAlwaysPushStyleAndColourCoherently()
    {
        foreach (var key in new[] { "subtitles.background", "subtitles.backgroundOpacity", "subtitles.backgroundColor" })
        {
            Assert.Equal(
                new[] { ("sub-border-style", "background-box"), ("sub-back-color", "#99000000") },
                Appearance(background: true).LiveProperties(key));
            // Turning it off must tell the running player to drop the box, not just stop mentioning it.
            Assert.Equal(
                new[] { ("sub-border-style", "outline-and-shadow"), ("sub-back-color", "#99000000") },
                Appearance(background: false).LiveProperties(key));
        }
    }

    [Fact]
    public void LiveChangesPushOnlyTheirOwnProperty()
    {
        var a = Appearance() with { Font = "Vazirmatn", Size = 54, Bold = true, Position = 92 };
        Assert.Equal(new[] { ("sub-font", "Vazirmatn") }, a.LiveProperties("subtitles.font"));
        Assert.Equal(new[] { ("sub-font-size", "54") }, a.LiveProperties("subtitles.size"));
        Assert.Equal(new[] { ("sub-bold", "yes") }, a.LiveProperties("subtitles.bold"));
        Assert.Equal(new[] { ("sub-pos", "92") }, a.LiveProperties("subtitles.position"));
        Assert.Empty(a.LiveProperties("general.theme"));
        // A font change must never carry sub-pos or sub-scale: per-file position and scale are not ours to stomp.
        Assert.DoesNotContain(a.LiveProperties("subtitles.font"), p => p.Name is "sub-pos" or "sub-scale" or "sub-delay");
    }

    [Fact]
    public void AppearanceKeysAreExactlyTheAppearanceRows()
    {
        var appearance = Catalog.In("subtitles").Where(d => d.Section == "Appearance").Select(d => d.Key).ToList();
        Assert.All(appearance, k => Assert.True(SubtitleAppearance.IsAppearanceKey(k), k));
        Assert.False(SubtitleAppearance.IsAppearanceKey("subtitles.enable"));
        Assert.False(SubtitleAppearance.IsAppearanceKey("snapshots.format"));
    }
}

[Collection("db")]
public class SubtitleBackgroundSettingsTests : IDisposable
{
    readonly string _file = Path.Combine(Path.GetTempPath(), "lumina-subbg-" + Guid.NewGuid().ToString("N") + ".json");
    readonly string? _old = Environment.GetEnvironmentVariable("LUMINA_CONFIG");

    public SubtitleBackgroundSettingsTests() => Environment.SetEnvironmentVariable("LUMINA_CONFIG", _file);
    public void Dispose() { Environment.SetEnvironmentVariable("LUMINA_CONFIG", _old); File.Delete(_file); }

    [Fact]
    public void DefaultsEmitNoBackgroundLines()
    {
        Assert.DoesNotContain(AppSettings.MpvLines(), l => l.StartsWith("sub-border-style") || l.StartsWith("sub-back-color"));
    }

    [Fact]
    public void TurningTheBoxOnMapsCoherentlyAndOffAgainRestoresTheBaseline()
    {
        AppSettings.Set("subtitles.background", "true");
        AppSettings.Set("subtitles.backgroundOpacity", "80");
        AppSettings.Set("subtitles.backgroundColor", "102030");
        var lines = AppSettings.MpvLines();
        Assert.Contains("sub-border-style=background-box", lines);
        Assert.Contains("sub-back-color=#CC102030", lines);
        Assert.Single(lines, l => l.StartsWith("sub-border-style"));
        Assert.Single(lines, l => l.StartsWith("sub-back-color"));

        AppSettings.Set("subtitles.background", "false");
        Assert.DoesNotContain(AppSettings.MpvLines(), l => l.StartsWith("sub-border-style") || l.StartsWith("sub-back-color"));
        // The chosen opacity and colour are remembered for the next time the box is switched on.
        Assert.Equal("80", AppSettings.Get("subtitles.backgroundOpacity"));
        Assert.Equal("102030", AppSettings.Get("subtitles.backgroundColor"));
    }

    [Fact]
    public void ACustomFontNameSurvivesExactly()
    {
        AppSettings.Set("subtitles.font", "My Unlisted Font");
        Assert.Equal("My Unlisted Font", AppSettings.Get("subtitles.font"));
        Assert.Contains("sub-font=My Unlisted Font", AppSettings.MpvLines());
    }
}

public class FontCatalogTests
{
    static Dictionary<int, ushort> Map(params int[] codepoints) =>
        codepoints.Select((c, i) => (c, (ushort)(i + 1))).ToDictionary(x => x.c, x => x.Item2);

    [Fact]
    public void PersianCoverageNeedsEveryPersianLetter()
    {
        Assert.True(FontCatalog.CoversPersian(Map(FontCatalog.PersianCodepoints)));
        // Plain Arabic coverage without peh, cheh, jeh and gaf is not Persian coverage.
        Assert.False(FontCatalog.CoversPersian(Map(0x0627, 0x0628, 0x062A, 0x06A9, 0x06CC)));
        Assert.False(FontCatalog.CoversPersian(Map()));
        var missingOne = FontCatalog.PersianCodepoints.Take(5).ToArray();
        Assert.False(FontCatalog.CoversPersian(Map(missingOne)));
    }

    static readonly FontChoice[] Installed =
    {
        new("Vazirmatn", PersianCapable: true),
        new("Arial", PersianCapable: false),
        new("Segoe UI Semibold", PersianCapable: true),
        new("arial", PersianCapable: false),   // duplicate family, other case
        new("  ", PersianCapable: false),
    };

    [Fact]
    public void TheListIsSortedDedupedAndKeepsTheSavedSpelling()
    {
        var list = FontCatalog.WithCurrent(Installed, "segoe ui semibold");
        Assert.Equal(new[] { "Arial", "segoe ui semibold", "Vazirmatn" }, list.Select(f => f.Name));
        Assert.All(list, f => Assert.False(f.Custom));
    }

    [Fact]
    public void AnUnlistedSavedFontStaysFirstAndMarkedCustom()
    {
        var list = FontCatalog.WithCurrent(Installed, "My Unlisted Font");
        Assert.Equal("My Unlisted Font", list[0].Name);
        Assert.True(list[0].Custom);
        Assert.Equal(4, list.Count);
    }

    [Fact]
    public void SearchAndThePersianFilterCompose()
    {
        var list = FontCatalog.WithCurrent(Installed, "My Unlisted Font");
        Assert.Equal(new[] { "Vazirmatn" },
            FontCatalog.Filter(list, "vazir", persianOnly: false).Select(f => f.Name));
        Assert.Equal(new[] { "My Unlisted Font", "Segoe UI Semibold", "Vazirmatn" },
            FontCatalog.Filter(list, "", persianOnly: true).Select(f => f.Name));
        // The custom saved name survives the Persian filter, so it can never be filtered out of existence.
        Assert.Contains(FontCatalog.Filter(list, "unlisted", persianOnly: true), f => f.Custom);
        Assert.Empty(FontCatalog.Filter(list, "no such font", persianOnly: false));
    }
}
