using System.Globalization;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace GateCommand.Views;

/// <summary>
/// The electrical drawing viewer: fast first render, then a high-detail render for zooming;
/// Ctrl+wheel zoom around the pointer, drag to pan, rotate, pages, revisions and pair status.
/// </summary>
public partial class DrawingViewer : UserControl
{
    private const int FastPixels = 2200, DetailPixels = 4400, ThumbPixels = 240;
    private static readonly string[] CadExtensions = [".dwg", ".dxf"];

    private IShell? _shell;
    private UnitItem? _unit;
    private string _path = "";
    private byte[]? _pdf;
    private int _page, _pageCount = 1;
    private int _autoAngle, _userAngle;
    private double _scale = 1;
    private bool _fit = true, _settingFiles, _dragging;
    private Point _dragStart; private double _dragH, _dragV;
    private CancellationTokenSource? _render, _thumbs, _status;
    private string? _dwgPath;
    private List<(DateTime When, string Path)> _revisions = [];
    private Action? _messageAction;

    public DrawingViewer()
    {
        InitializeComponent();
        UpdateZoomText();
        PreviewKeyDown += Viewer_PreviewKeyDown;
        Unloaded += (_, _) => Cancel();
    }

    internal AssignedDrawings.FileItem? Current => FileBox.SelectedItem as AssignedDrawings.FileItem;
    internal event Action<AssignedDrawings.FileItem?>? FileChanged;
    public bool ShowingArchive => ArchiveBanner.Visibility == Visibility.Visible;

    internal void Load(IShell shell, UnitItem unit, IReadOnlyList<AssignedDrawings.FileItem> files, string? prefer)
    {
        _shell = shell; _unit = unit;
        _settingFiles = true;
        FileBox.ItemsSource = files;
        FileBox.Visibility = files.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _settingFiles = false;
        if (files.Count == 0)
        {
            Clear();
            bool editable = shell.Library.CanEdit;
            if (unit.Gate.NoPrint)
            {
                ShowMessage("", "This asset has no print", "It is marked as equipment without an electrical drawing, so it is not listed as missing one. If a print is made later, upload it here.",
                    editable ? "Upload Drawing…" : null, () => UploadRequested?.Invoke());
                ShowSecondary(editable ? "It Needs a Print" : null, () => NoPrintRequested?.Invoke(false));
                PairText.Text = "No print for this asset.";
            }
            else
            {
                ShowMessage("", "No electrical drawing yet", "Generate the PDF from CAD, then upload the PDF and its DWG together. You choose which units the print covers.",
                    editable ? "Upload Drawing…" : null, () => UploadRequested?.Invoke());
                ShowSecondary(editable ? "This Asset Has No Print" : null, () => NoPrintRequested?.Invoke(true));
                PairText.Text = "No drawing assigned to this unit.";
            }
            PairGlyph.Text = ""; PairGlyph.Foreground = Ui.Res("InkSubtle");
            CoverageText.Text = "";
            FileChanged?.Invoke(null);
            return;
        }
        var choice = files.FirstOrDefault(f => prefer is not null && f.Path.Equals(prefer, StringComparison.OrdinalIgnoreCase)) ?? files[0];
        if (ReferenceEquals(FileBox.SelectedItem, choice)) _ = ShowFileAsync(choice);
        else FileBox.SelectedItem = choice;
    }

    /// <summary>Raised when the empty state's upload button is used.</summary>
    public event Action? UploadRequested;
    /// <summary>Raised when the empty state marks the asset as having no print (true) or as needing one (false).</summary>
    public event Action<bool>? NoPrintRequested;

    private void Cancel() { _render?.Cancel(); _thumbs?.Cancel(); _status?.Cancel(); }

    private void Clear()
    {
        Cancel();
        _path = ""; _pdf = null; _page = 0; _pageCount = 1; _dwgPath = null; _revisions = [];
        PageImage.Source = null; Sheet.Visibility = Visibility.Collapsed;
        PageControls.Visibility = Visibility.Collapsed; ThumbStrip.Visibility = Visibility.Collapsed; Thumbs.Children.Clear();
        OpenButton.IsEnabled = false; RevisionsButton.IsEnabled = false; RevisionsText.Text = "Revisions";
        ArchiveBanner.Visibility = Visibility.Collapsed; OrientationNote.Visibility = Visibility.Collapsed;
    }

