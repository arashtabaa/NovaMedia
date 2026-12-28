using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lumina.Library;

namespace Lumina.Subtitles;

/// <summary>One subtitle track as mpv reports it, enough to choose a track and remember it.</summary>
public sealed record SubTrackChoice(int Id, string? Lang, string? Title, string? ExternalFile, string? Codec = null);

/// <summary>The remembered pair for one video: which track was main and which was second.</summary>
public sealed record DualPair(SubTrackChoice? Primary, SubTrackChoice? Secondary);

/// <summary>
/// Dual subtitles: a primary track at the bottom and a secondary track above it, through mpv's
/// secondary-sid. Pure selection logic plus the per-file memory, so both are testable without a player.
/// Dialogue search and snapshot dialogue keep reading the primary track (sub-text), never the secondary.
/// </summary>
public static class DualSubtitles
{
    static bool SameFile(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b)
        && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    static bool SameTitle(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b)
        && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    static bool SameLang(string? a, string? b)
    {
        var x = EmbeddedSubtitles.NormalizeLang(a);
        return x.Length > 0 && x == EmbeddedSubtitles.NormalizeLang(b);
    }

    /// <summary>
    /// Finds the track a remembered choice means, in strict order: the same external file, then the
    /// exact id when language and title do not contradict it, then title with matching normalized
    /// language, then normalized language alone when exactly one candidate speaks it. An id that now
    /// belongs to another language is never taken on faith, and an ambiguous language picks nothing
    /// rather than a wrong track. <paramref name="excludeId"/> is the other slot: when the remembered
    /// track itself is sitting there, nothing is chosen (never a different same-language stand-in).
    /// </summary>
    static int? Choose(IReadOnlyList<SubTrackChoice> tracks, int? excludeId, SubTrackChoice? remembered, bool textOnly)
    {
        if (remembered == null) return null;
        bool Usable(SubTrackChoice t) => !textOnly || !EmbeddedSubtitles.IsImageCodec(t.Codec);
        var all = tracks.Where(Usable).ToList();

        if (!string.IsNullOrWhiteSpace(remembered.ExternalFile))
        {
            var byFile = all.FirstOrDefault(t => SameFile(t.ExternalFile, remembered.ExternalFile));
            // Found: it is the choice, unless it is already the other slot, in which case no
            // different same-language track may stand in for it. Not loaded: fall through.
            if (byFile != null) return byFile.Id == excludeId ? null : byFile.Id;
        }

        var byId = all.FirstOrDefault(t => t.Id == remembered.Id);
        if (byId != null
            && (string.IsNullOrWhiteSpace(remembered.Lang) || string.IsNullOrWhiteSpace(byId.Lang) || SameLang(byId.Lang, remembered.Lang))
            && (string.IsNullOrWhiteSpace(remembered.Title) || string.IsNullOrWhiteSpace(byId.Title) || SameTitle(byId.Title, remembered.Title)))
            return byId.Id == excludeId ? null : byId.Id;

        if (!string.IsNullOrWhiteSpace(remembered.Title))
        {
            var byTitle = all.Where(t => SameTitle(t.Title, remembered.Title)
                && (string.IsNullOrWhiteSpace(remembered.Lang) || SameLang(t.Lang, remembered.Lang))).ToList();
            if (byTitle.Count == 1) return byTitle[0].Id == excludeId ? null : byTitle[0].Id;
            if (byTitle.Count > 1 && byTitle.Any(t => t.Id == excludeId)) return null;
        }

        if (EmbeddedSubtitles.NormalizeLang(remembered.Lang).Length > 0)
        {
            var byLang = all.Where(t => SameLang(t.Lang, remembered.Lang)).ToList();
            if (byLang.Count == 1) return byLang[0].Id == excludeId ? null : byLang[0].Id;
            // Ambiguous, or the one track in that language is already the other slot: pick nothing.
            return null;
        }
        return null;
    }

    /// <summary>Every track the Second Track list offers: embedded and external text tracks,
    /// except the current primary. Image tracks cannot sit above the main subtitle.</summary>
    public static List<SubTrackChoice> SecondaryCandidates(IReadOnlyList<SubTrackChoice> tracks, int? primaryId) =>
        tracks.Where(t => t.Id != primaryId && !EmbeddedSubtitles.IsImageCodec(t.Codec)).ToList();

