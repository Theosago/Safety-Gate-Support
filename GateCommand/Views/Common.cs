using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace GateCommand.Views;

/// <summary>What every page can ask of the main window.</summary>
internal interface IShell
{
    LibraryService Library { get; }
    AppState State { get; }
    HealthReport? Health { get; }
    StockService Stock { get; }
    WorkOrderService WorkOrders { get; }
    Window Owner { get; }
    void OpenUnit(string unitId, string? tab = null);
    void Navigate(string page, object? argument = null);
    void Notify(string message, Level level = Level.Info);
    Task ReloadAsync();
    void OpenSetup(string? unitId = null);
    void OpenPublishing(string? unitId = null);
    void OpenMaintainX(UnitItem unit);
    bool RequireEditable(string action);
    PrintRequestFile? PrintRequests { get; }
    IReadOnlyList<PrintRequest> OpenPrintRequests(string unitId);
    Task RefreshPrintRequestsAsync();
    void ReportPrint(UnitItem unit);
    /// <summary>Shows the progress bar and status while slow work runs. Dispose the scope when done.</summary>
    WorkScope BeginWork(string text);
}

/// <summary>
/// One piece of slow work shown in the shell's progress bar. Report updates the text and, when known,
/// how far along it is (0–1); without a fraction the bar just moves. Safe to call from any thread.
/// </summary>
internal sealed class WorkScope : IDisposable
{
    private readonly Action<WorkScope> _changed, _ended;
    private int _disposed;
    internal string Text { get; private set; }
    internal double? Fraction { get; private set; }

    internal WorkScope(string text, Action<WorkScope> changed, Action<WorkScope> ended)
    {
        Text = text; _changed = changed; _ended = ended;
    }

    public void Report(string text, double? fraction = null)
    {
        if (_disposed != 0) return;
        Text = text; Fraction = fraction is null ? null : Math.Clamp(fraction.Value, 0, 1);
        _changed(this);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _ended(this);
    }
}

internal interface IPage
{
    /// <summary>Called when the library snapshot or background results changed.</summary>
    void Refresh();
    /// <summary>False when the page is busy (for example a USB operation) and cannot be left.</summary>
    bool CanLeave() => true;
}

/// <summary>Display-sized photos shared by every page, loaded off the UI thread a few at a time.</summary>
internal static class PhotoCache
{
    private static readonly Dictionary<string, BitmapSource?> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<string> Order = new();
    private static readonly SemaphoreSlim Gate = new(4);

    public static async Task<BitmapSource?> GetAsync(string path, int size = 480, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string key = size + "|" + path;
        lock (Cache) if (Cache.TryGetValue(key, out var cached)) return cached;
        await Gate.WaitAsync(token);
        try
        {
            lock (Cache) if (Cache.TryGetValue(key, out var cached)) return cached;
            var result = await IdentificationPhotoLoader.LoadAsync(path, size, token);
            lock (Cache)
            {
                Cache[key] = result.Source;
                Order.AddLast(key);
                while (Order.Count > 300) { Cache.Remove(Order.First!.Value); Order.RemoveFirst(); }
            }
            return result.Source;
        }
        catch (OperationCanceledException) { return null; }
        finally { Gate.Release(); }
    }

