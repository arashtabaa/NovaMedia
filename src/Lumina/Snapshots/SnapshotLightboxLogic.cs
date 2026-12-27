using System.IO;

namespace Lumina.Snapshots;

/// <summary>
/// Pure math and text for the snapshot large view: zoom toward the cursor, pan clamping,
/// and which lines the info row carries. Tested without a window.
/// </summary>
public static class SnapshotLightboxLogic
{
    public const double MinScale = 1;
    public const double MaxScale = 6;

    /// <summary>Zoom state: scale over the fitted size, plus pan offset in pixels from centre.</summary>
    public readonly record struct Zoom(double Scale, double X, double Y)
    {
        public static Zoom Fit => new(1, 0, 0);
        public bool IsFit => Scale <= MinScale + 0.001;
    }

    public static double ClampScale(double scale) => Math.Clamp(scale, MinScale, MaxScale);

    /// <summary>
    /// Zoom by a factor keeping the picture point under the cursor under the cursor.
    /// Cursor and offsets are measured from the centre of the stage; fit size is the picture
    /// at scale 1, view size is the stage the picture may not leave.
    /// </summary>
    public static Zoom ZoomAt(Zoom z, double factor, double cursorX, double cursorY,
        double fitW, double fitH, double viewW, double viewH)
    {
        double scale = ClampScale(z.Scale * factor);
        if (scale <= MinScale + 0.001) return Zoom.Fit;
        double ratio = scale / z.Scale;
        double x = cursorX - (cursorX - z.X) * ratio;
        double y = cursorY - (cursorY - z.Y) * ratio;
        return ClampPan(new Zoom(scale, x, y), fitW, fitH, viewW, viewH);
    }

    /// <summary>Pan, clamped so the picture never slides past the stage edge; a fitted picture cannot pan.</summary>
    public static Zoom ClampPan(Zoom z, double fitW, double fitH, double viewW, double viewH)
    {
        if (z.IsFit) return Zoom.Fit;
        double maxX = Math.Max(0, (fitW * z.Scale - viewW) / 2);
        double maxY = Math.Max(0, (fitH * z.Scale - viewH) / 2);
        return z with { X = Math.Clamp(z.X, -maxX, maxX), Y = Math.Clamp(z.Y, -maxY, maxY) };
    }

    /// <summary>The scale at which one image pixel is one screen pixel, for the double-click toggle.</summary>
    public static double ActualScale(double naturalWidth, double fitWidth) =>
        naturalWidth > 0 && fitWidth > 0 ? ClampScale(naturalWidth / fitWidth) : 2;

    /// <summary>The overlay headline: the title, or the file name for an imported picture.</summary>
    public static string OverlayTitle(string? title, string imagePath) =>
        string.IsNullOrWhiteSpace(title)
            ? Path.GetFileNameWithoutExtension(imagePath)
            : title.Trim();

    /// <summary>The quiet line under the title: episode or year, scene time, date, file name, empties dropped.</summary>
    public static string OverlayMeta(params string?[] parts) =>
        string.Join("  ·  ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));

    /// <summary>
    /// Width of the info row under the photo: the photo's width, but never so narrow that the
    /// buttons crush the title on a portrait picture, and never wider than the room available.
    /// </summary>
    public static double InfoWidth(double photoWidth, double availableWidth)
    {
        if (availableWidth <= 0) return Math.Max(0, photoWidth);
        return Math.Min(Math.Max(photoWidth, Math.Min(520, availableWidth)), availableWidth);
    }

    /// <summary>The honest note when Play from here cannot work, or null when it can. A moment
    /// that knows its scene but has no file (a stream, or a name read back on import) says so;
    /// an anonymous import knows neither.</summary>
    public static string? OverlayNote(bool canReturn, bool sourceGone, bool isStream = false,
        SnapshotGalleryLogic.LibraryMatchStatus? match = null) =>
        sourceGone
            ? "The video this moment came from has moved or been deleted. Locate it once and Play from here works again."
            : canReturn
                ? null
                : match == SnapshotGalleryLogic.LibraryMatchStatus.Ambiguous
                    ? "This moment knows its title, episode and scene from its file name, but more than one file in your library matches, so Nova Media did not guess which one it came from. Play from here stays off rather than opening the wrong file."
                    : match == SnapshotGalleryLogic.LibraryMatchStatus.NoMatch
                        ? "This moment knows its title, episode and scene from its file name, but no matching file is in your library yet. Add it to the library and Play from here will work by itself."
                        : match == SnapshotGalleryLogic.LibraryMatchStatus.Locked
                            ? "This moment matches a file in a locked folder. Unlock that folder and Play from here will work."
                            : isStream
                                ? "This moment knows its scene, shown above, but the file it came from is not recorded, so there is nowhere to go back to. Snapshots taken here record their file and get Play from here."
                                : "This picture was already in the snapshot folder (taken before the gallery, or by another copy of the app), so its scene is unknown and there is nowhere to go back to. Snapshots taken here record their scene and get Play from here.";
}
