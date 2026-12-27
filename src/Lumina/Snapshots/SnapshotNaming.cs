using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Lumina.Snapshots;

/// <summary>What a snapshot knows about the moment it came from, for naming the file.</summary>
public sealed record SnapshotMomentInfo(
    string? Title, int? Year, int? Season, int? Episode,
    double PositionSec, string? Dialogue, string? SourcePath, DateTime TakenAt);

/// <summary>What a Nova Media snapshot file name itself still knows, read back on import.</summary>
public sealed record ParsedSnapshotName(
    string Title, int? Year, int? Season, int? Episode, double? PositionSec, DateOnly? TakenDate);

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
            TimeDateLetters => FormattableString.Invariant($"{(takenAt ?? DateTime.Now):yyyy-MM-dd} - {h}h{t.Minutes:00}m{t.Seconds:00}s"),
            TimeLetters => h > 0 ? FormattableString.Invariant($"{h}h{t.Minutes:00}m{t.Seconds:00}s") : FormattableString.Invariant($"{t.Minutes}m{t.Seconds:00}s"),
            TimeDots => FormattableString.Invariant($"{h:00}.{t.Minutes:00}.{t.Seconds:00}"),
            TimeMinutes => FormattableString.Invariant($"{(int)t.TotalMinutes}m{t.Seconds:00}s"),
            TimeDate => FormattableString.Invariant($"{(takenAt ?? DateTime.Now):yyyy-MM-dd} {h:00}-{t.Minutes:00}-{t.Seconds:00}"),
            TimeNone => "",
            _ => FormattableString.Invariant($"{h:00}-{t.Minutes:00}-{t.Seconds:00}"),
        };
    }

    static string TitlePart(SnapshotMomentInfo info)
    {
        var title = string.IsNullOrWhiteSpace(info.Title) ? "Snapshot" : info.Title.Trim();
        if (info.Season is { } s && info.Episode is { } e) return FormattableString.Invariant($"{title} - S{s:00}E{e:00}");
        if (info.Season is { } onlySeason) return FormattableString.Invariant($"{title} - S{onlySeason:00}");
        if (info.Episode is { } onlyEpisode) return FormattableString.Invariant($"{title} - E{onlyEpisode:00}");
        return info.Year is { } y ? FormattableString.Invariant($"{title} ({y})") : title;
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
            StyleNumbered => FormattableString.Invariant($"Snapshot {Math.Max(1, nextNumber):0000}"),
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
            ["season"] = info.Season is { } se ? FormattableString.Invariant($"S{se:00}") : "",
            ["episode"] = info.Episode is { } ep ? FormattableString.Invariant($"E{ep:00}") : "",
            ["time"] = SceneTime(info.PositionSec, timeFormat, info.TakenAt),
            ["date"] = info.TakenAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["dialogue"] = dialogue,
        };
        // One pass: a title or dialogue line that itself contains {time} stays literal.
        var s = Regex.Replace(template, @"\{(title|year|season|episode|time|date|dialogue)\}",
            m => values[m.Groups[1].Value], RegexOptions.IgnoreCase);
        // Tidy what empty tokens left: "Title () - ", "Title []" and "Title -  - 01-00-00" read as mistakes.
        s = s.Replace("()", " ").Replace("[]", " ").Replace("{}", " ");
        // Alternate until stable: collapsing spaces can create "- -" ("Title -  - time"
        // from an empty season/episode token), which must then collapse too.
        string before;
        do
        {
            before = s;
            while (s.Contains("- -")) s = s.Replace("- -", "-");
            while (s.Contains("  ")) s = s.Replace("  ", " ");
        } while (s != before);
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
            folder = Path.Combine(folder, s == 0 ? "Specials" : FormattableString.Invariant($"Season {s:00}"));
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
            var suffix = FormattableString.Invariant($" ({n})");
            var stem = baseName.Length + suffix.Length > MaxBaseLength
                ? Sanitize(baseName, MaxBaseLength - suffix.Length) : baseName;
            var candidate = Path.Combine(folder, stem + suffix + extension);
            if (!exists(candidate)) return candidate;
        }
    }

    /// <summary>
    /// Reads back a name this app wrote, so a picture whose record lives in another copy of the
    /// database still lands in the gallery as its moment, not as an anonymous import:
    /// "Harry Potter - S01E01 - 2026-12-27 - 0h14m11s", "Dune Part Two (2024) - 01-24-10",
    /// the title-date and file-time styles, and a collision suffix " (2)" all parse.
    /// A name with no scene time only parses when it carries an episode tag or a year, so an
    /// arbitrary photo dropped in the folder is never claimed as a moment. mpv-shot names,
    /// numbered names and anything else return false. The source file is not in the name,
    /// so a parsed import still cannot Play from here.
    /// </summary>
    public static bool TryParseName(string? fileName, out ParsedSnapshotName parsed)
    {
        parsed = null!;
        var stem = Path.GetFileNameWithoutExtension(fileName ?? "").Trim();
        if (stem.Length == 0) return false;
        // A collision suffix from UniquePath is not part of the moment.
        stem = Regex.Replace(stem, @"\s*\(\d+\)$", "").TrimEnd();
        if (stem.Length == 0 || Regex.IsMatch(stem, @"^mpv-shot\d+$", RegexOptions.IgnoreCase)
            || Regex.IsMatch(stem, @"^Snapshot \d+$", RegexOptions.IgnoreCase))
            return false;

        string head = stem;
        double? position = null;
        DateOnly? taken = null;
        bool confident = false;

        // Suffixes, longest first: date plus scene time in every format SceneTime writes,
        // then the title-date style's capture timestamp, then a bare scene time.
        (string Pattern, Func<Match, (double? Pos, DateOnly? Date)> Read)[] suffixes =
        {
            (@"^(?<head>.+?) - (?<date>\d{4}-\d{2}-\d{2}) - (?<t>\d+h\d{2}m\d{2}s|\d+m\d{2}s)$",
                m => (Letters(m.Groups["t"].Value), Date(m.Groups["date"].Value))),
            (@"^(?<head>.+?) - (?<date>\d{4}-\d{2}-\d{2}) (?<t>\d{2}-\d{2}-\d{2})$",
                m => (Dash(m.Groups["t"].Value), Date(m.Groups["date"].Value))),
            (@"^(?<head>.+?) - (?<date>\d{4}-\d{2}-\d{2}) \d{2}-\d{2}-\d{2}$",
                m => (null, Date(m.Groups["date"].Value))), // title-date style: capture time, no scene
            (@"^(?<head>.+?) - (?<t>\d+h\d{2}m\d{2}s|\d+m\d{2}s)$",
                m => (Letters(m.Groups["t"].Value), null)),
            (@"^(?<head>.+?) - (?<t>\d{2}-\d{2}-\d{2}|\d{2}\.\d{2}\.\d{2})$",
                m => (Dash(m.Groups["t"].Value), null)),
        };
        foreach (var (pattern, read) in suffixes)
        {
            var m = Regex.Match(stem, pattern);
            if (!m.Success) continue;
            var (pos, date) = read(m);
            if (pos is null && date is null) continue; // an impossible date is not our name
            head = m.Groups["head"].Value.Trim();
            position = pos;
            taken = date;
            confident = true;
            break;
        }

        // The head is TitlePart's output: "Title - S02E04", "Title - S02", "Title - E04",
        // "Title (2024)", or a bare title when a scene suffix already vouched for the name.
        string title = head;
        int? year = null, season = null, episode = null;
        var ep = Regex.Match(head, @"^(?<title>.+?) - S(?<s>\d{1,3})E(?<e>\d{1,3})$", RegexOptions.IgnoreCase);
        var seasonOnly = Regex.Match(head, @"^(?<title>.+?) - S(?<s>\d{1,3})$", RegexOptions.IgnoreCase);
        var episodeOnly = Regex.Match(head, @"^(?<title>.+?) - E(?<e>\d{1,3})$", RegexOptions.IgnoreCase);
        var withYear = Regex.Match(head, @"^(?<title>.+?) \((?<y>(?:19|20)\d{2})\)$");
        if (ep.Success)
        {
            title = ep.Groups["title"].Value;
            season = int.Parse(ep.Groups["s"].Value, CultureInfo.InvariantCulture);
            episode = int.Parse(ep.Groups["e"].Value, CultureInfo.InvariantCulture);
            confident = true;
        }
        else if (seasonOnly.Success)
        {
            title = seasonOnly.Groups["title"].Value;
            season = int.Parse(seasonOnly.Groups["s"].Value, CultureInfo.InvariantCulture);
            confident = true;
        }
        else if (episodeOnly.Success)
        {
            title = episodeOnly.Groups["title"].Value;
            episode = int.Parse(episodeOnly.Groups["e"].Value, CultureInfo.InvariantCulture);
            confident = true;
        }
        else if (withYear.Success)
        {
            title = withYear.Groups["title"].Value;
            year = int.Parse(withYear.Groups["y"].Value, CultureInfo.InvariantCulture);
            confident = true;
        }
        title = title.Trim();
        if (!confident || title.Length == 0
            || title.Equals("Snapshot", StringComparison.OrdinalIgnoreCase))
            return false;
        parsed = new ParsedSnapshotName(title, year, season, episode, position, taken);
        return true;

        static double? Letters(string t)
        {
            var m = Regex.Match(t, @"^(?:(\d+)h)?(\d+)m(\d{2})s$");
            if (!m.Success) return null;
            int h = m.Groups[1].Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            int min = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            int sec = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            return sec < 60 && (h == 0 || min < 60) ? h * 3600 + min * 60 + sec : null;
        }
        static double? Dash(string t)
        {
            var p = t.Split('-', '.');
            if (p.Length != 3) return null;
            int h = int.Parse(p[0], CultureInfo.InvariantCulture);
            int min = int.Parse(p[1], CultureInfo.InvariantCulture);
            int sec = int.Parse(p[2], CultureInfo.InvariantCulture);
            return min < 60 && sec < 60 ? h * 3600 + min * 60 + sec : null;
        }
        static DateOnly? Date(string d) =>
            DateOnly.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var v)
                ? v : null;
    }

    /// <summary>
    /// The Settings warning for a naming choice whose file names do not describe themselves,
    /// or null when they do. Decided by round trip: build the name for a sample episode and a
    /// sample film exactly as capture would, read it back with <see cref="TryParseName"/>, and
    /// name whatever did not survive. The recommended Title and scene time needs no warning.
    /// Snapshots taken here are recorded either way; the name alone matters when another copy
    /// of the app imports the folder, or the record is gone.
    /// </summary>
    public static string? NamingWarning(string style, string? template, string timeFormat)
    {
        var taken = new DateTime(2026, 12, 27, 16, 39, 5);
        var episode = new SnapshotMomentInfo("Severance", 2022, 2, 4, 2462, null,
            @"C:\Shows\Severance.S02E04.mkv", taken);
        var movie = new SnapshotMomentInfo("Dune Part Two", 2024, null, null, 5050, null,
            @"C:\Films\Dune.Part.Two.2024.mkv", taken);
        var missing = new List<string>();
        // Some losses are invisible to round trip: a title-date capture timestamp parses
        // exactly like a date plus scene time, so the style itself must declare the loss.
        if (style == StyleTitleDate || timeFormat == TimeNone
            || (style == StyleCustom && !(template ?? "").Contains("{time}", StringComparison.OrdinalIgnoreCase)))
            missing.Add("the scene time");
        void Check(SnapshotMomentInfo info, bool isEpisode)
        {
            var name = BuildBaseName(style, template, info, 7, timeFormat);
            if (!TryParseName(name, out var p))
            {
                if (!missing.Contains("the title")) missing.Add("the title");
                if (isEpisode && !missing.Contains("the season and episode")) missing.Add("the season and episode");
                if (!missing.Contains("the scene time")) missing.Add("the scene time");
                return;
            }
            if (!string.Equals(p.Title, info.Title, StringComparison.OrdinalIgnoreCase)
                && !missing.Contains("the title"))
                missing.Add("the title");
            if (isEpisode && (p.Season != info.Season || p.Episode != info.Episode)
                && !missing.Contains("the season and episode"))
                missing.Add("the season and episode");
            if (p.PositionSec is null && !missing.Contains("the scene time"))
                missing.Add("the scene time");
        }
        Check(episode, true);
        Check(movie, false);
        if (missing.Count == 0) return null;
        return $"Warning: with this naming, a snapshot file name does not carry {string.Join(", ", missing)}. "
            + "Snapshots taken here are still recorded with everything, but if another copy of Nova Media "
            + "imports this folder, or the record is lost, the picture may not be recognized, grouped under "
            + "its title, or returned to its scene with Play from here. Choose Title and scene time to keep "
            + "names self-describing, or keep this knowingly.";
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