    public static void Clear() { lock (Cache) { Cache.Clear(); Order.Clear(); } }
}

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
    protected void Raise(string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>A unit tile in the gallery and on the dashboard.</summary>
public sealed class UnitCard : Observable
{
    private ImageSource? _photo;
    public UnitCard(UnitItem item, UnitHealth? health, int workOrders, bool pinned)
    {
        Item = item; Health = health; WorkOrders = workOrders; Pinned = pinned;
    }
    public UnitItem Item { get; }
    public UnitHealth? Health { get; }
    public int WorkOrders { get; }
    public bool Pinned { get; }
    public string Title => Item.Title;
    public string AssetLabel => Item.AssetLabel;
    public string UnitLabel => Item.Unit.IsWholeAsset ? "Whole asset" : Item.UnitLabel;
    public string Subtitle => Item.AreaAndLocation;
    public string Initials => Item.Initials;
    public ImageSource? Photo { get => _photo; set { Set(ref _photo, value); Raise(nameof(HasPhoto)); } }
    public bool HasPhoto => _photo is not null;
    public string DrawingText => Health?.DrawingText ?? "Checking…";
    public Brush DrawingBrush => Ui.LevelBrush(Health?.DrawingLevel ?? Level.Unknown);
    public string PublishText => Health?.Publish ?? "";
    public Brush PublishBrush => Ui.LevelBrush(Health?.PublishLevel ?? Level.Unknown);
    public bool ShowPublish => Health is { PublishLevel: not Level.Unknown };
    public string WorkOrderText => WorkOrders == 1 ? "1 open work order" : $"{WorkOrders} open work orders";
    public bool ShowWorkOrders => WorkOrders > 0;
}

internal static class Ui
{
    public static Brush Res(string key) => Application.Current.TryFindResource(key) as Brush ?? Brushes.Gray;

    public static Brush LevelBrush(Level level) => Res(level switch
    {
        Level.Good => "GcGood", Level.Warn => "GcWarn", Level.Bad => "GcBad", Level.Info => "GcInfo", _ => "InkSubtle"
    });

    public static Brush LevelSoft(Level level) => Res(level switch
    {
        Level.Good => "GcGoodSoft", Level.Warn => "GcWarnSoft", Level.Bad => "GcBadSoft", Level.Info => "GcInfoSoft", _ => "GcNeutralSoft"
    });

    public static string LevelGlyph(Level level) => level switch
    {
        Level.Good => "", Level.Warn => "", Level.Bad => "", Level.Info => "", _ => ""
    };

    public static Level SeverityLevel(Severity severity) => severity switch
    {
        Severity.Problem => Level.Bad, Severity.Warning => Level.Warn, _ => Level.Info
    };

    public static TextBlock Icon(string glyph, double size = 16, Brush? brush = null)
    {
        var text = new TextBlock { Text = glyph, FontSize = size, FontFamily = (FontFamily)Application.Current.FindResource("GcIcons"), VerticalAlignment = VerticalAlignment.Center };
        if (brush is not null) text.Foreground = brush;
        return text;
    }

    /// <summary>A rounded status chip: coloured dot or glyph plus text.</summary>
    public static Border Chip(string text, Level level, string? glyph = null)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(Icon(glyph ?? LevelGlyph(level), 12, LevelBrush(level)));
        row.Children.Add(new TextBlock { Text = text, Margin = new Thickness(6, 0, 0, 0), FontSize = 12, Foreground = LevelBrush(level), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        return new Border { Child = row, Background = LevelSoft(level), CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 3, 9, 3), Margin = new Thickness(0, 0, 6, 6) };
    }

    public static TextBlock Text(string text, string style, Thickness? margin = null)
    {
        var block = new TextBlock { Text = text };
        block.SetResourceReference(FrameworkElement.StyleProperty, style);
        if (margin is { } m) block.Margin = m;
        return block;
    }

    public static Button Btn(string label, string style, RoutedEventHandler click, string? glyph = null, string? tooltip = null)
    {
        object content = label;
        if (glyph is not null)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(Icon(glyph, 14));
            if (label.Length > 0) row.Children.Add(new TextBlock { Text = label, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            content = row;
        }
        var button = new Button { Content = content, ToolTip = tooltip };
        button.SetResourceReference(FrameworkElement.StyleProperty, style);
        button.Click += click;
        return button;
    }

    public static Border Card(UIElement child, Thickness? margin = null)
    {
        var card = new Border { Child = child };
        card.SetResourceReference(FrameworkElement.StyleProperty, "GcCard");
        if (margin is { } m) card.Margin = m;
        return card;
    }

    public static UIElement Empty(string glyph, string title, string detail)
    {
        var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(24, 36, 24, 36), MaxWidth = 460 };
        panel.Children.Add(Icon(glyph, 34, Res("InkSubtle")));
        var heading = Text(title, "GcH3", new Thickness(0, 12, 0, 4)); heading.HorizontalAlignment = HorizontalAlignment.Center;
        var body = Text(detail, "GcMuted"); body.TextAlignment = TextAlignment.Center;
        panel.Children.Add(heading); panel.Children.Add(body);
        return panel;
    }

    public static void Open(Window owner, string path)
    {
        try { FileLauncherService.Open(path); }
        catch (Exception error) { MessageBox.Show(owner, "The file could not be opened: " + error.Message, "Gate Command", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    public static void OpenFolder(Window owner, string path)
    {
        try
        {
            string folder = Directory.Exists(path) ? path : Path.GetDirectoryName(path) ?? path;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", File.Exists(path) ? $"/select,\"{path}\"" : $"\"{folder}\"") { UseShellExecute = true });
        }
        catch (Exception error) { MessageBox.Show(owner, "The folder could not be opened: " + error.Message, "Gate Command", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    public static async Task LoadPhotoAsync(UnitCard card, int size = 480)
    {
        if (card.Item.PhotoPath.Length == 0) return;
        card.Photo = await PhotoCache.GetAsync(card.Item.PhotoPath, size);
    }

    public static bool IsTyping() => Keyboard.FocusedElement is TextBox or PasswordBox or ComboBox { IsEditable: true };
}
