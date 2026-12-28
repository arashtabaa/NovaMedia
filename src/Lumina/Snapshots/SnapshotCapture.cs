using System.Globalization;
using System.IO;
using Lumina.Settings;

namespace Lumina.Snapshots;

/// <summary>The capture choices from Settings, Snapshots, resolved once per snapshot so changes apply at once.</summary>
public sealed record SnapshotCaptureSettings(
    string Folder, string Format, int Quality, bool WebpLossless, int PngCompression,
    string NamingStyle, string? Template, string TimeFormat = SnapshotNaming.TimeDateLetters,
    string Organize = "per-title")
{
    /// <summary>Where snapshots go when the folder setting is empty.</summary>
    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Nova Media");

    public string Extension => SnapshotNaming.ExtensionFor(Format);

    public static SnapshotCaptureSettings FromSettings()
    {
        var folder = AppSettings.Get("snapshots.folder").Trim();
        return new SnapshotCaptureSettings(
            folder.Length > 0 ? folder : DefaultFolder,
            OneOf(AppSettings.Get("snapshots.format"), "png", "png", "jpg", "webp"),
            Math.Clamp((int)Math.Round(AppSettings.Num("snapshots.quality")), 40, 100),
            AppSettings.Bool("snapshots.webpLossless"),
            Math.Clamp((int)Math.Round(AppSettings.Num("snapshots.pngCompression")), 0, 9),
            OneOf(AppSettings.Get("snapshots.naming"), SnapshotNaming.StyleTitleTime,
                SnapshotNaming.StyleTitleTime, SnapshotNaming.StyleTitleDate, SnapshotNaming.StyleFileTime,
                SnapshotNaming.StyleNumbered, SnapshotNaming.StyleCustom),
            AppSettings.Get("snapshots.template"),
            OneOf(AppSettings.Get("snapshots.timeFormat"), SnapshotNaming.TimeDateLetters,
                SnapshotNaming.TimeDateLetters, SnapshotNaming.TimeDash, SnapshotNaming.TimeLetters,
                SnapshotNaming.TimeDots, SnapshotNaming.TimeMinutes, SnapshotNaming.TimeDate, SnapshotNaming.TimeNone),
            OneOf(AppSettings.Get("snapshots.organize"), "per-title", "per-title", "per-title-season", "flat"));

        static string OneOf(string value, string fallback, params string[] allowed) =>
            allowed.Contains(value.Trim().ToLowerInvariant()) ? value.Trim().ToLowerInvariant() : fallback;
    }

    /// <summary>
    /// The mpv options that make the next screenshot match these settings. Applied at capture time, so a
    /// quality or format change in Settings needs no restart. PNG has no quality option on purpose: it is
    /// lossless, only its compression (file size against capture speed) can change.
    /// </summary>
    public IReadOnlyList<(string Name, string Value)> MpvOptions(string folder) => new[]
    {
        ("screenshot-directory", folder),
        ("screenshot-format", Format),
        ("screenshot-jpeg-quality", Quality.ToString(CultureInfo.InvariantCulture)),
        ("screenshot-webp-quality", Quality.ToString(CultureInfo.InvariantCulture)),
        ("screenshot-webp-lossless", WebpLossless ? "yes" : "no"),
        ("screenshot-png-compression", PngCompression.ToString(CultureInfo.InvariantCulture)),
    };
}

/// <summary>Where a snapshot came from. SourcePath is null for a stream: its address is never stored.</summary>
public sealed record SnapshotSource(
    string? SourcePath, string? Title, string? Kind, int? Year, int? Season, int? Episode,
    double PositionSec, double? DurationSec, string? Dialogue);

public sealed record SnapshotCaptureResult(bool Ok, string? ImagePath, string Message, bool UsedFallbackFolder);

