using System.IO;
using Lumina.Library;
using Lumina.Settings;
using Lumina.Snapshots;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Lumina.Tests;

public class SnapshotNamingTests
{
    static SnapshotMomentInfo Movie(string title = "Dune Part Two", int? year = 2024, double at = 5050) =>
        new(title, year, null, null, at, "Some dialogue", @"C:\Films\Dune.Part.Two.2024.mkv", new DateTime(2026, 12, 27, 16, 39, 5));

    static SnapshotMomentInfo Episode() =>
        new("Severance", 2022, 2, 4, 2462, null, @"C:\Shows\Severance.S02E04.mkv", new DateTime(2026, 12, 27, 16, 39, 5));

    [Fact]
    public void DefaultNameReadsLikeTheMoment()
    {
        Assert.Equal("Dune Part Two (2024) - 2026-12-27 - 1h24m10s",
            SnapshotNaming.BuildBaseName(SnapshotNaming.StyleTitleTime, null, Movie()));
        Assert.Equal("Severance - S02E04 - 2026-12-27 - 0h41m02s",
            SnapshotNaming.BuildBaseName(SnapshotNaming.StyleTitleTime, null, Episode()));
        Assert.Equal(".jpg", SnapshotNaming.ExtensionFor("jpg"));
        Assert.Equal(".png", SnapshotNaming.ExtensionFor("png"));
        Assert.Equal(".webp", SnapshotNaming.ExtensionFor("webp"));
    }

    [Theory]
    [InlineData(SnapshotNaming.TimeDateLetters, "2026-12-27 - 1h24m10s")]
    [InlineData(SnapshotNaming.TimeDash, "01-24-10")]
    [InlineData(SnapshotNaming.TimeLetters, "1h24m10s")]
    [InlineData(SnapshotNaming.TimeDots, "01.24.10")]
    [InlineData(SnapshotNaming.TimeMinutes, "84m10s")]
    [InlineData(SnapshotNaming.TimeDate, "2026-12-27 01-24-10")]
    [InlineData(SnapshotNaming.TimeNone, "")]
    public void EverySceneTimeFormat(string format, string expected)
    {
        Assert.Equal(expected, SnapshotNaming.SceneTime(5050, format, new DateTime(2026, 12, 27)));
        Assert.DoesNotContain(":", SnapshotNaming.SceneTime(5050, format, new DateTime(2026, 12, 27)));
    }

    [Fact]
    public void ShortScenesAndNoTimeNames()
    {
        Assert.Equal("41m02s", SnapshotNaming.SceneTime(2462, SnapshotNaming.TimeLetters));
        Assert.Equal("41m02s", SnapshotNaming.SceneTime(2462, SnapshotNaming.TimeMinutes));
        Assert.Equal("Dune Part Two (2024)",
            SnapshotNaming.BuildBaseName(SnapshotNaming.StyleTitleTime, null, Movie(), 1, SnapshotNaming.TimeNone));
        Assert.Equal("Dune Part Two (2024) - 1h24m10s",
            SnapshotNaming.BuildBaseName(SnapshotNaming.StyleTitleTime, null, Movie(), 1, SnapshotNaming.TimeLetters));
    }

    [Fact]
    public void OtherStylesAndCustomTemplate()
    {
        Assert.Equal("Dune Part Two (2024) - 2026-12-27 16-39-05",
            SnapshotNaming.BuildBaseName(SnapshotNaming.StyleTitleDate, null, Movie()));
        Assert.Equal("Dune.Part.Two.2024 - 2026-12-27 - 1h24m10s",
            SnapshotNaming.BuildBaseName(SnapshotNaming.StyleFileTime, null, Movie()));
        Assert.Equal("Snapshot 0007",
            SnapshotNaming.BuildBaseName(SnapshotNaming.StyleNumbered, null, Movie(), nextNumber: 7));
        Assert.Equal("Severance S02E04 - 00.41.02",
            SnapshotNaming.BuildBaseName(SnapshotNaming.StyleCustom, "{title} {season}{episode} - {time}",
                Episode(), 1, SnapshotNaming.TimeDots));
        // Empty tokens disappear with their separators instead of leaving "Title () -".
        Assert.Equal("Dune Part Two - 2026-12-27 - 1h24m10s",
            SnapshotNaming.BuildBaseName(SnapshotNaming.StyleCustom, "{title} ({season}) - {time}", Movie()));
    }

    [Fact]
    public void SanitizeKeepsPersianAndDropsWindowsForbidden()
    {
        Assert.Equal("فیلم زیبا - 2026-12-27 - 0h01m00s",
            SnapshotNaming.BuildBaseName(SnapshotNaming.StyleTitleTime, null, Movie("فیلم زیبا", null, 60)));
        Assert.Equal("a b c d e f g h i j", SnapshotNaming.Sanitize("a<b>c:d\"e/f\\g|h?i*j"));
        Assert.Equal("name", SnapshotNaming.Sanitize("name...   "));
        Assert.Equal("CON snapshot", SnapshotNaming.Sanitize("CON"));
        Assert.True(SnapshotNaming.Sanitize(new string('x', 300)).Length <= SnapshotNaming.MaxBaseLength);
    }

