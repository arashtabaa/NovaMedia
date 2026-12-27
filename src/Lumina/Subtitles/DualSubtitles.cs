using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lumina.Library;

namespace Lumina.Subtitles;

/// <summary>One subtitle track as mpv reports it, enough to choose a secondary track and remember it.</summary>
public sealed record SubTrackChoice(int Id, string? Lang, string? Title, string? ExternalFile);

/// <summary>
/// Dual subtitles: a primary track at the bottom and a secondary track above it, through mpv's
/// secondary-sid. Pure selection logic plus the per-file memory, so both are testable without a player.
/// Dialogue search and snapshot dialogue keep reading the primary track (sub-text), never the secondary.
/// </summary>
public static class DualSubtitles
{
    /// <summary>
    /// The secondary track to restore for a file: the remembered external file first, then the remembered
    /// language, then the remembered track id. Never the primary track itself.
    /// </summary>
    public static int? ChooseSecondary(IReadOnlyList<SubTrackChoice> tracks, int? primaryId, SubTrackChoice? remembered)
    {
        if (remembered == null) return null;
        var candidates = tracks.Where(t => t.Id != primaryId).ToList();
        if (!string.IsNullOrWhiteSpace(remembered.ExternalFile))
        {
            var byFile = candidates.FirstOrDefault(t =>
                string.Equals(t.ExternalFile, remembered.ExternalFile, StringComparison.OrdinalIgnoreCase));
            if (byFile != null) return byFile.Id;
        }
        if (!string.IsNullOrWhiteSpace(remembered.Lang))
        {
            var byLang = candidates.FirstOrDefault(t =>
                string.Equals(t.Lang, remembered.Lang, StringComparison.OrdinalIgnoreCase));
            if (byLang != null) return byLang.Id;
        }
        return candidates.Any(t => t.Id == remembered.Id) ? remembered.Id : null;
    }

    /// <summary>Swapping order exchanges the two slots; with only one track there is nothing to swap.</summary>
    public static (int? Primary, int? Secondary) Swap(int? primaryId, int? secondaryId) =>
        primaryId != null && secondaryId != null && primaryId != secondaryId
            ? (secondaryId, primaryId)
            : (primaryId, secondaryId);

    public static string? ToJson(SubTrackChoice? choice) =>
        choice == null ? null : JsonSerializer.Serialize(choice);

    public static SubTrackChoice? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<SubTrackChoice>(json); }
        catch (JsonException) { return null; }
    }
}

/// <summary>Remembers the secondary track per video file, beside the per-file subtitle look.</summary>
public static class DualSubtitleStore
{
    static string Key(string path) =>
        "dualsub:" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(LockedPaths.Normalize(path))))[..16];

    public static void Save(string path, SubTrackChoice? choice)
    {
        var json = DualSubtitles.ToJson(choice);
        if (json == null) Db.KvDelete(Key(path));
        else Db.KvSet(Key(path), json);
    }

    public static SubTrackChoice? Load(string path) => DualSubtitles.FromJson(Db.KvGet(Key(path)));
}
