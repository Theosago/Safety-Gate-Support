using System.Reflection;
using System.Windows.Input;
using System.Windows.Threading;

namespace GateCommand.Views;

public partial class ShellWindow : Window, IShell
{
    private readonly DispatcherTimer _publisher = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(4.5) };
    // Slow work in progress. The bar appears only after a short delay, so quick actions don't flicker.
    private readonly List<WorkScope> _work = new();
    private readonly DispatcherTimer _workDelay = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly Stack<(string Page, object? Argument)> _history = new();
    private readonly bool _isolated;
    private (string Page, object? Argument) _current = ("home", null);
    private CancellationTokenSource? _background;
    private SearchIndex _index = new();
    private Action? _bannerAction;
    private bool _suppressNav, _stockChecked, _ordersChecked, _closed, _publishing;
    private Task _backgroundWork = Task.CompletedTask;

    internal ShellWindow(DataService primary, AppState state, bool isolated = false)
    {
        InitializeComponent();
        _isolated = isolated;
        Library = new LibraryService(primary);
        State = state;
        VersionText.Text = "Version " + (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "9");
        ApplyThemeLabels();

        Library.ChangedExternally += who => ShowBanner(Level.Info, "The shared library was updated", who, "Reload", () => _ = ReloadAsync());
        Stock.Changed += () => Dispatcher.InvokeAsync(() => { if (Host.Content is PartsView or UnitView or HomeView) (Host.Content as IPage)?.Refresh(); });
        WorkOrders.Changed += () => Dispatcher.InvokeAsync(UpdateBadges);
        Library.PrintRequestsChanged += async () =>
        {
            int before = PrintRequests?.Requests.Count(r => !r.Resolved) ?? 0;
            await RefreshPrintRequestsAsync();
            var newest = PrintRequests?.Requests.Where(r => !r.Resolved).OrderByDescending(r => r.SubmittedUtc).FirstOrDefault();
            if ((PrintRequests?.Requests.Count(r => !r.Resolved) ?? 0) > before && newest is not null)
                Notify($"New print report for {UnitName(newest)}: {newest.Text}", Level.Warn);
        };

        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); Toast.Visibility = Visibility.Collapsed; };
        _clock.Tick += (_, _) => UpdateSyncText();
        _publisher.Tick += async (_, _) => await PublishPendingAsync();
        _workDelay.Tick += (_, _) => { _workDelay.Stop(); ShowWork(); };

        PreviewKeyDown += Shell_PreviewKeyDown;
        PreviewTextInput += Shell_PreviewTextInput;
        MouseUp += (_, e) => { if (e.ChangedButton == MouseButton.XButton1) GoBack(); };
        Closing += (_, e) => { if (Host.Content is IPage page && !page.CanLeave()) e.Cancel = true; };
        Closed += (_, _) => { _closed = true; _background?.Cancel(); _publisher.Stop(); _clock.Stop(); Library.StopWatching(); };
        Loaded += async (_, _) =>
        {
            Navigate("home", null, remember: false);
            await ReloadAsync();
            if (!_isolated) { Library.StartWatching(); _publisher.Start(); }
            _clock.Start();
        };
    }

    // ===== IShell =====
    public LibraryService Library { get; }
    public AppState State { get; }
    public HealthReport? Health { get; private set; }
    public StockService Stock { get; } = new();
    internal WorkOrderService WorkOrders { get; } = new();
    WorkOrderService IShell.WorkOrders => WorkOrders;
    Window IShell.Owner => this;
    internal SearchIndex Index => _index;
    /// <summary>Completes when background checks started by the last reload have finished.</summary>
    internal Task BackgroundWork => _backgroundWork;

    WorkScope IShell.BeginWork(string text) => BeginWork(text);

    internal WorkScope BeginWork(string text)
    {
        var scope = new WorkScope(text, changed => OnUi(ShowWork), ended => OnUi(() =>
        {
            _work.Remove(ended);
            ShowWork();
        }));
        OnUi(() =>
        {
            _work.Add(scope);
            if (WorkBar.Visibility != Visibility.Visible) _workDelay.Start(); else ShowWork();
        });
        return scope;
    }

    private void OnUi(Action action)
    {
        if (Dispatcher.CheckAccess()) action();
        else Dispatcher.InvokeAsync(action);
    }

    // The newest work wins the status line; the bar stays until all work has finished.
    private void ShowWork()
    {
        if (_work.Count == 0)
        {
            _workDelay.Stop();
            WorkBar.Visibility = WorkPill.Visibility = Visibility.Collapsed;
            return;
        }
        if (_workDelay.IsEnabled) return;
        var current = _work[^1];
        WorkBar.Visibility = WorkPill.Visibility = Visibility.Visible;
        WorkText.Text = _work.Count > 1 ? $"{current.Text}  (+{_work.Count - 1} more)" : current.Text;
        foreach (var bar in new[] { WorkBar, WorkPillBar })
        {
            bar.IsIndeterminate = current.Fraction is null;
            if (current.Fraction is { } fraction) bar.Value = fraction;
        }
    }

    public async Task ReloadAsync()
    {
        using var work = BeginWork("Loading the library…");
        HideBanner();
        ConnectionTitle.Text = "Loading…"; ConnectionDetail.Text = Library.Primary.SharedRoot;
        ReloadButton.IsEnabled = false;
        _background?.Cancel();
        try
        {
            bool loaded = await Library.LoadAsync();
            UpdateConnection();
            if (Library.Current is { } snapshot) Stock.Apply(snapshot.Parts);
            await LoadPrintRequestsAsync();
            Health = null;
            _index = SearchIndex.Build(Library.Current, null, Commands());
            UpdateBadges();
            RefreshPage();
            if (!loaded)
            {
                ShowBanner(Level.Bad, "No library is connected", Library.LastError ?? "Choose the shared library folder in Plant setup.", "Open Plant Setup", () => OpenSetup());
                return;
            }
            if (Library.IsOffline)
            {
                var meta = Library.OfflineMeta;
                ShowBanner(Level.Warn, "Working from the offline copy",
                    (Library.LastError ?? "The shared library cannot be reached.") +
                    (meta is null ? "" : $" Showing drawings, photos, notes and parts saved {TimeText.Ago(meta.SyncedUtc)}. Editing is turned off until the shared library is back."),
                    "Try Again", () => _ = ReloadAsync());
            }
            var source = new CancellationTokenSource();
            _background = source;
            _backgroundWork = RunBackgroundAsync(source.Token);
        }
        finally { ReloadButton.IsEnabled = true; }
    }

    private async Task RunBackgroundAsync(CancellationToken token)
    {
        if (Library.Current is not { } snapshot) return;
        var data = Library.Data;
        try
        {
            Health = await Task.Run(() => HealthScanner.Scan(data, snapshot, token), token);
            if (token.IsCancellationRequested || _closed) return;
            _index = SearchIndex.Build(snapshot, Health, Commands());
            UpdateBadges(); RefreshPage();

            if (!Library.IsOffline)
            {
                if (!_ordersChecked && WorkOrderService.HasKey) { _ordersChecked = true; _ = LoadWorkOrdersAsync(); }
                if (!_stockChecked && StockService.Plant(Library.Primary) is not null && snapshot.Parts.Count > 0 && !_isolated) { _stockChecked = true; _ = Stock.RefreshAsync(Library.Primary, snapshot.Parts); }
                if (State.OfflineCopy)
                {
                    try { await Library.RefreshMirrorAsync(State.OfflineManuals, token); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { }
                    UpdateSyncText();
                }
                var last = DoctorReport.LoadLast();
                if (last is null || DateTime.UtcNow - last.RunUtc > TimeSpan.FromHours(20))
                {
                    var report = await Task.Run(() => LibraryDoctor.Run(data, snapshot, Health, null, token), token);
                    report.Save();
                    UpdateBadges();
                    if (Host.Content is HomeView or DoctorView) RefreshPage();
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (!_closed) Notify("A background check could not finish: " + error.Message, Level.Warn);
        }
    }

    internal async Task LoadWorkOrdersAsync()
    {
        if (Library.Current is not { } snapshot || Library.IsOffline) return;
        try { await WorkOrders.LoadAsync(Library.Primary, snapshot, CancellationToken.None); }
        catch (Exception error) { Notify("MaintainX work orders could not be loaded: " + error.Message, Level.Warn); }
        RefreshPage();
    }

    private async Task PublishPendingAsync()
    {
        if (_publishing || Library.IsOffline || Library.Current is null) return;
        _publishing = true;
        // Only shows when units are actually being checked or uploaded; an idle check never reports.
        WorkScope? work = null;
        var progress = new Progress<OperatorPublishProgress>(p =>
        {
            if (p.Unit.Length == 0 || p.Total == 0) return;
            work ??= BeginWork("Updating Google Drive…");
            work.Report($"Updating Google Drive · {p.Completed + 1} of {p.Total} · {p.Unit}", (double)p.Completed / p.Total);
        });
        try { await OperatorDriveRunner.RunAsync(Library.Primary, progress: progress); }
        catch (Exception) { /* The publishing window shows the detailed status; the next tick retries. */ }
        finally { _publishing = false; work?.Dispose(); }
    }

    public PrintRequestFile? PrintRequests { get; private set; }

    public IReadOnlyList<PrintRequest> OpenPrintRequests(string unitId) =>
        PrintRequests?.Requests.Where(r => !r.Resolved && r.UnitId.Equals(unitId, StringComparison.OrdinalIgnoreCase)).ToList() ?? new List<PrintRequest>();

    internal string UnitName(PrintRequest request) => Library.Current?.Find(request.UnitId)?.Title ?? request.UnitLabel;

    private async Task LoadPrintRequestsAsync()
    {
        var data = Library.Data;
        try { PrintRequests = Library.Current is null ? null : await Task.Run(data.LoadPrintRequests); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { PrintRequests = null; }
    }

    public async Task RefreshPrintRequestsAsync()
    {
        await LoadPrintRequestsAsync();
        UpdateBadges();
        if (Host.Content is HomeView or UnitView or UnitsView or PrintUpdatesView) RefreshPage();
    }

    /// <summary>Adds any equipment by asset number, then opens it ready for its photo and drawing.</summary>
    internal async void AddAsset(string preferredArea = "")
    {
        if (!RequireEditable("adding assets") || Library.Current is not { } snapshot) return;
        var dialog = new AddAssetDialog(snapshot.Categories, preferredArea) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var data = Library.Primary;
            var (_, unit) = await Task.Run(() => data.CreateWholeAsset(dialog.Area, dialog.AssetNumber, dialog.Manufacturer, dialog.What, dialog.Location, dialog.NoPrint));
            await ReloadAsync();
            OpenUnit(unit.Id);
            Notify(dialog.NoPrint ? "Asset added. Click the photo area to add its identification photo."
                : "Asset added. Click the photo area to add its identification photo, then upload its drawing.", Level.Good);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MessageBox.Show(this, error.Message, "Add Asset", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    public void ReportPrint(UnitItem unit)
    {
        if (!RequireEditable("reporting prints")) return;
        var dialog = new ReportPrintDialog(unit) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        try
        {
            Library.Primary.AddPrintRequest(unit.Unit, unit.Title, dialog.Description, dialog.Reporter);
            Notify($"{unit.Title} is on the Prints to Update list.", Level.Good);
            _ = RefreshPrintRequestsAsync();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MessageBox.Show(this, "The report was not saved: " + error.Message, "Gate Command", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    public void OpenUnit(string unitId, string? tab = null)
    {
        if (Library.Current?.Find(unitId) is null) { Notify("That unit is not in the library any more.", Level.Warn); return; }
        State.Visited(unitId);
        Navigate("unit", new UnitView.Target(unitId, tab));
    }

    public void Navigate(string page, object? argument = null) => Navigate(page, argument, remember: true);

    private void Navigate(string page, object? argument, bool remember)
    {
        if (Host.Content is IPage current && !current.CanLeave()) return;
        if (remember && Host.Content is not null) _history.Push(_current);
        _current = (page, argument);
        Host.Content = CreatePage(page, argument);
        BackButton.IsEnabled = _history.Count > 0;
        _suppressNav = true;
        foreach (var nav in NavPanel.Children.OfType<RadioButton>())
            nav.IsChecked = (string)nav.Tag == (page == "unit" ? "units" : page);
        _suppressNav = false;
    }

    private UIElement CreatePage(string page, object? argument) => page switch
    {
        "units" => new UnitsView(this, argument as string),
        "unit" when argument is UnitView.Target target => new UnitView(this, target),
        "workorders" => new WorkOrdersView(this),
        "parts" => new PartsView(this, argument as string),
        "documents" => new DocumentsView(this),
        "doctor" => new DoctorView(this),
        "activity" => new ActivityView(this, argument as string),
        "prints" => new PrintUpdatesView(this),
        _ => new HomeView(this)
    };

    private void RefreshPage() { if (Host.Content is IPage page) page.Refresh(); }

    private void GoBack()
    {
        if (_history.Count == 0 || Host.Content is IPage page && !page.CanLeave()) return;
        var previous = _history.Pop();
        Navigate(previous.Page, previous.Argument, remember: false);
    }

    public void Notify(string message, Level level = Level.Info)
    {
        ToastText.Text = message;
        ToastGlyph.Text = Ui.LevelGlyph(level);
        ToastGlyph.Foreground = level == Level.Info ? Ui.Res("TooltipInk") : Ui.LevelBrush(level);
        Toast.Visibility = Visibility.Visible;
        _toastTimer.Stop(); _toastTimer.Start();
    }

    public bool RequireEditable(string action)
    {
        if (Library.CanEdit) return true;
        MessageBox.Show(this, Library.IsOffline
                ? $"You are viewing the offline copy, so {action} is turned off. Reconnect to the shared library and choose Reload."
                : $"Connect a shared library before {action}.",
            "Gate Command", MessageBoxButton.OK, MessageBoxImage.Information);
        return false;
    }

    public void OpenSetup(string? unitId = null)
    {
        if (Library.IsOffline) { RequireEditable("plant setup"); return; }
        if (Host.Content is IPage page && !page.CanLeave()) return;
        try
        {
            var setup = new SafetyGateSupport.AdminWindow(Library.Primary) { Owner = this, InitialPilotUnitId = unitId };
            setup.ShowDialog();
        }
        catch (Exception error) { MessageBox.Show(this, "Plant setup could not open: " + error.Message, "Gate Command", MessageBoxButton.OK, MessageBoxImage.Warning); }
        _ = ReloadAsync();
    }

    public void OpenPublishing(string? unitId = null)
    {
        if (!RequireEditable("QR publishing")) return;
        try { new SafetyGateSupport.OperatorDriveWindow(Library.Primary, unitId) { Owner = this }.ShowDialog(); }
        catch (Exception error) { MessageBox.Show(this, "Publishing could not open: " + error.Message, "Gate Command", MessageBoxButton.OK, MessageBoxImage.Warning); }
        _ = ReloadAsync();
    }

    public void OpenMaintainX(UnitItem unit)
    {
        if (!RequireEditable("MaintainX")) return;
        try { new SafetyGateSupport.MaintainXWorkOrdersWindow(Library.Primary, unit.Unit) { Owner = this }.ShowDialog(); }
        catch (Exception error) { MessageBox.Show(this, "MaintainX could not open: " + error.Message, "Gate Command", MessageBoxButton.OK, MessageBoxImage.Warning); }
        _ordersChecked = false;
        _ = ReloadAsync();
    }

    // ===== Status =====
    private void UpdateConnection()
    {
        if (Library.Current is null)
        {
            ConnectionDot.Fill = Ui.Res("GcBad"); ConnectionTitle.Text = "Not connected"; ConnectionDetail.Text = Library.Primary.SharedRoot;
        }
        else if (Library.IsOffline)
        {
            ConnectionDot.Fill = Ui.Res("GcWarn"); ConnectionTitle.Text = "Offline Copy";
            ConnectionDetail.Text = Library.OfflineMeta is { } meta ? "Saved " + TimeText.Ago(meta.SyncedUtc) : "Read-only";
        }
        else
        {
            ConnectionDot.Fill = Ui.Res("GcGood"); ConnectionTitle.Text = "Shared library";
            ConnectionDetail.Text = Library.Primary.SharedRoot;
        }
        PublishButton.IsEnabled = Library.CanEdit;
        UpdateSyncText();
    }

    private void UpdateSyncText()
    {
        if (Library.IsOffline || Library.Current is null) { SyncText.Text = ""; return; }
        var meta = Library.Mirror.ReadMeta();
        SyncText.Text = State.OfflineCopy && meta is not null ? $"Offline copy saved {TimeText.Ago(meta.SyncedUtc)}" : "";
        SyncText.ToolTip = meta is null ? null : $"{meta.Files} files ({TimeText.Size(meta.Bytes)}) are kept on this PC so drawings open without the network.";
    }

    private void UpdateBadges()
    {
        var snapshot = Library.Current;
        UnitsCount.Text = snapshot is null ? "" : snapshot.Items.Count.ToString();
        int open = WorkOrders.OpenCount;
        WorkOrdersBadge.Visibility = open > 0 ? Visibility.Visible : Visibility.Collapsed;
        WorkOrdersCount.Text = open.ToString();
        var report = DoctorReport.LoadLast();
        int issues = report is null ? 0 : report.Problems + report.Warnings;
        DoctorBadge.Visibility = issues > 0 ? Visibility.Visible : Visibility.Collapsed;
        DoctorCount.Text = issues.ToString();
        DoctorBadge.Background = Ui.Res(report?.Problems > 0 ? "GcBad" : "GcWarn");
        int prints = PrintRequests?.Requests.Count(r => !r.Resolved) ?? 0;
        PrintsBadge.Visibility = prints > 0 ? Visibility.Visible : Visibility.Collapsed;
        PrintsCount.Text = prints.ToString();
    }

    private void ShowBanner(Level level, string title, string detail, string? action = null, Action? onAction = null)
    {
        Banner.Background = Ui.LevelSoft(level);
        Banner.BorderBrush = Ui.Res("Line");
        BannerGlyph.Text = Ui.LevelGlyph(level); BannerGlyph.Foreground = Ui.LevelBrush(level);
        BannerTitle.Text = title; BannerTitle.Foreground = Ui.Res("Ink");
        BannerDetail.Text = detail; BannerDetail.Foreground = Ui.Res("InkMuted");
        BannerDetail.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;
        _bannerAction = onAction;
        BannerAction.Content = action;
        BannerAction.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
        Banner.Visibility = Visibility.Visible;
    }

    private void HideBanner() { Banner.Visibility = Visibility.Collapsed; _bannerAction = null; }
    private void BannerAction_Click(object sender, RoutedEventArgs e) { var action = _bannerAction; HideBanner(); action?.Invoke(); }
    private void BannerClose_Click(object sender, RoutedEventArgs e) => HideBanner();

    // ===== Rail and top bar =====
    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressNav || sender is not RadioButton { Tag: string page }) return;
        if (page == _current.Page && Host.Content is not null) return;
        Navigate(page);
        if (_current.Page != page) { _suppressNav = true; foreach (var nav in NavPanel.Children.OfType<RadioButton>()) nav.IsChecked = (string)nav.Tag == (_current.Page == "unit" ? "units" : _current.Page); _suppressNav = false; }
    }
    private void Back_Click(object sender, RoutedEventArgs e) => GoBack();
    private async void Reload_Click(object sender, RoutedEventArgs e) { PhotoCache.Clear(); await ReloadAsync(); }
    private void Publish_Click(object sender, RoutedEventArgs e) => OpenPublishing((Host.Content as UnitView)?.UnitId);

    // Writes the MaintainX import files and attachment folders. Read-only: the library isn't changed.
    private bool _exporting;
    private async void ExportMaintainX_Click(object sender, RoutedEventArgs e)
    {
        if (_exporting) return;
        if (Library.Primary is not { IsReady: true } data) { Notify("Connect the shared library first.", Level.Warn); return; }
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose where to save the MaintainX import files",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Desktop)
        };
        if (dialog.ShowDialog(this) != true) return;
        _exporting = true;
        using var work = BeginWork("Exporting for MaintainX…");
        var progress = new Progress<MaintainXExportProgress>(p =>
            work.Report(p.Done < p.Total ? $"Exporting for MaintainX · {p.Done + 1} of {p.Total} · {p.Name}" : "Finishing…",
                p.Total == 0 ? null : (double)p.Done / p.Total));
        try
        {
            string destination = dialog.FolderName;
            var result = await Task.Run(() => MaintainXExport.Export(data, destination, progress));
            Notify($"Exported {result.Assets} assets, {result.Parts} parts and {result.Files} files. {result.UnitsMissingSomething} units are missing something; see \"4 Missing items\"." +
                (result.Skipped.Count > 0 ? $" {result.Skipped.Count} listed files weren't found on Q:." : ""), result.Skipped.Count > 0 ? Level.Warn : Level.Good);
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{result.Folder}\"") { UseShellExecute = true }); }
            catch (Exception) { /* The toast already says where it went. */ }
        }
        catch (Exception error) { MessageBox.Show(this, "The export did not finish: " + error.Message, "Gate Command"); }
        finally { _exporting = false; }
    }
    private void Setup_Click(object sender, RoutedEventArgs e) => OpenSetup((Host.Content as UnitView)?.UnitId);
    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        State.Dark = !State.Dark; State.Save();
        ThemeSwitch.Apply(State.Dark);
        ApplyThemeLabels();
        UpdateConnection();
        Host.Content = CreatePage(_current.Page, _current.Argument);
    }
    /// <summary>Used by snapshot runs to render both themes.</summary>
    internal void SetTheme(bool dark)
    {
        if (State.Dark != dark) Theme_Click(this, new RoutedEventArgs());
    }

    private void ApplyThemeLabels()
    {
        ThemeGlyph.Text = State.Dark ? "" : "";
        ThemeLabel.Text = State.Dark ? "Light Appearance" : "Dark Appearance";
    }

    private void Shell_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var modifiers = Keyboard.Modifiers;
        if (Palette.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape) { ClosePalette(); e.Handled = true; }
            return;
        }
        if ((e.Key is Key.K or Key.F) && modifiers == ModifierKeys.Control) { OpenPalette(""); e.Handled = true; }
        else if (e.Key == Key.F5) { _ = ReloadAsync(); e.Handled = true; }
        else if (e.SystemKey == Key.Left && modifiers == ModifierKeys.Alt) { GoBack(); e.Handled = true; }
        else if (e.Key == Key.A && modifiers == (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift)) { OpenSetup((Host.Content as UnitView)?.UnitId); e.Handled = true; }
    }

    // Typing anywhere (outside a text field) starts a search.
    private void Shell_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (Palette.Visibility == Visibility.Visible || Ui.IsTyping() || e.Text.Length != 1 || !char.IsLetterOrDigit(e.Text[0])) return;
        if (Keyboard.Modifiers is not (ModifierKeys.None or ModifierKeys.Shift)) return;
        OpenPalette(e.Text);
        e.Handled = true;
    }

    // ===== Command palette =====
    private void SearchLauncher_Click(object sender, RoutedEventArgs e) => OpenPalette("");

    internal void OpenPalette(string text)
    {
        Palette.Visibility = Visibility.Visible;
        PaletteBox.Text = text;
        PaletteBox.CaretIndex = text.Length;
        UpdatePalette();
        Dispatcher.InvokeAsync(() => PaletteBox.Focus(), DispatcherPriority.Input);
    }

    private void ClosePalette()
    {
        Palette.Visibility = Visibility.Collapsed;
        PaletteBox.Text = "";
        SearchLauncher.Focus();
    }

    private void PaletteBox_TextChanged(object sender, TextChangedEventArgs e) => UpdatePalette();

    private void UpdatePalette()
    {
        string query = PaletteBox.Text.Trim();
        PaletteHint.Visibility = PaletteBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        List<SearchHit> hits;
        if (query.Length == 0)
        {
            var snapshot = Library.Current;
            var recent = State.PinnedUnitIds.Concat(State.RecentUnitIds).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(id => snapshot?.Find(id)).Where(i => i is not null).Take(6)
                .Select(i => new SearchHit(HitKind.Unit, i!.Title, (State.IsPinned(i.Id) ? "Pinned · " : "Recent · ") + i.AreaAndLocation, i.Id));
            hits = recent.Concat(Commands().Take(8)).ToList();
            PaletteFooter.Text = "Type an asset number like 1225 10, a drawing name, a part, or a command · Return to open · Esc to close";
        }
        else
        {
            hits = _index.Query(query, 40).ToList();
            PaletteFooter.Text = hits.Count == 0 ? "No matches. Try fewer words, an asset number, or an Item ID." : $"{hits.Count} matches · ↑↓ to move · Enter to open · Esc to close";
        }
        PaletteList.ItemsSource = hits;
        if (hits.Count > 0) PaletteList.SelectedIndex = 0;
    }

    private void PaletteBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Down || e.Key == Key.Up)
        {
            int count = PaletteList.Items.Count;
            if (count == 0) return;
            int index = PaletteList.SelectedIndex + (e.Key == Key.Down ? 1 : -1);
            PaletteList.SelectedIndex = (index % count + count) % count;
            PaletteList.ScrollIntoView(PaletteList.SelectedItem);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter) { Activate(PaletteList.SelectedItem as SearchHit); e.Handled = true; }
        else if (e.Key == Key.Escape) { ClosePalette(); e.Handled = true; }
    }

    private void PaletteList_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && (e.OriginalSource as FrameworkElement)?.DataContext is SearchHit hit) Activate(hit);
    }
    private void PaletteList_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) Activate(PaletteList.SelectedItem as SearchHit); }
    private void PaletteScrim_MouseDown(object sender, MouseButtonEventArgs e) => ClosePalette();
    private void PaletteCard_MouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void Activate(SearchHit? hit)
    {
        if (hit is null) return;
        ClosePalette();
        switch (hit.Kind)
        {
            case HitKind.Unit when hit.UnitId is not null: OpenUnit(hit.UnitId); break;
            case HitKind.Drawing when hit.UnitId is not null: OpenUnit(hit.UnitId, "drawing:" + hit.Path); break;
            case HitKind.Part when hit.Tag is PartRecord part: Navigate("parts", part.Id); break;
            case HitKind.Manual when hit.Tag is ManualRecord manual:
                if (!string.IsNullOrWhiteSpace(manual.FilePath)) Ui.Open(this, Library.Data.Resolve(manual.FilePath));
                break;
            case HitKind.Help when hit.Tag is HelpItem help:
                try { new SafetyGateSupport.HelpWindow(help, Library.Data) { Owner = this }.ShowDialog(); }
                catch (Exception error) { Notify("Help could not open: " + error.Message, Level.Warn); }
                break;
            case HitKind.Command when hit.CommandId is not null: RunCommand(hit.CommandId); break;
        }
    }

    private static IEnumerable<SearchHit> Commands() =>
    [
        new(HitKind.Command, "Go to Overview", "Plant dashboard", CommandId: "go:home"),
        new(HitKind.Command, "Browse All Units", "Photo gallery by area", CommandId: "go:units"),
        new(HitKind.Command, "Open Work Orders", "MaintainX work orders across the plant", CommandId: "go:workorders"),
        new(HitKind.Command, "Run Library Doctor", "Find missing drawings, broken links and duplicates", CommandId: "go:doctor"),
        new(HitKind.Command, "Parts and Stock", "Spare parts catalog with stockroom quantities", CommandId: "go:parts"),
        new(HitKind.Command, "Manuals and Files", "Manuals, guides and software", CommandId: "go:documents"),
        new(HitKind.Command, "Prints to Update", "Prints reported as not matching the equipment", CommandId: "go:prints"),
        new(HitKind.Command, "Recent Activity", "Who changed what in the library", CommandId: "go:activity"),
        new(HitKind.Command, "Publish and Print QR", "Google Drive unit guides and QR labels", CommandId: "publish"),
        new(HitKind.Command, "Add Asset", "Add any equipment by asset number", CommandId: "addasset"),
        new(HitKind.Command, "Plant Setup", "Units, assets, parts, manuals, library settings", CommandId: "setup"),
        new(HitKind.Command, "Reload Library", "Read the shared library again (F5)", CommandId: "reload"),
        new(HitKind.Command, "Check Stock Again", "Ask the stockroom for current quantities", CommandId: "stock"),
        new(HitKind.Command, "Switch Appearance", "Light or dark appearance", CommandId: "theme"),
        new(HitKind.Command, "Open Shared Library Folder", "Show the library in File Explorer", CommandId: "folder"),
    ];

    private void RunCommand(string id)
    {
        if (id.StartsWith("go:", StringComparison.Ordinal)) { Navigate(id[3..]); return; }
        switch (id)
        {
            case "publish": OpenPublishing((Host.Content as UnitView)?.UnitId); break;
            case "setup": OpenSetup((Host.Content as UnitView)?.UnitId); break;
            case "reload": _ = ReloadAsync(); break;
            case "addasset": AddAsset(); break;
            case "theme": Theme_Click(this, new RoutedEventArgs()); break;
            case "folder": Ui.OpenFolder(this, Library.Data.SharedRoot); break;
            case "stock":
                if (Library.Current is { } snapshot && !Library.IsOffline) _ = Stock.RefreshAsync(Library.Primary, snapshot.Parts);
                Navigate("parts");
                break;
        }
    }
}