    /// <summary>With no candidate (the common one-track file), the panel must say how a second
    /// track can exist at all instead of showing a bare Off.</summary>
    public static bool NeedsExternalHint(IReadOnlyList<SubTrackChoice> tracks, int? primaryId) =>
        SecondaryCandidates(tracks, primaryId).Count == 0;

    public enum SecondRoute { Ready, AlreadyPrimary, NotLoaded }

    /// <summary>
    /// Where a subtitle file brought in for the second slot (picked from disk, or downloaded
    /// online) must go: the track carrying that file becomes secondary, the primary is never
    /// touched, and a file that is already the main subtitle is refused instead of duplicated.
    /// </summary>
    public static (SecondRoute Route, int? TrackId) RouteFileToSecond(
        IReadOnlyList<SubTrackChoice> tracks, int? primaryId, string file)
    {
        var track = tracks.FirstOrDefault(t => SameFile(t.ExternalFile, file));
        if (track is null) return (SecondRoute.NotLoaded, null);
        if (track.Id == primaryId) return (SecondRoute.AlreadyPrimary, track.Id);
        return (SecondRoute.Ready, track.Id);
    }

    /// <summary>The secondary track to restore: text tracks only, never the primary track itself.</summary>
    public static int? ChooseSecondary(IReadOnlyList<SubTrackChoice> tracks, int? primaryId, SubTrackChoice? remembered) =>
        Choose(tracks, primaryId, remembered, textOnly: true);

    /// <summary>The primary track to restore (image tracks may be main), never the secondary itself.</summary>
    public static int? ChoosePrimary(IReadOnlyList<SubTrackChoice> tracks, int? secondaryId, SubTrackChoice? remembered) =>
        Choose(tracks, secondaryId, remembered, textOnly: false);

    /// <summary>Swapping order exchanges the two slots; with only one track there is nothing to swap.</summary>
    public static (int? Primary, int? Secondary) Swap(int? primaryId, int? secondaryId) =>
        primaryId != null && secondaryId != null && primaryId != secondaryId
            ? (secondaryId, primaryId)
            : (primaryId, secondaryId);

    /// <summary>
    /// The order mpv must be told in: setting sid to the track that is already secondary is rejected,
    /// so the secondary slot is cleared first, then sid, then the secondary. Each step is
    /// (property, value); "no" clears a slot.
    /// </summary>
    public static IReadOnlyList<(string Property, string Value)> ApplySequence(int? primaryId, int? secondaryId)
    {
        var steps = new List<(string, string)> { ("secondary-sid", "no") };
        if (primaryId is { } p) steps.Add(("sid", p.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        if (secondaryId is { } s && s != primaryId)
        {
            steps.Add(("secondary-sid", s.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            steps.Add(("secondary-sub-visibility", "yes"));
        }
        return steps;
    }

    public static string? ToJson(SubTrackChoice? choice) =>
        choice == null ? null : JsonSerializer.Serialize(choice);

    public static SubTrackChoice? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<SubTrackChoice>(json); }
        catch (JsonException) { return null; }
    }

    public static string? PairToJson(DualPair? pair) =>
        pair == null || (pair.Primary == null && pair.Secondary == null) ? null : JsonSerializer.Serialize(pair);

    /// <summary>Reads a remembered pair; the older single-track form reads as a secondary with no primary.</summary>
    public static DualPair? PairFromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && (doc.RootElement.TryGetProperty(nameof(DualPair.Primary), out _)
                    || doc.RootElement.TryGetProperty(nameof(DualPair.Secondary), out _)))
                return JsonSerializer.Deserialize<DualPair>(json);
        }
        catch (JsonException) { return null; }
        var single = FromJson(json);
        return single == null ? null : new DualPair(null, single);
    }
}

/// <summary>Remembers the main and second track per video file, beside the per-file subtitle look.</summary>
public static class DualSubtitleStore
{
    static string Key(string path) =>
        "dualsub:" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(LockedPaths.Normalize(path))))[..16];

    public static void Save(string path, SubTrackChoice? choice) =>
        SavePair(path, choice == null ? null : new DualPair(LoadPair(path)?.Primary, choice));

    public static SubTrackChoice? Load(string path) => LoadPair(path)?.Secondary;

    public static void SavePair(string path, DualPair? pair)
    {
        var json = DualSubtitles.PairToJson(pair);
        if (json == null) Db.KvDelete(Key(path));
        else Db.KvSet(Key(path), json);
    }

    public static DualPair? LoadPair(string path) => DualSubtitles.PairFromJson(Db.KvGet(Key(path)));
}
