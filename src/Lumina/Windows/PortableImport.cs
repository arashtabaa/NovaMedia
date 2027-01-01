using System.IO;
using Microsoft.Data.Sqlite;

namespace Lumina.Windows;

/// <summary>
/// First-launch import for the portable preview: when portable.txt is present and the preview
/// has no settings or database of its own yet, copy the installed app's data beside the exe so
/// settings, library and progress are already there. The installed folders are only read, an
/// existing preview data folder is never overwritten, and later launches do nothing because
/// config.json / lumina.db then exist.
/// </summary>
internal static class PortableImport
{
    internal sealed record Result(bool Attempted, bool Imported, int Copied, int Skipped, string Message)
    {
        internal static readonly Result None = new(false, false, 0, 0, "");
        internal bool Partial => Attempted && Skipped > 0;
    }

    internal static Result EnsureImported() => EnsureImported(
        AppPaths.ProgramDir,
        Path.Combine(AppPaths.ProgramDir, "data"),
        AppPaths.InstalledData,
        AppPaths.InstalledCache);

    internal static Result EnsureImported(string programDir, string previewData, string installedData, string installedCache)
    {
        try
        {
            if (!File.Exists(Path.Combine(programDir, "portable.txt"))) return Result.None;
            if (File.Exists(Path.Combine(previewData, "config.json")) ||
                File.Exists(Path.Combine(previewData, "lumina.db")))
                return Result.None;
            if (!Directory.Exists(installedData) && !Directory.Exists(installedCache)) return Result.None;
            if (SamePath(previewData, installedData)) return Result.None;

            int copied = 0, skipped = 0;
            var failures = new List<string>();
            CopyTree(installedData, previewData, isData: true, ref copied, ref skipped, failures);
            CopyTree(installedCache, Path.Combine(previewData, "cache"), isData: false, ref copied, ref skipped, failures);

            bool imported = copied > 0;
            string message = !imported
                ? "Could not import your installed Nova Media settings. The preview starts fresh; your installed data was not changed."
                : skipped == 0
                    ? "Imported your installed Nova Media settings, library and progress into this preview."
                    : $"Imported your installed Nova Media settings into this preview, but {skipped} file(s) could not be copied (they may be in use). Your installed data was not changed.";
            return new Result(true, imported, copied, skipped, message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new Result(true, false, 0, 1,
                "Could not import your installed Nova Media settings. The preview starts fresh; your installed data was not changed.");
        }
    }

    static void CopyTree(string source, string dest, bool isData, ref int copied, ref int skipped, List<string> failures)
    {
        if (!Directory.Exists(source) || SamePath(source, dest)) return;
        try { Directory.CreateDirectory(dest); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            skipped++; failures.Add(dest); return;
        }

        foreach (var entry in SafeEnumerate(source))
        {
            string name = Path.GetFileName(entry);
            string target = Path.Combine(dest, name);
            try
            {
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) != 0) { skipped++; continue; }
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    // Logs are not settings and are the likeliest files to be locked; the preview
                    // writes its own. The cache subtree is imported from LocalAppData separately.
                    if (isData && (name.Equals("logs", StringComparison.OrdinalIgnoreCase) ||
                                   name.Equals("cache", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    CopyTree(entry, target, isData: false, ref copied, ref skipped, failures);
                    continue;
                }
                if (IsTransient(name)) continue;
                if (File.Exists(target)) { skipped++; continue; }
                Directory.CreateDirectory(dest);
                if (IsSqlite(name)) BackupSqlite(entry, target);
                else CopyShared(entry, target);
                copied++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException or InvalidOperationException)
            {
                skipped++; failures.Add(entry);
                try { if (File.Exists(target) && new FileInfo(target).Length == 0) File.Delete(target); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    static IEnumerable<string> SafeEnumerate(string dir)
    {
        try { return Directory.EnumerateFileSystemEntries(dir).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
    }

    static bool IsTransient(string name) =>
        name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".temp", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith("-journal", StringComparison.OrdinalIgnoreCase);

    static bool IsSqlite(string name) =>
        name.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".sqlite3", StringComparison.OrdinalIgnoreCase);

    /// <summary>Consistent copy even while the installed app has the database open.</summary>
    static void BackupSqlite(string source, string dest)
    {
        var src = new SqliteConnectionStringBuilder
        {
            DataSource = source,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
        };
        var dst = new SqliteConnectionStringBuilder
        {
            DataSource = dest,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        };
        using var from = new SqliteConnection(src.ToString());
        using var to = new SqliteConnection(dst.ToString());
        from.Open();
        to.Open();
        from.BackupDatabase(to);
    }

    /// <summary>Read with sharing so a file the installed app holds open can still be copied.</summary>
    static void CopyShared(string source, string dest)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
        try { File.SetLastWriteTimeUtc(dest, File.GetLastWriteTimeUtc(source)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return false; }
    }
}
