using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Lumina.Subtitles;

namespace Lumina;

/// <summary>
/// A sample subtitle line over a dark, scene-like gradient, styled from the Appearance settings.
/// It is an honest approximation: mpv draws the real line, this only shows font, size, weight,
/// colours, outline and background box closely enough to choose by.
/// </summary>
public sealed class SubtitlePreview : Border
{
    public const string PersianSample = "بعضی راه ها را فقط یک بار میشود رفت.";
    public const string EnglishSample = "The quick brown fox jumps over the lazy dog.";

    readonly Border _box;
    readonly StackPanel _lines;
    readonly TextBlock _persian;
    readonly TextBlock _english;
    readonly Grid _stage;

    public SubtitlePreview()
    {
        Height = 148;
        CornerRadius = new CornerRadius(14);
        ClipToBounds = true;
        BorderThickness = new Thickness(1);
        SetResourceReference(BorderBrushProperty, "Lumina.Brush.Border");
        // A bright, busy backdrop on purpose: a background box and an outline earn their keep here.
        Background = new LinearGradientBrush(
            new GradientStopCollection
            {
                new(Color.FromRgb(0x1B, 0x2A, 0x4A), 0),
                new(Color.FromRgb(0x7A, 0x3B, 0x2E), 0.55),
                new(Color.FromRgb(0xE8, 0xA0, 0x4C), 1),
            },
            new Point(0, 0), new Point(1, 1));

        _persian = new TextBlock
        {
            Text = PersianSample,
            FlowDirection = FlowDirection.RightToLeft,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        _english = new TextBlock
        {
            Text = EnglishSample,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        _lines = new StackPanel { Children = { _persian, _english } };
        _box = new Border { Child = _lines, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 640 };
        _stage = new Grid { Margin = new Thickness(18, 10, 18, 10), Children = { _box } };
        Child = _stage;
        System.Windows.Automation.AutomationProperties.SetName(this, "Subtitle preview");
        Refresh(SubtitleAppearance.FromSettings());
    }

    /// <summary>
    /// Restyle the sample. A font override lets the picker preview a candidate before it is chosen;
    /// an added font must come as a family loaded from its file, since Windows does not know its name.
    /// </summary>
    public void Refresh(SubtitleAppearance a, string? fontOverride = null, FontFamily? familyOverride = null)
    {
        var family = familyOverride
            ?? UserFonts.PreviewFamilyFor(string.IsNullOrWhiteSpace(fontOverride) ? a.Font : fontOverride)
            ?? new FontFamily(string.IsNullOrWhiteSpace(fontOverride) ? a.Font : fontOverride);
        // mpv sizes are for a 720-line picture; the preview stage is shorter, so scale to fit it.
        var size = Math.Clamp(a.Size * 0.52, 13, 40);
        foreach (var line in new[] { _persian, _english })
        {
            line.FontFamily = family;
            line.FontSize = size;
            line.FontWeight = a.Bold ? FontWeights.Bold : FontWeights.Normal;
            line.Foreground = new SolidColorBrush(ParseHex(a.Color, Colors.White));
            line.LineHeight = size * 1.35;
        }

        if (a.Background)
        {
            var bg = ParseHex(a.BackgroundColor, Colors.Black);
            bg.A = (byte)Math.Round(Math.Clamp(a.BackgroundOpacity, 0, 100) / 100.0 * 255);
            _box.Background = new SolidColorBrush(bg);
            var pad = 4 + a.Outline * 3;
            _box.Padding = new Thickness(pad + 6, pad * 0.6, pad + 6, pad * 0.6);
            _box.CornerRadius = new CornerRadius(6);
            _lines.Effect = null;
        }
        else
        {
            _box.Background = Brushes.Transparent;
            _box.Padding = new Thickness(0);
            // A zero-depth shadow in the outline colour is the closest WPF gets to mpv's outline.
            _lines.Effect = a.Outline > 0 || a.Shadow
                ? new DropShadowEffect
                {
                    Color = ParseHex(a.OutlineColor, Colors.Black),
                    BlurRadius = Math.Max(1, a.Outline * 2.2),
                    ShadowDepth = a.Shadow ? 2 : 0,
                    Opacity = 0.95,
                }
                : null;
        }

        // Position is a percent of the picture height, 100 at the bottom like mpv's sub-pos.
        var frac = Math.Clamp(a.Position, 0, 100) / 100.0;
        _box.VerticalAlignment = frac < 0.34 ? VerticalAlignment.Top
            : frac > 0.67 ? VerticalAlignment.Bottom
            : VerticalAlignment.Center;
    }

    static Color ParseHex(string hex, Color fallback)
    {
        var h = hex.Trim().TrimStart('#');
        if (h.Length != 6 || !h.All(Uri.IsHexDigit)) return fallback;
        return Color.FromRgb(
            Convert.ToByte(h[..2], 16), Convert.ToByte(h[2..4], 16), Convert.ToByte(h[4..6], 16));
    }
}
