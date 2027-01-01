using System.Globalization;
using System.Text;
using Lumina.Subtitles;

namespace Lumina.LanguageLab;

public enum WordVerdict { Correct, Missed, Substituted, Extra }

public sealed record ScoredWord(string Expected, string? Heard, WordVerdict Verdict, double? Start, double? End);

public sealed record ShadowingResult(
    int Score,
    IReadOnlyList<ScoredWord> Words,
    string HeardText,
    double? HeardSeconds,
    double? ExpectedSeconds,
    string Summary);

/// <summary>
/// Word-level shadowing score: aligns what tinyasr heard with the subtitle line, so missed and
/// substituted words can be highlighted. This judges words and rhythm, not fine accent.
/// </summary>
public static class ShadowingScore
{
    public sealed record HeardWord(string Text, double Start, double End);

    public static string[] Words(string? text) =>
        Normalize(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var folded = DialogueSearch.Normalize(text);
        var sb = new StringBuilder(folded.Length);
        foreach (var ch in folded)
        {
            if (char.IsLetterOrDigit(ch) || char.IsWhiteSpace(ch)) sb.Append(ch);
            else if (ch is '\'' or '’') { /* don't -> dont, matching ASR output */ }
            else sb.Append(' ');
        }
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    public static ShadowingResult Score(string expected, IReadOnlyList<HeardWord> heard, double? expectedSeconds = null)
    {
        var want = Words(expected);
        var got = heard.Select(h => (Word: Normalize(h.Text), h.Start, h.End)).Where(h => h.Word.Length > 0).ToList();
        if (want.Length == 0)
            return new ShadowingResult(0, Array.Empty<ScoredWord>(), string.Join(' ', got.Select(g => g.Word)), null, expectedSeconds, "No subtitle line to practise.");

        // Levenshtein alignment over words.
        int n = want.Length, m = got.Count;
        var cost = new int[n + 1, m + 1];
        for (int i = 0; i <= n; i++) cost[i, 0] = i;
        for (int j = 0; j <= m; j++) cost[0, j] = j;
        for (int i = 1; i <= n; i++)
            for (int j = 1; j <= m; j++)
            {
                int sub = cost[i - 1, j - 1] + (want[i - 1] == got[j - 1].Word ? 0 : 1);
                cost[i, j] = Math.Min(sub, Math.Min(cost[i - 1, j] + 1, cost[i, j - 1] + 1));
            }

        var words = new List<ScoredWord>();
        int x = n, y = m, correct = 0;
        while (x > 0 || y > 0)
        {
            if (x > 0 && y > 0 && cost[x, y] == cost[x - 1, y - 1] + (want[x - 1] == got[y - 1].Word ? 0 : 1))
            {
                bool ok = want[x - 1] == got[y - 1].Word;
                if (ok) correct++;
                words.Add(new ScoredWord(want[x - 1], got[y - 1].Word, ok ? WordVerdict.Correct : WordVerdict.Substituted, got[y - 1].Start, got[y - 1].End));
                x--; y--;
            }
            else if (x > 0 && cost[x, y] == cost[x - 1, y] + 1)
            {
                words.Add(new ScoredWord(want[x - 1], null, WordVerdict.Missed, null, null));
                x--;
            }
            else
            {
                words.Add(new ScoredWord("", got[y - 1].Word, WordVerdict.Extra, got[y - 1].Start, got[y - 1].End));
                y--;
            }
        }
        words.Reverse();
        int extra = words.Count(w => w.Verdict == WordVerdict.Extra);
        int score = (int)Math.Round(100.0 * correct / Math.Max(want.Length, correct + extra));
        double? heardSeconds = got.Count > 0 ? Math.Max(0, got[^1].End - got[0].Start) : null;
        string summary = score switch
        {
            >= 95 => "Excellent. That line is yours.",
            >= 80 => "Very close. Polish the marked words.",
            >= 60 => "Good attempt. Repeat it slowly once, then at film speed.",
            > 0 => "Keep going. Listen once more and shadow it word by word.",
            _ => "Nothing matched yet. Play the line and repeat it in smaller pieces.",
        };
        if (heardSeconds is { } hs && expectedSeconds is { } es && es > 0.5)
        {
            var ratio = hs / es;
            summary += ratio switch
            {
                < 0.75 => " You were much faster than the actor.",
                > 1.35 => " You were slower than the actor; tighten the pauses.",
                _ => " Your rhythm was close to the actor.",
            };
        }
        return new ShadowingResult(score, words, string.Join(' ', got.Select(g => g.Word)), heardSeconds, expectedSeconds, summary);
    }

    public static string FormatSeconds(double? seconds) =>
        seconds is { } s ? s.ToString("0.0", CultureInfo.InvariantCulture) + "s" : "-";
}