    [Fact]
    public void UniquePathNeverOverwrites()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { @"C:\Pics\Dune - 01-24-10.jpg", @"C:\Pics\Dune - 01-24-10 (2).jpg" };
        Assert.Equal(@"C:\Pics\Dune - 01-24-10 (3).jpg",
            SnapshotNaming.UniquePath(@"C:\Pics", "Dune - 01-24-10", ".jpg", taken.Contains));
        Assert.Equal(@"C:\Pics\Other.jpg",
            SnapshotNaming.UniquePath(@"C:\Pics", "Other", ".jpg", taken.Contains));
    }

    [Fact]
    public void NamingEdgesNeverProduceABrokenName()
    {
        // Missing pieces: no year, season only, episode only, no source file, no time.
        Assert.Equal("Dune Part Two - 01-24-10", SnapshotNaming.BuildBaseName(
            SnapshotNaming.StyleTitleTime, null, Movie(year: null), 1, SnapshotNaming.TimeDash));
        var seasonOnly = new SnapshotMomentInfo("Severance", 2022, 2, null, 60, null, null, new DateTime(2026, 12, 27));
        Assert.Equal("Severance - S02 - 00-01-00", SnapshotNaming.BuildBaseName(
            SnapshotNaming.StyleTitleTime, null, seasonOnly, 1, SnapshotNaming.TimeDash));
        var episodeOnly = seasonOnly with { Season = null, Episode = 4 };
        Assert.Equal("Severance - E04 - 00-01-00", SnapshotNaming.BuildBaseName(
            SnapshotNaming.StyleTitleTime, null, episodeOnly, 1, SnapshotNaming.TimeDash));
        var noSource = Movie() with { SourcePath = null };
        Assert.Equal("Dune Part Two (2024)", SnapshotNaming.BuildBaseName(
            SnapshotNaming.StyleFileTime, null, noSource, 1, SnapshotNaming.TimeNone));
        // A position mpv has not settled yet must not throw or write NaN into a name.
        Assert.Equal("00-00-00", SnapshotNaming.SceneTime(double.NaN, SnapshotNaming.TimeDash));
        Assert.Equal("00-00-00", SnapshotNaming.SceneTime(-5, SnapshotNaming.TimeDash));
        // Reserved names stay reserved with an extension; leading separators are tidied.
        Assert.Equal("CON.txt snapshot", SnapshotNaming.Sanitize("CON.txt"));
        Assert.Equal("name", SnapshotNaming.Sanitize("- .name"));
        // Long titles keep the scene time whole instead of truncating it away.
        var longName = SnapshotNaming.BuildBaseName(SnapshotNaming.StyleTitleTime, null,
            Movie(new string('x', 200), null, 5050));
        Assert.True(longName.Length <= SnapshotNaming.MaxBaseLength);
        Assert.EndsWith("2026-12-27 - 1h24m10s", longName);
        // Collision suffix still fits the cap.
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { @"C:\Pics\" + new string('y', 120) + ".jpg" };
        var unique = SnapshotNaming.UniquePath(@"C:\Pics", new string('y', 120), ".jpg", taken.Contains);
        Assert.True(Path.GetFileNameWithoutExtension(unique).Length <= SnapshotNaming.MaxBaseLength);
        Assert.EndsWith(" (2).jpg", unique);
        // Numbered naming continues past the highest existing number.
        Assert.Equal(8, SnapshotNaming.NextNumber(new[] { "Snapshot 0007.jpg", "Dune.jpg" }));
        Assert.Equal(3, SnapshotNaming.NextNumber(new[] { "a.jpg", "b.jpg" }));
    }

    [Fact]
    public void CustomTemplateTokensAndPersianDialogue()
    {
        var info = Episode() with { Dialogue = "سلام دنیا: این یک خط است؟" };
        Assert.Equal("Severance 2022 S02 E04 2026-12-27 سلام دنیا این یک خط است؟",
            SnapshotNaming.BuildBaseName(SnapshotNaming.StyleCustom,
                "{title} {year} {season} {episode} {date} {dialogue}", info));
        // Missing year and dialogue leave no empty brackets behind.
        var bare = Movie(year: null) with { Dialogue = null };
        Assert.Equal("Dune Part Two", SnapshotNaming.BuildBaseName(
            SnapshotNaming.StyleCustom, "{title} [{year}] - {dialogue}", bare));
        // A title containing a token stays literal; tokens are not expanded twice.
        var tricky = Movie("{time} {dialogue}", null, 60) with { Dialogue = "hello" };
        Assert.Equal("{time} {dialogue} - hello", SnapshotNaming.BuildBaseName(
            SnapshotNaming.StyleCustom, "{title} - {dialogue}", tricky));
        // Unknown tokens are left as typed, and an empty template falls back to the default.
        Assert.Equal("Dune Part Two {foo}", SnapshotNaming.BuildBaseName(
            SnapshotNaming.StyleCustom, "{title} {foo}", Movie(year: null)));
        Assert.Equal("Dune Part Two - 2026-12-27 - 1h24m10s", SnapshotNaming.BuildBaseName(
            SnapshotNaming.StyleCustom, "  ", Movie()));
    }

    [Fact]
    public void ImportReadsBackNamesTheAppWrote()
    {
        // The default name, from another copy of the database: title, episode, date and
        // scene time all come back, so the tile groups and reads like the moment it is.
        Assert.True(SnapshotNaming.TryParseName(
            @"C:\Pics\Harry Potter\Harry Potter - S01E01 - 2026-12-27 - 0h14m11s.jpg", out var hp));
        Assert.Equal("Harry Potter", hp.Title);
        Assert.Equal(1, hp.Season);
        Assert.Equal(1, hp.Episode);
        Assert.Equal(14 * 60 + 11, hp.PositionSec);
        Assert.Equal(new DateOnly(2026, 12, 27), hp.TakenDate);

        // Movie with year, every scene-time format, and a collision suffix.
        Assert.True(SnapshotNaming.TryParseName("Dune Part Two (2024) - 2026-12-27 - 1h24m10s (2).jpg", out var dune));
        Assert.Equal(("Dune Part Two", 2024, 5050.0), (dune.Title, dune.Year, dune.PositionSec));
        Assert.True(SnapshotNaming.TryParseName("Dune Part Two (2024) - 01-24-10.png", out var dash));
        Assert.Equal(5050, dash.PositionSec);
        Assert.True(SnapshotNaming.TryParseName("Severance - S02E04 - 84m10s.jpg", out var minutes));
        Assert.Equal(5050, minutes.PositionSec);
        Assert.True(SnapshotNaming.TryParseName("Severance - S02E04 - 2026-12-27 00-41-02.jpg", out var dateDash));
        Assert.Equal(2462, dateDash.PositionSec);
        // No scene time in the name: an episode tag or a year still vouches for it.
        Assert.True(SnapshotNaming.TryParseName("Severance - S02E04.jpg", out var bare));
        Assert.Null(bare.PositionSec);
        Assert.Equal(4, bare.Episode);

        // Persian titles survive the round trip.
        Assert.True(SnapshotNaming.TryParseName("فیلم زیبا - 2026-12-27 - 0h01m00s.jpg", out var fa));
        Assert.Equal("فیلم زیبا", fa.Title);
        Assert.Equal(60, fa.PositionSec);

        // Names the app did not write stay anonymous imports.
        Assert.False(SnapshotNaming.TryParseName("mpv-shot0005.jpg", out _));
        Assert.False(SnapshotNaming.TryParseName("Snapshot 0007.jpg", out _));
        Assert.False(SnapshotNaming.TryParseName("holiday photo.jpg", out _));
        Assert.False(SnapshotNaming.TryParseName("IMG_20261227.jpg", out _));
    }

    [Fact]
    public void FolderPerTitleAndSeason()
    {
        Assert.Equal(@"C:\Pics", SnapshotNaming.FolderFor(@"C:\Pics", "flat", "Dune Part Two", 2024, null));
        Assert.Equal(@"C:\Pics\Dune Part Two (2024)",
            SnapshotNaming.FolderFor(@"C:\Pics", "per-title", "Dune Part Two", 2024, null));
        Assert.Equal(@"C:\Pics\Severance (2022)\Season 02",
            SnapshotNaming.FolderFor(@"C:\Pics", "per-title-season", "Severance", 2022, 2));
        Assert.Equal(@"C:\Pics\Severance (2022)",
            SnapshotNaming.FolderFor(@"C:\Pics", "per-title-season", "Severance", 2022, null));
        // Folder names are sanitized like file names.
        Assert.Equal(@"C:\Pics\What If (2021)",
            SnapshotNaming.FolderFor(@"C:\Pics", "per-title", "What: If?", 2021, null));
    }
}

