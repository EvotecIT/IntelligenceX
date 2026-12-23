using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using DesktopForgeX;

namespace IntelligenceX.Desktop.Views;

/// <summary>
/// The strip at the edge of the screen. Closed it is a few numbers; pointing at it or clicking it opens the glance
/// panel in place. The window itself never moves: it always has room for the open panel, and its hit region follows
/// what is drawn, so the rest of the screen stays clickable.
/// </summary>
internal sealed partial class NotchWindow : Window {
    private const double Shadow = 36, Thin = 40, Side = 48, PanelWidth = 440, TallestPanel = 720;
    private static readonly TimeSpan OpenAfter = TimeSpan.FromMilliseconds(120), CloseAfter = TimeSpan.FromMilliseconds(280),
        Travel = Motion.IsAllowed ? TimeSpan.FromMilliseconds(260) : TimeSpan.Zero;

    private readonly DispatcherTimer _hover = new();
    private readonly DispatcherTimer _settle = new() { Interval = Travel + TimeSpan.FromMilliseconds(40) };
    private readonly DispatcherTimer _covered = new() { Interval = TimeSpan.FromSeconds(1) };
    private DeskSettings _settings;
    private bool _open, _pinned;

    public NotchWindow() : this(new DeskViewModel(new(), (_, _) => Task.FromResult(false), _ => { }), new()) { }

