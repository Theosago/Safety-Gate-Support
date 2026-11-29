using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace GateCommand.Views;

/// <summary>Common page layout: a header (title, subtitle, actions, optional filter bar) and a scrolling body.</summary>
internal abstract class PageBase : UserControl, IPage
{
    protected readonly IShell Shell;
    protected readonly StackPanel Body = new();
    protected readonly StackPanel Actions = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    protected readonly StackPanel FilterBar = new();
    protected readonly TextBlock SubtitleBlock;
    protected readonly ScrollViewer Scroller;
    private bool _built;

    protected PageBase(IShell shell, string title, string subtitle)
    {
        Shell = shell;
        var header = new DockPanel();
        DockPanel.SetDock(Actions, Dock.Right);
        header.Children.Add(Actions);
        var titles = new StackPanel();
        titles.Children.Add(Ui.Text(title, "GcH1"));
        SubtitleBlock = Ui.Text(subtitle, "GcMuted", new Thickness(0, 4, 0, 0));
        titles.Children.Add(SubtitleBlock);
        header.Children.Add(titles);

        var top = new StackPanel { Margin = new Thickness(32, 26, 32, 0) };
        top.Children.Add(header);
        FilterBar.Margin = new Thickness(0, 16, 0, 0);
        top.Children.Add(FilterBar);

        Body.Margin = new Thickness(32, 18, 32, 32);
        var content = new StackPanel();
        content.Children.Add(top);
        content.Children.Add(Body);
        Scroller = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
        Content = Scroller;
        Loaded += (_, _) => { if (!_built) { _built = true; Refresh(); } };
    }

    public virtual void Refresh()
    {
        Body.Children.Clear();
        if (Shell.Library.Current is null)
        {
            Body.Children.Add(Ui.Card(Ui.Empty("", "No library is connected", Shell.Library.LastError ?? "Open Plant setup to choose the shared library folder.")));
            return;
        }
        Build(Shell.Library.Current);
    }

    protected abstract void Build(LibrarySnapshot snapshot);
    public virtual bool CanLeave() => true;

    protected static RadioButton FilterChip(string text, bool selected, Action onSelect, string group)
    {
        var chip = new RadioButton { Content = text, IsChecked = selected, GroupName = group };
        chip.SetResourceReference(StyleProperty, "GcFilterChip");
        chip.Checked += (_, _) => onSelect();
        return chip;
    }

    protected static TextBox SearchField(string hint, Action<string> changed, double width = 280)
    {
        var box = new TextBox { Width = width, VerticalContentAlignment = VerticalAlignment.Center, Tag = hint, ToolTip = hint };
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        timer.Tick += (_, _) => { timer.Stop(); changed(box.Text.Trim()); };
        box.TextChanged += (_, _) => { timer.Stop(); timer.Start(); };
        box.KeyDown += (_, e) => { if (e.Key == Key.Escape) { box.Text = ""; e.Handled = true; } };
        return box;
    }

    protected static UIElement Labeled(string label, UIElement field)
    {
        var stack = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 12, 0) };
        var text = Ui.Text(label, "GcCaption", new Thickness(0, 0, 8, 0)); text.VerticalAlignment = VerticalAlignment.Center;
        stack.Children.Add(text); stack.Children.Add(field);
        return stack;
    }

    protected static TextBlock Section(string title, Thickness? margin = null) => Ui.Text(title, "GcH2", margin ?? new Thickness(0, 26, 0, 12));
}