public class SnapshotSettingsTests : IDisposable
{
    readonly string _file = Path.Combine(Path.GetTempPath(), "lumina-snap-settings-" + Guid.NewGuid().ToString("N") + ".json");
    readonly string? _old = Environment.GetEnvironmentVariable("LUMINA_CONFIG");

    public SnapshotSettingsTests() => Environment.SetEnvironmentVariable("LUMINA_CONFIG", _file);
    public void Dispose() { Environment.SetEnvironmentVariable("LUMINA_CONFIG", _old); File.Delete(_file); }

    [Fact]
    public void CaptureOptionsCarryFormatQualityAndCompression()
    {
        var s = new SnapshotCaptureSettings(@"C:\Pics", "webp", 88, true, 5, "title-time", null, "hms-letters");
        var opts = s.MpvOptions(@"C:\Pics").ToDictionary(o => o.Name, o => o.Value);
        Assert.Equal("webp", opts["screenshot-format"]);
        Assert.Equal("88", opts["screenshot-jpeg-quality"]);
        Assert.Equal("88", opts["screenshot-webp-quality"]);
        Assert.Equal("yes", opts["screenshot-webp-lossless"]);
        Assert.Equal("5", opts["screenshot-png-compression"]);
        Assert.Equal(@"C:\Pics", opts["screenshot-directory"]);
        Assert.Equal(".webp", s.Extension);
    }

