using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using Xunit;

namespace Lumina.Tests;

public class FontPickerDialogTests
{
    // The row style is runtime-parsed XAML; its FocusMode.Keyboard Condition needs the
    // clr-namespace qualified with the assembly or Parse throws and Choose crashes.
    // Parsed with stub resources and no Application: creating one here would change
    // default window sizing for every other WPF test in the process.
    [Fact]
    public void RowContainerStyleXamlParsesWithTheKeyboardFocusCondition()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                var xaml =
                    "<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'" +
                    " xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>" +
                    "<Style x:Key='Lumina.Row.Item' TargetType='ListBoxItem' />" +
                    "<CornerRadius x:Key='Lumina.Radius.Control'>6</CornerRadius>" +
                    FontPickerDialog.RowContainerStyleXaml.Replace(
                        "<Style ", "<Style x:Key='Row' ", StringComparison.Ordinal) +
                    "</ResourceDictionary>";
                var dict = (ResourceDictionary)XamlReader.Parse(xaml);
                var style = (Style)dict["Row"];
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
}
