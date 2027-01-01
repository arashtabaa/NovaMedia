using System;
using System.IO;
using Lumina.Windows;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Lumina.Tests;

public class PortableImportTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "lumina-portable-import-" + Guid.NewGuid().ToString("N"));
    string Program => Path.Combine(_root, "program");
    string PreviewData => Path.Combine(Program, "data");
    string Installed => Path.Combine(_root, "installed");
    string InstalledCache => Path.Combine(_root, "installed-cache");

    public PortableImportTests()
    {
        Directory.CreateDirectory(Program);
        Directory.CreateDirectory(Installed);
        Directory.CreateDirectory(InstalledCache);
        File.WriteAllText(Path.Combine(Program, "portable.txt"), "preview");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    void SeedInstalled()
    {
        File.WriteAllText(Path.Combine(Installed, "config.json"), "{\"general.accent\":\"FF0000\"}");
        Directory.CreateDirectory(Path.Combine(Installed, "user-art"));
        File.WriteAllText(Path.Combine(Installed, "user-art", "poster.txt"), "art");
        Directory.CreateDirectory(Path.Combine(Installed, "logs"));
        File.WriteAllText(Path.Combine(Installed, "logs", "old.log"), "log");
        File.WriteAllText(Path.Combine(Installed, "stale.lock"), "lock");
        Directory.CreateDirectory(Path.Combine(InstalledCache, "subs"));
        File.WriteAllText(Path.Combine(InstalledCache, "subs", "film.srt"), "subtitle");
        using var c = new SqliteConnection("Data Source=" + Path.Combine(Installed, "lumina.db"));
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "CREATE TABLE kv(key TEXT PRIMARY KEY, value TEXT); INSERT INTO kv VALUES('progress','42');";
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void FirstLaunchImportsSettingsDatabaseAndCache()
    {
        SeedInstalled();
        var result = PortableImport.EnsureImported(Program, PreviewData, Installed, InstalledCache);
        Assert.True(result.Attempted);
        Assert.True(result.Imported);
        Assert.Equal(0, result.Skipped);
        Assert.Contains("FF0000", File.ReadAllText(Path.Combine(PreviewData, "config.json")));
        Assert.Equal("art", File.ReadAllText(Path.Combine(PreviewData, "user-art", "poster.txt")));
        Assert.Equal("subtitle", File.ReadAllText(Path.Combine(PreviewData, "cache", "subs", "film.srt")));
        Assert.False(File.Exists(Path.Combine(PreviewData, "logs", "old.log")));
        Assert.False(File.Exists(Path.Combine(PreviewData, "stale.lock")));
        using var c = new SqliteConnection("Data Source=" + Path.Combine(PreviewData, "lumina.db") + ";Mode=ReadOnly");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM kv WHERE key='progress'";
        Assert.Equal("42", cmd.ExecuteScalar());
    }

    [Fact]
    public void SecondLaunchAndExistingPreviewDataAreNeverOverwritten()
    {
        SeedInstalled();
        PortableImport.EnsureImported(Program, PreviewData, Installed, InstalledCache);
        File.WriteAllText(Path.Combine(PreviewData, "config.json"), "{\"preview\":true}");
        var again = PortableImport.EnsureImported(Program, PreviewData, Installed, InstalledCache);
        Assert.False(again.Attempted);
        Assert.Contains("preview", File.ReadAllText(Path.Combine(PreviewData, "config.json")));
    }

    [Fact]
    public void NoPortableMarkerMeansNoImport()
    {
        SeedInstalled();
        File.Delete(Path.Combine(Program, "portable.txt"));
        var result = PortableImport.EnsureImported(Program, PreviewData, Installed, InstalledCache);
        Assert.False(result.Attempted);
        Assert.False(File.Exists(Path.Combine(PreviewData, "config.json")));
    }

    [Fact]
    public void DatabaseImportsWhileInstalledAppHoldsItOpen()
    {
        SeedInstalled();
        using var held = new SqliteConnection("Data Source=" + Path.Combine(Installed, "lumina.db"));
        held.Open();
        using var cmd = held.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=WAL; INSERT INTO kv VALUES('while-open','yes');";
        cmd.ExecuteNonQuery();
        var result = PortableImport.EnsureImported(Program, PreviewData, Installed, InstalledCache);
        Assert.True(result.Imported);
        using var c = new SqliteConnection("Data Source=" + Path.Combine(PreviewData, "lumina.db") + ";Mode=ReadOnly");
        c.Open();
        using var read = c.CreateCommand();
        read.CommandText = "SELECT value FROM kv WHERE key='while-open'";
        Assert.Equal("yes", read.ExecuteScalar());
    }
}
