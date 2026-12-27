using System.Windows;
using System.Windows.Controls;
using Xunit;

namespace Lumina.Tests;

public class FontPickerDialogTests
{
    // The row style is runtime-parsed XAML; its FocusMode.Keyboard Condition needs the
    // clr-namespace qualified with the assembly or Parse throws and Choose crashes.
    [Fact]
    public void RowContainerStyleParsesWithTheKeyboardFocusCondition()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                EnsureAppResources();
                var style = FontPickerDialog.RowContainerStyle();
                Assert.Equal(typeof(ListBoxItem), style.TargetType);
                var template = style.Setters.OfType<Setter>()
                    .Select(s => s.Value).OfType<ControlTemplate>().Single();
                var conditions = template.Triggers.OfType<MultiTrigger>()
                    .SelectMany(t => t.Conditions).ToList();
                Assert.Contains(conditions, c => c.Property == FocusMode.KeyboardProperty);
            }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    static void EnsureAppResources()
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (app.Resources.Contains("Lumina.Row.Item")) return;
        app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ThemesDictionary { Theme = Wpf.Ui.Appearance.ApplicationTheme.Dark });
        app.Resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ControlsDictionary());
        foreach (var name in new[] { "Tokens", "BrandMark", "RatingLogos", "Controls", "Templates" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/NovaMedia;component/Theme/{name}.xaml"),
            });
    }
}
