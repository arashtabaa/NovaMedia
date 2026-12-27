using System.Windows.Media;

namespace Lumina.Subtitles;

/// <summary>One row in the font picker. Custom marks a saved name that is not an installed family.</summary>
public sealed record FontChoice(string Name, bool PersianCapable, bool Custom = false);

/// <summary>
/// The installed font families for the subtitle font picker, each checked for real Persian
/// glyphs so a font that would render boxes or a fallback face is easy to spot and filter out.
/// The filtering and coverage rules are pure and tested; only <see cref="Installed"/> touches WPF.
/// </summary>
public static class FontCatalog
{
    /// <summary>
    /// The letters that separate Persian from plain Arabic, plus the everyday Persian forms of
    /// yeh and kaf. A family that has all of these can set a Persian subtitle line by itself.
    /// </summary>
    public static readonly int[] PersianCodepoints =
    {
        0x067E, // peh
        0x0686, // cheh
        0x0698, // jeh
        0x06AF, // gaf
        0x06A9, // keheh, the Persian kaf
        0x06CC, // farsi yeh
    };

    /// <summary>True when a character-to-glyph map covers every Persian letter above.</summary>
    public static bool CoversPersian(IReadOnlyDictionary<int, ushort> characterToGlyphMap) =>
        PersianCodepoints.All(characterToGlyphMap.ContainsKey);

    /// <summary>
    /// The list as the picker shows it, in name order with duplicates and blanks removed.
    /// The saved name is always present: in its alphabetical place when it is an installed
    /// family, or first and marked custom when it is not, so opening the picker can never lose it.
    /// </summary>
    public static List<FontChoice> WithCurrent(IEnumerable<FontChoice> installed, string current)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<FontChoice>();
        foreach (var f in installed)
        {
            if (string.IsNullOrWhiteSpace(f.Name) || !seen.Add(f.Name.Trim())) continue;
            list.Add(f with { Name = f.Name.Trim() });
        }
        list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

        var name = current.Trim();
        if (name.Length == 0) return list;
        var at = list.FindIndex(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
        // Keep the saved spelling, not the family's: mpv was given exactly this string.
        if (at >= 0) list[at] = list[at] with { Name = name };
        else list.Insert(0, new FontChoice(name, PersianCapable: false, Custom: true));
        return list;
    }

    /// <summary>Search by name, optionally only Persian-capable families. The current custom name always survives the filter.</summary>
    public static List<FontChoice> Filter(IEnumerable<FontChoice> choices, string query, bool persianOnly)
    {
        var q = query.Trim();
        return choices.Where(f =>
            (f.Custom || !persianOnly || f.PersianCapable) &&
            (q.Length == 0 || f.Name.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    /// <summary>Every installed family with its Persian coverage. Slow enough to run off the UI thread.</summary>
    public static List<FontChoice> Installed()
    {
        var list = new List<FontChoice>();
        foreach (var family in Fonts.SystemFontFamilies)
        {
            var name = family.Source;
            if (string.IsNullOrWhiteSpace(name)) continue;
            list.Add(new FontChoice(name, HasPersianGlyphs(family)));
        }
        return list;
    }

    static bool HasPersianGlyphs(FontFamily family)
    {
        try
        {
            foreach (var typeface in family.GetTypefaces())
            {
                if (typeface.TryGetGlyphTypeface(out var glyphs) && CoversPersian(glyphs.CharacterToGlyphMap))
                    return true;
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.IO.IOException or NotSupportedException)
        {
            // A family Windows lists but cannot open simply is not marked Persian-capable.
        }
        return false;
    }
}
