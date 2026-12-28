using Lumina.Snapshots;
using Xunit;

namespace Lumina.Tests;

public class SnapshotLightboxTests
{
    [Fact]
    public void ZoomKeepsThePointUnderTheCursor()
    {
        // Fit picture 800x450 in a 1000x600 stage, cursor right of centre, zoom in twice.
        var z = SnapshotLightboxLogic.ZoomAt(SnapshotLightboxLogic.Zoom.Fit, 2, 200, 0, 800, 450, 1000, 600);
        Assert.Equal(2, z.Scale);
        // The point that was under the cursor (200 from centre at scale 1) sits at 400 when doubled,
        // so the offset pulls it back to 200.
        Assert.Equal(-200, z.X);
        Assert.Equal(0, z.Y);
    }

    [Fact]
    public void ZoomOutToFitResetsPan()
    {
        var zoomed = new SnapshotLightboxLogic.Zoom(1.2, 40, -30);
        var z = SnapshotLightboxLogic.ZoomAt(zoomed, 0.5, 100, 50, 800, 450, 1000, 600);
        Assert.True(z.IsFit);
        Assert.Equal(0, z.X);
        Assert.Equal(0, z.Y);
    }

    [Fact]
    public void ZoomClampsAtBothEnds()
    {
        var big = SnapshotLightboxLogic.ZoomAt(SnapshotLightboxLogic.Zoom.Fit, 100, 0, 0, 800, 450, 1000, 600);
        Assert.Equal(SnapshotLightboxLogic.MaxScale, big.Scale);
        var small = SnapshotLightboxLogic.ZoomAt(big, 0.0001, 0, 0, 800, 450, 1000, 600);
        Assert.True(small.IsFit);
    }

    [Fact]
    public void PanCannotLeaveTheStage()
    {
        // 800 wide at scale 2 is 1600 in a 1000 stage: at most 300 either way.
        var z = SnapshotLightboxLogic.ClampPan(new SnapshotLightboxLogic.Zoom(2, 9999, -9999), 800, 450, 1000, 600);
        Assert.Equal(300, z.X);
        Assert.Equal(-150, z.Y);
        // A fitted picture cannot pan at all.
        var fit = SnapshotLightboxLogic.ClampPan(new SnapshotLightboxLogic.Zoom(1, 50, 50), 800, 450, 1000, 600);
        Assert.Equal(SnapshotLightboxLogic.Zoom.Fit, fit);
    }

    [Fact]
    public void ActualScaleIsOneToOne()
    {
        Assert.Equal(2.4, SnapshotLightboxLogic.ActualScale(1920, 800), 3);
        Assert.Equal(1, SnapshotLightboxLogic.ActualScale(640, 800));
        Assert.Equal(2, SnapshotLightboxLogic.ActualScale(0, 800));
    }

    [Fact]
    public void OverlayText()
    {
        Assert.Equal("Dune Part Two", SnapshotLightboxLogic.OverlayTitle(" Dune Part Two ", @"C:\P\mpv-shot0002.jpg"));
        Assert.Equal("mpv-shot0002", SnapshotLightboxLogic.OverlayTitle(null, @"C:\P\mpv-shot0002.jpg"));
        Assert.Equal("S02E04  ·  Scene 41:02", SnapshotLightboxLogic.OverlayMeta("S02E04", "", null, "Scene 41:02"));
        Assert.Null(SnapshotLightboxLogic.OverlayNote(canReturn: true, sourceGone: false));
        Assert.Contains("already in the snapshot folder",
            SnapshotLightboxLogic.OverlayNote(canReturn: false, sourceGone: false));
        Assert.Contains("moved or been deleted",
            SnapshotLightboxLogic.OverlayNote(canReturn: true, sourceGone: true));
        // A moment that knows its scene but not its file (stream, or a name read back on
        // import) is not an anonymous import with an unknown scene.
        Assert.Contains("knows its scene",
            SnapshotLightboxLogic.OverlayNote(canReturn: false, sourceGone: false, isStream: true));
    }

    [Fact]
    public void InfoRowWidthClampsForPortraitPhotos()
    {
        // Landscape: exactly the photo's width.
        Assert.Equal(900, SnapshotLightboxLogic.InfoWidth(900, 1000));
        // Portrait: wider than the photo so the buttons do not crush the title.
        Assert.Equal(520, SnapshotLightboxLogic.InfoWidth(300, 1000));
        // Never wider than the room available, however narrow the window.
        Assert.Equal(400, SnapshotLightboxLogic.InfoWidth(300, 400));
        Assert.Equal(400, SnapshotLightboxLogic.InfoWidth(900, 400));
    }
}
