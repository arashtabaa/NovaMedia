using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Lumina.Snapshots;

/// <summary>What a snapshot knows about the moment it came from, for naming the file.</summary>
public sealed record SnapshotMomentInfo(
    string? Title, int? Year, int? Season, int? Episode,
    double PositionSec, string? Dialogue, string? SourcePath, DateTime TakenAt);

/// <summary>
/// Snapshot file names. The default reads like the moment itself,
/// "Dune Part Two (2024) - 2026-12-27 - 1h24m10s.jpg" or "Severance - S02E04 - 2026-12-27 - 0h41m02s.jpg",
/// instead of mpv's mpv-shot0003. Pure: no disk access except the
/// existence check the caller passes to <see cref="UniquePath"/>.
/// </summary>
public static class SnapshotNaming
{
    public const string StyleTitleTime = "title-time";
    public const string StyleTitleDate = "title-date";
    public const string StyleFileTime = "file-time";
    public const string StyleNumbered = "numbered";
    public const string StyleCustom = "custom";

    public const string TimeDateLetters = "date-letters"; // 2026-12-27 - 1h24m10s, the default
    public const string TimeDash = "hms-dash";       // 01-24-10, sorts in scene order
    public const string TimeLetters = "hms-letters"; // 1h24m10s
    public const string TimeDots = "hms-dots";       // 01.24.10
    public const string TimeMinutes = "minutes";    // 84m10s
    public const string TimeDate = "date-time";     // 2026-12-27 01-24-10
    public const string TimeNone = "none";          // no time; duplicates are numbered

    /// <summary>Windows stops at 255 characters for the whole path; keep the name itself comfortably inside that.</summary>
    public const int MaxBaseLength = 120;

    public static string ExtensionFor(string format) => format.ToLowerInvariant() switch
    {
        "jpg" or "jpeg" => ".jpg",
        "webp" => ".webp",
        _ => ".png",
    };

    /// <summary>
    /// Scene time as it appears in a name. The default carries the capture date and letters form,
    /// 2026-12-27 - 1h24m10s, hours always shown. Colons are impossible in a Windows file name,
    /// so 01:24:10 is never offered.
    /// </summary>
    public static string SceneTime(double sec, string format = TimeDash, DateTime? takenAt = null)
    {
        if (!double.IsFinite(sec) || sec < 0) sec = 0;
        var t = TimeSpan.FromSeconds(Math.Min(sec, 999 * 3600));
        int h = (int)t.TotalHours;
        return format switch
        {
            TimeDateLetters => $"{(takenAt ?? DateTime.Now):yyyy-MM-dd} - {h}h{t.Minutes:00}m{t.Seconds:00}s",
            TimeLetters => h > 0 ? $"{h}h{t.Minutes:00}m{t.Seconds:00}s" : $"{t.Minutes}m{t.Seconds:00}s",
            TimeDots => $"{h:00}.{t.Minutes:00}.{t.Seconds:00}",
            TimeMinutes => $"{(int)t.TotalMinutes}m{t.Seconds:00}s",
            TimeDate => $"{(takenAt ?? DateTime.Now):yyyy-MM-dd} {h:00}-{t.Minutes:00}-{t.Seconds:00}",
            TimeNone => "",
            _ => $"{h:00}-{t.Minutes:00}-{t.Seconds:00}",
        };
    }

    static string TitlePart(SnapshotMomentInfo info)
    {
        var title = string.IsNullOrWhiteSpace(info.Title) ? "Snapshot" : info.Title.Trim();
        if (info.Season is { } s && info.Episode is { } e) return $"{title} - S{s:00}E{e:00}";
        if (info.Season is { } onlySeason) return $"{title} - S{onlySeason:00}";
        if (info.Episode is { } onlyEpisode) return $"{title} - E{onlyEpisode:00}";
        return info.Year is { } y ? $"{title} ({y})" : title;
    }

