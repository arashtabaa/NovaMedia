using System.Text.Json;

namespace Lumina.Subtitles;

/// <summary>
/// Recent dialogue search queries, most recent first. Pure list handling like
/// <see cref="Lumina.Windows.RecentFiles"/>; storage (Db key-value) is the caller's.
/// Two queries count as the same when they fold to the same text, so "Café" and
/// "cafe", or the same Persian phrase typed with Arabic letters, keep one entry.
/// </summary>
public static class DialogueSearchHistory
{
    public const int Max = 20;
    public const string KvKey = "dialogue_search_history";

    /// <summary>Record a query that led to a jump: trimmed, moved to the front, capped.</summary>
    public static List<string> Add(IEnumerable<string> current, string? query, int max = Max)
    {
        var q = query?.Trim();
        if (string.IsNullOrEmpty(q)) return Clean(current, max);
        var list = new List<string> { q };
        list.AddRange(Clean(current, max).Where(p => !Same(p, q)));
        return list.Take(max).ToList();
    }

    /// <summary>Remove one entry (exact match, as shown in the list).</summary>
    public static List<string> Remove(IEnumerable<string> current, string entry) =>
        Clean(current, Max).Where(p => !string.Equals(p, entry, StringComparison.Ordinal)).ToList();

    public static string Serialize(IEnumerable<string> list) => JsonSerializer.Serialize(Clean(list, Max));

    /// <summary>Stored value back to a list; anything corrupt or unexpected reads as empty.</summary>
    public static List<string> Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return Clean(JsonSerializer.Deserialize<List<string>>(json) ?? new(), Max); }
        catch (JsonException) { return new(); }
    }

    static bool Same(string a, string b) =>
        string.Equals(DialogueSearch.Normalize(a), DialogueSearch.Normalize(b), StringComparison.Ordinal);

    // Trim, drop blanks and folded duplicates, cap. Stored data is never trusted as-is.
    static List<string> Clean(IEnumerable<string> list, int max)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var clean = new List<string>();
        foreach (var raw in list)
        {
            var q = raw?.Trim();
            if (string.IsNullOrEmpty(q) || !seen.Add(DialogueSearch.Normalize(q))) continue;
            clean.Add(q);
            if (clean.Count >= max) break;
        }
        return clean;
    }
}