/// <summary>
/// Taking a snapshot must not break. The layers, in order: write the exact named file with
/// screenshot-to-file; if that produces nothing, mpv's plain screenshot into the same folder, then find
/// the file it wrote; if the chosen folder cannot be written, Pictures\Nova Media instead, said out loud.
/// A snapshot counts as saved only when a real non-empty file exists. The mpv calls arrive as delegates
/// so the whole ladder is testable without a player.
/// </summary>
public static class SnapshotCapture
{
    static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".webp" };

    public static bool IsImageFile(string path) =>
        ImageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates the folder and proves it can be written. False means: use somewhere else.</summary>
    public static bool TryEnsureWritable(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var probe = Path.Combine(folder, ".nova-media-write-test-" + Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(probe, new byte[] { 1 });
            File.Delete(probe);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    static bool RealFile(string path)
    {
        try { return new FileInfo(path) is { Exists: true, Length: > 0 }; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    static bool WaitForFile(string path, int tries = 40)
    {
        for (int i = 0; i < tries; i++)
        {
            if (RealFile(path)) return true;
            Thread.Sleep(50);
        }
        return RealFile(path);
    }

    static HashSet<string> ImagesIn(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder).Where(IsImageFile)
                .Select(p => Path.GetFullPath(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return new HashSet<string>(); }
    }

    /// <summary>The newest image in the folder that was not there before, or null. How the plain-screenshot fallback is found.</summary>
    public static string? NewestNewImage(string folder, IReadOnlySet<string> before)
    {
        try
        {
            return Directory.EnumerateFiles(folder).Where(IsImageFile)
                .Select(p => new FileInfo(p))
                .Where(f => f.Length > 0 && !before.Contains(f.FullName))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault()?.FullName;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    public static SnapshotCaptureResult Capture(
        Action<string[]> command, Action<string, string> setOption,
        SnapshotCaptureSettings settings, SnapshotSource source, DateTime takenAt,
        string? defaultFolder = null)
    {
        defaultFolder ??= SnapshotCaptureSettings.DefaultFolder;
        // Folder per title (or per title and season) under the chosen folder. Every step down this
        // ladder still saves the picture: subfolder, then the base folder, then Pictures\Nova Media.
        var wanted = SnapshotNaming.FolderFor(settings.Folder, settings.Organize,
            source.Title, source.Year, source.Season);
        var folder = wanted;
        bool fellBack = false;
        if (!TryEnsureWritable(folder))
        {
            fellBack = true;
            folder = settings.Folder;
            if (!TryEnsureWritable(folder))
            {
                var wantedDefault = SnapshotNaming.FolderFor(defaultFolder, settings.Organize,
                    source.Title, source.Year, source.Season);
                if (TryEnsureWritable(wantedDefault)) folder = wantedDefault;
                else if (!string.Equals(settings.Folder, defaultFolder, StringComparison.OrdinalIgnoreCase)
                         && TryEnsureWritable(defaultFolder)) folder = defaultFolder;
                else return PlainScreenshotOnly(command, setOption, settings, source, takenAt, settings.Folder, defaultFolder);
            }
        }

        foreach (var (name, value) in settings.MpvOptions(folder))
        {
            try { setOption(name, value); }
            catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { /* an option mpv refuses must not stop the picture */ }
        }

        var info = new SnapshotMomentInfo(source.Title, source.Year, source.Season, source.Episode,
            source.PositionSec, source.Dialogue, source.SourcePath, takenAt);
        int nextNumber = SnapshotNaming.NextNumber(ImagesIn(folder).Select(Path.GetFileName)!);
        var baseName = SnapshotNaming.BuildBaseName(settings.NamingStyle, settings.Template, info, nextNumber, settings.TimeFormat);
        var target = SnapshotNaming.UniquePath(folder, baseName, settings.Extension);

        var before = ImagesIn(folder);
        try { command(new[] { "screenshot-to-file", target, "subtitles" }); }
        catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { /* fall through to plain screenshot */ }

        if (WaitForFile(target))
            return Saved(target, fellBack);

        // The exact file did not appear (a name mpv disliked, a full disk mid-write, a partial empty file).
        try { if (File.Exists(target) && new FileInfo(target).Length == 0) File.Delete(target); } catch (IOException) { }
        try { command(new[] { "screenshot" }); }
        catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { }
        if (WaitForNewImage(folder, before) is { } found)
            return Saved(RenameToMomentName(found, target), fellBack);

        return new SnapshotCaptureResult(false, null,
            "Snapshot could not be saved. Check the snapshot folder in Settings.", fellBack);
    }

    /// <summary>Neither folder can be written: still try mpv's own screenshot, which may have somewhere of its own to go.</summary>
    static SnapshotCaptureResult PlainScreenshotOnly(
        Action<string[]> command, Action<string, string> setOption,
        SnapshotCaptureSettings settings, SnapshotSource source, DateTime takenAt, string folder, string defaultFolder)
    {
        var before = ImagesIn(folder);
        var beforeDefault = ImagesIn(defaultFolder);
        foreach (var (name, value) in settings.MpvOptions(folder))
        {
            try { setOption(name, value); }
            catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { }
        }
        try { command(new[] { "screenshot" }); }
        catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { }
        if (WaitForNewImage(folder, before) is { } found) return Saved(RenameFound(found, settings, source, takenAt, before.Count), false);
        if (WaitForNewImage(defaultFolder, beforeDefault) is { } foundDefault) return Saved(RenameFound(foundDefault, settings, source, takenAt, beforeDefault.Count), true);
        return new SnapshotCaptureResult(false, null,
            "Snapshot could not be saved. The snapshot folder is not writable; check Settings, Snapshots.", false);
    }

    static string? WaitForNewImage(string folder, IReadOnlySet<string> before, int tries = 40)
    {
        for (int i = 0; i < tries; i++)
        {
            if (NewestNewImage(folder, before) is { } found) return found;
            Thread.Sleep(50);
        }
        return NewestNewImage(folder, before);
    }

    /// <summary>
    /// The plain-screenshot fallback writes an mpv-shotNNNN name. Rename it to the moment name the exact
    /// write would have used, so a snapshot taken in the app never looks like an anonymous import.
    /// A rename that fails keeps the found file: the picture matters more than its name.
    /// </summary>
    static string RenameToMomentName(string found, string target)
    {
        try
        {
            if (string.Equals(found, target, StringComparison.OrdinalIgnoreCase)) return found;
            var dest = File.Exists(target)
                ? SnapshotNaming.UniquePath(Path.GetDirectoryName(target)!, Path.GetFileNameWithoutExtension(target), Path.GetExtension(target))
                : target;
            File.Move(found, dest);
            return dest;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return found; }
    }

    static string RenameFound(string found, SnapshotCaptureSettings settings, SnapshotSource source, DateTime takenAt, int imagesBefore)
    {
        var info = new SnapshotMomentInfo(source.Title, source.Year, source.Season, source.Episode,
            source.PositionSec, source.Dialogue, source.SourcePath, takenAt);
        var folder = Path.GetDirectoryName(found)!;
        var baseName = SnapshotNaming.BuildBaseName(settings.NamingStyle, settings.Template, info,
            SnapshotNaming.NextNumber(ImagesIn(folder).Select(Path.GetFileName)!), settings.TimeFormat);
        var target = SnapshotNaming.UniquePath(folder, baseName, Path.GetExtension(found));
        return RenameToMomentName(found, target);
    }

    static SnapshotCaptureResult Saved(string path, bool fellBack) => new(true, path,
        fellBack
            ? $"Snapshot saved: {Path.GetFileName(path)} (the chosen folder was not writable, so it went to {Path.GetDirectoryName(path)})"
            : $"Snapshot saved: {Path.GetFileName(path)}",
        fellBack);
}

/// <summary>Picture size from the file header alone, so recording a moment never decodes the whole frame.</summary>
public static class SnapshotImageInfo
{
    public static (int Width, int Height)? SizeOf(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var head = new byte[64 * 1024];
            int read = fs.Read(head, 0, head.Length);
            return SizeOf(head.AsSpan(0, read));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    public static (int Width, int Height)? SizeOf(ReadOnlySpan<byte> b)
    {
        // PNG: IHDR width and height, big-endian at 16 and 20.
        if (b.Length >= 24 && b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G')
            return (Be32(b, 16), Be32(b, 20));
        // WebP: RIFF....WEBP then a VP8 / VP8L / VP8X chunk.
        if (b.Length >= 30 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' &&
            b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P')
        {
            var chunk = System.Text.Encoding.ASCII.GetString(b.Slice(12, 4));
            if (chunk == "VP8X" && b.Length >= 30)
                return (Le24(b, 24) + 1, Le24(b, 27) + 1);
            if (chunk == "VP8L" && b.Length >= 25)
            {
                int bits = b[21] | (b[22] << 8) | (b[23] << 16) | (b[24] << 24);
                return ((bits & 0x3FFF) + 1, ((bits >> 14) & 0x3FFF) + 1);
            }
            if (chunk == "VP8 " && b.Length >= 30)
                return (Le16(b, 26) & 0x3FFF, Le16(b, 28) & 0x3FFF);
            return null;
        }
        // JPEG: walk the segments to a start-of-frame marker.
        if (b.Length >= 4 && b[0] == 0xFF && b[1] == 0xD8)
        {
            int i = 2;
            while (i + 9 < b.Length)
            {
                if (b[i] != 0xFF) { i++; continue; }
                byte marker = b[i + 1];
                if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                    return (Be16(b, i + 7), Be16(b, i + 5));
                int len = Be16(b, i + 2);
                if (len < 2) return null;
                i += 2 + len;
            }
        }
        return null;
    }

    static int Be32(ReadOnlySpan<byte> b, int at) => (b[at] << 24) | (b[at + 1] << 16) | (b[at + 2] << 8) | b[at + 3];
    static int Be16(ReadOnlySpan<byte> b, int at) => (b[at] << 8) | b[at + 1];
    static int Le16(ReadOnlySpan<byte> b, int at) => b[at] | (b[at + 1] << 8);
    static int Le24(ReadOnlySpan<byte> b, int at) => b[at] | (b[at + 1] << 8) | (b[at + 2] << 16);
}
