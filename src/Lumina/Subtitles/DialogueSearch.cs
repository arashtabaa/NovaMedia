using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Lumina.Player;

namespace Lumina.Subtitles;

/// <summary>
/// "Ctrl+F for dialogue": parses the selected subtitle into timed plain-text cues and finds the
/// lines matching a typed phrase, so playback can jump to one. External files (SRT, WebVTT,
/// ASS/SSA) are parsed here; embedded text tracks are read out of the container by
/// <see cref="EmbeddedSubtitles"/>, since mpv only exposes the cue currently on screen.
/// </summary>
public static partial class DialogueSearch
{
    public sealed record Cue(double Start, double End, string Text);

    [GeneratedRegex(@"(\d{1,2}:\d{2}(?::\d{2})?[,.]\d{1,3})\s*-->\s*(\d{1,2}:\d{2}(?::\d{2})?[,.]\d{1,3})")]
    private static partial Regex TimingRegex();

    [GeneratedRegex(@"<[^>]+>|\{[^}]+\}")]
    private static partial Regex MarkupRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    /// <summary>Everything the caller needs about the selected subtitle track.</summary>
    /// <param name="ExternalFile">Sidecar/downloaded file behind the track, or null when embedded.</param>
    /// <param name="Hints">mpv's view of the track, for finding it inside the container.</param>
    /// <param name="MediaPath">The playing file's path, for embedded extraction; null for streams.</param>
    public sealed record SelectedSubtitle(string? ExternalFile, EmbeddedSubtitles.TrackHints Hints, string? MediaPath);

    /// <summary>The selected subtitle track, or null when no subtitle is selected.</summary>
    public static SelectedSubtitle? SelectedTrack(Mpv m)
    {
        if (!int.TryParse(m.Get("track-list/count"), out var n)) return null;
        int embeddedOrdinal = 0;
        for (int i = 0; i < n; i++)
        {
            if (m.Get($"track-list/{i}/type") != "sub") continue;
            var file = m.Get($"track-list/{i}/external-filename");
            bool external = !string.IsNullOrWhiteSpace(file);
            if (m.Get($"track-list/{i}/selected") != "yes")
            {
                if (!external) embeddedOrdinal++;
                continue;
            }
            var hints = new EmbeddedSubtitles.TrackHints(
                m.Get($"track-list/{i}/codec"), m.Get($"track-list/{i}/lang"), m.Get($"track-list/{i}/title"),
                embeddedOrdinal,
                int.TryParse(m.Get($"track-list/{i}/ff-index"), out var ff) ? ff : null);
            var media = m.Get("path");
            return new SelectedSubtitle(
                external && !file!.Contains("://", StringComparison.Ordinal) ? file : null,
                hints,
                string.IsNullOrWhiteSpace(media) || media.Contains("://", StringComparison.Ordinal) ? null : media);
        }
        return null;
    }

    // Extracted embedded cues, kept for the session: reopening Ctrl+F on the same film and track
    // is instant instead of re-walking the container. Keyed by file identity plus track hints.
    static readonly ConcurrentDictionary<string, List<Cue>> EmbeddedCache = new();

    /// <summary>
    /// Cues from the selected embedded track of a local media file, or null when that track cannot
    /// be read as text. Blocking file work; call off the UI thread.
    /// </summary>
    public static List<Cue>? LoadEmbedded(string mediaPath, EmbeddedSubtitles.TrackHints hints)
    {
        var info = new FileInfo(mediaPath);
        string key = string.Join('|', mediaPath, info.Length, info.LastWriteTimeUtc.Ticks,
            hints.Codec, hints.Lang, hints.Title, hints.SubtitleOrdinal, hints.FfIndex);
        if (EmbeddedCache.TryGetValue(key, out var cached)) return cached;
        using var stream = new FileStream(mediaPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.RandomAccess);
        var cues = EmbeddedSubtitles.Extract(stream, hints);
        if (cues != null) EmbeddedCache[key] = cues;
        return cues;
    }

    /// <summary>Reads and parses a subtitle file, decoding UTF-8, UTF-16 and legacy Windows-1256 like <see cref="SubtitleBidi"/>.</summary>
    public static List<Cue> ParseFile(string path) => Parse(SubtitleBidi.DecodeBytes(File.ReadAllBytes(path)));

