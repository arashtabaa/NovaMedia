using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Lumina.Player;

namespace Lumina.Subtitles;

/// <summary>
/// "Ctrl+F for dialogue": parses the selected subtitle into timed plain-text cues and finds the
/// lines matching a typed phrase, so playback can jump to one. External files (SRT, WebVTT,
/// ASS/SSA, MicroDVD/SubViewer .sub, SAMI .smi, TTML .ttml/.dfxp, YouTube .sbv) are parsed here;
/// embedded text tracks are read out of the container by
/// <see cref="EmbeddedSubtitles"/>, since mpv only exposes the cue currently on screen.
/// </summary>
public static partial class DialogueSearch
{
    public sealed record Cue(double Start, double End, string Text);

    /// <summary>
    /// One search result: the cue to jump to (combined text for a cross-cue match), where it sits
    /// in the cue list and how many cues it spans, so the dialog can show the lines before and
    /// after it as context. Score is 1 for exact matches, lower for fuzzy suggestions.
    /// </summary>
    public sealed record Hit(Cue Cue, int Index, int Span, double Score = 1.0);

    [GeneratedRegex(@"(\d{1,2}:\d{2}(?::\d{2})?[,.]\d{1,3})\s*-->\s*(\d{1,2}:\d{2}(?::\d{2})?[,.]\d{1,3})")]
    private static partial Regex TimingRegex();

