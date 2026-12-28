using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Lumina;

/// <summary>Decides whether a click in a page header is on empty space (drag the window) or on a control (leave it alone).</summary>
public static class DragZone
{
    /// <summary>How far down from the top of the pages the header counts as a drag area.</summary>
    public const double HeaderHeight = 72;

    public static bool IsEmptyArea(DependencyObject? source)
    {
        for (var d = source; d != null; d = (d is Visual ? VisualTreeHelper.GetParent(d) : null) ?? LogicalTreeHelper.GetParent(d))
            if (d is ButtonBase or TextBoxBase or ComboBox or Slider or ScrollBar or Thumb or Selector or MenuBase) return false;
        return true;
    }

    /// <summary>True once the pointer has moved far enough to mean a drag, not a click.</summary>
    public static bool PastDragThreshold(double dx, double dy, double minX, double minY) =>
        Math.Abs(dx) >= Math.Max(1, minX) || Math.Abs(dy) >= Math.Max(1, minY);

    /// <summary>
    /// Screen coordinates from PointToScreen are physical pixels; window Left and Top are
    /// device-independent. On a scaled display the two differ by the DPI factor, and mixing
    /// them throws the restored window away from the cursor.
    /// </summary>
    public static Point PhysicalToDip(Point physical, double dpiScaleX, double dpiScaleY) =>
        new(physical.X / (dpiScaleX > 0 ? dpiScaleX : 1), physical.Y / (dpiScaleY > 0 ? dpiScaleY : 1));

    /// <summary>
    /// Where a maximized window lands when a drag restores it: the cursor keeps the same
    /// fraction across the width and the same grab offset from the top it started with.
    /// All values device-independent.
    /// </summary>
    public static Point RestoredOrigin(Point cursorDip, double restoreWidth, double grabFractionX, double grabOffsetY) =>
        new(cursorDip.X - restoreWidth * Math.Clamp(grabFractionX, 0, 1), cursorDip.Y - Math.Max(0, grabOffsetY));
}