    /// <summary>Parses subtitle text, detecting ASS/SSA and WebVTT by content and treating the rest as SRT.</summary>
    public static List<Cue> Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new List<Cue>();
        var cues = text.Contains("[Events]", StringComparison.OrdinalIgnoreCase) || text.Contains("\nDialogue:", StringComparison.OrdinalIgnoreCase)
            ? ParseAss(text)
            : ParseTimedBlocks(text);
        cues.Sort((a, b) => a.Start.CompareTo(b.Start));
        return cues;
    }

    /// <summary>Cues whose text contains the phrase, ignoring case and Persian/Arabic letter variants. Empty query, no results.</summary>
    public static List<Cue> Search(IReadOnlyList<Cue> cues, string? query, int limit = 200)
    {
        var needle = Normalize(query);
        if (needle.Length == 0) return new List<Cue>();
        var needleTight = needle.Replace(" ", "");   // ZWNJ vs space vs nothing: "می‌خوام" must match however it was typed
        var hits = new List<Cue>();
        foreach (var cue in cues)
        {
            var text = Normalize(cue.Text);
            if (!text.Contains(needle, StringComparison.Ordinal) && !text.Replace(" ", "").Contains(needleTight, StringComparison.Ordinal)) continue;
            hits.Add(cue);
            if (hits.Count >= limit) break;
        }
        return hits;
    }

    /// <summary>
    /// Folds text for matching: lower case, Arabic ي/ك/ى/ة to their Persian forms, and drops the
    /// zero-width non-joiner, tatweel and vowel marks, so "مي‌خوام" typed either way still matches.
    /// </summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(text.Length);
        foreach (var raw in text)
        {
            var c = raw switch
            {
                '\u064A' or '\u0649' => '\u06CC',   // ي ى -> ی
                '\u0643' => '\u06A9',               // ك -> ک
                '\u0629' => '\u0647',               // ة -> ه
                _ => char.ToLowerInvariant(raw),
            };
            if (c is '\u200C' or '\u200D') { sb.Append(' '); continue; }
            if (c is '\u0640' or '\u0670' || (c >= '\u064B' && c <= '\u0652')) continue;
            sb.Append(c);
        }
        return WhitespaceRegex().Replace(sb.ToString(), " ").Trim();
    }

    // SRT and WebVTT share the block shape: an optional index/identifier line, a timing line, then text lines.
    static List<Cue> ParseTimedBlocks(string text)
    {
        var cues = new List<Cue>();
        using var reader = new StringReader(text);
        string? line;
        double start = 0, end = 0;
        bool inCue = false;
        var body = new List<string>();
        void Flush()
        {
            if (body.Count == 0) return;
            var plain = PlainText(string.Join(" ", body));
            if (plain.Length > 0) cues.Add(new Cue(start, end, plain));
            body.Clear();
        }
        while ((line = reader.ReadLine()) != null)
        {
            var timing = TimingRegex().Match(line);
            if (timing.Success)
            {
                Flush();
                start = ParseTime(timing.Groups[1].Value);
                end = ParseTime(timing.Groups[2].Value);
                inCue = true;
                continue;
            }
            if (line.Trim().Length == 0) { Flush(); inCue = false; continue; }
            if (!inCue) continue;   // WEBVTT header, NOTE/STYLE blocks, cue index/identifier lines
            body.Add(line.Trim());
        }
        Flush();
        return cues;
    }

    static List<Cue> ParseAss(string text)
    {
        var cues = new List<Cue>();
        string[] format = { "Layer", "Start", "End", "Style", "Name", "MarginL", "MarginR", "MarginV", "Effect", "Text" };
        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
            {
                format = trimmed[7..].Split(',').Select(f => f.Trim()).ToArray();
                continue;
            }
            if (!trimmed.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase)) continue;
            var parts = trimmed[9..].Split(',', format.Length);
            if (parts.Length < format.Length) continue;
            string Field(string name)
            {
                var i = Array.FindIndex(format, f => f.Equals(name, StringComparison.OrdinalIgnoreCase));
                return i >= 0 ? parts[i].Trim() : "";
            }
            var plain = PlainText(Field("Text").Replace("\\N", " ").Replace("\\n", " ").Replace("\\h", " "));
            if (plain.Length == 0) continue;
            cues.Add(new Cue(ParseTime(Field("Start")), ParseTime(Field("End")), plain));
        }
        return cues;
    }

    internal static string PlainText(string text) =>
        WhitespaceRegex().Replace(WebUtility.HtmlDecode(MarkupRegex().Replace(text, "")), " ").Trim();

    /// <summary>"1:02:03,500", "02:03.500" and ASS "0:02:03.50" to seconds. Unparseable reads as 0.</summary>
    static double ParseTime(string text)
    {
        var parts = text.Trim().Replace(',', '.').Split(':');
        double total = 0;
        foreach (var part in parts)
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return 0;
            total = total * 60 + v;
        }
        return total;
    }
}
