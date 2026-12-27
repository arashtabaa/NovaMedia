using System.IO;
using Lumina.Library;
using Lumina.Subtitles;

namespace Lumina.Snapshots;

public enum SnapshotSort { Newest, Oldest, Title }

/// <summary>Filtering, searching, sorting and grouping for the gallery. Pure, so it is tested without a window.</summary>
public static class SnapshotGalleryLogic
{
    /// <summary>Grouping remembered from last time; a fresh gallery groups by title, so the
    /// categories are visible without hunting for the toggle. Only an explicit All moments stays flat.</summary>
    public static string GroupingDefault(string? saved) => saved == "all" ? "all" : "by-title";

    public static string GroupHeading(string title, int count) =>
        count == 1 ? $"{title}  ·  1 moment" : $"{title}  ·  {count} moments";

    /// <summary>
    /// The moments to show: favorites only when asked, locked sources hidden by the caller's predicate,
    /// and a search that matches title or dialogue with the dialogue search folding, so Persian and
    /// Arabic letter forms and digit forms find each other.
    /// </summary>
    public static List<Db.Snapshot> Filter(
        IEnumerable<Db.Snapshot> moments, string? query, bool favoritesOnly,
        Func<Db.Snapshot, bool>? hidden = null)
    {
        var needle = DialogueSearch.Normalize(query?.Trim());
        return moments.Where(m =>
            (!favoritesOnly || m.Favorite) &&
            hidden?.Invoke(m) != true &&
            (needle.Length == 0 ||
             DialogueSearch.Normalize(m.Title).Contains(needle) ||
             DialogueSearch.Normalize(m.Dialogue).Contains(needle) ||
             DialogueSearch.Normalize(Path.GetFileNameWithoutExtension(m.ImagePath)).Contains(needle)))
            .ToList();
    }

    public static List<Db.Snapshot> Sort(IEnumerable<Db.Snapshot> moments, SnapshotSort sort) => sort switch
    {
        SnapshotSort.Oldest => moments.OrderBy(m => m.CreatedAt).ThenBy(m => m.Id).ToList(),
        SnapshotSort.Title => moments
            .OrderBy(m => m.Title ?? "~", StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Season ?? 0).ThenBy(m => m.Episode ?? 0)
            .ThenBy(m => m.PositionSec ?? 0).ThenBy(m => m.CreatedAt).ToList(),
        _ => moments.OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id).ToList(),
    };

    /// <summary>
    /// Moments grouped under their title. Groups with the newest moment come first; inside a group the
    /// moments run in scene order. Imported pictures with no known title share one honest group.
    /// </summary>
    public static List<(string Title, List<Db.Snapshot> Moments)> GroupByTitle(IEnumerable<Db.Snapshot> moments) =>
        moments.GroupBy(m => string.IsNullOrWhiteSpace(m.Title) ? "Imported snapshots" : m.Title.Trim(),
                StringComparer.OrdinalIgnoreCase)
            .Select(g => (Title: g.First().Title?.Trim() is { Length: > 0 } t ? t : "Imported snapshots",
                Moments: g.OrderBy(m => m.Season ?? 0).ThenBy(m => m.Episode ?? 0)
                    .ThenBy(m => m.PositionSec ?? double.MaxValue).ThenBy(m => m.CreatedAt).ToList()))
            .OrderByDescending(g => g.Moments.Max(m => m.CreatedAt))
            .ToList();

    /// <summary>
    /// Folder reconciliation: pictures in the folder with no record yet are imports to add (with their
    /// file date), records whose picture is gone drop out of view while their row waits in case the
    /// file comes back, and an old import row whose file name this app wrote is upgraded with the
    /// moment the name still knows, so it is not stuck anonymous forever. A record that already
    /// knows its title (a capture, a stream) is never touched here.
    /// </summary>
    public static (List<(string Path, long CreatedAt)> Imports, List<Db.Snapshot> Visible,
        List<(long Id, ParsedSnapshotName Parsed)> Upgrades) Reconcile(
        IReadOnlyList<Db.Snapshot> records, IEnumerable<(string Path, long CreatedAt)> folderImages,
        Func<string, bool>? imageExists = null)
    {
        imageExists ??= File.Exists;
        var known = records.Select(r => Path.GetFullPath(r.ImagePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var imports = folderImages
            .Where(f => SnapshotCapture.IsImageFile(f.Path) && !known.Contains(Path.GetFullPath(f.Path)))
            .ToList();
        var visible = records.Where(r => imageExists(r.ImagePath)).ToList();
        var upgrades = records
            .Where(r => string.IsNullOrWhiteSpace(r.Title) && string.IsNullOrWhiteSpace(r.SourcePath))
            .Select(r => (r.Id, Ok: SnapshotNaming.TryParseName(r.ImagePath, out var p), Parsed: p))
            .Where(x => x.Ok)
            .Select(x => (x.Id, x.Parsed))
            .ToList();
        return (imports, visible, upgrades);
    }

    /// <summary>
    /// Every picture under the snapshot folder, recursively: flat snapshots and per-title subfolders
    /// alike. Unreadable subfolders are skipped, never fatal.
    /// </summary>
    public static List<(string Path, long CreatedAt)> ScanFolderImages(string folder)
    {
        var found = new List<(string, long)>();
        if (!Directory.Exists(folder)) return found;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        try
        {
            foreach (var f in Directory.EnumerateFiles(folder, "*", options).Where(SnapshotCapture.IsImageFile))
            {
                var fi = new FileInfo(f);
                found.Add((fi.FullName, new DateTimeOffset(fi.CreationTimeUtc).ToUnixTimeSeconds()));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        return found;
    }

    /// <summary>Where Play from here starts: the exact saved second, or null when the scene is unknown.</summary>
    public static double? ReturnStart(Db.Snapshot moment) => moment.CanReturn ? moment.PositionSec : null;

    /// <summary>"128 moments from 23 titles", or the honest smaller forms.</summary>
    public static string CountLine(IReadOnlyCollection<Db.Snapshot> moments)
    {
        if (moments.Count == 0) return "No moments yet";
        var titles = moments.Select(m => m.Title?.Trim()).Where(t => !string.IsNullOrEmpty(t))
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var noun = moments.Count == 1 ? "moment" : "moments";
        return titles == 0 ? $"{moments.Count} {noun}"
            : $"{moments.Count} {noun} from {titles} {(titles == 1 ? "title" : "titles")}";
    }
}
