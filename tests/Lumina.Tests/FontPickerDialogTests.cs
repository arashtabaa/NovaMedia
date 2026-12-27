using System.Windows;
using System.Windows.Controls;
using Xunit;

namespace Lumina.Tests;

public class FontPickerDialogTests
{
    // The row style is runtime-parsed XAML; its FocusMode.Keyboard Condition needs the
    // clr-namespace qualified with the assembly or Parse throws and Choose crashes.
    // Runs on the shared STA dispatcher: a second Application-owning thread would
    // poison every other WPF test in the process.
    [Fact]
    public void RowContainerStyleParsesWithTheKeyboardFocusCondition() =>
        KeyboardNavTests.RunSta(() =>
        {
            var style = FontPickerDialog.RowContainerStyle();
            Assert.Equal(typeof(ListBoxItem), style.TargetType);
            var template = style.Setters.OfType<Setter>()
                .Select(s => s.Value).OfType<ControlTemplate>().Single();
            var conditions = template.Triggers.OfType<MultiTrigger>()
                .SelectMany(t => t.Conditions).ToList();
            Assert.Contains(conditions, c => c.Property == FocusMode.KeyboardProperty);
        });
}
