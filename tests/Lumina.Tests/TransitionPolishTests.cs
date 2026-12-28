using System.IO;
using Xunit;

namespace Lumina.Tests;

/// <summary>Transition surfaces must all be the theme page colour: a pure black or white gap
/// between page and video reads as a flash. A WPF cover cannot paint over the mpv HWND
/// (airspace), so no cover layer may exist; Back reveals the already laid out page directly.</summary>
public class TransitionPolishTests
{
    static string RepoFile(params string[] parts)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "Lumina.sln")))
                return File.ReadAllText(Path.Combine(new[] { d.FullName }.Concat(parts).ToArray()));
        throw new InvalidOperationException("repo not found");
    }

    [Fact]
    public void StageAndHostsUseThemeBackgroundNotBlack()
    {
        var xaml = RepoFile("src", "Lumina", "MainWindow.xaml");
        Assert.DoesNotContain("Background=\"Black\"", xaml);
        Assert.Contains("x:Name=\"Stage\"", xaml);
        Assert.Contains("Lumina.Brush.Bg", xaml);
    }

    [Fact]
    public void NoTransitionCoverLayerExists()
    {
        Assert.DoesNotContain("TransitionCover", RepoFile("src", "Lumina", "MainWindow.xaml"));
        Assert.DoesNotContain("TransitionCover", RepoFile("src", "Lumina", "MainWindow.xaml.cs"));
    }

    [Fact]
    public void MpvHostErasesWithThemeBackground()
    {
        var host = RepoFile("src", "Lumina", "Player", "MpvHost.cs");
        Assert.Contains("ThemeManager.CurrentBackground", host);
        Assert.Contains("WM_ERASEBKGND", host);
        Assert.DoesNotContain("CreateSolidBrush(0)", host);
    }

    [Fact]
    public void MpvBackgroundColorIsThemeBackground()
    {
        var main = RepoFile("src", "Lumina", "MainWindow.xaml.cs");
        Assert.Contains("background-color", main);
        Assert.Contains("CurrentBackgroundHex", main);
        Assert.DoesNotContain("\"#000000\"", main);
    }

    [Fact]
    public void ShippedDarkBackgroundIsNotPureBlack()
    {
        var palette = RepoFile("src", "Lumina", "Theme", "Palette.g.cs");
        Assert.Contains("[\"bg\"] = \"13151B\"", palette);
    }
}