    /// <summary>The base name (no folder, no extension) for one moment under the chosen style.</summary>
    public static string BuildBaseName(string style, string? template, SnapshotMomentInfo info, int nextNumber = 1, string timeFormat = TimeDateLetters)
    {
        string Join(params string?[] parts) => string.Join(" - ", parts.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim()));
        var raw = style switch
        {
            StyleTitleDate => Join(TitlePart(info), info.TakenAt.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture)),
            StyleFileTime => Join(
                Path.GetFileNameWithoutExtension(info.SourcePath ?? "") is { Length: > 0 } file ? file : TitlePart(info),
                SceneTime(info.PositionSec, timeFormat, info.TakenAt)),
            StyleNumbered => $"Snapshot {Math.Max(1, nextNumber):0000}",
            StyleCustom => ApplyTemplate(template, info, timeFormat),
            _ => Join(TitlePart(info), SceneTime(info.PositionSec, timeFormat, info.TakenAt)),
        };
        var clean = Sanitize(raw, 1000);
        if (clean.Length == 0)
            clean = Join("Snapshot", SceneTime(info.PositionSec, timeFormat, info.TakenAt));
        if (clean.Length <= MaxBaseLength) return clean;
        // A long title or dialogue must not push the scene time off the end: keep the last
        // separator segment (the time or date) whole and shorten what came before it.
        int cut = clean.LastIndexOf(" - ", StringComparison.Ordinal);
        // Date plus time is two segments; keep both when they fit the suffix budget.
        int earlier = cut > 0 ? clean.LastIndexOf(" - ", cut - 1, StringComparison.Ordinal) : -1;
        if (earlier > 0 && clean.Length - earlier <= 42) cut = earlier;
        if (cut > 0 && clean.Length - cut <= 42)
        {
            var suffix = clean[cut..];
            return Sanitize(clean[..cut], MaxBaseLength - suffix.Length) + suffix;
        }
        return Sanitize(clean);
    }

    /// <summary>
    /// Custom template tokens: {title} {year} {season} {episode} {time} {date} {dialogue}.
    /// A token with nothing behind it disappears, and the separators it leaves behind are tidied away.
    /// </summary>
    public static string ApplyTemplate(string? template, SnapshotMomentInfo info, string timeFormat = TimeDateLetters)
    {
        if (string.IsNullOrWhiteSpace(template)) template = "{title} - {time}";
        var dialogue = info.Dialogue?.Trim() ?? "";
        if (dialogue.Length > 60)
        {
            dialogue = dialogue[..60];
            if (char.IsHighSurrogate(dialogue[^1])) dialogue = dialogue[..^1];
            dialogue = dialogue.TrimEnd();
        }
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["title"] = info.Title?.Trim() ?? "",
            ["year"] = info.Year?.ToString(CultureInfo.InvariantCulture) ?? "",
            ["season"] = info.Season is { } se ? $"S{se:00}" : "",
            ["episode"] = info.Episode is { } ep ? $"E{ep:00}" : "",
            ["time"] = SceneTime(info.PositionSec, timeFormat, info.TakenAt),
            ["date"] = info.TakenAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["dialogue"] = dialogue,
        };
        // One pass: a title or dialogue line that itself contains {time} stays literal.
        var s = Regex.Replace(template, @"\{(title|year|season|episode|time|date|dialogue)\}",
            m => values[m.Groups[1].Value], RegexOptions.IgnoreCase);
        // Tidy what empty tokens left: "Title () - ", "Title []" and "Title -  - 01-00-00" read as mistakes.
        s = s.Replace("()", " ").Replace("[]", " ").Replace("{}", " ");
        while (s.Contains("- -")) s = s.Replace("- -", "-");
        while (s.Contains("  ")) s = s.Replace("  ", " ");
        return s.Trim(' ', '-', '_', '.');
    }

    /// <summary>
    /// Makes a name safe for Windows without flattening it: forbidden characters become a space, runs of
    /// spaces collapse, trailing dots and spaces go (Windows strips them silently), reserved device names
    /// get a suffix, and the result is capped so a long dialogue line cannot break the path.
    /// </summary>
    public static string Sanitize(string? name, int maxLength = MaxBaseLength)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (ch < 32 || ch is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*') sb.Append(' ');
            else sb.Append(ch);
        }
        var s = sb.ToString();
        while (s.Contains("  ")) s = s.Replace("  ", " ");
        s = s.Trim().Trim('.', ' ', '-', '_');
        if (s.Length > maxLength)
        {
            s = s[..maxLength];
            if (char.IsHighSurrogate(s[^1])) s = s[..^1];
            s = s.TrimEnd('.', ' ', '-', '_');
        }
        // Reserved device names stay reserved with an extension too: CON.txt is still CON.
        var stem = s.Split('.')[0].TrimEnd('.', ' ').ToUpperInvariant()
            .Replace('¹', '1').Replace('²', '2').Replace('³', '3');
        var reserved = new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
        if (reserved.Contains(stem)) s += " snapshot";
        return s;
    }

    /// <summary>
    /// The folder a moment belongs in under the organize setting: the snapshot folder itself, a folder
    /// per title ("Dune Part Two (2024)"), or per title and season ("Severance (2022)/Season 02").
    /// Folder names are sanitized exactly like file names. Grouping in the gallery comes from recorded
    /// metadata, never from this structure, so moving pictures between folders breaks nothing.
    /// </summary>
    public static string FolderFor(string baseFolder, string organize, string? title, int? year, int? season)
    {
        if (organize is not ("per-title" or "per-title-season")) return baseFolder;
        var name = Sanitize(string.IsNullOrWhiteSpace(title) ? "Snapshot" : title.Trim());
        if (name.Length == 0) name = "Snapshot";
        if (year is { } y) name = Sanitize($"{name} ({y})");
        var folder = Path.Combine(baseFolder, name);
        if (organize == "per-title-season" && season is { } s)
            folder = Path.Combine(folder, s == 0 ? "Specials" : $"Season {s:00}");
        return folder;
    }

    /// <summary>
    /// A path in the folder that nothing uses yet: the name itself, or with " (2)", " (3)" and so on.
    /// A snapshot never overwrites an earlier one, even two taken in the same second.
    /// </summary>
    public static string UniquePath(string folder, string baseName, string extension, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        if (extension.Length > 0 && !extension.StartsWith(".")) extension = "." + extension;
        baseName = Sanitize(baseName);
        if (baseName.Length == 0) baseName = "Snapshot";
        var first = Path.Combine(folder, baseName + extension);
        if (!exists(first)) return first;
        for (int n = 2; ; n++)
        {
            var suffix = $" ({n})";
            var stem = baseName.Length + suffix.Length > MaxBaseLength
                ? Sanitize(baseName, MaxBaseLength - suffix.Length) : baseName;
            var candidate = Path.Combine(folder, stem + suffix + extension);
            if (!exists(candidate)) return candidate;
        }
    }

    /// <summary>Next Snapshot NNNN number: one past the highest already there, so deletions
    /// and unrelated pictures never make numbered naming reuse or skip backwards.</summary>
    public static int NextNumber(IEnumerable<string> existingFileNames)
    {
        int highest = 0, count = 0;
        foreach (var name in existingFileNames)
        {
            count++;
            var stem = Path.GetFileNameWithoutExtension(name);
            if (stem.StartsWith("Snapshot ", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(stem["Snapshot ".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out int n))
                highest = Math.Max(highest, n);
        }
        return highest > 0 ? highest + 1 : count + 1;
    }
}