    [GeneratedRegex(@"<[^>]+>|\{[^}]+\}")]
    private static partial Regex MarkupRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"^\{(\d+)\}\{(\d+)\}(.*)$", RegexOptions.Multiline)]
    private static partial Regex MicroDvdRegex();

    [GeneratedRegex(@"^(\d{1,2}:\d{2}:\d{2}[.,]\d{1,3}),(\d{1,2}:\d{2}:\d{2}[.,]\d{1,3})\s*$", RegexOptions.Multiline)]
    private static partial Regex SubViewerRegex();

    [GeneratedRegex(@"^(\d{1,2}:\d{2}:\d{2}\.\d{3}),(\d{1,2}:\d{2}:\d{2}\.\d{3})\s*$", RegexOptions.Multiline)]
    private static partial Regex SbvRegex();

    [GeneratedRegex(@"<SYNC\s+Start\s*=\s*""?(\d+)""?[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex SamiSyncRegex();

    [GeneratedRegex(@"<P\s+Class\s*=\s*""?([A-Za-z0-9_-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex SamiClassRegex();

    /// <summary>Everything the caller needs about the selected subtitle track.</summary>
    /// <param name="ExternalFile">Sidecar/downloaded file behind the track, or null when embedded.</param>
    /// <param name="Hints">mpv's view of the track, for finding it inside the container.</param>
    /// <param name="MediaPath">The playing file's path, for embedded extraction; null for streams.</param>
    /// <param name="AutoPicked">True when nothing was selected and this track was chosen for search only.</param>
    public sealed record SelectedSubtitle(string? ExternalFile, EmbeddedSubtitles.TrackHints Hints, string? MediaPath,
        bool AutoPicked = false);

    /// <summary>One subtitle track as mpv reports it, for ranking when none is selected.</summary>
    public sealed record TrackCandidate(string? Codec, string? Lang, string? Title,
        bool External, bool IsDefault, bool IsForced);

    /// <summary>
    /// How good a track is to search when the user has none selected: text beats image, Persian
    /// then Arabic beats other languages (this app's subtitle work is Persian-first), a local
    /// external file beats embedded, the container's default beats the rest, and forced tracks
    /// (signs and foreign snippets only) go last.
    /// </summary>
    public static int RankTrack(TrackCandidate t)
    {
        int score = 0;
        if (EmbeddedSubtitles.IsImageCodec(t.Codec)) score -= 100;
        var lang = (t.Lang ?? "").Trim().ToLowerInvariant();
        var title = (t.Title ?? "").ToLowerInvariant();
        if (lang is "fa" or "fas" or "per" || title.Contains("persian") || title.Contains("farsi")) score += 50;
        else if (lang is "ar" or "ara" || title.Contains("arabic")) score += 40;
        else if (lang is "ur" or "urd") score += 20;
        if (t.External) score += 10;
        if (t.IsDefault) score += 15;
        if (t.IsForced || title.Contains("forced")) score -= 20;
        return score;
    }

    /// <summary>Index of the best track to search, or -1 when there are none. Ties keep mpv's order.</summary>
    public static int PickBestTrack(IReadOnlyList<TrackCandidate> tracks)
    {
        int best = -1, bestScore = int.MinValue;
        for (int i = 0; i < tracks.Count; i++)
        {
            int score = RankTrack(tracks[i]);
            if (score <= bestScore) continue;
            bestScore = score;
            best = i;
        }
        return best;
    }

    /// <summary>
    /// The selected subtitle track. When none is selected but tracks exist, the best one is
    /// picked for searching only (the user's actual selection in mpv is left alone), so Ctrl+F
    /// still works with subtitles switched off. Null only when the file has no subtitle tracks.
    /// </summary>
    public static SelectedSubtitle? SelectedTrack(Mpv m)
    {
        if (!int.TryParse(m.Get("track-list/count"), out var n)) return null;
        var media = m.Get("path");
        string? mediaPath = string.IsNullOrWhiteSpace(media) || media.Contains("://", StringComparison.Ordinal) ? null : media;
        var found = new List<(SelectedSubtitle Sub, TrackCandidate Candidate, bool Selected)>();
        int embeddedOrdinal = 0;
        for (int i = 0; i < n; i++)
        {
            if (m.Get($"track-list/{i}/type") != "sub") continue;
            var file = m.Get($"track-list/{i}/external-filename");
            bool externalFile = !string.IsNullOrWhiteSpace(file) && !file!.Contains("://", StringComparison.Ordinal);
            var hints = new EmbeddedSubtitles.TrackHints(
                m.Get($"track-list/{i}/codec"), m.Get($"track-list/{i}/lang"), m.Get($"track-list/{i}/title"),
                embeddedOrdinal,
                int.TryParse(m.Get($"track-list/{i}/ff-index"), out var ff) ? ff : null);
            if (!externalFile && string.IsNullOrWhiteSpace(file)) embeddedOrdinal++;
            var candidate = new TrackCandidate(hints.Codec, hints.Lang, hints.Title, externalFile,
                m.Get($"track-list/{i}/default") == "yes", m.Get($"track-list/{i}/forced") == "yes");
            found.Add((new SelectedSubtitle(externalFile ? file : null, hints, mediaPath),
                candidate, m.Get($"track-list/{i}/selected") == "yes"));
        }
        foreach (var f in found)
            if (f.Selected) return f.Sub;
        int best = PickBestTrack(found.Select(f => f.Candidate).ToList());
        return best < 0 ? null : found[best].Sub with { AutoPicked = true };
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

    /// <summary>
    /// Reads and parses a subtitle file, decoding UTF-8, UTF-16 and legacy Windows-1256 like
    /// <see cref="SubtitleBidi"/>. <paramref name="fps"/> is the video frame rate for frame-based
    /// MicroDVD .sub files, which carry no timing of their own.
    /// </summary>
    public static List<Cue> ParseFile(string path, double? fps = null) =>
        Parse(SubtitleBidi.DecodeBytes(File.ReadAllBytes(path)), fps);

    /// <summary>
    /// Parses subtitle text, detecting the format by content: ASS/SSA, TTML, SAMI, MicroDVD and
    /// SubViewer .sub, YouTube .sbv, and SRT/WebVTT timed blocks as the fallback.
    /// </summary>
    public static List<Cue> Parse(string? text, double? fps = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return new List<Cue>();
        var head = text.Length > 4096 ? text[..4096] : text;
        List<Cue> cues;
        if (head.Contains("[Events]", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("\nDialogue:", StringComparison.OrdinalIgnoreCase))
            cues = ParseAss(text);
        else if (head.Contains("<tt", StringComparison.OrdinalIgnoreCase) &&
                 head.Contains("ttml", StringComparison.OrdinalIgnoreCase))
            cues = ParseTtml(text);
        else if (head.Contains("<SAMI", StringComparison.OrdinalIgnoreCase) ||
                 head.Contains("<SYNC", StringComparison.OrdinalIgnoreCase))
            cues = ParseSami(text);
        else if (MicroDvdRegex().IsMatch(text))
            cues = ParseMicroDvd(text, fps);
        else if (head.Contains("[SUBTITLE]", StringComparison.OrdinalIgnoreCase) ||
                 SubViewerRegex().IsMatch(text))
            cues = ParseSubViewer(text);
        else if (SbvRegex().IsMatch(text))
            cues = ParseSbv(text);
        else
            cues = ParseTimedBlocks(text);
        cues.Sort((x, y) => x.Start.CompareTo(y.Start));
        return cues;
    }

    /// <summary>Cues whose text contains the phrase, ignoring case, accents and letter variants. Empty query, no results.</summary>
    public static List<Cue> Search(IReadOnlyList<Cue> cues, string? query, int limit = 200) =>
        Search(cues, query, limit, out _);

    /// <summary>
    /// Like <see cref="Search(IReadOnlyList{Cue}, string, int)"/>, also reporting whether more
    /// matches exist beyond <paramref name="limit"/>.
    /// </summary>
    public static List<Cue> Search(IReadOnlyList<Cue> cues, string? query, int limit, out bool truncated) =>
        SearchHits(cues, query, limit, out truncated).Select(h => h.Cue).ToList();

    /// <summary>
    /// Exact matches with their place in the cue list. A phrase split across two or three
    /// consecutive cues (the usual way a sentence is subtitled) matches as one result showing the
    /// combined text and jumping to the first cue; a phrase already inside a single cue is not
    /// reported again as a cross-cue match.
    /// </summary>
    public static List<Hit> SearchHits(IReadOnlyList<Cue> cues, string? query, int limit, out bool truncated)
    {
        truncated = false;
        var needle = Normalize(query);
        if (needle.Length == 0 || limit <= 0) return new List<Hit>();
        var needleTight = needle.Replace(" ", "");   // ZWNJ vs space vs nothing: "می‌خوام" must match however it was typed
        var texts = new string[cues.Count];
        for (int i = 0; i < cues.Count; i++) texts[i] = Normalize(cues[i].Text);
        bool Matches(string text) =>
            text.Contains(needle, StringComparison.Ordinal) ||
            text.Replace(" ", "").Contains(needleTight, StringComparison.Ordinal);
        var hits = new List<Hit>();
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
                    // The phrase must actually cross into this cue: if the later cues alone
                    // already contain it, that tighter match is reported at its own start.
                    if (Matches(string.Join(" ", texts.Skip(i + 1).Take(span - 1)))) break;
                    hit = new Cue(cues[i].Start, cues[i + span - 1].End,
                        string.Join(" ", cues.Skip(i).Take(span).Select(c => c.Text)));
                    hitSpan = span;
                    break;
                }
            }
            if (hit == null) continue;
            if (hits.Count >= limit) { truncated = true; break; }
            hits.Add(new Hit(hit, i, hitSpan));
            i += hitSpan - 1;   // the cues this match consumed do not match again on their own
        }
        return hits;
    }

    /// <summary>
    /// Closest lines when exact search finds nothing: the query may be misheard or mistyped, so
    /// each query word is scored against the cue's words by edit distance under the same folding
    /// as exact search, and cues averaging at least 0.72 (with no word below 0.5) are suggested,
    /// best first. Unrelated queries still return nothing. Short queries return nothing too:
    /// two letters are close to everything.
    /// </summary>
    public static List<Hit> FuzzySearch(IReadOnlyList<Cue> cues, string? query, int limit = 20)
    {
        var words = Words(Normalize(query));
        if (words.Length == 0 || string.Join("", words).Length < 3 || limit <= 0) return new List<Hit>();
        var scored = new List<Hit>();
        for (int i = 0; i < cues.Count; i++)
        {
            var cueWords = Words(Normalize(cues[i].Text));
            if (cueWords.Length == 0) continue;
            double total = 0, worst = 1;
            foreach (var word in words)
            {
                double best = 0;
                foreach (var candidate in cueWords)
                {
                    // Edit distance cannot beat the length gap; skip hopeless pairs without computing it.
                    if (Math.Abs(word.Length - candidate.Length) > Math.Max(2, word.Length / 3)) continue;
                    double score = candidate.Contains(word, StringComparison.Ordinal) ||
                                   word.Contains(candidate, StringComparison.Ordinal)
                        ? 1.0
                        : 1.0 - (double)EditDistance(word, candidate) / Math.Max(word.Length, candidate.Length);
                    if (score > best) best = score;
                    if (best >= 1.0) break;
                }
                total += best;
                if (best < worst) worst = best;
            }
            double average = total / words.Length;
            if (average >= 0.72 && worst >= 0.5) scored.Add(new Hit(cues[i], i, 1, average));
        }
        return scored.OrderByDescending(h => h.Score).ThenBy(h => h.Cue.Start).Take(limit).ToList();
    }

    // Normalized text to bare words: punctuation at the edges is not part of the word.
    static string[] Words(string normalized) => normalized
        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Select(w => w.Trim('.', ',', '!', '?', ';', ':', '"', '\'', '(', ')', '[', ']', '-'))
        .Where(w => w.Length > 0)
        .ToArray();

    // Levenshtein distance, two rows. Words are short, so this stays cheap per keystroke.
    static int EditDistance(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[b.Length];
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


    // MicroDVD .sub: {startFrame}{endFrame}text, lines joined with |. Timing is frames, so the
    // frame rate comes from the file's own {1}{1}fps declaration when present, else the video's
    // rate the caller passes, else the usual 23.976 film rate.
    static List<Cue> ParseMicroDvd(string text, double? fps)
    {
        double rate = fps is > 5 and < 120 ? fps.Value : 23.976;
        var rows = new List<(int Start, int End, string Text)>();
        foreach (Match m in MicroDvdRegex().Matches(text))
        {
            int start = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            int end = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            var body = m.Groups[3].Value.Trim();
            if (start == 1 && end == 1 && rows.Count == 0 &&
                double.TryParse(body, NumberStyles.Float, CultureInfo.InvariantCulture, out var declared) &&
                declared is > 5 and < 120)
            {
                rate = declared;   // {1}{1}23.976 declares the rate, it is not dialogue
                continue;
            }
            var plain = PlainText(body.Replace('|', ' '));
            if (plain.Length > 0) rows.Add((start, end, plain));
        }
        return rows.Select(r => new Cue(r.Start / rate, Math.Max(r.End, r.Start + 1) / rate, r.Text)).ToList();
    }

    // SubViewer .sub: a [SUBTITLE] header, then "hh:mm:ss.cc,hh:mm:ss.cc" lines with the text
    // under each, blank line between cues. [br] joins lines.
    static List<Cue> ParseSubViewer(string text) => ParseCommaTimed(text, SubViewerRegex());

    // YouTube .sbv: "h:mm:ss.mmm,h:mm:ss.mmm" lines with the text under each. Same shape as
    // SubViewer, so one reader serves both.
    static List<Cue> ParseSbv(string text) => ParseCommaTimed(text, SbvRegex());

    static List<Cue> ParseCommaTimed(string text, Regex timing)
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
            var plain = PlainText(string.Join(" ", body).Replace("[br]", " ", StringComparison.OrdinalIgnoreCase));
            if (plain.Length > 0) cues.Add(new Cue(start, end, plain));
            body.Clear();
        }
        while ((line = reader.ReadLine()) != null)
        {
            var m = timing.Match(line.Trim());
            if (m.Success)
            {
                Flush();
                start = ParseTime(m.Groups[1].Value);
                end = ParseTime(m.Groups[2].Value);
                inCue = true;
                continue;
            }
            if (line.Trim().Length == 0) { Flush(); inCue = false; continue; }
            if (inCue) body.Add(line.Trim());
        }
        Flush();
        return cues;
    }

    // SAMI .smi: <SYNC Start=milliseconds> blocks holding <P Class=...> text. A cue runs until
    // the next SYNC (capped, so a long pause does not stretch it); an empty SYNC clears the
    // screen and is not dialogue. Multi-language files carry one class per language: the class
    // with the most lines wins, so the search reads one language, not every language interleaved.
    static List<Cue> ParseSami(string text)
    {
        var syncs = SamiSyncRegex().Matches(text);
        var entries = new List<(double Start, string Class, string Text)>();
        var clears = new List<double>();   // empty SYNCs: the screen clears here, ending the cue
        for (int i = 0; i < syncs.Count; i++)
        {
            int from = syncs[i].Index + syncs[i].Length;
            int to = i + 1 < syncs.Count ? syncs[i + 1].Index : text.Length;
            var block = text[from..to];
            var cls = SamiClassRegex().Match(block);
            var plain = PlainText(block.Replace("<br>", " ", StringComparison.OrdinalIgnoreCase)
                .Replace("<BR>", " ", StringComparison.Ordinal));
            double start = double.Parse(syncs[i].Groups[1].Value, CultureInfo.InvariantCulture) / 1000.0;
            if (plain.Length == 0) { clears.Add(start); continue; }
            entries.Add((start, cls.Success ? cls.Groups[1].Value : "", plain));
        }
        if (entries.Count == 0) return new List<Cue>();
        var mainClass = entries.GroupBy(e => e.Class, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count()).First().Key;
        var chosen = entries.Where(e => e.Class.Equals(mainClass, StringComparison.OrdinalIgnoreCase)).ToList();
        var cues = new List<Cue>();
        for (int i = 0; i < chosen.Count; i++)
        {
            double next = i + 1 < chosen.Count ? chosen[i + 1].Start : chosen[i].Start + 4;
            double clear = clears.FirstOrDefault(c => c > chosen[i].Start, double.MaxValue);
            cues.Add(new Cue(chosen[i].Start,
                Math.Min(Math.Min(next, clear), chosen[i].Start + 10), chosen[i].Text));
        }
        return cues;
    }

    // TTML .ttml/.dfxp: XML <p begin end> cues, namespace-agnostic. Times are clock times
    // (hh:mm:ss.mmm, optionally :frames) or offset times (12.5s, 500ms, 2m, frames, ticks).
    // Malformed XML reads as no cues rather than throwing into playback.
    static List<Cue> ParseTtml(string text)
    {
        XDocument doc;
        try { doc = XDocument.Parse(text); }
        catch (System.Xml.XmlException) { return new List<Cue>(); }
        var root = doc.Root;
        if (root == null) return new List<Cue>();
        double frameRate = AttrDouble(root, "frameRate") ?? 25;
        double tickRate = AttrDouble(root, "tickRate") ?? 1;
        var cues = new List<Cue>();
        foreach (var p in root.Descendants().Where(e => e.Name.LocalName == "p"))
        {
            double? begin = TtmlTime(Attr(p, "begin"), frameRate, tickRate);
            if (begin == null) continue;
            double end = TtmlTime(Attr(p, "end"), frameRate, tickRate)
                ?? begin.Value + (TtmlTime(Attr(p, "dur"), frameRate, tickRate) ?? 4);
            var plain = PlainText(TtmlText(p));
            if (plain.Length > 0) cues.Add(new Cue(begin.Value, Math.Max(end, begin.Value), plain));
        }
        return cues;
    }

    static string? Attr(XElement e, string localName) =>
        e.Attributes().FirstOrDefault(a => a.Name.LocalName == localName)?.Value;

    static double? AttrDouble(XElement e, string localName) =>
        double.TryParse(Attr(e, localName), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    // Text of a TTML cue: text nodes and <br/> as spaces, spans flattened.
    static string TtmlText(XNode node)
    {
        var sb = new StringBuilder();
        void Walk(XNode n)
        {
            if (n is XText t) sb.Append(t.Value);
            else if (n is XElement e)
            {
                if (e.Name.LocalName == "br") { sb.Append(' '); return; }
                foreach (var child in e.Nodes()) Walk(child);
            }
        }
        Walk(node);
        return sb.ToString();
    }

    static double? TtmlTime(string? value, double frameRate, double tickRate)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        if (value.Contains(':'))
        {
            var parts = value.Split(':');
            // hh:mm:ss.mmm, or hh:mm:ss:frames with the document's frame rate.
            if (parts.Length == 4 &&
                double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var frames))
                return ParseTime(string.Join(":", parts[..3])) + frames / frameRate;
            return ParseTime(value);
        }
        var m = Regex.Match(value, @"^([\d.]+)(h|ms|m|s|f|t)$");
        if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var amount)) return null;
        return m.Groups[2].Value switch
        {
            "h" => amount * 3600,
            "m" => amount * 60,
            "s" => amount,
            "ms" => amount / 1000,
            "f" => amount / frameRate,
            "t" => amount / tickRate,
            _ => null,
        };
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
