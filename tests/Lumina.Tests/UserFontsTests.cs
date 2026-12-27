using System.Globalization;
using System.IO;
using Lumina.Subtitles;
using Xunit;

namespace Lumina.Tests;

public class UserFontsLogicTests
{
    [Theory]
    [InlineData("Vazirmatn.ttf", true)]
    [InlineData("Vazirmatn.OTF", true)]
    [InlineData("collection.ttc", true)]
    [InlineData("font.woff2", false)]
    [InlineData("font.zip", false)]
    [InlineData("font", false)]
    public void OnlyRealFontFilesAreAccepted(string path, bool ok) =>
        Assert.Equal(ok, UserFonts.IsSupportedFile(path));

    [Fact]
    public void DuplicateFileNamesAreNumberedNeverOverwritten()
    {
        Assert.Equal("Vazirmatn.ttf",
            UserFonts.DestinationFileName(Array.Empty<string>(), "Vazirmatn.ttf"));
        Assert.Equal("Vazirmatn (2).ttf",
            UserFonts.DestinationFileName(new[] { "Vazirmatn.ttf" }, "Vazirmatn.ttf"));
        Assert.Equal("Vazirmatn (3).ttf",
            UserFonts.DestinationFileName(new[] { "vazirmatn.ttf", "Vazirmatn (2).ttf" }, "Vazirmatn.ttf"));
    }

    [Fact]
    public void TheEnglishFamilyNameWins()
    {
        var names = new Dictionary<CultureInfo, string>
        {
            [CultureInfo.GetCultureInfo("fa-IR")] = "وزیرمتن",
            [CultureInfo.GetCultureInfo("en-US")] = "Vazirmatn",
        };
        Assert.Equal("Vazirmatn", UserFonts.PickFamilyName(names));
        Assert.Equal("وزیرمتن", UserFonts.PickFamilyName(
            new Dictionary<CultureInfo, string> { [CultureInfo.GetCultureInfo("fa-IR")] = "وزیرمتن" }));
        Assert.Null(UserFonts.PickFamilyName(new Dictionary<CultureInfo, string>()));
    }

    [Fact]
    public void RemovingTheFontInUseFallsBackToTheDefault()
    {
        Assert.Equal("Segoe UI Semibold",
            UserFonts.FallbackAfterRemoval("Vazirmatn", "vazirmatn", "Segoe UI Semibold"));
        Assert.Equal("Arial",
            UserFonts.FallbackAfterRemoval("Arial", "Vazirmatn", "Segoe UI Semibold"));
    }

    [Fact]
    public void AddedFontsLeadInTheirOwnSectionAndShadowInstalledNames()
    {
        var installed = new[]
        {
            new FontChoice("Vazirmatn", PersianCapable: true),
            new FontChoice("Arial", PersianCapable: false),
        };
        var uploaded = new[] { new FontChoice("Vazirmatn", PersianCapable: true, Uploaded: true, FileName: "Vazirmatn.ttf") };
        var list = FontCatalog.WithCurrent(installed, "Vazirmatn", uploaded);
        Assert.Equal(new[] { "Vazirmatn", "Arial" }, list.Select(f => f.Name));
        Assert.True(list[0].Uploaded);
        Assert.Equal("Added fonts", list[0].Section);
        Assert.Equal("Installed fonts", list[1].Section);
        Assert.False(list[0].Custom);   // an added current font is known, not custom
    }
}

[Collection("db")]
public class UserFontsImportTests : IDisposable
{
    readonly string _folder = Path.Combine(Path.GetTempPath(), "lumina-fonts-" + Guid.NewGuid().ToString("N"));
    readonly string? _old = Environment.GetEnvironmentVariable("LUMINA_FONTS");

    public UserFontsImportTests() => Environment.SetEnvironmentVariable("LUMINA_FONTS", _folder);
    public void Dispose()
    {
        Environment.SetEnvironmentVariable("LUMINA_FONTS", _old);
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    static string InterFont()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, "src", "Lumina", "Assets", "Fonts", "Inter-Regular.ttf");
            if (File.Exists(p)) return p;
        }
        throw new FileNotFoundException("Inter-Regular.ttf not found above " + AppContext.BaseDirectory);
    }

    [Fact]
    public void ImportCopiesTheFileAndReadsTheRealFamilyName()
    {
        var added = UserFonts.Import(InterFont());
        Assert.Equal("Inter", added.Name);
        Assert.True(added.Uploaded);
        // The bundled Inter file names are taken, so the copy is numbered rather than shadowing them.
        Assert.Equal("Inter-Regular (2).ttf", added.FileName);
        Assert.True(File.Exists(Path.Combine(_folder, added.FileName!)));
        Assert.Contains(UserFonts.List(), f => f.Name == "Inter" && f.Uploaded);
        Assert.NotNull(UserFonts.PreviewFamilyFor("Inter"));
    }

    [Fact]
    public void ImportingTheSameFileAgainNumbersTheCopyAndListsTheFamilyOnce()
    {
        UserFonts.Import(InterFont());
        var second = UserFonts.Import(InterFont());
        Assert.Equal("Inter-Regular (3).ttf", second.FileName);
        Assert.Single(UserFonts.List(), f => f.Name == "Inter");
    }

    [Fact]
    public void ACorruptFontIsRefusedAndLeavesNothingBehind()
    {
        var bad = Path.Combine(Path.GetTempPath(), "lumina-bad-" + Guid.NewGuid().ToString("N") + ".ttf");
        File.WriteAllText(bad, "this is not a font, whatever the extension says");
        try
        {
            var e = Assert.Throws<UserFontException>(() => UserFonts.Import(bad));
            Assert.Contains("could not be read as a font", e.Message);
            Assert.False(Directory.Exists(_folder) && Directory.EnumerateFiles(_folder).Any());
        }
        finally { File.Delete(bad); }
    }

    [Fact]
    public void ANonFontFileIsRefusedByExtension()
    {
        var e = Assert.Throws<UserFontException>(() => UserFonts.Import("notes.txt"));
        Assert.Contains(".ttf, .otf or .ttc", e.Message);
    }

    [Fact]
    public void RemoveDeletesEveryFileCarryingTheFamily()
    {
        UserFonts.Import(InterFont());
        UserFonts.Import(InterFont());
        Assert.Equal(2, UserFonts.Remove("Inter"));
        Assert.Empty(UserFonts.List());
        Assert.Equal(0, UserFonts.Remove("Inter"));
    }
}