    public NotchWindow(DeskViewModel desk, DeskSettings settings) {
        InitializeComponent();
        DataContext = desk;
        _settings = settings;
        ScreenEdge.KeepOutOfTheWay(this);
        if (Travel > TimeSpan.Zero) {
            var easing = new CubicEaseOut();
            Shell.Transitions = [
                new DoubleTransition { Property = WidthProperty, Duration = Travel, Easing = easing },
                new DoubleTransition { Property = HeightProperty, Duration = Travel, Easing = easing }
            ];
            Reveal.Transitions = [new DoubleTransition { Property = OpacityProperty, Duration = Travel * 0.7 }];
        }
        Glance.OpenRequested += () => { SetOpen(false); OpenRequested?.Invoke(); };
        Glance.CloseRequested += () => SetOpen(false);
        Shell.PointerEntered += (_, _) => After(OpenAfter, () => SetOpen(true));
        Shell.PointerExited += (_, _) => { if (!_pinned) After(CloseAfter, () => SetOpen(false)); };
        // A click keeps the panel open until the next one; hovering alone lets it go again.
        Pill.PointerPressed += (_, e) => {
            if (!e.GetCurrentPoint(Pill).Properties.IsLeftButtonPressed) return;
            _pinned = !_pinned;
            SetOpen(_pinned);
        };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) SetOpen(false); };
        _settle.Tick += (_, _) => { _settle.Stop(); UpdateRegion(); };
        _covered.Tick += (_, _) => FollowFullScreen();
        LayoutUpdated += (_, _) => Resize();
        Opened += (_, _) => { Place(); _covered.Start(); };
        Screens.Changed += OnScreensChanged;
        ScalingChanged += (_, _) => Place();
        Closed += (_, _) => { _hover.Stop(); _settle.Stop(); _covered.Stop(); Screens.Changed -= OnScreensChanged; };
        Arrange();
    }

    public event Action? OpenRequested;

    /// <summary>Set when drawing to a file: the window stays where it was put, off screen, instead of moving to its edge.</summary>
    internal bool KeepsPosition { get; init; }

    internal Border Body => Shell;
    internal bool IsOpen => _open;

    public void Apply(DeskSettings settings) {
        _settings = settings;
        SetOpen(false);
        Arrange();
        Place();
    }

    /// <summary>Lays the parts out for the chosen edge.</summary>
    private void Arrange() {
        var (top, left) = (_settings.Edge == NotchEdge.Top, _settings.Edge == NotchEdge.Left);
        var line = top ? Orientation.Horizontal : Orientation.Vertical;
        Shell.HorizontalAlignment = top ? HorizontalAlignment.Center : left ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        Shell.VerticalAlignment = top ? VerticalAlignment.Top : VerticalAlignment.Center;
        Shell.CornerRadius = top ? new(0, 0, 20, 20) : left ? new(0, 20, 20, 0) : new(20, 0, 0, 20);
        Shell.BorderThickness = top ? new(1, 0, 1, 1) : left ? new(0, 1, 1, 1) : new(1, 1, 0, 1);
        Reveal.Top = top ? Thin : 0;
        Reveal.Anchor = top ? 0.5 : left ? 0 : 1;
        // At the top the strip stays above the open panel and closes it. At the sides the panel takes its place.
        Glance.CanClose = !top;
        Pill.VerticalAlignment = top ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        Pill.Height = top ? Thin : double.NaN;
        Summary.Orientation = Rings.Orientation = line;
        Summary.Spacing = 16;
        foreach (var fact in Summary.Children.OfType<StackPanel>()) {
            fact.Orientation = line;
            fact.Spacing = top ? 7 : 3;
            foreach (var part in fact.Children) {
                part.HorizontalAlignment = HorizontalAlignment.Center;
                part.VerticalAlignment = VerticalAlignment.Center;
            }
        }
        if (Rings.Children[0] is ItemsControl rings) rings.ItemsPanel = new Avalonia.Controls.Templates.FuncTemplate<Panel?>(() => new StackPanel { Orientation = line, Spacing = 8 });
        Width = PanelWidth + (top ? 2 * Shadow : Shadow);
        Height = TallestPanel + (top ? Shadow : 2 * Shadow);
        Reveal.InvalidateArrange();
        SetLook();
    }

    /// <summary>Puts the window against its edge of the primary screen.</summary>
    private void Place() {
        if (KeepsPosition || Screens.Primary is not { } screen) return;
        var (width, height) = ((int)Math.Ceiling(Width * screen.Scaling), (int)Math.Ceiling(Height * screen.Scaling));
        var area = screen.Bounds;
        Position = _settings.Edge switch {
            NotchEdge.Top => new(area.X + (area.Width - width) / 2, area.Y),
            NotchEdge.Left => new(area.X, area.Y + (area.Height - height) / 2),
            _ => new(area.Right - width, area.Y + (area.Height - height) / 2)
        };
        UpdateRegion();
    }

    private void OnScreensChanged(object? sender, EventArgs e) => Place();

    internal void SetOpen(bool open) {
        _hover.Stop();
        if (!open) _pinned = false;
        if (_open == open) return;
        _open = open;
        SetLook();
        Resize();
        // Open the hit region first and shrink it only once the panel has gone.
        if (open) ScreenEdge.SetRegion(this, null); else { _settle.Stop(); _settle.Start(); }
    }

    private void SetLook() {
        Reveal.Opacity = _open ? 1 : 0;
        Reveal.IsHitTestVisible = _open;
        Pill.IsVisible = !_open || _settings.Edge == NotchEdge.Top;
        Idle.IsVisible = DataContext is DeskViewModel { HasNeeds: false, HasWork: false, Tightest: null };
    }

    private Size _target;

    /// <summary>Follows the content: the closed strip is as long as its numbers, the open one as tall as the panel.</summary>
    private void Resize() {
        SetLook();
        var full = Reveal.FullSize;
        var content = (ShowsRings ? (Control)Rings : Summary).DesiredSize;
        var target = _open ? new Size(PanelWidth, Math.Min(full.Height, TallestPanel))
            : _settings.Edge == NotchEdge.Top ? new Size(content.Width + 44, Thin) : new Size(Side, content.Height + 32);
        if (target == _target) return;
        _target = target;
        (Shell.Width, Shell.Height) = (target.Width, target.Height);
        if (!_open) { _settle.Stop(); _settle.Start(); }
    }

    private bool ShowsRings => DataContext is DeskViewModel { ShowsRings: true };

    private void UpdateRegion() {
        if (_open || _target == default) return;
        var x = _settings.Edge switch { NotchEdge.Top => (Width - _target.Width) / 2, NotchEdge.Left => 0, _ => Width - _target.Width };
        var y = _settings.Edge == NotchEdge.Top ? 0 : (Height - _target.Height) / 2;
        ScreenEdge.SetRegion(this, new Rect(new Point(x, y), _target));
    }

    private void FollowFullScreen() {
        var covered = ScreenEdge.IsCoveredByFullScreen(this);
        if (covered && IsVisible) Hide();
        else if (!covered && !IsVisible) { Show(); UpdateRegion(); }
    }

    private void After(TimeSpan delay, Action run) {
        _hover.Stop();
        _hover.Interval = delay;
        _hoverAction = run;
        _hover.Tick -= OnHover;
        _hover.Tick += OnHover;
        _hover.Start();
    }

    private Action? _hoverAction;

    private void OnHover(object? sender, EventArgs e) { _hover.Stop(); _hoverAction?.Invoke(); }
}