    [Fact]
    public void SettingsRoundTripAndChangedValuesReachMpv()
    {
        AppSettings.Set("snapshots.format", "jpg");
        AppSettings.Set("snapshots.quality", "80");
        AppSettings.Set("snapshots.timeFormat", "minutes");
        AppSettings.Set("snapshots.naming", "custom");
        AppSettings.Set("snapshots.template", "{title} {time}");
        AppSettings.Set("snapshots.organize", "per-title-season");
        var s = SnapshotCaptureSettings.FromSettings();
        Assert.Equal("jpg", s.Format);
        Assert.Equal(80, s.Quality);
        Assert.Equal("minutes", s.TimeFormat);
        Assert.Equal("custom", s.NamingStyle);
        Assert.Equal("per-title-season", s.Organize);
        var lines = AppSettings.MpvLines();
        Assert.Contains("screenshot-format=jpg", lines);
        Assert.Contains("screenshot-jpeg-quality=80", lines);
        Assert.Contains("screenshot-webp-quality=80", lines);
    }

    [Fact]
    public void FormatHelpExplainsTheTradeOff()
    {
        var format = Catalog.Find("snapshots.format")!;
        Assert.Contains("lossless", format.Help);
        Assert.Contains("JPEG", format.Help);
        Assert.Contains("WebP", format.Help);
        Assert.Contains("PNG quality never changes", Catalog.Find("snapshots.quality")!.Help);
        Assert.Contains("colon", Catalog.Find("snapshots.timeFormat")!.Help);
    }
}

public class SnapshotCaptureTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "lumina-snap-" + Guid.NewGuid().ToString("N"));

    public SnapshotCaptureTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    SnapshotCaptureSettings Settings(string folder, string organize = "flat") =>
        new(folder, "jpg", 92, false, 7, SnapshotNaming.StyleTitleTime, null, SnapshotNaming.TimeDash, organize);

    static SnapshotSource Source() =>
        new(@"C:\Films\Dune.mkv", "Dune Part Two", "movie", 2024, null, null, 5050, 9960, "A line");

    [Fact]
    public void ExactNamedFileIsWrittenAndOptionsApplied()
    {
        var options = new Dictionary<string, string>();
        var result = SnapshotCapture.Capture(
            args => { if (args[0] == "screenshot-to-file") File.WriteAllBytes(args[1], new byte[] { 1, 2, 3 }); },
            (n, v) => options[n] = v,
            Settings(_dir), Source(), new DateTime(2026, 12, 27));
        Assert.True(result.Ok);
        Assert.Equal("Dune Part Two (2024) - 01-24-10.jpg", Path.GetFileName(result.ImagePath));
        Assert.Contains("Dune Part Two (2024) - 01-24-10.jpg", result.Message);
        Assert.Equal("92", options["screenshot-jpeg-quality"]);
        Assert.False(result.UsedFallbackFolder);
    }

    [Fact]
    public void PlainScreenshotFallbackFindsAndRenamesTheFileMpvWrote()
    {
        var result = SnapshotCapture.Capture(
            args =>
            {
                if (args[0] == "screenshot-to-file") File.WriteAllBytes(args[1], Array.Empty<byte>()); // partial, empty
                if (args[0] == "screenshot") File.WriteAllBytes(Path.Combine(_dir, "mpv-shot0009.jpg"), new byte[] { 9 });
            },
            (_, _) => { },
            Settings(_dir), Source(), new DateTime(2026, 12, 27));
        Assert.True(result.Ok);
        // Renamed to the moment name, so it never looks like an anonymous mpv-shot import;
        // the caller records title, scene time and dialogue against this path.
        Assert.Equal("Dune Part Two (2024) - 01-24-10.jpg", Path.GetFileName(result.ImagePath));
        Assert.False(File.Exists(Path.Combine(_dir, "mpv-shot0009.jpg")));
    }

    [Fact]
    public void UnwritableFolderFallsBackAndSaysSo()
    {
        var blocker = Path.Combine(_dir, "a-file-not-a-folder");
        File.WriteAllText(blocker, "x");
        var fallback = Path.Combine(_dir, "fallback");
        var result = SnapshotCapture.Capture(
            args => { if (args[0] == "screenshot-to-file") File.WriteAllBytes(args[1], new byte[] { 1 }); },
            (_, _) => { },
            Settings(blocker), Source(), new DateTime(2026, 12, 27), defaultFolder: fallback);
        Assert.True(result.Ok);
        Assert.True(result.UsedFallbackFolder);
        Assert.StartsWith(fallback, result.ImagePath);
        Assert.Contains("not writable", result.Message);
    }

    [Fact]
    public void PerTitleFolderIsCreatedAndUsed()
    {
        var result = SnapshotCapture.Capture(
            args => { if (args[0] == "screenshot-to-file") File.WriteAllBytes(args[1], new byte[] { 1 }); },
            (_, _) => { },
            Settings(_dir, "per-title"), Source(), new DateTime(2026, 12, 27));
        Assert.True(result.Ok);
        Assert.Equal(Path.Combine(_dir, "Dune Part Two (2024)", "Dune Part Two (2024) - 01-24-10.jpg"), result.ImagePath);
        Assert.False(result.UsedFallbackFolder);
    }

    [Fact]
    public void BlockedSubfolderFallsBackToBaseFolder()
    {
        File.WriteAllText(Path.Combine(_dir, "Dune Part Two (2024)"), "a file where the folder should be");
        var result = SnapshotCapture.Capture(
            args => { if (args[0] == "screenshot-to-file") File.WriteAllBytes(args[1], new byte[] { 1 }); },
            (_, _) => { },
            Settings(_dir, "per-title"), Source(), new DateTime(2026, 12, 27));
        Assert.True(result.Ok);
        Assert.True(result.UsedFallbackFolder);
        Assert.Equal(_dir, Path.GetDirectoryName(result.ImagePath));
    }

    [Fact]
    public void RecursiveScanFindsFlatAndPerTitlePictures()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "Dune Part Two (2024)"));
        Directory.CreateDirectory(Path.Combine(_dir, "Severance (2022)", "Season 02"));
        File.WriteAllBytes(Path.Combine(_dir, "mpv-shot0001.jpg"), new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(_dir, "Dune Part Two (2024)", "a.jpg"), new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(_dir, "Severance (2022)", "Season 02", "b.png"), new byte[] { 1 });
        File.WriteAllText(Path.Combine(_dir, "notes.txt"), "not a picture");
        var found = SnapshotGalleryLogic.ScanFolderImages(_dir);
        Assert.Equal(3, found.Count);
        // And reconciliation imports the nested ones as unknown-origin moments.
        var (imports, _, _) = SnapshotGalleryLogic.Reconcile(Array.Empty<Db.Snapshot>(), found);
        Assert.Equal(3, imports.Count);
    }

    [Fact]
    public void TotalFailureIsHonest()
    {
        var result = SnapshotCapture.Capture(
            _ => throw new InvalidOperationException("mpv refused"),
            (_, _) => throw new InvalidOperationException("nope"),
            Settings(_dir), Source(), new DateTime(2026, 12, 27));
        Assert.False(result.Ok);
        Assert.Null(result.ImagePath);
        Assert.Contains("could not be saved", result.Message);
    }
}

