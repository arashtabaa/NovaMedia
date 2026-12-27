using System.Globalization;
using Lumina.Settings;

namespace Lumina.Subtitles;

/// <summary>
/// How plain subtitles look: the Appearance settings as one value, and how they reach mpv.
/// The background is a composite (a box style plus a colour with alpha), so it is computed in
/// one place instead of three settings each emitting half of it and fighting over order.
/// Styled ASS subtitles keep their own look; mpv only applies these to plain subtitles.
/// </summary>
public sealed record SubtitleAppearance(
    string Font, double Size, bool Bold, string Color,
    double Outline, string OutlineColor, bool Shadow, double Position,
    bool Background, double BackgroundOpacity, string BackgroundColor)
{
    public static SubtitleAppearance FromSettings() => new(
        AppSettings.Get("subtitles.font"),
        AppSettings.Num("subtitles.size"),
        AppSettings.Bool("subtitles.bold"),
        AppSettings.Get("subtitles.color"),
        AppSettings.Num("subtitles.outline"),
        AppSettings.Get("subtitles.outlineColor"),
        AppSettings.Bool("subtitles.shadow"),
        AppSettings.Num("subtitles.position"),
        AppSettings.Bool("subtitles.background"),
        AppSettings.Num("subtitles.backgroundOpacity"),
        AppSettings.Get("subtitles.backgroundColor"));

    /// <summary>Every Appearance key, so the host knows a change is worth pushing to a running player.</summary>
    public static bool IsAppearanceKey(string key) => key is
        "subtitles.font" or "subtitles.size" or "subtitles.bold" or "subtitles.color" or
        "subtitles.outline" or "subtitles.outlineColor" or "subtitles.shadow" or "subtitles.position" or
        "subtitles.background" or "subtitles.backgroundOpacity" or "subtitles.backgroundColor";

    /// <summary>Opacity percent as the alpha byte mpv wants in #AARRGGBB: 0 is invisible, 100 is solid.</summary>
    public static string AlphaHex(double opacityPercent)
    {
        var alpha = (int)Math.Round(Math.Clamp(opacityPercent, 0, 100) / 100.0 * 255);
        return alpha.ToString("X2", CultureInfo.InvariantCulture);
    }

    /// <summary>The sub-back-color value: the chosen colour carrying the chosen opacity as alpha.</summary>
    public string BackColorValue => "#" + AlphaHex(BackgroundOpacity) + CleanHex(BackgroundColor);

    static string CleanHex(string hex)
    {
        var h = hex.Trim().TrimStart('#');
        return h.Length == 6 && h.All(Uri.IsHexDigit) ? h.ToUpperInvariant() : "000000";
    }

    /// <summary>
    /// The mpv option lines for the background at startup. Off emits nothing, so the shipped
    /// mpv.conf baseline (outline and shadow, no box) stands exactly as before this setting existed.
    /// </summary>
    public string[] BackgroundLines() => Background
        ? new[] { "sub-border-style=background-box", "sub-back-color=" + BackColorValue }
        : Array.Empty<string>();

    /// <summary>
    /// The properties to push to a running player when one Appearance setting changes. Only that
    /// setting's own property goes, so a font change never stomps a per-file position or scale;
    /// the three background settings always push the style and colour together, coherently.
    /// Turning the background off pushes the outline-and-shadow style back explicitly, because
    /// the running player still has the box until it is told otherwise.
    /// </summary>
    public (string Name, string Value)[] LiveProperties(string changedKey) => changedKey switch
    {
        "subtitles.font" => new[] { ("sub-font", Font) },
        "subtitles.size" => new[] { ("sub-font-size", Catalog.Num(Size)) },
        "subtitles.bold" => new[] { ("sub-bold", Bold ? "yes" : "no") },
        "subtitles.color" => new[] { ("sub-color", "#" + CleanHex(Color)) },
        "subtitles.outline" => new[] { ("sub-border-size", Catalog.Num(Outline)) },
        "subtitles.outlineColor" => new[] { ("sub-border-color", "#" + CleanHex(OutlineColor)) },
        "subtitles.shadow" => new[] { ("sub-shadow-offset", Shadow ? "1" : "0") },
        "subtitles.position" => new[] { ("sub-pos", Catalog.Num(Position)) },
        "subtitles.background" or "subtitles.backgroundOpacity" or "subtitles.backgroundColor" => new[]
        {
            ("sub-border-style", Background ? "background-box" : "outline-and-shadow"),
            ("sub-back-color", BackColorValue),
        },
        _ => Array.Empty<(string, string)>(),
    };
}
