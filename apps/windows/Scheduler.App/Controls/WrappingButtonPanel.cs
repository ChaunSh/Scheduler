using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Scheduler.App.Controls;

/// <summary>Keep a small set of differently sized buttons reachable at narrow widths and large text scales.</summary>
internal sealed class WrappingButtonPanel : Panel
{
    public double Spacing { get; init; } = 6;

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (UIElement child in Children)
            child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        return LayoutRows(availableSize.Width, arrange: false);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        LayoutRows(finalSize.Width, arrange: true);
        return finalSize;
    }

    private Size LayoutRows(double width, bool arrange)
    {
        double x = 0, y = 0, lineHeight = 0, used = 0;
        foreach (UIElement child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > width)
            {
                x = 0;
                y += lineHeight + Spacing;
                lineHeight = 0;
            }

            if (arrange) child.Arrange(new Rect(x, y, size.Width, size.Height));
            lineHeight = Math.Max(lineHeight, size.Height);
            used = Math.Max(used, x + size.Width);
            x += size.Width + Spacing;
        }
        return new Size(used, y + lineHeight);
    }
}
