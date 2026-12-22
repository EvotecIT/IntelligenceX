using Avalonia;
using Avalonia.Controls;

namespace IntelligenceX.Desktop.Views;

/// <summary>Settings. It looks for model servers every time it opens.</summary>
internal sealed partial class SettingsView : UserControl {
    public SettingsView() => InitializeComponent();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) {
        base.OnAttachedToVisualTree(e);
        _ = (DataContext as DeskViewModel)?.Chat?.Setup.LookAsync();
    }
}