    private async void FileBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingFiles || FileBox.SelectedItem is not AssignedDrawings.FileItem file) return;
        await ShowFileAsync(file);
    }

    private async Task ShowFileAsync(AssignedDrawings.FileItem file, bool archived = false)
    {
        Clear();
        _path = file.Path; _userAngle = 0; _fit = true;
        if (!archived) { FileChanged?.Invoke(file); UpdateCoverage(file); _ = CheckPairAsync(file); _ = FindRevisionsAsync(file); }
        OpenButton.IsEnabled = true;
        string extension = Path.GetExtension(file.Path).ToLowerInvariant();
        if (CadExtensions.Contains(extension))
        {
            ShowMessage("", "CAD drawing", "This file needs the CAD viewer installed on this PC. Upload its PDF with it to view it here.", "Open in CAD Viewer", () => Ui.Open(Window.GetWindow(this)!, file.Path));
            return;
        }
        await RenderAsync(0, reset: true);
    }

    private async Task RenderAsync(int page, bool reset)
    {
        _render?.Cancel();
        var source = new CancellationTokenSource(); _render = source; var token = source.Token;
        string path = _path;
        Busy.Visibility = Visibility.Visible; MessagePanel.Visibility = Visibility.Collapsed;
        try
        {
            BitmapSource image;
            if (Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                _pdf ??= await DrawingPreviewService.ReadAsync(path, token);
                var rendered = await DrawingPreviewService.RenderPdfAsync(_pdf, page, FastPixels, token);
                image = rendered.Image; _pageCount = rendered.PageCount;
            }
            else
            {
                var loaded = await IdentificationPhotoLoader.LoadAsync(path, 4096, token);
                if (loaded.Source is null) throw new InvalidDataException("The image could not be read.");
                image = loaded.Source; _pageCount = 1;
            }
            if (token.IsCancellationRequested || path != _path) return;
            _page = page;
            PageImage.Source = image;
            PageImage.Width = image.PixelWidth; PageImage.Height = image.PixelHeight;
            Sheet.Visibility = Visibility.Visible;
            if (reset) { _autoAngle = image.PixelHeight > image.PixelWidth ? 90 : 0; _fit = true; }
            ApplyTransform();
            UpdatePages();
            if (reset && _pageCount > 1) _ = RenderThumbsAsync(path);
            _ = DetectOrientationAsync(image, path, page, token);
            if (_pdf is not null) _ = RenderDetailAsync(path, page, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (path == _path && !token.IsCancellationRequested)
            {
                Sheet.Visibility = Visibility.Collapsed;
                ShowMessage("", "The drawing preview is unavailable", error.Message + " You can still open the file in the installed viewer.", "Open File", () => Ui.Open(Window.GetWindow(this)!, path));
            }
        }
        finally { if (ReferenceEquals(_render, source)) Busy.Visibility = Visibility.Collapsed; }
    }

    // A second, sharper render keeps fine print readable when zoomed in.
    private async Task RenderDetailAsync(string path, int page, CancellationToken token)
    {
        try
        {
            await Task.Delay(350, token);
            var detail = await DrawingPreviewService.RenderPdfAsync(_pdf!, page, DetailPixels, token);
            if (!token.IsCancellationRequested && path == _path && page == _page) PageImage.Source = detail.Image;
        }
        catch (Exception error) when (error is OperationCanceledException or InvalidDataException or ArgumentException or IOException) { }
    }

    private async Task DetectOrientationAsync(BitmapSource image, string path, int page, CancellationToken token)
    {
        if (_shell is null) return;
        try
        {
            var result = await DrawingOrientationService.DetectAsync(image, _pdf, page, _shell.Library.Data.DrawingOrientationCache, token);
            if (token.IsCancellationRequested || path != _path || page != _page) return;
            if (result.Confidence > 0 && result.Angle != _autoAngle) { _autoAngle = result.Angle; ApplyTransform(); }
            OrientationText.Text = result.Confidence > 0 ? "Turned for reading automatically" : "";
            OrientationNote.Visibility = result.Confidence > 0 && result.Angle != 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception) { /* Orientation is a convenience; the drawing stays visible as rendered. */ }
    }

    private async Task RenderThumbsAsync(string path)
    {
        _thumbs?.Cancel();
        var source = new CancellationTokenSource(); _thumbs = source;
        Thumbs.Children.Clear(); ThumbStrip.Visibility = Visibility.Visible;
        var buttons = new List<Button>();
        for (int i = 0; i < _pageCount; i++)
        {
            int index = i;
            var image = new Image { Height = 72, Stretch = Stretch.Uniform };
            var stack = new StackPanel();
            stack.Children.Add(new Border { Child = image, Background = Brushes.White, Height = 72, MinWidth = 54, BorderBrush = Ui.Res("Line"), BorderThickness = new Thickness(1) });
            stack.Children.Add(new TextBlock { Text = (i + 1).ToString(CultureInfo.CurrentCulture), HorizontalAlignment = HorizontalAlignment.Center, FontSize = 11, Foreground = Ui.Res("InkMuted"), Margin = new Thickness(0, 4, 0, 0) });
            var button = new Button { Content = stack, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(4), Tag = image, ToolTip = $"Page {i + 1}" };
            button.SetResourceReference(StyleProperty, "GcGhost");
            button.Click += async (_, _) => { if (index != _page) await RenderAsync(index, reset: false); };
            buttons.Add(button); Thumbs.Children.Add(button);
        }
        HighlightThumb();
        try
        {
            for (int i = 0; i < _pageCount && _pdf is not null; i++)
            {
                var page = await DrawingPreviewService.RenderPdfAsync(_pdf, i, ThumbPixels, source.Token);
                if (source.IsCancellationRequested || path != _path) return;
                ((Image)buttons[i].Tag).Source = page.Image;
            }
        }
        catch (Exception error) when (error is OperationCanceledException or InvalidDataException or ArgumentException) { }
    }

    private void HighlightThumb()
    {
        for (int i = 0; i < Thumbs.Children.Count; i++)
            if (Thumbs.Children[i] is Button { Content: StackPanel panel } && panel.Children.Count > 0 && panel.Children[0] is Border border)
            {
                border.BorderBrush = Ui.Res(i == _page ? "AccentBrush" : "Line");
                border.BorderThickness = new Thickness(i == _page ? 2 : 1);
            }
    }

    private void UpdatePages()
    {
        PageControls.Visibility = _pageCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        PageText.Text = $"Page {_page + 1} of {_pageCount}";
        PrevPage.IsEnabled = _page > 0; NextPage.IsEnabled = _page + 1 < _pageCount;
        HighlightThumb();
    }

    // ===== Zoom, rotate, pan =====
    private int Angle => ((_autoAngle + _userAngle) % 360 + 360) % 360;

    private void ApplyTransform()
    {
        Turn.Angle = Angle;
        if (_fit) _scale = FitScale();
        Zoom.ScaleX = Zoom.ScaleY = _scale;
        UpdateZoomText();
    }

    private double FitScale()
    {
        if (PageImage.Width is not > 0 || PageImage.Height is not > 0) return 1;
        bool sideways = Angle is 90 or 270;
        double w = sideways ? PageImage.Height : PageImage.Width, h = sideways ? PageImage.Width : PageImage.Height;
        double availableW = Math.Max(100, Scroller.ActualWidth - 40), availableH = Math.Max(100, Scroller.ActualHeight - 40);
        return Math.Max(0.02, Math.Min(availableW / w, availableH / h));
    }

    private void UpdateZoomText()
    {
        double fit = FitScale();
        ZoomButton.Content = _fit ? "Fit" : $"{Math.Round(_scale / fit * 100):0}%";
    }

    private void SetZoom(double scale, Point? anchor = null)
    {
        double fit = FitScale();
        scale = Math.Clamp(scale, fit * 0.5, fit * 12);
        Point viewport = anchor ?? new Point(Scroller.ViewportWidth / 2, Scroller.ViewportHeight / 2);
        double contentX = (Scroller.HorizontalOffset + viewport.X) / Math.Max(_scale, 0.0001);
        double contentY = (Scroller.VerticalOffset + viewport.Y) / Math.Max(_scale, 0.0001);
        _fit = false; _scale = scale;
        Zoom.ScaleX = Zoom.ScaleY = _scale;
        Scroller.UpdateLayout();
        Scroller.ScrollToHorizontalOffset(contentX * _scale - viewport.X);
        Scroller.ScrollToVerticalOffset(contentY * _scale - viewport.Y);
        UpdateZoomText();
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => SetZoom(_scale * 1.25);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => SetZoom(_scale / 1.25);
    private void Fit_Click(object sender, RoutedEventArgs e) { _fit = true; ApplyTransform(); }
    private void Rotate_Click(object sender, RoutedEventArgs e) { _userAngle = (_userAngle + 90) % 360; _fit = true; ApplyTransform(); }
    private void Scroller_SizeChanged(object sender, SizeChangedEventArgs e) { if (_fit) ApplyTransform(); else UpdateZoomText(); }

    private void Scroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control || PageImage.Source is null) return;
        SetZoom(_scale * (e.Delta > 0 ? 1.15 : 1 / 1.15), e.GetPosition(Scroller));
        e.Handled = true;
    }

    private void Scroller_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (PageImage.Source is null || e.OriginalSource is ScrollBar || IsInsideScrollBar(e.OriginalSource as DependencyObject)) return;
        if (e.ClickCount == 2)
        {
            if (_fit) SetZoom(FitScale() * 2.5, e.GetPosition(Scroller)); else { _fit = true; ApplyTransform(); }
            e.Handled = true; return;
        }
        _dragging = true; _dragStart = e.GetPosition(Scroller); _dragH = Scroller.HorizontalOffset; _dragV = Scroller.VerticalOffset;
        Scroller.CaptureMouse(); Scroller.Cursor = Cursors.SizeAll; Focus();
        e.Handled = true;
    }

    private static bool IsInsideScrollBar(DependencyObject? node)
    {
        for (; node is not null; node = node is Visual ? VisualTreeHelper.GetParent(node) : null)
            if (node is ScrollBar) return true;
        return false;
    }

    private void Scroller_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var now = e.GetPosition(Scroller);
        Scroller.ScrollToHorizontalOffset(_dragH - (now.X - _dragStart.X));
        Scroller.ScrollToVerticalOffset(_dragV - (now.Y - _dragStart.Y));
    }

    private void Scroller_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false; Scroller.ReleaseMouseCapture(); Scroller.Cursor = null;
    }

    private async void Viewer_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is ComboBox or TextBox) return;
        switch (e.Key)
        {
            case Key.OemPlus or Key.Add: SetZoom(_scale * 1.25); e.Handled = true; break;
            case Key.OemMinus or Key.Subtract: SetZoom(_scale / 1.25); e.Handled = true; break;
            case Key.D0 or Key.NumPad0: _fit = true; ApplyTransform(); e.Handled = true; break;
            case Key.R when Keyboard.Modifiers == ModifierKeys.None: Rotate_Click(this, e); e.Handled = true; break;
            case Key.PageDown when _page + 1 < _pageCount: e.Handled = true; await RenderAsync(_page + 1, false); break;
            case Key.PageUp when _page > 0: e.Handled = true; await RenderAsync(_page - 1, false); break;
        }
    }

    private async void PrevPage_Click(object sender, RoutedEventArgs e) { if (_page > 0) await RenderAsync(_page - 1, false); }
    private async void NextPage_Click(object sender, RoutedEventArgs e) { if (_page + 1 < _pageCount) await RenderAsync(_page + 1, false); }

    // ===== Status, coverage, revisions =====
    private void UpdateCoverage(AssignedDrawings.FileItem file)
    {
        if (_shell?.Library.Current is not { } snapshot || _unit is null) { CoverageText.Text = ""; return; }
        var siblings = snapshot.UnitsOf(_unit.Gate.Id);
        IReadOnlyCollection<string>? scope = file.GuideUnitIds ?? file.Resource?.FileScope(Path.GetFileName(file.Path));
        if (siblings.Count <= 1) { CoverageText.Text = file.GuideUnitIds is not null ? "Guide PDF for this unit" : ""; return; }
        var covered = scope is null || scope.Count == 0 ? siblings : siblings.Where(s => scope.Contains(s.Id, StringComparer.OrdinalIgnoreCase)).ToList();
        CoverageText.Text = covered.Count == siblings.Count ? $"Covers all {siblings.Count} units on {_unit.AssetLabel}"
            : "Covers " + string.Join(", ", covered.Select(c => c.Unit.UnitDisplay));
    }

    private async Task CheckPairAsync(AssignedDrawings.FileItem file)
    {
        _status?.Cancel();
        var source = new CancellationTokenSource(); _status = source;
        if (file.GuideUnitIds is not null || file.Resource is null || _shell is null || _unit is null)
        {
            SetPair(Level.Unknown, file.GuideUnitIds is not null ? "Guide PDF added to the unit's QR guide. It has no DWG companion." : "This file is not part of a recorded PDF + DWG pair.");
            return;
        }
        SetPair(Level.Unknown, "Checking the PDF and DWG companions…");
        try
        {
            var data = _shell.Library.Data; var gate = _unit.Gate; var resource = file.Resource;
            var status = await Task.Run(() => DrawingPairStatus.Check(data, gate, resource, file.Path, source.Token), source.Token);
            if (source.IsCancellationRequested || file.Path != _path) return;
            _dwgPath = status.DwgPath is not null && File.Exists(status.DwgPath) ? status.DwgPath : null;
            SetPair(status.NeedsAttention ? Level.Warn : Level.Good, status.Message);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (file.Path == _path) SetPair(Level.Warn, "Companion files could not be checked: " + error.Message); }
    }

    private void SetPair(Level level, string text)
    {
        PairGlyph.Text = Ui.LevelGlyph(level); PairGlyph.Foreground = Ui.LevelBrush(level);
        PairText.Text = text; PairText.ToolTip = text;
    }

    private async Task FindRevisionsAsync(AssignedDrawings.FileItem file)
    {
        if (file.Resource is null || _shell is null || _unit is null) return;
        var data = _shell.Library.Data; var gate = _unit.Gate; var resource = file.Resource; string path = file.Path;
        var found = await Task.Run(() =>
        {
            var list = new List<(DateTime, string)>();
            try
            {
                string archive = data.ResourceArchiveFolder(resource, gate);
                if (!Directory.Exists(archive)) return list;
                string name = Path.GetFileName(path), stem = Path.GetFileNameWithoutExtension(path);
                var pair = resource.DrawingPairs.FirstOrDefault(p => p.Pdf.Equals(name, StringComparison.OrdinalIgnoreCase));
                string replaced = pair is null ? "" : Path.GetFileNameWithoutExtension(pair.ReplacedPdf);
                foreach (string candidate in Directory.EnumerateFiles(archive, "*" + Path.GetExtension(path), SearchOption.AllDirectories))
                {
                    string candidateStem = Path.GetFileNameWithoutExtension(candidate);
                    bool related = candidateStem.StartsWith(stem, StringComparison.OrdinalIgnoreCase) ||
                                   (replaced.Length > 0 && candidateStem.StartsWith(replaced, StringComparison.OrdinalIgnoreCase));
                    if (!related) continue;
                    list.Add((ArchivedWhen(candidate), candidate));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            return list.OrderByDescending(r => r.Item1).ToList();
        });
        if (path != _path) return;
        _revisions = found;
        RevisionsButton.IsEnabled = found.Count > 0;
        RevisionsText.Text = found.Count == 0 ? "No Earlier Revisions" : found.Count == 1 ? "1 Earlier Revision" : $"{found.Count} Earlier Revisions";
    }

    // Archive folders are named "yyyy-MM-dd HHmmssfff-xxxxxx"; older single-file archives end in " - yyyy-MM-dd HHmmssfff".
    private static DateTime ArchivedWhen(string path)
    {
        string folder = Path.GetFileName(Path.GetDirectoryName(path) ?? "");
        if (folder.Length >= 17 && DateTime.TryParseExact(folder[..17], "yyyy-MM-dd HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var fromFolder)) return fromFolder;
        string stem = Path.GetFileNameWithoutExtension(path);
        int dash = stem.LastIndexOf(" - ", StringComparison.Ordinal);
        if (dash >= 0 && stem.Length - dash - 3 >= 17 && DateTime.TryParseExact(stem.Substring(dash + 3, 17), "yyyy-MM-dd HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var fromName)) return fromName;
        try { return File.GetLastWriteTime(path); } catch (IOException) { return DateTime.MinValue; }
    }

    private void Revisions_Click(object sender, RoutedEventArgs e)
    {
        if (_revisions.Count == 0) return;
        var menu = new ContextMenu { PlacementTarget = RevisionsButton, Placement = PlacementMode.Bottom };
        foreach (var (when, path) in _revisions)
        {
            var item = new MenuItem { Header = $"Replaced {when:MMM d, yyyy  h:mm tt} — {Path.GetFileName(path)}" };
            item.Click += async (_, _) => await ShowArchivedAsync(path, when);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private async Task ShowArchivedAsync(string path, DateTime when)
    {
        var current = Current;
        await ShowFileAsync(new AssignedDrawings.FileItem("Archived • " + Path.GetFileName(path), path), archived: true);
        ArchiveText.Text = $"Archived revision replaced on {when:MMMM d, yyyy}. It is shown for comparison only and is not the current print.";
        ArchiveBanner.Visibility = Visibility.Visible;
        RevisionsButton.IsEnabled = false;
        if (current is not null) UpdateCoverage(current);
        SetPair(Level.Info, Path.GetFileName(path));
    }

    private async void BackToCurrent_Click(object sender, RoutedEventArgs e)
    {
        if (Current is { } file) await ShowFileAsync(file);
    }

    // ===== Actions =====
    private void Open_Click(object sender, RoutedEventArgs e) { if (_path.Length > 0) Ui.Open(Window.GetWindow(this)!, _path); }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        var owner = Window.GetWindow(this)!;
        var menu = new ContextMenu { PlacementTarget = MoreButton, Placement = PlacementMode.Bottom };
        void Add(string header, bool enabled, Action action)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add("Save a Copy of the PDF…", _path.Length > 0, () => SaveCopy(_path));
        Add("Open DWG in CAD Viewer", _dwgPath is not null, () => Ui.Open(owner, _dwgPath!));
        Add("Save a Copy of the DWG…", _dwgPath is not null, () => SaveCopy(_dwgPath!));
        Add("Show in File Explorer", _path.Length > 0 && _shell?.Library.IsOffline == false, () => Ui.OpenFolder(owner, _path));
        if (ExtraMenu is { } extra) { menu.Items.Add(new Separator()); extra(menu); }
        menu.IsOpen = true;
    }

    /// <summary>Lets the unit page add drawing-management commands to the viewer's menu.</summary>
    public Action<ContextMenu>? ExtraMenu { get; set; }

    private async void SaveCopy(string source)
    {
        var owner = Window.GetWindow(this)!;
        string extension = Path.GetExtension(source);
        var dialog = new SaveFileDialog { Title = "Save a copy", FileName = Path.GetFileName(source), Filter = $"{extension.TrimStart('.').ToUpperInvariant()} file|*{extension}", AddExtension = true, OverwritePrompt = true };
        if (dialog.ShowDialog(owner) != true) return;
        try
        {
            if (Path.GetFullPath(source).Equals(Path.GetFullPath(dialog.FileName), StringComparison.OrdinalIgnoreCase)) return;
            await Task.Run(() => DataService.AtomicCopy(source, dialog.FileName, true));
            _shell?.Notify("Copy saved to " + dialog.FileName, Level.Good);
        }
        catch (Exception error) { MessageBox.Show(owner, "The copy was not saved: " + error.Message, "Gate Command", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void ShowMessage(string glyph, string title, string text, string? action = null, Action? onAction = null)
    {
        MessageGlyph.Text = glyph; MessageTitle.Text = title; MessageText.Text = text;
        _messageAction = onAction;
        MessageAction.Content = action;
        MessageAction.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
        MessagePanel.Visibility = Visibility.Visible;
        ShowSecondary(null, null);
    }

    private Action? _secondaryAction;
    private void ShowSecondary(string? text, Action? onAction)
    {
        _secondaryAction = onAction;
        MessageSecondary.Content = text;
        MessageSecondary.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void MessageSecondary_Click(object sender, RoutedEventArgs e) => _secondaryAction?.Invoke();

    private void MessageAction_Click(object sender, RoutedEventArgs e) => _messageAction?.Invoke();
}
