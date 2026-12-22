using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using OfficeIMO.Markdown;

namespace IntelligenceX.Desktop.Views;

/// <summary>Shows an answer written in Markdown. OfficeIMO reads it; this only draws the parts. Pictures are named, not loaded.</summary>
internal sealed class MarkdownView : StackPanel {
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<MarkdownView, string?>(nameof(Text));
    public static readonly StyledProperty<ICommand?> OpenProperty = AvaloniaProperty.Register<MarkdownView, ICommand?>(nameof(Open));
    private const int MaxRows = 100;
    private DispatcherTimer? _later;
    private string? _drawn;

    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    /// <summary>Runs with the address when a link is clicked.</summary>
    public ICommand? Open { get => GetValue(OpenProperty); set => SetValue(OpenProperty, value); }

    public MarkdownView() => Spacing = 12;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change) {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty) Later();
    }

    /// <summary>Text streams in many small parts, so it is drawn at most ten times a second.</summary>
    private void Later() {
        if (_drawn is null) { Draw(); return; }
        if (_later is not null) return;
        _later = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) => { _later?.Stop(); _later = null; Draw(); });
        _later.Start();
    }

    // A line such as "Note: this is slow" is a sentence in an answer, not a definition list.
    private static readonly MarkdownReaderOptions Reading = new() { DefinitionLists = false };

    private void Draw() {
        if (_drawn == Text) return;
        _drawn = Text ?? "";
        Children.Clear();
        Add(this, MarkdownNativeDocument.Parse(_drawn, Reading).Blocks);
    }

    private void Add(Panel panel, IEnumerable<MarkdownNativeBlock> blocks) { foreach (var block in blocks) panel.Children.Add(Block(block)); }

    private StackPanel Stack(IEnumerable<MarkdownNativeBlock> blocks, double spacing = 8) { var panel = new StackPanel { Spacing = spacing }; Add(panel, blocks); return panel; }

    private Control Block(MarkdownNativeBlock block) => block switch {
        MarkdownNativeHeadingBlock heading => Line(heading.InlineRuns, heading.Level <= 2 ? "answer" : "heading"),
        MarkdownNativeParagraphBlock paragraph => Line(paragraph.InlineRuns),
        MarkdownNativeListBlock list => List(list),
        MarkdownNativeTableBlock table => Table(table),
        MarkdownNativeCodeBlock code => Code(code.Content),
        MarkdownNativeVisualBlock visual => Code(visual.Content),
        MarkdownNativeQuoteBlock quote => Aside(Stack(quote.Children), "Accent"),
        MarkdownNativeCalloutBlock callout => Aside(Titled(callout.Title, callout.CalloutKind, callout.Children),
            callout.CalloutKind.ToLowerInvariant() switch { "warning" or "caution" => "Warn", "danger" or "error" => "Bad", "tip" or "success" => "Good", _ => "Accent" }),
        MarkdownNativeDetailsBlock details => Titled(details.SummaryText, "Details", details.Children),
        MarkdownNativeCustomContainerBlock container => Stack(container.Children),
        MarkdownNativeThematicBreakBlock => Styled(new Border { Height = 1 }, Border.BackgroundProperty, "Hairline"),
        MarkdownNativeImageBlock image => Plain(image.PlainAlt is { Length: > 0 } name ? name : "Picture"),
        MarkdownNativeOtherBlock other => Plain(other.Markdown),
        _ => Plain(block.SourceBlock.RenderMarkdown())
    };

    private StackPanel Titled(string? title, string fallback, IEnumerable<MarkdownNativeBlock> children) {
        var panel = Stack(children);
        panel.Children.Insert(0, new SelectableTextBlock { Text = string.IsNullOrWhiteSpace(title) ? fallback : title, Classes = { "strong" }, TextWrapping = TextWrapping.Wrap });
        return panel;
    }

    private static T Styled<T>(T control, AvaloniaProperty property, string token) where T : Control { control[!property] = new DynamicResourceExtension(token); return control; }

    private static Border Aside(Control child, string token) => Styled(new Border { Child = child, BorderThickness = new(3, 0, 0, 0), Padding = new(14, 2, 0, 2) }, Border.BorderBrushProperty, token);

    private static SelectableTextBlock Plain(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 22 };

    private SelectableTextBlock Line(IEnumerable<MarkdownNativeInline> parts, string? look = null) {
        var line = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 15, LineHeight = 23 };
        if (look is not null) { line.ClearValue(TextBlock.FontSizeProperty); line.ClearValue(TextBlock.LineHeightProperty); line.Classes.Add(look); }
        foreach (var part in parts) line.Inlines!.Add(Part(part));
        return line;
    }

    private Inline Part(MarkdownNativeInline part) {
        switch (part.Kind) {
            case MarkdownNativeInlineKind.HardBreak: return new LineBreak();
            case MarkdownNativeInlineKind.SoftBreak: return new Run(" ");
            case MarkdownNativeInlineKind.Strong: return Group(new Span { FontWeight = FontWeight.SemiBold }, part);
            case MarkdownNativeInlineKind.Emphasis: return Group(new Span { FontStyle = FontStyle.Italic }, part);
            case MarkdownNativeInlineKind.StrongEmphasis: return Group(new Span { FontWeight = FontWeight.SemiBold, FontStyle = FontStyle.Italic }, part);
            case MarkdownNativeInlineKind.Strikethrough: return Group(new Span { TextDecorations = TextDecorations.Strikethrough }, part);
            case MarkdownNativeInlineKind.Underline or MarkdownNativeInlineKind.Inserted: return Group(new Span { TextDecorations = TextDecorations.Underline }, part);
            case MarkdownNativeInlineKind.Code:
                var code = new Run(part.Text) { [!TextElement.ForegroundProperty] = new DynamicResourceExtension("AccentInk") };
                code[!TextElement.FontFamilyProperty] = new DynamicResourceExtension("CodeFont");
                return code;
            case MarkdownNativeInlineKind.Link when Address(part) is { } address:
                return new InlineUIContainer(new Button { Classes = { "link" }, Content = part.Text, Command = Open, CommandParameter = address, [ToolTip.TipProperty] = address });
            case MarkdownNativeInlineKind.Image or MarkdownNativeInlineKind.ImageLink: return new Run(part.Text.Length > 0 ? part.Text : "Picture");
            default: return part.Children.Count > 0 ? Group(new Span(), part) : new Run(part.Text);
        }
    }

    private Span Group(Span span, MarkdownNativeInline part) {
        if (part.Children.Count == 0) span.Inlines.Add(new Run(part.Text));
        foreach (var child in part.Children) span.Inlines.Add(Part(child));
        return span;
    }

    private static string? Address(MarkdownNativeInline part) =>
        part.GetMetadata("target") is { } value && Uri.TryCreate(value, UriKind.Absolute, out var link) && link.Scheme is "https" or "http" ? link.AbsoluteUri : null;

    private Grid List(MarkdownNativeListBlock list) {
        var grid = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 10, RowSpacing = 6 };
        for (var index = 0; index < list.Items.Count; index++) {
            var item = list.Items[index];
            grid.RowDefinitions.Add(new(GridLength.Auto));
            var mark = Plain(item.IsTask ? item.Checked ? "☑" : "☐" : list.IsOrdered ? (list.Start ?? 1) + index + "." : "•");
            mark.Classes.Add("second");
            mark.HorizontalAlignment = HorizontalAlignment.Right;
            var body = new StackPanel { Spacing = 6 };
            if (item.Paragraphs.Count == 0) body.Children.Add(Line(item.InlineRuns));
            foreach (var paragraph in item.Paragraphs) body.Children.Add(Line(paragraph.InlineRuns));
            Add(body, item.Children.Where(child => child is not MarkdownNativeParagraphBlock));
            Grid.SetRow(mark, index); Grid.SetRow(body, index); Grid.SetColumn(body, 1);
            grid.Children.Add(mark); grid.Children.Add(body);
        }
        return grid;
    }

    private Control Table(MarkdownNativeTableBlock table) {
        var grid = new Grid();
        for (var column = 0; column < table.HeaderCells.Count; column++) grid.ColumnDefinitions.Add(new(GridLength.Auto) { MaxWidth = 360 });
        void Row(IReadOnlyList<MarkdownNativeTableCell> cells, bool header) {
            var row = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new(GridLength.Auto));
            var rule = Styled(new Border { BorderThickness = new(0, 0, 0, 1) }, Border.BorderBrushProperty, "Hairline");
            Grid.SetRow(rule, row); Grid.SetColumnSpan(rule, Math.Max(1, table.HeaderCells.Count));
            grid.Children.Add(rule);
            for (var column = 0; column < Math.Min(cells.Count, table.HeaderCells.Count); column++) {
                var cell = Line(cells[column].InlineRuns);
                (cell.FontSize, cell.LineHeight, cell.Margin) = (13, 19, new Thickness(column == 0 ? 16 : 10, 9, 14, 9));
                if (header) { cell.Classes.Add("second"); cell.FontWeight = FontWeight.SemiBold; }
                Grid.SetRow(cell, row); Grid.SetColumn(cell, column);
                grid.Children.Add(cell);
            }
        }
        Row(table.HeaderCells, true);
        foreach (var row in table.Rows.Take(MaxRows)) Row(row, false);
        var panel = new StackPanel { Children = { new ScrollViewer { Content = grid, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled } } };
        if (table.Rows.Count > MaxRows) panel.Children.Add(new TextBlock { Text = "and " + (table.Rows.Count - MaxRows) + " more rows", Classes = { "caption" }, Margin = new(16, 8) });
        return new Border { Classes = { "tile" }, Child = panel, HorizontalAlignment = HorizontalAlignment.Left };
    }

    private Border Code(string text) {
        var code = new SelectableTextBlock { Text = text.TrimEnd(), FontSize = 13, LineHeight = 19, Margin = new(16, 12, 72, 12) };
        code[!TextBlock.FontFamilyProperty] = new DynamicResourceExtension("CodeFont");
        var copy = new Button { Classes = { "ix", "small" }, Content = "Copy", HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new(8) };
        copy.Click += async (_, _) => { if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) await clipboard.SetTextAsync(text); };
        return new Border { Classes = { "tile" }, Child = new Panel { Children = { new ScrollViewer { Content = code, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled }, copy } } };
    }
}
