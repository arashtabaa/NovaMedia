using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Lumina.Library;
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

        // Recent searches header, shown only while the box is empty and history exists.
        var historyTitle = new TextBlock
        {
            Text = "Recent searches",
            Style = (Style)Application.Current.FindResource("Lumina.Text.Caption"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var clearAll = new Button
        {
            Content = "Clear all",
            Style = (Style)Application.Current.FindResource("Lumina.Btn.Link"),
            HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(8, 2, 8, 2),
        };
        System.Windows.Automation.AutomationProperties.SetName(clearAll, "Clear all recent searches");
        var historyHeader = new Grid { Margin = new Thickness(2, 10, 0, 0), Visibility = Visibility.Collapsed };
        historyHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        historyHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(clearAll, 1);
        historyHeader.Children.Add(historyTitle);
        historyHeader.Children.Add(clearAll);

        var panel = new StackPanel();
        panel.Children.Add(box);
        panel.Children.Add(status);
        panel.Children.Add(historyHeader);
        panel.Children.Add(list);

        var hits = new List<DialogueSearch.Cue>();
        var history = LoadHistory();
        bool HistoryMode() => box.Text.Trim().Length == 0 && history.Count > 0;
        var dialog = ConfirmDialog.Form(owner, "Search dialogue", "Jump to line", panel, width: 680);
        dialog.OkBtn.IsEnabled = false;

        void SaveHistory()
        {
            try { Db.KvSet(DialogueSearchHistory.KvKey, DialogueSearchHistory.Serialize(history)); }
            catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or System.IO.IOException)
            { Lumina.Diagnostics.Log.Error("Could not save dialogue search history", e); }
        }

        void Refresh()
        {
            list.Items.Clear();
            if (HistoryMode())
            {
                hits = new List<DialogueSearch.Cue>();
                foreach (var entry in history) list.Items.Add(HistoryRow(entry));
                if (list.Items.Count > 0) list.SelectedIndex = 0;
                dialog.OkBtn.IsEnabled = false;
                historyHeader.Visibility = Visibility.Visible;
                System.Windows.Automation.AutomationProperties.SetName(list, "Recent searches");
                status.Text = $"{cues.Count} lines in {subtitleName}. Pick a recent search or type a line.";
                return;
            }
            historyHeader.Visibility = Visibility.Collapsed;
            System.Windows.Automation.AutomationProperties.SetName(list, "Matching lines");
            hits = DialogueSearch.Search(cues, box.Text, ResultLimit, out bool truncated);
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

        void UseHistoryEntry(string entry)
        {
            box.Text = entry;   // TextChanged refreshes into results mode
            box.Focus();
            box.CaretIndex = box.Text.Length;
        }

        void RemoveHistoryEntry(string entry)
        {
            history = DialogueSearchHistory.Remove(history, entry);
            SaveHistory();
            Refresh();
            box.Focus();
        }

        // Rows are rebuilt on every Refresh, so their handlers are wired here by index.
        ListBoxItem HistoryRow(string entry)
        {
            var text = new TextBlock
            {
                Text = entry,
                Style = (Style)Application.Current.FindResource("Lumina.Text.Muted"),
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                FlowDirection = entry.Any(c => c >= '\u0590' && c <= '\u08FF') ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
            };
            var trash = new Button
            {
                Style = (Style)Application.Current.FindResource("Lumina.Btn.Icon"),
                Width = 32,
                Height = 32,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Remove from history",
                Content = new Wpf.Ui.Controls.SymbolIcon
                {
                    Symbol = Wpf.Ui.Controls.SymbolRegular.Delete24,
                    FontSize = 15,
                    Foreground = (Brush)Application.Current.FindResource("Lumina.Brush.TextMuted"),
                },
            };
            System.Windows.Automation.AutomationProperties.SetName(trash, $"Remove \"{entry}\" from history");
            trash.Click += (_, _) => RemoveHistoryEntry(entry);
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(trash, 1);
            grid.Children.Add(text);
            grid.Children.Add(trash);
            var item = new ListBoxItem { Content = grid, Padding = new Thickness(8, 4, 8, 4) };
            item.MouseLeftButtonUp += (_, e) =>
            {
                // The trash button handles its own click; anywhere else on the row reuses the search.
                if (DialogNav.FindAncestor<Button>(e.OriginalSource as DependencyObject) == null)
                    UseHistoryEntry(entry);
            };
            return item;
        }

        clearAll.Click += (_, _) =>
        {
            history = new List<string>();
            SaveHistory();
            Refresh();
            box.Focus();
        };

        box.TextChanged += (_, _) =>
        {
            // Persian/Arabic/Hebrew queries read right-to-left, so the field flips with the text.
            bool rtl = box.Text.Any(c => c >= '\u0590' && c <= '\u08FF');
            box.FlowDirection = rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            box.TextAlignment = rtl ? TextAlignment.Right : TextAlignment.Left;
            Refresh();
        };
        list.MouseDoubleClick += (_, _) => { if (!HistoryMode() && list.SelectedIndex >= 0) dialog.OnOk(null!, null!); };
        Refresh();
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
                int count = HistoryMode() ? history.Count : hits.Count;
                if (count == 0) return;
                int step = e.Key switch { Key.Down => 1, Key.Up => -1, Key.PageDown => 10, _ => -10 };
                list.SelectedIndex = Math.Clamp(list.SelectedIndex + step, 0, count - 1);
                list.ScrollIntoView(list.Items[list.SelectedIndex]);
                box.Focus();
                e.Handled = true;
            }
            else if (inSearch && e.Key == Key.Enter && HistoryMode() && list.SelectedIndex >= 0)
            {
                UseHistoryEntry(history[list.SelectedIndex]);
                e.Handled = true;
            }
            else if (inSearch && e.Key == Key.Delete && HistoryMode() && list.SelectedIndex >= 0)
            {
                RemoveHistoryEntry(history[list.SelectedIndex]);
                e.Handled = true;
            }
            else if (inSearch && e.Key == Key.Enter && hits.Count > 0)
            {
                dialog.OnOk(null!, null!);
                e.Handled = true;
            }
        }), handledEventsToo: true);

        if (dialog.ShowDialog() != true || hits.Count == 0) return null;
        // Only a search that actually jumps is remembered, never keystrokes or a cancel.
        history = DialogueSearchHistory.Add(history, box.Text);
        SaveHistory();
        return hits[Math.Clamp(list.SelectedIndex, 0, hits.Count - 1)];
    }

    static List<string> LoadHistory()
    {
        try { return DialogueSearchHistory.Deserialize(Db.KvGet(DialogueSearchHistory.KvKey)); }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or System.IO.IOException)
        { return new List<string>(); }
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
