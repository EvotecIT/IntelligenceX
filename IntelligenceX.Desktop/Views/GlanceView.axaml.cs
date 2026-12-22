using Avalonia.Controls;

namespace IntelligenceX.Desktop.Views;

/// <summary>The short answer: what needs you, what is running and how much is left. The notch and the tray both open it.</summary>
internal sealed partial class GlanceView : UserControl {
    public GlanceView() {
        InitializeComponent();
        OpenButton.Click += (_, _) => OpenRequested?.Invoke();
    }

    public event Action? OpenRequested;
}
