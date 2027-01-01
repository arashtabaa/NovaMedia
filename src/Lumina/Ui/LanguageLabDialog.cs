using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Lumina.LanguageLab;
using Lumina.Player;
using Lumina.Subtitles;

namespace Lumina;

/// <summary>
/// Language Lab sheet over paused playback: translate the current line offline with Hy-MT2,
/// then shadow it and get a word-by-word tinyasr score. Built on ConfirmDialog for theme parity.
/// </summary>
public static class LanguageLabDialog
{
    public sealed record Actions(
        Func<IReadOnlyList<string>, string, IReadOnlyList<string>, IProgress<string>, CancellationToken, Task<string>> Translate,
        Func<float[], DialogueSearch.Cue, IProgress<string>, CancellationToken, Task<ShadowingResult>> Score,
        Action<DialogueSearch.Cue> Replay);

    public static void Show(Window? owner, IReadOnlyList<DialogueSearch.Cue> cues, int currentIndex, string subtitleName, Actions actions, int micDevice = 0)
    {
        int index = Math.Clamp(currentIndex, 0, cues.Count - 1);
        var cts = new CancellationTokenSource();
        var recorder = new MicRecorder();
        bool busy = false;

        TextBlock MakeText(string style, double size = 0)
        {
            var text = new TextBlock
            {
                Style = (Style)Application.Current.FindResource(style),
                TextWrapping = TextWrapping.Wrap,
            };
            if (size > 0) text.FontSize = size;
            return text;
        }
        Button MakeButton(string text, string style = "Lumina.Btn.Secondary")
        {
            var button = new Button
            {
                Content = text,
                Style = (Style)Application.Current.FindResource(style),
                Margin = new Thickness(0, 0, 8, 8),
                MinHeight = 40,
                Padding = new Thickness(16, 8, 16, 8),
            };
            System.Windows.Automation.AutomationProperties.SetName(button, text);
            return button;
        }

        var context = MakeText("Lumina.Text.Caption");
        var beforeLine = MakeText("Lumina.Text.Muted");
        var line = MakeText("Lumina.Text", 24);
        var afterLine = MakeText("Lumina.Text.Muted");
        line.LineHeight = 34;
        var translation = MakeText("Lumina.Text", 20);
        translation.FlowDirection = FlowDirection.RightToLeft;
        translation.TextAlignment = TextAlignment.Right;
        translation.Visibility = Visibility.Collapsed;
        var status = MakeText("Lumina.Text.Muted");
        var scoreTitle = MakeText("Lumina.Text", 20);
        scoreTitle.Visibility = Visibility.Collapsed;
        var scored = MakeText("Lumina.Text", 18);
        scored.Visibility = Visibility.Collapsed;
        var heard = MakeText("Lumina.Text.Muted");
        heard.Visibility = Visibility.Collapsed;

        var prev = MakeButton("Previous line");
        var next = MakeButton("Next line");
        var replay = MakeButton("Replay scene");
        var translate = MakeButton("Translate to Persian", "Lumina.Btn.Primary");
        var record = MakeButton("Record my voice", "Lumina.Btn.Primary");
        var buttons = new WrapPanel { Margin = new Thickness(0, 18, 0, 0) };
        foreach (var b in new[] { prev, next, replay, translate, record }) buttons.Children.Add(b);

        var panel = new StackPanel();
        panel.Children.Add(context);
        panel.Children.Add(beforeLine);
        panel.Children.Add(line);
        panel.Children.Add(afterLine);
        panel.Children.Add(translation);
        panel.Children.Add(buttons);
        panel.Children.Add(status);
        panel.Children.Add(scoreTitle);
        panel.Children.Add(scored);
        panel.Children.Add(heard);
        beforeLine.Margin = new Thickness(0, 12, 0, 6);
        afterLine.Margin = new Thickness(0, 6, 0, 0);
        status.Margin = new Thickness(0, 14, 0, 0);
        translation.Margin = new Thickness(0, 16, 0, 0);
        scoreTitle.Margin = new Thickness(0, 18, 0, 0);
        scored.Margin = new Thickness(0, 8, 0, 0);
        heard.Margin = new Thickness(0, 8, 0, 0);

        var dialog = ConfirmDialog.Form(owner, "Language Lab", "Done", panel, width: 760);
        dialog.CancelBtn.Visibility = Visibility.Collapsed;

        void Refresh()
        {
            var cue = cues[index];
            context.Text = $"{subtitleName}  ·  {Timecode.Format(cue.Start)}  ·  line {index + 1} of {cues.Count}  ·  Ctrl+L";
            beforeLine.Text = index > 0 ? cues[index - 1].Text : "";
            beforeLine.Visibility = index > 0 ? Visibility.Visible : Visibility.Collapsed;
            line.Text = cue.Text;
            afterLine.Text = index + 1 < cues.Count ? cues[index + 1].Text : "";
            afterLine.Visibility = index + 1 < cues.Count ? Visibility.Visible : Visibility.Collapsed;
            translation.Visibility = Visibility.Collapsed;
            translation.Text = "";
            scoreTitle.Visibility = Visibility.Collapsed;
            scored.Visibility = Visibility.Collapsed;
            heard.Visibility = Visibility.Collapsed;
            status.Text = "Translate this line offline, replay the scene, or record yourself shadowing it.";
            UpdateButtons();
        }
        void UpdateButtons()
        {
            bool recording = recorder.Recording;
            prev.IsEnabled = !busy && !recording && index > 0;
            next.IsEnabled = !busy && !recording && index < cues.Count - 1;
            replay.IsEnabled = !busy && !recording;
            translate.IsEnabled = !busy && !recording;
            record.IsEnabled = !busy || recording;
        }
        void SetBusy(bool value)
        {
            busy = value;
            UpdateButtons();
        }
        IProgress<string> Progress() => new Progress<string>(s => status.Text = s);

        prev.Click += (_, _) => { if (index > 0) { index--; Refresh(); } };
        next.Click += (_, _) => { if (index < cues.Count - 1) { index++; Refresh(); } };
        replay.Click += (_, _) => actions.Replay(cues[index]);

        translate.Click += async (_, _) =>
        {
            if (busy || recorder.Recording) return;
            SetBusy(true);
            try
            {
                var before = cues.Skip(Math.Max(0, index - 3)).Take(Math.Min(3, index)).Select(c => c.Text).ToList();
                var after = cues.Skip(index + 1).Take(2).Select(c => c.Text).ToList();
                translation.Text = await actions.Translate(before, cues[index].Text, after, Progress(), cts.Token);
                translation.Visibility = Visibility.Visible;
                status.Text = "Translated offline on this PC. The result is cached for this line.";
            }
            catch (OperationCanceledException) { status.Text = "Translation cancelled."; }
            catch (Exception e) { status.Text = "Translation failed: " + e.Message; }
            finally { SetBusy(false); }
        };

        record.Click += async (_, _) =>
        {
            if (!recorder.Recording)
            {
                try
                {
                    recorder.Start(micDevice);
                    record.Content = "Stop and score";
                    System.Windows.Automation.AutomationProperties.SetName(record, "Stop and score");
                    status.Text = "Recording... repeat the line, then press Stop and score.";
                    UpdateButtons();
                }
                catch (Exception e) { status.Text = e.Message; }
                return;
            }
            var samples = recorder.Stop();
            bool truncated = recorder.Truncated;
            record.Content = "Record my voice";
            System.Windows.Automation.AutomationProperties.SetName(record, "Record my voice");
            UpdateButtons();
            if (samples.Length < 16000 / 2)
            {
                status.Text = "That was too short. Record the whole line.";
                return;
            }
            SetBusy(true);
            try
            {
                var result = await actions.Score(samples, cues[index], Progress(), cts.Token);
                scoreTitle.Text = $"Score {result.Score}/100";
                scoreTitle.Visibility = Visibility.Visible;
                scored.Inlines.Clear();
                foreach (var word in result.Words)
                {
                    var brush = word.Verdict switch
                    {
                        WordVerdict.Correct => (Brush)Application.Current.FindResource("Lumina.Brush.Accent"),
                        WordVerdict.Missed => (Brush)Application.Current.FindResource("Lumina.Brush.Danger"),
                        WordVerdict.Substituted => (Brush)Application.Current.FindResource("Lumina.Brush.Text"),
                        _ => (Brush)Application.Current.FindResource("Lumina.Brush.TextMuted"),
                    };
                    var label = word.Verdict == WordVerdict.Extra ? $"+{word.Heard}" : word.Expected;
                    var run = new Run(label + " ") { Foreground = brush, FontWeight = FontWeights.SemiBold };
                    if (word.Verdict == WordVerdict.Substituted) run.TextDecorations = TextDecorations.Underline;
                    scored.Inlines.Add(run);
                }
                scored.Visibility = Visibility.Visible;
                heard.Text = $"tinyasr heard: {result.HeardText}  ·  you {ShadowingScore.FormatSeconds(result.HeardSeconds)}, actor {ShadowingScore.FormatSeconds(result.ExpectedSeconds)}";
                heard.Visibility = Visibility.Visible;
                status.Text = result.Summary + (truncated ? $" Recording was capped at {MicRecorder.MaxSeconds} seconds." : "");
            }
            catch (OperationCanceledException) { status.Text = "Scoring cancelled."; }
            catch (Exception e) { status.Text = "Shadowing failed: " + e.Message; }
            finally { SetBusy(false); }
        };

        dialog.Closed += (_, _) =>
        {
            cts.Cancel();
            recorder.Dispose();
            // Do not dispose the CTS here: an in-flight download may still observe its token.
        };
        Refresh();
        dialog.ShowDialog();
    }
}
