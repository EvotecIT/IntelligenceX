using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace IntelligenceX.Desktop.Look;

/// <summary>A round gauge. No <see cref="Percent"/> draws only the track, which reads as "no reading" rather than zero.</summary>
internal class Ring : Control {
    public static readonly StyledProperty<double?> PercentProperty = AvaloniaProperty.Register<Ring, double?>(nameof(Percent));
    public static readonly StyledProperty<double> ThicknessProperty = AvaloniaProperty.Register<Ring, double>(nameof(Thickness), 5);
    public static readonly StyledProperty<IBrush?> TrackProperty = AvaloniaProperty.Register<Ring, IBrush?>(nameof(Track));
    public static readonly StyledProperty<IBrush?> FillProperty = AvaloniaProperty.Register<Ring, IBrush?>(nameof(Fill));

    static Ring() => AffectsRender<Ring>(PercentProperty, ThicknessProperty, TrackProperty, FillProperty);

    public double? Percent { get => GetValue(PercentProperty); set => SetValue(PercentProperty, value); }
    public double Thickness { get => GetValue(ThicknessProperty); set => SetValue(ThicknessProperty, value); }
    public IBrush? Track { get => GetValue(TrackProperty); set => SetValue(TrackProperty, value); }
    public IBrush? Fill { get => GetValue(FillProperty); set => SetValue(FillProperty, value); }

    public override void Render(DrawingContext context) {
        DrawArc(context, Track, 0, 1);
        if (Percent is { } percent && percent > 0) DrawArc(context, Fill, 0, Math.Min(percent, 100) / 100);
    }

    /// <summary>Draws part of the circle, both ends given as fractions of a turn clockwise from the top.</summary>
    protected void DrawArc(DrawingContext context, IBrush? brush, double from, double length) {
        var radius = (Math.Min(Bounds.Width, Bounds.Height) - Thickness) / 2;
        if (brush is null || radius <= 0) return;
        var pen = new Pen(brush, Thickness, lineCap: PenLineCap.Round);
        var centre = new Point(Bounds.Width / 2, Bounds.Height / 2);
        if (length >= 0.999) { context.DrawEllipse(null, pen, centre, radius, radius); return; }
        Point At(double turn) => centre + new Vector(Math.Sin(turn * Math.Tau), -Math.Cos(turn * Math.Tau)) * radius;
        var arc = new StreamGeometry();
        using (var path = arc.Open()) {
            path.BeginFigure(At(from), false);
            path.ArcTo(At(from + length), new Size(radius, radius), 0, length > 0.5, SweepDirection.Clockwise);
            path.EndFigure(false);
        }
        context.DrawGeometry(null, pen, arc);
    }
}

/// <summary>
/// Shows that something is running. It steps ten times a second instead of animating every frame: the notch is on
/// screen all day and must cost next to nothing. It stands still when the system asks for less motion.
/// </summary>
internal sealed class Spinner : Ring {
    private const int Steps = 16;
    private static readonly DispatcherTimer Clock = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private static int _step;
    private static int _watching;

    /// <summary>Off on the always-on notch: turning costs about ten times what the rest of it does.</summary>
    public bool Still { get; init; }
    private bool Turns => Motion.IsAllowed && !Still;

    static Spinner() => Clock.Tick += (_, _) => _step = (_step + 1) % Steps;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        if (!Turns) return;
        Clock.Tick += OnTick;
        if (_watching++ == 0) Clock.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnDetachedFromVisualTree(e);
        if (!Turns) return;
        Clock.Tick -= OnTick;
        if (--_watching == 0) Clock.Stop();
    }

    private void OnTick(object? sender, EventArgs e) { if (IsEffectivelyVisible) InvalidateVisual(); }

    public override void Render(DrawingContext context) {
        DrawArc(context, Track, 0, 1);
        DrawArc(context, Fill, Turns ? _step / (double)Steps : 0, 0.25);
    }
}
