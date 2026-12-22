using Avalonia;
using Avalonia.Controls;

namespace IntelligenceX.Desktop.Views;

/// <summary>Keeps its child at full size while the host around it grows or shrinks, so opening uncovers the panel
/// instead of re-flowing its text on every frame.</summary>
internal sealed class RevealHost : Decorator {
    /// <summary>Space above the child, where the closed notch stays visible.</summary>
    public double Top { get; set; }
    /// <summary>Where the child sits in a narrower host: 0 left, 0.5 centre, 1 right.</summary>
    public double Anchor { get; set; } = 0.5;

    public Size FullSize => Child is { } child ? child.DesiredSize.WithHeight(child.DesiredSize.Height + Top) : default;

    protected override Size MeasureOverride(Size availableSize) {
        Child?.Measure(Size.Infinity);
        return default;
    }

    protected override Size ArrangeOverride(Size finalSize) {
        if (Child is { } child) child.Arrange(new Rect(new Point((finalSize.Width - child.DesiredSize.Width) * Anchor, Top), child.DesiredSize));
        return finalSize;
    }
}
