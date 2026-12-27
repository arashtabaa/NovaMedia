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

    /// <summary>Cues whose text contains the phrase, ignoring case, accents and letter variants. Empty query, no results.</summary>
    public static List<Cue> Search(IReadOnlyList<Cue> cues, string? query, int limit = 200) =>
        Search(cues, query, limit, out _);

    /// <summary>
    /// Like <see cref="Search(IReadOnlyList{Cue}, string, int)"/>, also reporting whether more
    /// matches exist beyond <paramref name="limit"/>. A phrase split across two or three
    /// consecutive cues (the usual way a sentence is subtitled) matches as one result showing the
    /// combined text and jumping to the first cue; a phrase already inside a single cue is not
    /// reported again as a cross-cue match.
    /// </summary>
    public static List<Cue> Search(IReadOnlyList<Cue> cues, string? query, int limit, out bool truncated)
    {
        truncated = false;
        var needle = Normalize(query);
        if (needle.Length == 0 || limit <= 0) return new List<Cue>();
        var needleTight = needle.Replace(" ", "");   // ZWNJ vs space vs nothing: "می‌خوام" must match however it was typed
        var texts = new string[cues.Count];
        for (int i = 0; i < cues.Count; i++) texts[i] = Normalize(cues[i].Text);
        bool Matches(string text) =>
            text.Contains(needle, StringComparison.Ordinal) ||
            text.Replace(" ", "").Contains(needleTight, StringComparison.Ordinal);
        var hits = new List<Cue>();
        for (int i = 0; i < cues.Count; i++)
        {
            Cue? hit = null;
            int hitSpan = 1;
            if (Matches(texts[i])) hit = cues[i];
            else
            {
                // Only bridge cues that follow each other closely; a phrase does not span a long silence.
                for (int span = 2; span <= 3 && i + span - 1 < cues.Count; span++)
                {
                    if (cues[i + span - 1].Start - cues[i + span - 2].End > 10) break;
                    if (!Matches(string.Join(" ", texts.Skip(i).Take(span)))) continue;
                    hit = new Cue(cues[i].Start, cues[i + span - 1].End,
                        string.Join(" ", cues.Skip(i).Take(span).Select(c => c.Text)));
                    hitSpan = span;
                    break;
                }
            }
            if (hit == null) continue;
            if (hits.Count >= limit) { truncated = true; break; }
            hits.Add(hit);
            i += hitSpan - 1;   // the cues this match consumed do not match again on their own
        }
        return hits;
    }

    /// <summary>
    /// Folds text for matching, so a line is found however it was typed: lower case; Latin accents
    /// dropped (café = cafe, ß = ss, æ = ae, Turkish İ/ı = i); Arabic ي/ك/ى/ة to their Persian
    /// forms and آ/أ/إ to ا, ؤ to و, ئ to ی; Arabic presentation forms unfolded; Persian and
    /// Arabic-Indic digits to ASCII; Hebrew niqqud, Arabic vowel marks and tatweel dropped;
    /// curly quotes, «», dashes, ellipsis and Arabic ،؛؟ to their plain forms; the zero-width
    /// non-joiner reads as a space, so "مي‌خوام" typed either way still matches.
    /// </summary>
    public static string Normalize(string? text) => NormalizeWithMap(text).Text;

    /// <summary>
    /// <see cref="Normalize"/> plus, for every normalized character, the index in the original
    /// string it came from. Lets the dialog highlight the matched span in the original line even
    /// though folding changes lengths (ß to ss, dropped accents, collapsed spaces).
    /// </summary>
    internal static (string Text, int[] Map) NormalizeWithMap(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return ("", Array.Empty<int>());
        var sb = new StringBuilder(text.Length);
        var map = new List<int>(text.Length);
        void Append(string folded, int origin)
        {
            foreach (var c in folded)
            {
                if (c == ' ' && (sb.Length == 0 || sb[^1] == ' ')) continue;   // collapse and trim spaces
                sb.Append(c);
                map.Add(origin);
            }
        }
        for (int i = 0; i < text.Length; i++)
        {
            int len = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            Append(Fold(text.Substring(i, len)), i);
            i += len - 1;
        }
        if (sb.Length > 0 && sb[^1] == ' ') { sb.Length--; map.RemoveAt(map.Count - 1); }
        return (sb.ToString(), map.ToArray());
    }

    /// <summary>
    /// The span of <paramref name="text"/> matching <paramref name="query"/> under the same folding
    /// as search, for highlighting; null when there is no match to point at.
    /// </summary>
    public static (int Start, int Length)? FindMatchSpan(string text, string? query)
    {
        var needle = Normalize(query);
        if (needle.Length == 0) return null;
        var (folded, map) = NormalizeWithMap(text);
        int at = folded.IndexOf(needle, StringComparison.Ordinal);
        int span = needle.Length;
        if (at < 0)
        {
            // The spaceless match search also accepts ("میخوام" for "می خوام"): find it in the
            // space-free text and translate the position back through the map.
            var tight = new StringBuilder(folded.Length);
            var tightMap = new List<int>(folded.Length);
            for (int i = 0; i < folded.Length; i++)
                if (folded[i] != ' ') { tight.Append(folded[i]); tightMap.Add(map[i]); }
            var needleTight = needle.Replace(" ", "");
            int tightAt = tight.ToString().IndexOf(needleTight, StringComparison.Ordinal);
            if (tightAt < 0) return null;
            int start = tightMap[tightAt];
            int end = tightMap[tightAt + needleTight.Length - 1] + 1;
            return (start, ExtendOverMarks(text, end) - start);
        }
        int from = map[at];
        int to = map[at + span - 1] + 1;
        return (from, ExtendOverMarks(text, to) - from);
    }

    // A match ending on a letter should also cover its trailing combining marks (an accent or
    // niqqud typed as a separate character), which folding dropped from the normalized text.
    static int ExtendOverMarks(string text, int end)
    {
        while (end < text.Length && CharUnicodeInfo.GetUnicodeCategory(text[end]) == UnicodeCategory.NonSpacingMark) end++;
        return end;
    }

    // One original character (or surrogate pair) folded for matching; may become "", " " or several characters.
    static string Fold(string s)
    {
        if (s.Length == 1)
        {
            var c = s[0];
            switch (c)
            {
                case '\u200C' or '\u200D': return " ";                    // ZWNJ/ZWJ read as a space
                case '\u0640' or '\u00AD' or '\uFEFF': return "";        // tatweel, soft hyphen, BOM
                case >= '\u06F0' and <= '\u06F9': return ((char)('0' + c - '\u06F0')).ToString();   // Persian digits
                case >= '\u0660' and <= '\u0669': return ((char)('0' + c - '\u0660')).ToString();   // Arabic-Indic digits
                case '\u2018' or '\u2019' or '\u201A' or '\u201B' or '\u02BC': return "'";
                case '\u201C' or '\u201D' or '\u201E' or '\u00AB' or '\u00BB': return "\"";
                case '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or '\u2015' or '\u2212': return "-";
                case '\u060C': return ",";                               // ،
                case '\u061B': return ";";                               // ؛
                case '\u061F': return "?";                               // ؟
                case '\u00DF' or '\u1E9E': return "ss";                  // ß ẞ
                case '\u00E6' or '\u00C6': return "ae";                  // æ Æ
                case '\u0153' or '\u0152': return "oe";                  // œ Œ
                case '\u00F8' or '\u00D8': return "o";                   // ø Ø (no decomposition)
                case '\u0111' or '\u0110' or '\u00F0' or '\u00D0': return "d";   // đ Đ ð Ð
                case '\u0142' or '\u0141': return "l";                   // ł Ł
                case '\u00FE' or '\u00DE': return "th";                  // þ Þ
                case '\u0131': return "i";                               // Turkish dotless ı (İ decomposes to I + dot)
                case '\u014B' or '\u014A': return "n";                   // ŋ Ŋ
                case '\u0127' or '\u0126': return "h";                   // ħ Ħ
                case '\u0167' or '\u0166': return "t";                   // ŧ Ŧ
                case '\u06D5' or '\u06BE' or '\u06C1': return "\u0647";   // ە ھ ہ read as ه
            }
            if (char.IsWhiteSpace(c)) return " ";
        }
        // Compatibility unfolding (Arabic presentation forms, ligatures, fullwidth, … to ...),
        // then canonical decomposition so accents become separate marks that can be dropped:
        // café to cafe, آ to ا, ؤ to و, ئ to ي. Only marks from the Latin/Greek/Cyrillic combining
        // block, Hebrew niqqud and Arabic vowel marks are dropped, so scripts whose vowel signs
        // are marks (Devanagari and friends) keep theirs.
        var sb = new StringBuilder(s.Length);
        foreach (var raw in s.Normalize(NormalizationForm.FormKC).Normalize(NormalizationForm.FormD))
        {
            if (IsDroppedMark(raw)) continue;
            var c = raw switch
            {
                '\u064A' or '\u0649' => '\u06CC',   // ي ى -> ی
                '\u0643' => '\u06A9',               // ك -> ک
                '\u0629' => '\u0647',               // ة -> ه
                _ => char.ToLowerInvariant(raw),
            };
            sb.Append(c);
        }
        return sb.ToString();
    }

    static bool IsDroppedMark(char c) =>
        CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark &&
        ((c >= '\u0300' && c <= '\u036F') ||        // combining diacritics: accents, tonos, İ's dot
         (c >= '\u05B0' && c <= '\u05C7') ||        // Hebrew niqqud
         (c >= '\u064B' && c <= '\u065F') ||        // Arabic vowel marks, maddah, hamza carriers' marks
         c == '\u0670' || (c >= '\u06D6' && c <= '\u06ED'));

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
