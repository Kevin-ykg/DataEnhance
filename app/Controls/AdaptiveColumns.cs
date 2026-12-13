using System.Windows;
using System.Windows.Controls;

namespace DataEnhance.Controls;

/// <summary>两列均保持各自表单顺序，窄屏自动上下排列。</summary>
public sealed class AdaptiveColumns : Panel
{
    private const double Gap = 14;
    private const double Breakpoint = 1080;
    protected override Size MeasureOverride(Size availableSize)
    {
        bool wide = availableSize.Width >= Breakpoint;
        double w = wide ? (availableSize.Width - Gap) / 2 : availableSize.Width;
        double height = 0;
        foreach (UIElement item in InternalChildren)
        {
            item.Measure(new Size(w,double.PositiveInfinity));
            height = wide ? Math.Max(height,item.DesiredSize.Height) : height + item.DesiredSize.Height;
        }
        return new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : 1080, height);
    }
    protected override Size ArrangeOverride(Size finalSize)
    {
        bool wide = finalSize.Width >= Breakpoint;
        double w = wide ? (finalSize.Width - Gap) / 2 : finalSize.Width;
        double x = 0, y = 0;
        foreach (UIElement item in InternalChildren)
        {
            item.Arrange(new Rect(x,y,w,item.DesiredSize.Height));
            if (wide) x += w + Gap; else y += item.DesiredSize.Height;
        }
        return finalSize;
    }
}