[Collection("db")]
public class SnapshotDbTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "lumina-snapdb-" + Guid.NewGuid().ToString("N"));

    public SnapshotDbTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("LUMINA_DB", Path.Combine(_dir, "t.db"));
        Db.Init();
    }

    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(_dir, true); }

    [Fact]
    public void MomentsRecordFavoriteRelinkAndDelete()
    {
        Assert.True(Db.SchemaVersion() >= 16);
        var id = Db.AddSnapshot(@"C:\Pics\a.jpg", @"C:\Films\Dune.mkv", "Dune Part Two", "movie",
            2024, null, null, 5050, 9960, "یک جمله", 1000, 1920, 1080);
        Db.AddSnapshot(@"C:\Pics\old.jpg", null, null, null, null, null, null, null, null, null, 500, 1280, 720);

        var all = Db.Snapshots();
        Assert.Equal(2, all.Count);
        Assert.Equal(id, all[0].Id); // newest first
        Assert.True(all[0].CanReturn);
        Assert.False(all[1].CanReturn); // imported, origin unknown
        Assert.Equal(5050, SnapshotGalleryLogic.ReturnStart(all[0]));
        Assert.Null(SnapshotGalleryLogic.ReturnStart(all[1]));

        Db.SetSnapshotFavorite(id, true);
        Assert.True(Db.Snapshots()[0].Favorite);
        // Re-recording the same picture refreshes facts but keeps the favorite.
        Db.AddSnapshot(@"C:\Pics\a.jpg", @"C:\Films\Dune.mkv", "Dune Part Two", "movie",
            2024, null, null, 5051, 9960, "یک جمله", 1000, 1920, 1080);
        Assert.True(Db.Snapshots()[0].Favorite);
        Assert.Equal(2, Db.Snapshots().Count);

        Db.RelinkSnapshot(id, @"D:\Moved\Dune.mkv");
        Assert.Equal(@"D:\Moved\Dune.mkv", Db.Snapshots()[0].SourcePath);
        Assert.Single(Db.SnapshotsForSources(new[] { @"D:\Moved\Dune.mkv" }));

        Db.DeleteSnapshot(id);
        Assert.Single(Db.Snapshots());
    }

    [Fact]
    public void ImportNeverClobbersACaptureAndCaptureUpgradesAnImport()
    {
        // Capture recorded first, reconciliation import arrives late: facts survive.
        Db.AddSnapshot(@"C:\Pics\Harry Potter - S01E01 - 2026-12-27 - 0h14m11s.jpg",
            @"C:\Shows\Harry.Potter.S01E01.mkv", "Harry Potter", "show",
            null, 1, 1, 851, 3600, "یک جمله", 2000, 1920, 1080);
        Assert.False(Db.AddImportedSnapshot(
            @"C:\Pics\Harry Potter - S01E01 - 2026-12-27 - 0h14m11s.jpg",
            "Harry Potter", "show", null, 1, 1, 851, 2000, 1920, 1080));
        var captured = Db.Snapshots().Single();
        Assert.True(captured.CanReturn);
        Assert.Equal("یک جمله", captured.Dialogue);

        // Import first (another copy's picture), capture later: the row upgrades in place
        // and keeps its favorite mark.
        Assert.True(Db.AddImportedSnapshot(@"C:\Pics\Dune Part Two (2024) - 01-24-10.jpg",
            "Dune Part Two", "movie", 2024, null, null, 5050, 1000, 1920, 1080));
        var imported = Db.Snapshots().Single(m => m.Title == "Dune Part Two");
        Assert.False(imported.CanReturn); // scene known from the name, file unknown
        Db.SetSnapshotFavorite(imported.Id, true);
        Db.AddSnapshot(@"C:\Pics\Dune Part Two (2024) - 01-24-10.jpg",
            @"C:\Films\Dune.mkv", "Dune Part Two", "movie",
            2024, null, null, 5050, 9960, null, 1000, 1920, 1080);
        var upgraded = Db.Snapshots().Single(m => m.Title == "Dune Part Two");
        Assert.Equal(imported.Id, upgraded.Id);
        Assert.True(upgraded.CanReturn);
        Assert.True(upgraded.Favorite);
    }
}

