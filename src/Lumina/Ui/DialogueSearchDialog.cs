using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Lumina.Player;
using Lumina.Subtitles;

namespace Lumina;

/// <summary>
/// Search-the-dialogue sheet shown over playback (Ctrl+F): type a phrase from the current
/// subtitle, pick a line, and playback jumps to it. Built on ConfirmDialog so it inherits the
/// theme, keyboard/air-mouse navigation and fullscreen behaviour of the other player dialogs.
/// Playback is paused by the caller while this is open.
/// </summary>
public static class DialogueSearchDialog
{
    const int ResultLimit = 200;

    /// <summary>Returns the cue to jump to, or null when cancelled.</summary>
    public static DialogueSearch.Cue? Show(Window? owner, IReadOnlyList<DialogueSearch.Cue> cues, string subtitleName)
    {
        var box = new TextBox { Style = (Style)Application.Current.FindResource("Lumina.Input"), Tag = "Type a line from the film" };
        System.Windows.Automation.AutomationProperties.SetName(box, "Search dialogue");
        var status = new TextBlock
        {
            Text = $"{cues.Count} lines in {subtitleName}. Enter jumps to the selected match.",
            Style = (Style)Application.Current.FindResource("Lumina.Text.Caption"),
            Margin = new Thickness(2, 12, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        var list = new ListBox
        {
            MaxHeight = 320,
            Margin = new Thickness(0, 10, 0, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        System.Windows.Automation.AutomationProperties.SetName(list, "Matching lines");

        var panel = new StackPanel();
        panel.Children.Add(box);
        panel.Children.Add(status);
        panel.Children.Add(list);

        var hits = new List<DialogueSearch.Cue>();
        var dialog = ConfirmDialog.Form(owner, "Search dialogue", "Jump to line", panel, width: 680);
        dialog.OkBtn.IsEnabled = false;

        void Refresh()
        {
            hits = DialogueSearch.Search(cues, box.Text, ResultLimit, out bool truncated);
            list.Items.Clear();
            foreach (var cue in hits) list.Items.Add(Row(cue, box.Text));
            if (list.Items.Count > 0) list.SelectedIndex = 0;
            dialog.OkBtn.IsEnabled = hits.Count > 0;
            status.Text = box.Text.Trim().Length == 0
                ? $"{cues.Count} lines in {subtitleName}. Enter jumps to the selected match."
                : hits.Count == 0
                    ? "No line matches that."
                    : truncated
                        ? $"{ResultLimit}+ matching lines. Keep typing to narrow it down."
                        : hits.Count == 1 ? "1 matching line." : $"{hits.Count} matching lines.";
        }

        box.TextChanged += (_, _) =>
        {
            // Persian/Arabic/Hebrew queries read right-to-left, so the field flips with the text.
            bool rtl = box.Text.Any(c => c >= '\u0590' && c <= '\u08FF');
            box.FlowDirection = rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            box.TextAlignment = rtl ? TextAlignment.Right : TextAlignment.Left;
            Refresh();
        };
        list.MouseDoubleClick += (_, _) => { if (list.SelectedIndex >= 0) dialog.OnOk(null!, null!); };
        dialog.Loaded += (_, _) => box.Focus();

        // Arrow keys move through the matches without leaving the search box, and Enter jumps to
        // the selected row. ConfirmDialog's own PreviewKeyDown runs first and would move focus
        // instead, so this handler also runs for already-handled keys and takes the keys back.
        dialog.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler((_, e) =>
        {
            bool inSearch = ReferenceEquals(Keyboard.FocusedElement, box) ||
                DialogNav.FindAncestor<ListBox>(Keyboard.FocusedElement as DependencyObject) == list;
            if (inSearch && e.Key is Key.Down or Key.Up or Key.PageDown or Key.PageUp)
            {
                if (hits.Count == 0) return;
                int step = e.Key switch { Key.Down => 1, Key.Up => -1, Key.PageDown => 10, _ => -10 };
                list.SelectedIndex = Math.Clamp(list.SelectedIndex + step, 0, hits.Count - 1);
                list.ScrollIntoView(list.Items[list.SelectedIndex]);
                box.Focus();
                e.Handled = true;
            }
            else if (inSearch && e.Key == Key.Enter && hits.Count > 0)
            {
                dialog.OnOk(null!, null!);
                e.Handled = true;
            }
        }), handledEventsToo: true);

        if (dialog.ShowDialog() != true || hits.Count == 0) return null;
        return hits[Math.Clamp(list.SelectedIndex, 0, hits.Count - 1)];
    }

    static ListBoxItem Row(DialogueSearch.Cue cue, string query)
    {
        var time = new TextBlock
        {
            Text = Timecode.Format(cue.Start),
            Style = (Style)Application.Current.FindResource("Lumina.Text.Caption"),
            Width = 64,
            VerticalAlignment = VerticalAlignment.Top,
        };
        var text = new TextBlock
        {
            Style = (Style)Application.Current.FindResource("Lumina.Text.Muted"),
            TextWrapping = TextWrapping.Wrap,
            FlowDirection = cue.Text.Any(c => c >= '\u0590' && c <= '\u08FF') ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
        };
        // The matched words in accent bold; plain text when the span cannot be pointed at.
        if (DialogueSearch.FindMatchSpan(cue.Text, query) is { } span)
        {
            if (span.Start > 0) text.Inlines.Add(new Run(cue.Text[..span.Start]));
            text.Inlines.Add(new Run(cue.Text.Substring(span.Start, span.Length))
            {
                FontWeight = FontWeights.Bold,
                Foreground = (Brush)Application.Current.FindResource("Lumina.Brush.Accent"),
            });
            int rest = span.Start + span.Length;
            if (rest < cue.Text.Length) text.Inlines.Add(new Run(cue.Text[rest..]));
        }
        else text.Text = cue.Text;
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(text, 1);
        grid.Children.Add(time);
        grid.Children.Add(text);
        return new ListBoxItem { Content = grid, Padding = new Thickness(8, 6, 8, 6) };
    }
}
