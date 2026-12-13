using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using SafetyGateSupport;

namespace GateCommand.Views;

public partial class UnitView : UserControl, IPage
{
    public sealed record Target(string UnitId, string? Tab);

    private readonly IShell _shell;
    private readonly DispatcherTimer _notesSave = new() { Interval = TimeSpan.FromSeconds(1.2) };
    private readonly DispatcherTimer _notesPoll = new() { Interval = TimeSpan.FromSeconds(15) };
    private UnitItem _item;
    private LibrarySnapshot? _snapshot;
    private string _drawingSignature = "";
    private string? _preferredDrawing;
    private string _notesBaseline = "";
    private DateTime _notesStamp;
    private bool _notesLoading, _notesDirty, _notesConflict;
    private Window? _toolWindow;
    private Window? _overlayWindow;
    private string _tab = "drawing";

    internal UnitView(IShell shell, Target target)
    {
        InitializeComponent();
        _shell = shell;
        _item = shell.Library.Current!.Find(target.UnitId)!;
        if (target.Tab?.StartsWith("drawing:", StringComparison.Ordinal) == true) { _preferredDrawing = target.Tab["drawing:".Length..]; _tab = "drawing"; }
        else if (target.Tab is not null) _tab = target.Tab;

        _notesSave.Tick += async (_, _) => { _notesSave.Stop(); await SaveNotesAsync(); };
        _notesPoll.Tick += async (_, _) => await PollNotesAsync();
        Viewer.UploadRequested += () => Upload_Click(this, new RoutedEventArgs());
        Viewer.NoPrintRequested += noPrint => _ = SetNoPrintAsync(noPrint);
        // Drop an image file on the photo to make it the identification photo.
        PhotoButton.AllowDrop = true;
        PhotoButton.DragOver += (_, e) =>
        {
            e.Effects = Editable && DroppedImage(e) is not null ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        PhotoButton.Drop += (_, e) => { if (DroppedImage(e) is { } file) _ = SavePhotoAsync(file, temporary: false); e.Handled = true; };
        Viewer.ExtraMenu = AddDrawingCommands;
        Unloaded += (_, _) => { _notesSave.Stop(); _notesPoll.Stop(); };
        Loaded += (_, _) =>
        {
            SelectTab(_tab);
            Refresh();
            _ = LoadNotesAsync();
            _notesPoll.Start();
        };
    }

    public string UnitId => _item.Id;
    private DataService Data => _shell.Library.Data;
    private bool Editable => _shell.Library.CanEdit;
    private Window OwnerWindow => _shell.Owner;

    // ===== IPage =====
    public void Refresh()
    {
        var snapshot = _shell.Library.Current;
        if (snapshot?.Find(_item.Id) is not { } fresh) return;
        bool newSnapshot = !ReferenceEquals(snapshot, _snapshot);
        _snapshot = snapshot; _item = fresh;
        BuildHeader();
        BuildFacts();
        BuildWorkOrders();
        BuildQr();
        BuildPrintBanner();
        _ = LoadHeaderPhotoAsync();
        if (newSnapshot) _ = LoadDrawingsAsync();
        if (_tab == "parts") BuildParts();
        if (_tab == "documents") BuildDocuments();
        if (_tab == "equipment" && ToolHost.Visibility != Visibility.Visible) BuildTools();
        NotesBox.IsReadOnly = !Editable;
        UploadButton.IsEnabled = Editable;
    }

    public bool CanLeave()
    {
        if (IsToolBusy()) { MessageBox.Show(OwnerWindow, "Finish or cancel the current equipment operation first.", "Gate Command"); return false; }
        if (_notesDirty && Editable && !_notesConflict)
        {
            _notesSave.Stop();
            try
            {
                var unit = _item.Unit; string text = NotesBox.Text, expected = _notesBaseline; var data = Data;
                if (!Task.Run(() => data.TryUpdateSystemNotes(unit, expected, text)).Wait(TimeSpan.FromSeconds(8)))
                    throw new TimeoutException("The shared library did not answer.");
            }
            catch (Exception error)
            {
                if (MessageBox.Show(OwnerWindow, "Your notes could not be saved: " + error.Message + "\n\nLeave anyway?", "Shared notes", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return false;
            }
        }
        CloseTool();
        return true;
    }

    // ===== Header =====
    private void BuildHeader()
    {
        AreaText.Text = _item.Area;
        TitleText.Text = _item.Title;
        SubtitleText.Text = UnitItem.Join(" · ", _item.Gate.Location, _item.Gate.ManufacturerDisplay == "Unspecified" ? "" : _item.Gate.ManufacturerDisplay, _item.Gate.Model, _item.Unit.DisplayName.Contains(" - ") ? "" : _item.Unit.DisplayName);
        HeaderInitials.Text = _item.Initials;
        bool pinned = _shell.State.IsPinned(_item.Id);
        PinButton.Content = pinned ? "" : "";
        PinButton.ToolTip = pinned ? "Unpin from Overview" : "Pin to Overview";

        Chips.Children.Clear();
        var health = _shell.Health?.For(_item.Id);
        if (health is null) Chips.Children.Add(Ui.Chip("Checking files…", Level.Unknown, ""));
        else
        {
            Chips.Children.Add(Ui.Chip(health.DrawingText, health.DrawingLevel, ""));
            if (health.PublishLevel != Level.Unknown) Chips.Children.Add(Ui.Chip(health.Publish, health.PublishLevel, ""));
        }
        int parts = _snapshot?.PartsFor(_item.Unit).Count ?? 0;
        Chips.Children.Add(Ui.Chip(parts == 1 ? "1 spare part" : $"{parts} spare parts", Level.Unknown, ""));
        var orders = _shell.WorkOrders.ForUnit(_item.Id);
        if (orders.Count > 0) Chips.Children.Add(Ui.Chip(orders.Count == 1 ? "1 open work order" : $"{orders.Count} open work orders", orders.Any(o => o.Overdue) ? Level.Bad : Level.Info, ""));
        else if (health?.MaintainXAssetId is not null) Chips.Children.Add(Ui.Chip("MaintainX linked", Level.Good, ""));
        if (_shell.Library.IsOffline) Chips.Children.Add(Ui.Chip("Offline copy · read-only", Level.Warn, ""));

        WorkOrdersButton.Content = orders.Count > 0 ? $"Work orders ({orders.Count})" : "Work Orders";
        WorkOrdersButton.IsEnabled = Editable;
        TabParts.Content = parts > 0 ? $"Spare Parts ({parts})" : "Spare Parts";
        int manuals = _snapshot?.ManualsFor(_item.Unit).Count ?? 0;
        TabDocuments.Content = manuals > 0 ? $"Manuals & files ({manuals})" : "Manuals & Files";
    }

    private async Task LoadHeaderPhotoAsync()
    {
        string path = _item.PhotoPath;
        var small = await PhotoCache.GetAsync(path, 320);
        if (path != _item.PhotoPath) return;
        HeaderPhoto.Background = small is null ? Ui.Res("GcNeutralSoft") : new ImageBrush(small) { Stretch = Stretch.UniformToFill };
        HeaderInitials.Visibility = small is null ? Visibility.Visible : Visibility.Collapsed;
        var large = await PhotoCache.GetAsync(path, 900);
        if (path != _item.PhotoPath) return;
        PhotoFrame.Background = large is null ? Ui.Res("GcNeutralSoft") : new ImageBrush(large) { Stretch = Stretch.UniformToFill };
        PhotoEmpty.Visibility = large is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BuildFacts()
    {
        FactsGrid.Children.Clear(); FactsGrid.RowDefinitions.Clear();
        var gate = _item.Gate; var unit = _item.Unit;
        var rows = new List<(string, string)>
        {
            ("Asset", gate.AssetKey), ("Unit", unit.IsWholeAsset ? "Whole asset" : unit.UnitNumber ?? "Unknown"), ("Area", _item.Area),
            ("Location", gate.Location), ("Manufacturer", gate.Manufacturer), ("Model", gate.Model), ("Equipment", gate.EquipmentType),
            ("PLC", UnitItem.Join(" · ", gate.PlcModel, gate.PlcAddress))
        };
        foreach (var (label, value) in rows.Where(r => !string.IsNullOrWhiteSpace(r.Item2)))
        {
            FactsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            int row = FactsGrid.RowDefinitions.Count - 1;
            var name = Ui.Text(label, "GcCaption", new Thickness(0, 3, 8, 3));
            var text = Ui.Text(value, "GcBody", new Thickness(0, 3, 0, 3));
            Grid.SetRow(name, row); Grid.SetRow(text, row); Grid.SetColumn(text, 1);
            FactsGrid.Children.Add(name); FactsGrid.Children.Add(text);
        }
    }

    private void BuildWorkOrders()
    {
        WorkOrdersPanel.Children.Clear();
        WorkOrdersPanel.Children.Add(Ui.Text("MaintainX Work Orders", "GcOverline"));
        var health = _shell.Health?.For(_item.Id);
        var orders = _shell.WorkOrders.ForUnit(_item.Id);
        if (health?.MaintainXAssetId is null)
        {
            WorkOrdersPanel.Children.Add(Ui.Text("This unit is not linked to a MaintainX asset yet.", "GcMuted"));
            var link = Ui.Btn("Link to MaintainX…", "GcGhost", (_, _) => _shell.OpenMaintainX(_item), "");
            link.HorizontalAlignment = HorizontalAlignment.Left; link.Margin = new Thickness(-8, 6, 0, 0); link.IsEnabled = Editable;
            WorkOrdersPanel.Children.Add(link);
            return;
        }
        WorkOrdersPanel.Children.Add(Ui.Text("Linked to " + (health.MaintainXName ?? "asset " + health.MaintainXAssetId), "GcCaption", new Thickness(0, 0, 0, 6)));
        if (!WorkOrderService.HasKey) WorkOrdersPanel.Children.Add(Ui.Text("Enter your MaintainX API key in Work orders to see open orders here.", "GcMuted"));
        else if (_shell.WorkOrders.LoadedUtc is null) WorkOrdersPanel.Children.Add(Ui.Text(_shell.WorkOrders.Busy ? "Loading…" : "Not loaded yet.", "GcMuted"));
        else if (orders.Count == 0) WorkOrdersPanel.Children.Add(Ui.Text("No open, in-progress or on-hold work orders.", "GcMuted"));
        foreach (var order in orders.Take(5))
        {
            var row = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };
            row.Children.Add(Ui.Text($"{order.Order.NumberText}  {order.Order.TitleText}", "GcH3"));
            var meta = Ui.Text($"{order.Order.StatusText} · {order.Order.PriorityText} priority · due {order.Order.DueText}", "GcCaption");
            if (order.Overdue) meta.Foreground = Ui.Res("GcBad");
            row.Children.Add(meta);
            WorkOrdersPanel.Children.Add(row);
        }
        var open = Ui.Btn(orders.Count > 5 ? $"See All {orders.Count}…" : "Open Work Orders…", "GcGhost", (_, _) => _shell.OpenMaintainX(_item), "");
        open.HorizontalAlignment = HorizontalAlignment.Left; open.Margin = new Thickness(-8, 6, 0, 0); open.IsEnabled = Editable;
        WorkOrdersPanel.Children.Add(open);
    }

    private void BuildQr()
    {
        QrPanel.Children.Clear();
        QrPanel.Children.Add(Ui.Text("Operator QR Folder", "GcOverline"));
        var health = _shell.Health?.For(_item.Id);
        if (health is null || health.PublishLevel == Level.Unknown)
        {
            QrPanel.Children.Add(Ui.Text("QR publishing is not set up for this library.", "GcMuted"));
        }
        else
        {
            QrPanel.Children.Add(Ui.Chip(health.Publish, health.PublishLevel));
            if (!string.IsNullOrWhiteSpace(health.PublishDetail)) QrPanel.Children.Add(Ui.Text(health.PublishDetail!, "GcMuted"));
            if (!string.IsNullOrWhiteSpace(health.FolderLink))
            {
                var link = Ui.Btn("Open QR Folder", "GcGhost", (_, _) => Ui.Open(OwnerWindow, health.FolderLink!), "");
                link.HorizontalAlignment = HorizontalAlignment.Left; link.Margin = new Thickness(-8, 2, 0, 0);
                QrPanel.Children.Add(link);
            }
        }
        var publish = Ui.Btn("Publish & Print QR…", "GcGhost", (_, _) => _shell.OpenPublishing(_item.Id), "");
        publish.HorizontalAlignment = HorizontalAlignment.Left; publish.Margin = new Thickness(-8, 0, 0, 0); publish.IsEnabled = Editable;
        QrPanel.Children.Add(publish);
    }

    // ===== Prints reported as needing an update =====
    private void BuildPrintBanner()
    {
        PrintBanner.Children.Clear();
        var open = _shell.OpenPrintRequests(_item.Id);
        if (open.Count == 0) return;
        var panel = new StackPanel();
        var title = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        title.Children.Add(Ui.Icon("\uE7BA", 14, Ui.Res("GcWarn")));
        title.Children.Add(Ui.Text(open.Count == 1 ? "This print was reported as needing an update" : $"This print was reported as needing an update ({open.Count} reports)", "GcH3", new Thickness(8, 0, 0, 0)));
        panel.Children.Add(title);
        DateTimeOffset? uploaded = _snapshot is null ? null : open.Select(r => PrintUpdatesView.NewPrintSince(_snapshot, _item, r)).Max();
        foreach (var request in open.Take(4))
        {
            var row = new DockPanel { Margin = new Thickness(22, 2, 0, 2) };
            var mark = Ui.Btn("Mark Updated", "GcGhost", (_, _) => _ = ResolvePrintAsync(request), "\uE73E");
            mark.IsEnabled = Editable; DockPanel.SetDock(mark, Dock.Right);
            row.Children.Add(mark);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(Ui.Text(request.Text, "GcBody"));
            text.Children.Add(Ui.Text($"{(request.Reporter.Length > 0 ? request.Reporter : "Someone")} · {(request.Source == "Phone" ? "from a phone" : "from a PC")} · {TimeText.Ago(request.SubmittedUtc.UtcDateTime)}", "GcCaption"));
            row.Children.Add(text);
            panel.Children.Add(row);
        }
        if (uploaded is { } when)
            panel.Children.Add(Ui.Text($"A new PDF + DWG was uploaded {TimeText.Ago(when.UtcDateTime)}. If it fixes the report, click Mark Updated.", "GcMuted", new Thickness(22, 4, 0, 0)));
        PrintBanner.Children.Add(new Border { Child = panel, Background = Ui.Res("GcWarnSoft"), CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 10, 10, 10), Margin = new Thickness(0, 0, 0, 12) });
    }

    private async Task ResolvePrintAsync(PrintRequest request)
    {
        if (!_shell.RequireEditable("marking prints updated")) return;
        var data = _shell.Library.Primary;
        try
        {
            await Task.Run(() => data.ResolvePrintRequest(request.Id, ""));
            _shell.Notify("Marked updated.", Level.Good);
            await _shell.RefreshPrintRequestsAsync();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MessageBox.Show(OwnerWindow, error.Message, "Gate Command", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ===== Drawings =====
    private async Task LoadDrawingsAsync()
    {
        var data = Data; var item = _item; var snapshot = _snapshot!;
        bool offline = _shell.Library.IsOffline;
        var result = await Task.Run(() =>
        {
            var listing = AssignedDrawings.List(data, item.Gate, item.Unit, snapshot.Resources, CancellationToken.None);
            var files = listing.Files.ToList();
            if (!offline)
            {
                try
                {
                    foreach (var guide in OperatorPublishingState.GuidePdfsFor(data.SharedRoot, item.Gate.Id, item.Id))
                        files.Add(new AssignedDrawings.FileItem("Guide PDF • " + Path.GetFileName(guide.Path), guide.Path) { GuideUnitIds = guide.UnitIds });
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
            }
            string signature = string.Join("|", files.Select(f =>
            {
                try { return f.Path + ":" + File.GetLastWriteTimeUtc(f.Path).Ticks; } catch (IOException) { return f.Path; }
            }));
            return (Files: (IReadOnlyList<AssignedDrawings.FileItem>)files, listing.Unavailable, Signature: signature);
        });
        if (item.Id != _item.Id) return;
        if (result.Signature == _drawingSignature && _drawingSignature.Length > 0 && Viewer.Current is not null) return;
        _drawingSignature = result.Signature;
        string? prefer = _preferredDrawing ?? Viewer.Current?.Path;
        _preferredDrawing = null;
        Viewer.Load(_shell, _item, result.Files, prefer);
        if (result.Files.Count == 0 && result.Unavailable.Count > 0 && await Task.Run(() => HealthScanner.DrawingFoldersUnreachable(data, item, snapshot)))
            _shell.Notify("The drawing folder could not be reached: " + string.Join(", ", result.Unavailable), Level.Warn);
    }

    private void AddDrawingCommands(ContextMenu menu)
    {
        void Add(string header, bool enabled, Action action)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        var current = Viewer.Current;
        Add("Report Print Problem…", Editable, () => _shell.ReportPrint(_item));
        Add("Units Covered and Drawing Files…", Editable && current?.Resource is { StorageMode: "Asset" }, ManageDrawings);
        Add("Remove Guide PDF from This Unit…", Editable && current?.GuideUnitIds is not null, () => _ = RemoveGuideAsync());
    }

    private async void Upload_Click(object sender, RoutedEventArgs e)
    {
        if (!_shell.RequireEditable("uploading drawings")) return;
        var selected = Viewer.ShowingArchive ? null : Viewer.Current;
        bool canReplace = selected is { Resource: { StorageMode: "Asset", AllowUserUpload: true }, GuideUnitIds: null };
        bool replace = false;
        if (canReplace)
        {
            int choice = ChoiceDialog.Ask(OwnerWindow, "Upload drawing", "What are you uploading?",
                ($"A new revision of {Path.GetFileName(selected!.Path)}", "Replaces the PDF and DWG on every unit this drawing covers. The old pair is archived."),
                ("A different drawing", "Adds a separate PDF and DWG pair. You choose which units it covers."));
            if (choice < 0) return;
            replace = choice == 0;
        }
        UploadButton.IsEnabled = false;
        try
        {
            var data = Data; var gate = _item.Gate; var unit = _item.Unit;
            var resources = await Task.Run(data.LoadResources);
            var choices = data.ResourcesFor(gate, unit, resources).Where(AssignedDrawings.IsDrawing).ToList();
            var resource = choices.FirstOrDefault(r => r.Id == selected?.Resource?.Id && r.StorageMode == "Asset");
            if (replace && resource is null) throw new InvalidOperationException("Reload the unit before replacing this drawing.");
            resource ??= choices.FirstOrDefault(r => r.StorageMode == "Asset");
            if (resource is null && !string.IsNullOrWhiteSpace(gate.AssetFolder)) resource = AssetFileLayout.Create(gate, "Electrical Drawings").ForUnit(unit.Id);
            if (resource is null || resource.StorageMode != "Asset")
            {
                MessageBox.Show(OwnerWindow, "This asset still uses the older folder layout. Organize asset folders once in Plant setup → Library & software, then upload the drawing pair.", "Upload drawing", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var upload = new ResourceWindow(data, gate, unit, resource) { Owner = OwnerWindow };
            ShowOverlay(upload, replace ? "Upload New Revision" : "Upload Drawing Pair", closable: false);
            try
            {
                var receipt = await upload.UploadDrawingPairAsync(replace ? selected!.Path : null);
                if (receipt is not null)
                {
                    _shell.Notify(receipt.Status.Length > 0 ? receipt.Status : "Drawing pair saved.", Level.Good);
                    _drawingSignature = "";
                    await _shell.ReloadAsync();
                }
            }
            finally { CloseOverlay(); }
        }
        catch (Exception error) { MessageBox.Show(OwnerWindow, error.Message, "Upload drawing pair", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { UploadButton.IsEnabled = Editable; }
    }

    private async void ManageDrawings()
    {
        if (!_shell.RequireEditable("managing drawings")) return;
        try
        {
            var data = Data; var gate = _item.Gate; var unit = _item.Unit;
            var resources = await Task.Run(data.LoadResources);
            var assetDrawings = resources.Where(r => r.GateId == gate.Id && r.StorageMode == "Asset" && r.IsVisible && AssignedDrawings.IsDrawing(r)).ToArray();
            var resource = assetDrawings.FirstOrDefault(r => r.Id == Viewer.Current?.Resource?.Id) ?? assetDrawings.FirstOrDefault();
            if (resource is null) return;
            var window = new ResourceWindow(data, gate, unit, resource, Viewer.Current?.Path, true) { Owner = OwnerWindow };
            ShowOverlay(window, "Drawing files on " + _item.AssetLabel, closable: true);
        }
        catch (Exception error) { MessageBox.Show(OwnerWindow, "Drawing files could not be opened: " + error.Message, "Gate Command"); }
    }

    private async Task RemoveGuideAsync()
    {
        if (Viewer.Current is not { GuideUnitIds: { } covered } file || !_shell.RequireEditable("removing guide PDFs")) return;
        string name = Path.GetFileName(file.Path);
        string others = covered.Count > 1 ? " Other units on this asset keep it." : " No other unit uses it, so it moves to Removed Guide PDFs on the shared library.";
        if (MessageBox.Show(OwnerWindow, $"Remove {name} from {_item.Unit.UnitDisplay}'s QR guide?{others}\n\nThe guide on Google Drive is rebuilt without it at the next publish; QR links stay the same.",
                "Remove guide PDF", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        try
        {
            await OperatorDriveRunner.RemoveGuidePdfAsync(Data, _item.Gate.Id, _item.Id, file.Path);
            _shell.Notify($"Removed {name} from this unit's guide.", Level.Good);
            _drawingSignature = "";
            await LoadDrawingsAsync();
        }
        catch (Exception error) { MessageBox.Show(OwnerWindow, error.Message, "Guide PDF was not removed", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    // Engine windows keep their tested logic; their content is shown inside Gate Command.
    private void ShowOverlay(Window window, string title, bool closable)
    {
        CloseOverlay();
        _overlayWindow = window;
        var content = (FrameworkElement)window.Content;
        window.Content = null;
        OverlayContent.Content = content;
        OverlayTitle.Text = title;
        OverlayClose.Visibility = closable ? Visibility.Visible : Visibility.Collapsed;
        Overlay.Visibility = Visibility.Visible;
        window.Closed += (_, _) => { if (ReferenceEquals(_overlayWindow, window)) HideOverlay(); };
    }

    private void HideOverlay() { _overlayWindow = null; OverlayContent.Content = null; Overlay.Visibility = Visibility.Collapsed; }

    private void CloseOverlay()
    {
        if (_overlayWindow is ResourceWindow { IsEmbeddedBusy: true }) return;
        var window = _overlayWindow;
        HideOverlay();
        window?.Close();
    }

    private async void OverlayClose_Click(object sender, RoutedEventArgs e)
    {
        if (_overlayWindow is ResourceWindow { IsEmbeddedBusy: true }) { _shell.Notify("Wait for the file operation to finish.", Level.Warn); return; }
        CloseOverlay();
        _drawingSignature = "";
        await _shell.ReloadAsync();
    }

    // ===== Notes =====
    private async Task LoadNotesAsync()
    {
        var data = Data; var unit = _item.Unit;
        try
        {
            var (text, stamp) = await Task.Run(() => (data.LoadSystemNotes(unit), data.GetSystemNotesLastWriteUtc(unit)));
            _notesLoading = true; NotesBox.Text = text; _notesLoading = false;
            _notesBaseline = text; _notesStamp = stamp; _notesDirty = false;
            NotesStatus.Text = Editable ? (stamp == DateTime.MinValue ? "" : "Updated " + TimeText.Ago(stamp)) : "Read-only";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { NotesStatus.Text = "Unavailable"; NotesBox.IsReadOnly = true; }
    }

    private void NotesBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_notesLoading || !Editable) return;
        _notesDirty = true; NotesStatus.Text = "Editing…";
        _notesSave.Stop(); _notesSave.Start();
    }

    private async void NotesBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_notesDirty) { _notesSave.Stop(); await SaveNotesAsync(); }
    }

    private async Task SaveNotesAsync()
    {
        if (!_notesDirty || _notesConflict || !Editable) return;
        var data = Data; var unit = _item.Unit; string text = NotesBox.Text, expected = _notesBaseline;
        NotesStatus.Text = "Saving…";
        try
        {
            bool saved = await Task.Run(() => data.TryUpdateSystemNotes(unit, expected, text));
            if (saved)
            {
                _notesBaseline = text; _notesStamp = await Task.Run(() => data.GetSystemNotesLastWriteUtc(unit));
                _notesDirty = NotesBox.Text != text;
                NotesStatus.Text = "Saved " + DateTime.Now.ToString("t");
                await _shell.Library.AcknowledgeOwnChangeAsync();
            }
            else { _notesConflict = true; NotesConflict.Visibility = Visibility.Visible; NotesStatus.Text = "Changed elsewhere"; }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            NotesStatus.Text = "Not saved"; _shell.Notify("Notes were not saved: " + error.Message, Level.Warn);
        }
    }

    private async Task PollNotesAsync()
    {
        if (_notesDirty || _notesConflict || _notesLoading) return;
        var data = Data; var unit = _item.Unit;
        try
        {
            var stamp = await Task.Run(() => data.GetSystemNotesLastWriteUtc(unit));
            if (stamp != _notesStamp && !_notesDirty) await LoadNotesAsync();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private async void KeepMine_Click(object sender, RoutedEventArgs e)
    {
        var data = Data; var unit = _item.Unit;
        string theirs = await Task.Run(() => data.LoadSystemNotes(unit));
        _notesBaseline = theirs; _notesConflict = false; NotesConflict.Visibility = Visibility.Collapsed;
        await Task.Run(() => data.SaveNotesRecoveryCopy(unit, theirs, draft: false));
        _notesDirty = true;
        await SaveNotesAsync();
    }

    private async void ShowTheirs_Click(object sender, RoutedEventArgs e)
    {
        var data = Data; var unit = _item.Unit; string mine = NotesBox.Text;
        await Task.Run(() => data.SaveNotesRecoveryCopy(unit, mine, draft: true));
        _notesConflict = false; NotesConflict.Visibility = Visibility.Collapsed;
        await LoadNotesAsync();
        _shell.Notify("Your text was kept as a recovery copy in the unit's Notes archive.", Level.Info);
    }

    // ===== Tabs =====
    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tab } || !IsLoaded) return;
        if (tab != "equipment" && IsToolBusy()) { SelectTab("equipment"); return; }
        _tab = tab;
        DrawingPane.Visibility = tab == "drawing" ? Visibility.Visible : Visibility.Collapsed;
        PartsPane.Visibility = tab == "parts" ? Visibility.Visible : Visibility.Collapsed;
        DocumentsPane.Visibility = tab == "documents" ? Visibility.Visible : Visibility.Collapsed;
        EquipmentPane.Visibility = tab == "equipment" ? Visibility.Visible : Visibility.Collapsed;
        HistoryPane.Visibility = tab == "history" ? Visibility.Visible : Visibility.Collapsed;
        DetailsToggle.Visibility = tab == "drawing" ? Visibility.Visible : Visibility.Collapsed;
        switch (tab)
        {
            case "parts": BuildParts(); break;
            case "documents": BuildDocuments(); break;
            case "equipment": if (ToolHost.Visibility != Visibility.Visible) BuildTools(); break;
            case "history": _ = BuildHistoryAsync(); break;
        }
    }

    internal void SelectTab(string tab)
    {
        var button = TabBar.Children.OfType<RadioButton>().FirstOrDefault(r => (string)r.Tag == tab) ?? TabDrawing;
        if (button.IsChecked == true) Tab_Checked(button, new RoutedEventArgs());
        else button.IsChecked = true;
    }

    private void DetailsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (DetailsColumn is null || DetailsScroll is null) return;
        bool show = DetailsToggle.IsChecked == true;
        DetailsColumn.Width = show ? new GridLength(340) : new GridLength(0);
        DetailsScroll.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    // ===== Spare parts =====
    private void BuildParts()
    {
        PartsContent.Children.Clear();
        if (_snapshot is null) return;
        var parts = _snapshot.PartsFor(_item.Unit);
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(actions, Dock.Right);
        var check = Ui.Btn("Check Stock", "GcGhost", (_, _) => { if (!_shell.Library.IsOffline) _ = _shell.Stock.RefreshAsync(_shell.Library.Primary, _snapshot.Parts); }, "");
        check.IsEnabled = Editable && !_shell.Stock.Busy;
        var choose = Ui.Btn("Choose Spare Parts…", "PrimaryButton", (_, _) => ChooseParts(), "");
        choose.IsEnabled = Editable && _snapshot.Parts.Count > 0; choose.Margin = new Thickness(8, 0, 0, 0);
        actions.Children.Add(check); actions.Children.Add(choose);
        header.Children.Add(actions);
        var titles = new StackPanel();
        titles.Children.Add(Ui.Text("Spare Parts", "GcH2"));
        titles.Children.Add(Ui.Text(_shell.Stock.Message.Length > 0 ? _shell.Stock.Message : "Bins and quantities come from the plant stockroom.", "GcMuted", new Thickness(0, 3, 0, 0)));
        header.Children.Add(titles);
        PartsContent.Children.Add(header);
        if (parts.Count == 0)
        {
            PartsContent.Children.Add(Ui.Card(Ui.Empty("", "No spare parts chosen yet", "Click Choose Spare Parts to select the parts used on this equipment. They also appear on the unit's QR spare-parts sheet.")));
            return;
        }
        var list = new StackPanel();
        foreach (var part in parts) list.Children.Add(PartRow(part));
        PartsContent.Children.Add(Ui.Card(list));
    }

    private UIElement PartRow(PartRecord part)
    {
        var grid = new Grid { Margin = new Thickness(0, 6, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var photo = new Border { Width = 52, Height = 52, CornerRadius = new CornerRadius(8), Background = Ui.Res("GcNeutralSoft") };
        photo.Child = Ui.Icon("", 18, Ui.Res("InkSubtle"));
        if (!string.IsNullOrWhiteSpace(part.PhotoPath))
        {
            string path = Data.Resolve(part.PhotoPath);
            _ = Task.Run(async () => await PhotoCache.GetAsync(path, 160)).ContinueWith(t =>
            {
                if (t.Result is { } image) { photo.Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill }; photo.Child = null; }
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }
        grid.Children.Add(photo);
        var text = new StackPanel { Margin = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Ui.Text(string.IsNullOrWhiteSpace(part.Description) ? part.PartNumber : part.Description, "GcH3"));
        text.Children.Add(Ui.Text(UnitItem.Join(" · ", string.IsNullOrWhiteSpace(part.PartNumber) ? "" : "Item " + part.PartNumber, part.InventoryLocationLabel + part.InventoryLocationDisplay, part.Manufacturer), "GcCaption", new Thickness(0, 2, 0, 0)));
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        var (label, level) = part.AvailableQuantity switch
        {
            null => ("Stock unknown", Level.Unknown),
            <= 0m => ("Out of stock", Level.Bad),
            { } n => ($"{PartRecord.FormatQuantity(n)} in stock", Level.Good)
        };
        var chip = Ui.Chip(label, level); chip.VerticalAlignment = VerticalAlignment.Center; chip.Margin = new Thickness(0);
        Grid.SetColumn(chip, 2); grid.Children.Add(chip);
        var row = new Button { Content = grid, ToolTip = "Show in Parts & stock" };
        row.SetResourceReference(StyleProperty, "GcRowButton");
        row.Click += (_, _) => _shell.Navigate("parts", part.Id);
        return row;
    }

    private async void ChooseParts()
    {
        if (_snapshot is null || !_shell.RequireEditable("choosing parts")) return;
        var current = _snapshot.PartsFor(_item.Unit).Select(p => p.Id).ToList();
        var options = _snapshot.Parts.OrderBy(p => p.Description).Select(p => new AssignmentPickerWindow.Option(p.Id, p.Description,
            UnitItem.Join(" · ", string.IsNullOrWhiteSpace(p.PartNumber) ? "" : "Item " + p.PartNumber, p.LocationValue.Length > 0 ? "Bin " + p.LocationValue : ""))).ToList();
        var siblings = _snapshot.UnitsOf(_item.Gate.Id);
        var picked = AssignmentPickerWindow.Show(OwnerWindow, "Spare parts for " + _item.Title, "Select the parts used on this equipment.", options, current, _item.Unit.UnitDisplay, _item.AssetLabel, siblings.Count);
        if (picked is null) return;
        var targets = picked.WholeAsset ? siblings.Select(u => u.Id).ToList() : [_item.Id];
        try
        {
            var data = Data;
            await Task.Run(() => data.SaveUnitsReplacementParts(targets, picked.SelectedIds));
            _shell.Notify("Spare parts saved.", Level.Good);
            await _shell.ReloadAsync();
        }
        catch (Exception error) { MessageBox.Show(OwnerWindow, "Spare parts were not saved: " + error.Message, "Gate Command"); }
    }

    // ===== Manuals and files =====
    private void BuildDocuments()
    {
        DocumentsContent.Children.Clear();
        if (_snapshot is null) return;
        var manuals = _snapshot.ManualsFor(_item.Unit);
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(actions, Dock.Right);
        var import = Ui.Btn("Import Documents…", "GcGhost", (_, _) => ImportDocuments(), ""); import.IsEnabled = Editable;
        var choose = Ui.Btn("Choose Manuals…", "PrimaryButton", (_, _) => ChooseManuals(), ""); choose.IsEnabled = Editable && _snapshot.Manuals.Count > 0; choose.Margin = new Thickness(8, 0, 0, 0);
        actions.Children.Add(import); actions.Children.Add(choose);
        header.Children.Add(actions);
        header.Children.Add(Ui.Text("Manuals and Documents", "GcH2"));
        DocumentsContent.Children.Add(header);
        if (manuals.Count == 0)
            DocumentsContent.Children.Add(Ui.Card(Ui.Empty("", "No manuals chosen for this unit", "Import PDF or Word documents, then click Choose Manuals to select the ones used on this equipment.")));
        else
        {
            var list = new StackPanel();
            foreach (var manual in manuals)
            {
                string path = string.IsNullOrWhiteSpace(manual.FilePath) ? "" : Data.Resolve(manual.FilePath);
                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.Children.Add(Ui.Icon(Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase) ? "" : "", 18, Ui.Res("AccentBrush")));
                var text = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
                text.Children.Add(Ui.Text(manual.Title, "GcH3"));
                text.Children.Add(Ui.Text(UnitItem.Join(" · ", manual.Manufacturer, manual.Model, Path.GetFileName(path)), "GcCaption"));
                Grid.SetColumn(text, 1); grid.Children.Add(text);
                var row = new Button { Content = grid, ToolTip = path, IsEnabled = path.Length > 0 };
                row.SetResourceReference(StyleProperty, "GcRowButton");
                row.Click += (_, _) => Ui.Open(OwnerWindow, path);
                list.Children.Add(row);
            }
            DocumentsContent.Children.Add(Ui.Card(list));
        }

        DocumentsContent.Children.Add(Ui.Text("Files on This Asset", "GcH2", new Thickness(0, 26, 0, 12)));
        var tiles = new WrapPanel();
        tiles.Children.Add(ToolTile("", "All Unit Files", "Drawings, configurations, PLC programs and photos linked to this unit.", Editable, () =>
            new UnitFilesWindow(Data, _item.Gate, _item.Unit, _snapshot.Resources) { Owner = OwnerWindow }.ShowDialog()));
        tiles.Children.Add(ToolTile("", "Software & Configuration", "Large source files, ZIPs and vendor software assigned to units.", Editable, () =>
            new SupportLibraryWindow(Data, _item.Gate, _item.Unit) { Owner = OwnerWindow }.ShowDialog()));
        tiles.Children.Add(ToolTile("", "Asset Folder", "Open this asset's folder on the shared library in File Explorer.", true, () =>
            Ui.OpenFolder(OwnerWindow, Data.Resolve(Data.GateRoot(_item.Gate)))));
        DocumentsContent.Children.Add(tiles);
    }

    private async void ChooseManuals()
    {
        if (_snapshot is null || !_shell.RequireEditable("choosing manuals")) return;
        var current = DataService.ManualIdsFor(_item.Unit, _snapshot.Manuals);
        var options = _snapshot.Manuals.OrderBy(m => m.Title).Select(m => new AssignmentPickerWindow.Option(m.Id, m.Title, UnitItem.Join(" · ", m.Manufacturer, m.Model))).ToList();
        var siblings = _snapshot.UnitsOf(_item.Gate.Id);
        var picked = AssignmentPickerWindow.Show(OwnerWindow, "Manuals for " + _item.Title, "Select the manuals and documents used on this equipment.", options, current, _item.Unit.UnitDisplay, _item.AssetLabel, siblings.Count);
        if (picked is null) return;
        var targets = picked.WholeAsset ? siblings.Select(u => u.Id).ToList() : [_item.Id];
        try
        {
            var data = Data;
            await Task.Run(() => data.SaveUnitsManuals(targets, picked.SelectedIds));
            _shell.Notify("Manual choices saved.", Level.Good);
            await _shell.ReloadAsync();
        }
        catch (Exception error) { MessageBox.Show(OwnerWindow, "Manual choices were not saved: " + error.Message, "Gate Command"); }
    }

    private async void ImportDocuments()
    {
        if (!_shell.RequireEditable("importing documents")) return;
        var dialog = new OpenFileDialog { Title = "Import manuals and documents", Filter = "Documents (*.pdf;*.doc;*.docx)|*.pdf;*.doc;*.docx|All files|*.*", Multiselect = true };
        if (dialog.ShowDialog(OwnerWindow) != true) return;
        try
        {
            var data = Data; var files = dialog.FileNames;
            var result = await Task.Run(() => SupportLibraryService.ImportDocuments(data, files));
            string message = $"{result.Added} added, {result.Existing} already in the library.";
            if (result.Errors.Count > 0) MessageBox.Show(OwnerWindow, message + "\n\n" + string.Join("\n", result.Errors), "Import documents", MessageBoxButton.OK, MessageBoxImage.Warning);
            else _shell.Notify(message + " Click Choose Manuals to add them to this unit.", Level.Good);
            await _shell.ReloadAsync();
        }
        catch (Exception error) { MessageBox.Show(OwnerWindow, "Documents were not imported: " + error.Message, "Gate Command"); }
    }

    private Button ToolTile(string glyph, string title, string detail, bool enabled, Action open)
    {
        var stack = new StackPanel { Margin = new Thickness(18, 16, 18, 16) };
        var icon = new Border { Width = 40, Height = 40, CornerRadius = new CornerRadius(10), Background = Ui.Res("AccentSoft"), HorizontalAlignment = HorizontalAlignment.Left };
        icon.Child = Ui.Icon(glyph, 18, Ui.Res("AccentInk"));
        stack.Children.Add(icon);
        stack.Children.Add(Ui.Text(title, "GcH3", new Thickness(0, 12, 0, 4)));
        stack.Children.Add(Ui.Text(detail, "GcMuted"));
        var button = new Button { Content = stack, Width = 260, MinHeight = 150, Margin = new Thickness(0, 0, 14, 14), IsEnabled = enabled, VerticalContentAlignment = VerticalAlignment.Top };
        button.SetResourceReference(StyleProperty, "GcCardButton");
        button.Click += (_, _) =>
        {
            try { open(); }
            catch (Exception error) { MessageBox.Show(OwnerWindow, title + " could not open: " + error.Message, "Gate Command", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        return button;
    }

    // ===== Equipment tools =====
    private void BuildTools()
    {
        ToolsContent.Children.Clear();
        ToolsContent.Children.Add(Ui.Text("Equipment Tools", "GcH2"));
        ToolsContent.Children.Add(Ui.Text(_shell.Library.IsOffline
            ? "Equipment tools need the shared library, because they read and save configuration files there."
            : "Connect to the unit's devices over USB, compare and upload configurations, and manage saved files.", "GcMuted", new Thickness(0, 3, 0, 16)));
        bool online = Editable;
        var tiles = new WrapPanel();
        tiles.Children.Add(ToolTile("", "Signal Column", "Siemens 8WD4 light column: see every input state, compare and upload the approved configuration with verification.", online, () => _ = OpenSignalColumnAsync()));
        tiles.Children.Add(ToolTile("", "Safety Scanner", "Hokuyo UAM read-only diagnostics over USB: status, faults and configuration record.", online, OpenScanner));
        tiles.Children.Add(ToolTile("", "PLC Files", "PLC programs and backups for this asset (DirectSOFT and others).", online, () =>
            new PlcWindow(Data, _item.Gate, _item.Unit) { Owner = OwnerWindow }.ShowDialog()));
        tiles.Children.Add(ToolTile("", "Scanner Configuration Files", "Saved scanner configurations and which units use them.", online, () => _ = OpenFilesAsync("Scanner Configurations")));
        tiles.Children.Add(ToolTile("", "Light Configuration Files", "Saved .signal files and their PDFs, with unit links and archive.", online, () => _ = OpenFilesAsync(DataService.SignalCategory)));
        ToolsContent.Children.Add(tiles);
    }

    private bool IsToolBusy() => _toolWindow is SiemensUsbCheck.MainWindow { IsEmbeddedBusy: true } or UamDiagnosticsWindow { IsEmbeddedBusy: true } or ResourceWindow { IsEmbeddedBusy: true };

    private void HostTool(Window window, FrameworkElement content, string title)
    {
        CloseTool();
        _toolWindow = window;
        ToolTitle.Text = title;
        ToolContent.Content = content;
        ToolsScroll.Visibility = Visibility.Collapsed;
        ToolHost.Visibility = Visibility.Visible;
        window.Closed += (_, _) => { if (ReferenceEquals(_toolWindow, window)) ResetToolHost(); };
    }

    private void ResetToolHost()
    {
        _toolWindow = null; ToolContent.Content = null; ToolActions.Children.Clear();
        ToolHost.Visibility = Visibility.Collapsed; ToolsScroll.Visibility = Visibility.Visible;
    }

    private void CloseTool()
    {
        var window = _toolWindow;
        if (window is null) return;
        ResetToolHost();
        window.Close();
    }

    private void CloseTool_Click(object sender, RoutedEventArgs e)
    {
        if (IsToolBusy()) { _shell.Notify("Finish or cancel the current operation first.", Level.Warn); return; }
        CloseTool();
        BuildTools();
    }

    private async Task OpenSignalColumnAsync()
    {
        var data = Data; var gate = _item.Gate; var unit = _item.Unit;
        var resources = await Task.Run(data.LoadResources);
        var assigned = data.ResourcesFor(gate, unit, resources).Where(r => AssetFileLayout.Category(r) == DataService.SignalCategory).ToList();
        var paths = await Task.Run(() => assigned.SelectMany(r => Directory.Exists(data.ResourceCurrentFolder(r, gate)) ? data.GetResourceFiles(r, gate) : Array.Empty<string>())
            .Where(p => Path.GetExtension(p).Equals(".signal", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray());
        var column = new SiemensUsbCheck.MainWindow($"{gate.Display} / {unit.UnitDisplay}", paths)
        {
            RenderPdf = async (pdf, token) => (await DrawingPreviewService.RenderPdfAsync(await DrawingPreviewService.ReadAsync(pdf, token), 0, token)).Image,
            OpenFile = path => Ui.Open(OwnerWindow, path)
        };
        HostTool(column, column.CreateEmbeddedView(OwnerWindow), "Signal Column");
        var upload = Ui.Btn("Upload Configuration Pair…", "PrimaryButton", (_, _) => _ = UploadSignalPairAsync(column), "");
        upload.ToolTip = "Save a .signal file together with the PDF that shows its configuration";
        ToolActions.Children.Add(upload);
    }

    private async Task UploadSignalPairAsync(SiemensUsbCheck.MainWindow column)
    {
        if (column.IsEmbeddedBusy) { _shell.Notify("Finish or cancel the current column operation first.", Level.Warn); return; }
        var dialog = new OpenFileDialog { Title = "Choose the .signal file and its PDF together", Filter = "Signal configuration pair (*.signal, *.pdf)|*.signal;*.pdf", Multiselect = true };
        if (dialog.ShowDialog(OwnerWindow) != true) return;
        var signals = dialog.FileNames.Where(f => Path.GetExtension(f).Equals(".signal", StringComparison.OrdinalIgnoreCase)).ToArray();
        var pdfs = dialog.FileNames.Where(f => Path.GetExtension(f).Equals(".pdf", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (dialog.FileNames.Length != 2 || signals.Length != 1 || pdfs.Length != 1)
        {
            MessageBox.Show(OwnerWindow, "Select one .signal file and the PDF that goes with it, together (hold Ctrl to pick both).", "Both files are required", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var data = Data; var gate = _item.Gate; var unit = _item.Unit;
        try
        {
            string? replacing = null;
            if (column.SelectedConfigurationPath is { } current)
            {
                int choice = ChoiceDialog.Ask(OwnerWindow, "Upload configuration pair", $"What is {Path.GetFileName(signals[0])}?",
                    ("A new revision of " + Path.GetFileName(current), "Replaces it, and its PDF, for the units you choose next. The previous files are archived."),
                    ("A different configuration", "Saved as a separate pair. You choose which units use it next."));
                if (choice < 0) return;
                if (choice == 0) replacing = current;
            }
            IReadOnlyList<string>? units = null;
            if (!string.IsNullOrWhiteSpace(gate.AssetFolder))
            {
                var (eligible, linked) = await Task.Run(() => data.SignalPairUnits(gate, replacing));
                if (eligible.Count == 0) throw new InvalidOperationException("Add a unit to this asset before uploading a configuration.");
                var preselected = replacing is null ? new[] { unit.Id } : linked;
                var picker = new DrawingUnitsWindow(gate, eligible, Path.GetFileName(signals[0]) + Environment.NewLine + Path.GetFileName(pdfs[0]),
                    preselected, replacing is null ? "Save configuration" : "Replace configuration", replacing: replacing is not null) { Owner = OwnerWindow };
                if (picker.ShowDialog() != true) return;
                units = picker.UnitIds;
            }
            await Task.Run(() => data.SaveSignalPair(gate, unit, signals[0], pdfs[0], replacing, units));
            _ = OperatorDriveRunner.AfterDrawingSavedAsync(data, units ?? new[] { unit.Id });
            _shell.Notify("Configuration pair saved. Covered units are queued for their QR guides.", Level.Good);
            CloseTool();
            await OpenSignalColumnAsync();
        }
        catch (Exception error) { MessageBox.Show(OwnerWindow, "The configuration was not saved: " + error.Message, "Upload configuration pair", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void OpenScanner()
    {
        var scanner = new UamDiagnosticsWindow(Data, _item.Gate, _item.Unit);
        HostTool(scanner, scanner.CreateEmbeddedView(OwnerWindow), "Safety Scanner");
    }

    private async Task OpenFilesAsync(string category)
    {
        var data = Data; var gate = _item.Gate; var unit = _item.Unit;
        var resources = await Task.Run(data.LoadResources);
        var resource = data.ResourcesFor(gate, unit, resources).FirstOrDefault(r => AssetFileLayout.Category(r) == category)
            ?? (string.IsNullOrWhiteSpace(gate.AssetFolder) ? null : AssetFileLayout.Create(gate, category).ForUnit(unit.Id));
        if (resource is null) { _shell.Notify("No file collection is set up for this asset yet. Organize asset folders in Plant setup.", Level.Warn); return; }
        var view = new ResourceWindow(data, gate, unit, resource) { Owner = OwnerWindow };
        view.EmbeddedColumnRequested = () => _ = OpenSignalColumnAsync();
        view.EmbeddedScannerRequested = OpenScanner;
        var content = (FrameworkElement)view.Content; view.Content = null;
        HostTool(view, content, category);
    }

    // ===== History =====
    private async Task BuildHistoryAsync()
    {
        HistoryContent.Children.Clear();
        HistoryContent.Children.Add(Ui.Text("History", "GcH2"));
        HistoryContent.Children.Add(Ui.Text("Changes recorded in the shared library for this unit and its asset, newest first.", "GcMuted", new Thickness(0, 3, 0, 14)));
        var data = Data; string unitId = _item.Id, gateId = _item.Gate.Id;
        var entries = await Task.Run(() => data.LoadRecentAudit(5000)
            .Where(a => a.UnitId.Equals(unitId, StringComparison.OrdinalIgnoreCase) || (a.UnitId.Length == 0 && a.GateId.Equals(gateId, StringComparison.OrdinalIgnoreCase)))
            .Take(200).ToList());
        if (!IsLoaded || _tab != "history") return;
        if (entries.Count == 0) { HistoryContent.Children.Add(Ui.Card(Ui.Empty("", "No recorded changes yet", "Uploads, link changes and photo updates for this unit will appear here."))); return; }
        HistoryContent.Children.Add(Ui.Card(ActivityView.Timeline(entries, _snapshot, showUnit: false)));
    }

    // ===== Header actions =====
    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        bool pinned = _shell.State.TogglePin(_item.Id);
        _shell.Notify(pinned ? "Pinned to Overview." : "Removed from pinned units.", Level.Good);
        BuildHeader();
    }

    private void WorkOrders_Click(object sender, RoutedEventArgs e) => _shell.OpenMaintainX(_item);

    // The photo area views, adds or replaces the identification photo. A new photo is saved at once,
    // for a whole asset or a numbered unit alike; there is no separate save step.
    private void Photo_Click(object sender, RoutedEventArgs e)
    {
        bool hasPhoto = _item.PhotoPath.Length > 0;
        if (!Editable)
        {
            if (hasPhoto) Ui.Open(OwnerWindow, _item.PhotoPath);
            return;
        }
        var menu = new ContextMenu { PlacementTarget = PhotoButton.IsVisible ? PhotoButton : MoreButton, Placement = PlacementMode.Bottom };
        void Add(string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        if (hasPhoto) Add("View Photo", ShowPhotos);
        Add(hasPhoto ? "Replace Photo…" : "Choose Photo…", ChoosePhoto);
        Add("Paste Image", PastePhoto);
        menu.IsOpen = true;
    }

    private void ShowPhotos()
    {
        try { new UnitPhotoWindow(Data, _item.Gate, _item.Unit) { Owner = OwnerWindow }.ShowDialog(); }
        catch (Exception error) { MessageBox.Show(OwnerWindow, "The photo could not open: " + error.Message, "Gate Command"); }
    }

    private static readonly string[] PhotoTypes = [".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tif", ".tiff"];

    private static string? DroppedImage(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] files
            ? files.FirstOrDefault(f => PhotoTypes.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            : null;

    private void ChoosePhoto()
    {
        var dialog = new OpenFileDialog { Title = "Choose the identification photo for " + _item.Title, Filter = "Images|*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.tif;*.tiff|All files|*.*" };
        if (dialog.ShowDialog(OwnerWindow) == true) _ = SavePhotoAsync(dialog.FileName, temporary: false);
    }

    private void PastePhoto()
    {
        try
        {
            if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } image)
            {
                string folder = Path.Combine(Path.GetTempPath(), "GateCommand", "Clipboard");
                Directory.CreateDirectory(folder);
                string temp = Path.Combine(folder, $"Identification_{Guid.NewGuid():N}.png");
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using (var stream = File.Create(temp)) encoder.Save(stream);
                _ = SavePhotoAsync(temp, temporary: true);
                return;
            }
            if (Clipboard.ContainsFileDropList() &&
                Clipboard.GetFileDropList().Cast<string>().FirstOrDefault(f => PhotoTypes.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)) is { } file)
            {
                _ = SavePhotoAsync(file, temporary: false);
                return;
            }
            MessageBox.Show(OwnerWindow, "There is no image on the clipboard. Use Win + Shift + S to snip one, or choose a photo file.", "Gate Command");
        }
        catch (Exception error) { MessageBox.Show(OwnerWindow, "The clipboard image could not be pasted: " + error.Message, "Gate Command"); }
    }

    private async Task SavePhotoAsync(string path, bool temporary)
    {
        try
        {
            if (!_shell.RequireEditable("adding a photo")) return;
            var check = await IdentificationPhotoLoader.LoadAsync(path);
            if (check.Source is null) { MessageBox.Show(OwnerWindow, "This image could not be read. Try a JPG or PNG file.", "Gate Command"); return; }
            var data = Data; string unitId = _item.Id;
            await Task.Run(() => data.SaveIdentificationPhoto(unitId, path));
            PhotoCache.Clear();
            _shell.Notify("Identification photo saved.", Level.Good);
            await _shell.ReloadAsync();
        }
        catch (Exception error) { MessageBox.Show(OwnerWindow, "The photo was not saved: " + error.Message, "Gate Command"); }
        finally { if (temporary) try { File.Delete(path); } catch (Exception) { /* A leftover temp snip is harmless. */ } }
    }

    // Equipment without an electrical drawing is marked on the asset, so none of its units is
    // counted or flagged as missing a print. It can be undone, and drawings can still be uploaded.
    private async Task SetNoPrintAsync(bool noPrint)
    {
        if (!_shell.RequireEditable(noPrint ? "marking an asset as having no print" : "changing the asset's print setting")) return;
        if (noPrint && _shell.Health?.For(_item.Id) is { HasDrawing: true } &&
            MessageBox.Show(OwnerWindow, $"{_item.AssetLabel} already has a drawing. Mark it as having no print anyway? Its drawings stay where they are.",
                "Gate Command", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            var data = Data; string gateId = _item.Gate.Id;
            await Task.Run(() => data.SetAssetNoPrint(gateId, noPrint));
            _shell.Notify(noPrint ? $"{_item.AssetLabel} is marked as having no print." : $"{_item.AssetLabel} is listed as needing a print again.", Level.Good);
            await _shell.ReloadAsync();
        }
        catch (Exception error) { MessageBox.Show(OwnerWindow, "The print setting was not saved: " + error.Message, "Gate Command"); }
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = MoreButton, Placement = PlacementMode.Bottom };
        void Add(string header, bool enabled, Action action)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        Add("Report Print Problem…", Editable, () => _shell.ReportPrint(_item));
        Add("Identification Photo…", true, () => Photo_Click(this, new RoutedEventArgs()));
        Add("Edit Unit in Plant Setup…", Editable, () => _shell.OpenSetup(_item.Id));
        if (_item.Gate.NoPrint) Add("Asset Needs a Print", Editable, () => _ = SetNoPrintAsync(false));
        else Add("Asset Has No Print", Editable, () => _ = SetNoPrintAsync(true));
        Add("Publish & Print QR…", Editable, () => _shell.OpenPublishing(_item.Id));
        var link = _shell.Health?.For(_item.Id)?.FolderLink;
        Add("Open QR Folder in Browser", !string.IsNullOrWhiteSpace(link), () => Ui.Open(OwnerWindow, link!));
        Add("Show Asset Folder in File Explorer", !_shell.Library.IsOffline, () => Ui.OpenFolder(OwnerWindow, Data.Resolve(Data.GateRoot(_item.Gate))));
        menu.Items.Add(new Separator());
        foreach (var sibling in (_snapshot?.UnitsOf(_item.Gate.Id) ?? Array.Empty<UnitItem>()).Where(s => s.Id != _item.Id))
            Add("Go to " + sibling.Unit.UnitDisplay, true, () => _shell.OpenUnit(sibling.Id));
        menu.IsOpen = true;
    }
}