public class SnapshotGalleryLogicTests
{
    static Db.Snapshot M(long id, string? title, string? dialogue = null, bool fav = false,
        long created = 0, int? season = null, int? episode = null, double? pos = null, string? source = @"C:\f.mkv") =>
        new(id, $@"C:\Pics\{id}.jpg", source, title, "movie", 2024, season, episode, pos, null, dialogue,
            created, 1920, 1080, fav);

    [Fact]
    public void SearchFoldsPersianAndArabicForms()
    {
        var moments = new[] { M(1, "Film", "يك جمله زيبا"), M(2, "Other", "nothing") };
        // Arabic ي/ك in the stored line, Persian ی/ک in the query: still found.
        Assert.Single(SnapshotGalleryLogic.Filter(moments, "یک جمله", false));
        Assert.Single(SnapshotGalleryLogic.Filter(moments, "film", false));
        Assert.Equal(2, SnapshotGalleryLogic.Filter(moments, "", false).Count);
    }

    [Fact]
    public void FavoritesAndHiddenAreRespected()
    {
        var moments = new[] { M(1, "A", fav: true), M(2, "B"), M(3, "C", fav: true) };
        Assert.Equal(new long[] { 1, 3 }, SnapshotGalleryLogic.Filter(moments, null, true).Select(m => m.Id));
        Assert.Single(SnapshotGalleryLogic.Filter(moments, null, true, m => m.Id == 3));
        // Toggling inside the large view replaces the moment; the filter follows at once, both ways.
        var toggled = moments.Select(m => m.Id == 2 ? m with { Favorite = true } : m).ToArray();
        Assert.Equal(new long[] { 1, 2, 3 }, SnapshotGalleryLogic.Filter(toggled, null, true).Select(m => m.Id));
        var untoggled = toggled.Select(m => m.Id == 1 ? m with { Favorite = false } : m).ToArray();
        Assert.Equal(new long[] { 2, 3 }, SnapshotGalleryLogic.Filter(untoggled, null, true).Select(m => m.Id));
    }

    [Fact]
    public void GroupingRunsInSceneOrderWithImportedLast()
    {
        var moments = new[]
        {
            M(1, "Severance", season: 2, episode: 4, pos: 100, created: 10),
            M(2, "Severance", season: 1, episode: 1, pos: 50, created: 30),
            M(3, null, source: null, created: 20),
        };
        var groups = SnapshotGalleryLogic.GroupByTitle(moments);
        Assert.Equal("Severance", groups[0].Title);
        Assert.Equal(new long[] { 2, 1 }, groups[0].Moments.Select(m => m.Id));
        Assert.Equal("Imported snapshots", groups[1].Title);
    }