internal static class Tiles
{
    /// <summary>Photo tile for a unit with its drawing, QR and work-order status.</summary>
    public static Button Unit(UnitItem item, UnitHealth? health, int workOrders, bool pinned, Action open, double width = 236, double photoHeight = 148, int printReports = 0)
    {
        var photo = new Border { Height = photoHeight, CornerRadius = new CornerRadius(11.5, 11.5, 0, 0), Background = Ui.Res("GcNeutralSoft") };
        var initials = new TextBlock { Text = item.Initials, FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Ui.Res("InkSubtle"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var photoGrid = new Grid();
        photoGrid.Children.Add(initials);
        if (pinned)
        {
            var pin = new Border { Background = Ui.Res("Surface"), CornerRadius = new CornerRadius(10), Padding = new Thickness(6, 3, 6, 3), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8), Opacity = 0.94 };
            pin.Child = Ui.Icon("", 11, Ui.Res("AccentInk"));
            photoGrid.Children.Add(pin);
        }
        photo.Child = photoGrid;
        if (item.PhotoPath.Length > 0)
            _ = LoadAsync(item.PhotoPath, photo, initials);

        var text = new StackPanel { Margin = new Thickness(12, 10, 12, 12) };
        text.Children.Add(Ui.Text(item.Title, "GcH3"));
        var sub = Ui.Text(item.AreaAndLocation, "GcCaption", new Thickness(0, 2, 0, 8));
        text.Children.Add(sub);
        var chips = new WrapPanel();
        if (health is null) chips.Children.Add(Ui.Chip("Checking…", Level.Unknown, ""));
        else
        {
            chips.Children.Add(Ui.Chip(health.DrawingText, health.DrawingLevel, ""));
            if (health.PublishLevel is Level.Bad or Level.Warn) chips.Children.Add(Ui.Chip(health.Publish, health.PublishLevel, ""));
        }
        if (workOrders > 0) chips.Children.Add(Ui.Chip(workOrders.ToString(), Level.Info, ""));
        if (printReports > 0) chips.Children.Add(Ui.Chip("Print reported", Level.Warn, "\uE70F"));
        text.Children.Add(chips);

        var stack = new StackPanel();
        stack.Children.Add(photo); stack.Children.Add(text);
        var button = new Button { Content = stack, Width = width, Margin = new Thickness(0, 0, 14, 14), VerticalContentAlignment = VerticalAlignment.Top, ToolTip = item.Subtitle.Length > 0 ? item.Subtitle : null };
        button.SetResourceReference(FrameworkElement.StyleProperty, "GcCardButton");
        button.Click += (_, _) => open();
        return button;
    }

    private static async Task LoadAsync(string path, Border photo, TextBlock initials)
    {
        var image = await PhotoCache.GetAsync(path, 480);
        if (image is null) return;
        photo.Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
        initials.Visibility = Visibility.Collapsed;
    }

    /// <summary>A dashboard figure: small coloured icon and label, a big number, and a short explanation.</summary>
    public static Button Kpi(string glyph, string value, string label, string detail, Level level, Action open)
    {
        var stack = new StackPanel { Margin = new Thickness(16, 14, 16, 16) };
        var top = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(7), Background = level == Level.Unknown ? Ui.Res("AccentBrush") : Ui.LevelBrush(level) };
        icon.Child = Ui.Icon(glyph, 12, Brushes.White);
        top.Children.Add(icon);
        var name = Ui.Text(label, "GcH3", new Thickness(8, 0, 0, 0)); name.VerticalAlignment = VerticalAlignment.Center; name.Foreground = Ui.Res("InkMuted");
        top.Children.Add(name);
        stack.Children.Add(top);
        stack.Children.Add(new TextBlock { Text = value, FontSize = 32, FontWeight = FontWeights.Bold, Foreground = Ui.Res("Ink"), FontFamily = (FontFamily)Application.Current.FindResource("GcDisplay"), Margin = new Thickness(0, 8, 0, 2) });
        var caption = Ui.Text(detail, "GcCaption"); caption.TextWrapping = TextWrapping.Wrap; caption.TextTrimming = TextTrimming.None;
        stack.Children.Add(caption);
        var button = new Button { Content = stack, Margin = new Thickness(0, 0, 14, 14), VerticalContentAlignment = VerticalAlignment.Top };
        button.SetResourceReference(FrameworkElement.StyleProperty, "GcCardButton");
        button.Click += (_, _) => open();
        return button;
    }

    /// <summary>Equal-width tiles that wrap to fewer columns when the window is narrow.</summary>
    public static System.Windows.Controls.Primitives.UniformGrid Responsive(double minTileWidth, int maxColumns)
    {
        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = maxColumns, Margin = new Thickness(0, 0, -14, 0) };
        grid.SizeChanged += (_, e) =>
        {
            int columns = Math.Clamp((int)(e.NewSize.Width / minTileWidth), 1, maxColumns);
            if (grid.Columns != columns) grid.Columns = columns;
        };
        return grid;
    }

    public static Button Row(UIElement content, Action click, string? tooltip = null)
    {
        var button = new Button { Content = content, ToolTip = tooltip };
        button.SetResourceReference(FrameworkElement.StyleProperty, "GcRowButton");
        button.Click += (_, _) => click();
        return button;
    }
}
