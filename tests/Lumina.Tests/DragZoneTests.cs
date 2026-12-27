using System.Windows;
using System.Windows.Controls;
using Xunit;

namespace Lumina.Tests;

public class DragZoneTests
{
    static void OnSta(Action body)
    {
        Exception? error = null;
        var t = new Thread(() => { try { body(); } catch (Exception e) { error = e; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error != null) throw new Exception("STA body failed: " + error.Message, error);
    }

    [Fact]
    public void Empty_space_and_text_drag_but_controls_do_not() => OnSta(() =>
    {
        var text = new TextBlock { Text = "Home" };
        var inner = new TextBlock { Text = "Open" };
        var button = new Button { Content = inner };
        var box = new TextBox();
        var panel = new StackPanel();
        panel.Children.Add(text); panel.Children.Add(button); panel.Children.Add(box);
        var grid = new Grid();
        grid.Children.Add(panel);

        Assert.True(DragZone.IsEmptyArea(grid));
        Assert.True(DragZone.IsEmptyArea(text));
        Assert.False(DragZone.IsEmptyArea(button));
        Assert.False(DragZone.IsEmptyArea(inner)); // a label inside a button is still the button
        Assert.False(DragZone.IsEmptyArea(box));
        Assert.True(DragZone.IsEmptyArea(null));
    });

    [Fact]
    public void Drag_threshold_separates_clicks_from_drags()
    {
        Assert.False(DragZone.PastDragThreshold(2, 2, 4, 4));
        Assert.True(DragZone.PastDragThreshold(4, 0, 4, 4));
        Assert.True(DragZone.PastDragThreshold(0, -5, 4, 4));
    }

    [Fact]
    public void Physical_pixels_convert_to_device_independent_units()
    {
        // 150 percent scaling: 300 physical pixels are 200 device-independent ones.
        Assert.Equal(new Point(200, 100), DragZone.PhysicalToDip(new Point(300, 150), 1.5, 1.5));
        Assert.Equal(new Point(300, 150), DragZone.PhysicalToDip(new Point(300, 150), 1, 1));
        Assert.Equal(new Point(300, 150), DragZone.PhysicalToDip(new Point(300, 150), 0, 0));
    }

    [Fact]
    public void Restored_window_keeps_cursor_fraction_and_grab_offset()
    {
        // Cursor at 75 percent of the maximized width, grabbed 30 down: the restored window
        // puts the cursor at 75 percent of its own width, still 30 below its top.
        Assert.Equal(new Point(900, 70), DragZone.RestoredOrigin(new Point(1500, 100), 800, 0.75, 30));
        Assert.Equal(new Point(1500, 100), DragZone.RestoredOrigin(new Point(1500, 100), 800, -1, -5));
    }
}