    [Fact]
    public void GroupingDefaultsToByTitleAndRemembersAllMoments()
    {
        Assert.Equal("by-title", SnapshotGalleryLogic.GroupingDefault(null));
        Assert.Equal("by-title", SnapshotGalleryLogic.GroupingDefault(""));
        Assert.Equal("by-title", SnapshotGalleryLogic.GroupingDefault("by-title"));
        Assert.Equal("all", SnapshotGalleryLogic.GroupingDefault("all"));
        Assert.Equal("Harry Potter  ·  1 moment", SnapshotGalleryLogic.GroupHeading("Harry Potter", 1));
        Assert.Equal("Imported snapshots  ·  5 moments", SnapshotGalleryLogic.GroupHeading("Imported snapshots", 5));
    }

    [Fact]
    public void ReconcileImportsNewAndHidesMissing()
    {
        var records = new[] { M(1, "A"), M(2, "B") };
        var folder = new[] { (@"C:\Pics\1.jpg", 100L), (@"C:\Pics\new.png", 200L), (@"C:\Pics\notes.txt", 300L) };
        var (imports, visible, _) = SnapshotGalleryLogic.Reconcile(records, folder,
            imageExists: p => p.EndsWith("1.jpg"));
        Assert.Single(imports);
        Assert.Equal(@"C:\Pics\new.png", imports[0].Path);
        Assert.Single(visible);
    }

    [Fact]
    public void ReconcileUpgradesOldAnonymousImportsFromTheirNames()
    {
        var records = new[]
        {
            new Db.Snapshot(1, @"C:\Pics\Harry Potter\Harry Potter - S01E01 - 2026-12-27 - 0h14m11s.jpg",
                null, null, null, null, null, null, null, null, null, 100, 1920, 1080, false),
            new Db.Snapshot(2, @"C:\Pics\mpv-shot0005.jpg",
                null, null, null, null, null, null, null, null, null, 100, 1920, 1080, false),
            M(3, "Severance", season: 2, episode: 4, pos: 100), // a real capture: untouched
        };
        var (_, _, upgrades) = SnapshotGalleryLogic.Reconcile(records,
            Array.Empty<(string, long)>(), imageExists: _ => true);
        var upgrade = Assert.Single(upgrades);
        Assert.Equal(1, upgrade.Id);
        Assert.Equal("Harry Potter", upgrade.Parsed.Title);
        Assert.Equal(851, upgrade.Parsed.PositionSec);
    }

    [Fact]
    public void LibraryMatchAttachesOnlyOneConfidentFile()
    {
        MediaItem Ep(string path, string title = "Harry Potter", int s = 1, int e = 1) =>
            new() { Path = path, Kind = "show", Title = title, Season = s, Episode = e };
        var parsed = new ParsedSnapshotName("Harry Potter", null, 1, 1, 851, null);
        var library = new[] { Ep(@"C:\Shows\HP.S01E01.mkv"), Ep(@"C:\Shows\HP.S01E02.mkv", e: 2) };

        var match = SnapshotGalleryLogic.MatchLibrary(parsed, library, fileExists: _ => true);
        Assert.Equal(SnapshotGalleryLogic.LibraryMatchStatus.Matched, match.Status);
        Assert.Equal(@"C:\Shows\HP.S01E01.mkv", match.Item!.Path);

        // Two copies of the same episode: ambiguous, never guessed.
        var dup = library.Append(Ep(@"D:\Backup\HP.S01E01.mkv")).ToArray();
        Assert.Equal(SnapshotGalleryLogic.LibraryMatchStatus.Ambiguous,
            SnapshotGalleryLogic.MatchLibrary(parsed, dup, fileExists: _ => true).Status);

        // Not in the library, locked, missing on disk, and no scene time in the name.
        Assert.Equal(SnapshotGalleryLogic.LibraryMatchStatus.NoMatch,
            SnapshotGalleryLogic.MatchLibrary(parsed, Array.Empty<MediaItem>(), fileExists: _ => true).Status);
        Assert.Equal(SnapshotGalleryLogic.LibraryMatchStatus.Locked,
            SnapshotGalleryLogic.MatchLibrary(parsed, library, isLocked: _ => true, fileExists: _ => true).Status);
        Assert.Equal(SnapshotGalleryLogic.LibraryMatchStatus.NoMatch,
            SnapshotGalleryLogic.MatchLibrary(parsed, library, fileExists: _ => false).Status);
        Assert.Equal(SnapshotGalleryLogic.LibraryMatchStatus.NoScene,
            SnapshotGalleryLogic.MatchLibrary(parsed with { PositionSec = null }, library, fileExists: _ => true).Status);

        // A film matches on title and year; the wrong year is a different film.
        var film = new ParsedSnapshotName("Dune Part Two", 2024, null, null, 5050, null);
        var films = new[]
        {
            new MediaItem { Path = @"C:\Films\Dune2.mkv", Kind = "movie", Title = "Dune: Part Two", FileTitle = "Dune Part Two", Year = 2024 },
            new MediaItem { Path = @"C:\Films\Dune1984.mkv", Kind = "movie", Title = "Dune Part Two", Year = 1984 },
        };
        var filmMatch = SnapshotGalleryLogic.MatchLibrary(film, films, fileExists: _ => true);
        Assert.Equal(SnapshotGalleryLogic.LibraryMatchStatus.Matched, filmMatch.Status);
        Assert.Equal(@"C:\Films\Dune2.mkv", filmMatch.Item!.Path);

        // Attachments: only rows with a known scene and no file yet.
        var rows = new[]
        {
            new Db.Snapshot(1, @"C:\Pics\a.jpg", null, "Harry Potter", "show", null, 1, 1, 851, null, null, 100, 1920, 1080, false),
            new Db.Snapshot(2, @"C:\Pics\b.jpg", @"C:\Shows\HP.S01E01.mkv", "Harry Potter", "show", null, 1, 1, 851, null, null, 100, 1920, 1080, false),
            new Db.Snapshot(3, @"C:\Pics\mpv-shot0005.jpg", null, null, null, null, null, null, null, null, null, 100, 1920, 1080, false),
        };
        var attachments = SnapshotGalleryLogic.LibraryAttachments(rows, library, fileExists: _ => true);
        Assert.Equal(new[] { (1L, @"C:\Shows\HP.S01E01.mkv") }, attachments);
    }

    [Fact]
    public void NamingWarningOnlyWhenNamesDoNotDescribeThemselves()
    {
        // The recommended style, and every scene-time format that keeps the scene: no warning.
        Assert.Null(SnapshotNaming.NamingWarning(
            SnapshotNaming.StyleTitleTime, null, SnapshotNaming.TimeDateLetters));
        Assert.Null(SnapshotNaming.NamingWarning(
            SnapshotNaming.StyleTitleTime, null, SnapshotNaming.TimeDash));
        Assert.Null(SnapshotNaming.NamingWarning(
            SnapshotNaming.StyleCustom, "{title} - {season}{episode} - {time}", SnapshotNaming.TimeLetters));

        // Numbered, title-date, file-time and no-time names lose something; the warning says what.
        var numbered = SnapshotNaming.NamingWarning(
            SnapshotNaming.StyleNumbered, null, SnapshotNaming.TimeDateLetters);
        Assert.Contains("the title", numbered);
        Assert.Contains("the season and episode", numbered);
        Assert.Contains("the scene time", numbered);
        Assert.Contains("Play from here", numbered);
        Assert.Contains("the scene time", SnapshotNaming.NamingWarning(
            SnapshotNaming.StyleTitleDate, null, SnapshotNaming.TimeDateLetters));
        Assert.Contains("the scene time", SnapshotNaming.NamingWarning(
            SnapshotNaming.StyleTitleTime, null, SnapshotNaming.TimeNone));
        Assert.Contains("the title", SnapshotNaming.NamingWarning(
            SnapshotNaming.StyleFileTime, null, SnapshotNaming.TimeDateLetters));
        // A custom template without the episode or the time warns; adding them clears it.
        Assert.Contains("the season and episode", SnapshotNaming.NamingWarning(
            SnapshotNaming.StyleCustom, "{title} - {time}", SnapshotNaming.TimeLetters));
        Assert.Contains("the scene time", SnapshotNaming.NamingWarning(
            SnapshotNaming.StyleCustom, "{title} - {season}{episode}", SnapshotNaming.TimeLetters));
    }

    [Fact]
    public void CountLineReadsNaturally()
    {
        Assert.Equal("No moments yet", SnapshotGalleryLogic.CountLine(Array.Empty<Db.Snapshot>()));
        Assert.Equal("1 moment from 1 title", SnapshotGalleryLogic.CountLine(new[] { M(1, "A") }));
        Assert.Equal("3 moments from 2 titles",
            SnapshotGalleryLogic.CountLine(new[] { M(1, "A"), M(2, "A"), M(3, "B") }));
    }
}

public class SnapshotImageInfoTests
{
    [Fact]
    public void ReadsPngJpegAndWebpHeaders()
    {
        var png = new byte[24];
        png[0] = 0x89; png[1] = (byte)'P'; png[2] = (byte)'N'; png[3] = (byte)'G';
        png[18] = 0x07; png[19] = 0x80; // 1920
        png[22] = 0x04; png[23] = 0x38; // 1080
        Assert.Equal((1920, 1080), SnapshotImageInfo.SizeOf(png));

        var webp = new byte[30];
        "RIFF"u8.CopyTo(webp); "WEBP"u8.CopyTo(webp.AsSpan(8)); "VP8X"u8.CopyTo(webp.AsSpan(12));
        webp[24] = 0x7F; webp[25] = 0x07; // 1919 + 1
        webp[27] = 0x37; webp[28] = 0x04; // 1079 + 1
        Assert.Equal((1920, 1080), SnapshotImageInfo.SizeOf(webp));

        var jpg = new byte[] { 0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x11, 0x08, 0x04, 0x38, 0x07, 0x80, 0x03 };
        Assert.Equal((1920, 1080), SnapshotImageInfo.SizeOf(jpg));
        Assert.Null(SnapshotImageInfo.SizeOf(new byte[] { 1, 2, 3 }));
    }
}
