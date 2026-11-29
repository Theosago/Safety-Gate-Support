namespace GateCommand.Views;

/// <summary>The spare-parts catalog with live stockroom quantities, bins and the units that use each part.</summary>
internal sealed class PartsView : PageBase
{
    private string _filter = "used";
    private string _text = "";
    private string? _expanded;
    private bool _scrollToExpanded;

    public PartsView(IShell shell, string? partId) : base(shell, "Parts & Stock", "")
    {
        _expanded = partId;
        _scrollToExpanded = partId is not null;
        if (partId is not null) _filter = "all";
        var plant = new ComboBox { Width = 170, ItemsSource = StockroomPlant.All, DisplayMemberPath = "Name", SelectedItem = StockService.Plant(shell.Library.Primary), ToolTip = "Stockroom used for quantities on this PC" };
        plant.SelectionChanged += (_, _) =>
        {
            if (plant.SelectedItem is not StockroomPlant chosen) return;
            StockService.SetPlant(Shell.Library.Primary, chosen);
            if (Shell.Library.Current is { } snapshot && !Shell.Library.IsOffline) _ = Shell.Stock.RefreshAsync(Shell.Library.Primary, snapshot.Parts);
        };
        var check = Ui.Btn("Check Stock", "GcGhost", (_, _) =>
        {
            if (Shell.Library.Current is { } snapshot && !Shell.Library.IsOffline) _ = Shell.Stock.RefreshAsync(Shell.Library.Primary, snapshot.Parts);
        }, "");
        var search = SearchField("Description, Item ID, bin or manufacturer", text => { _text = text; Refresh(); });
        Actions.Children.Add(Labeled("Filter", search));
        Actions.Children.Add(Labeled("Stockroom", plant));
        Actions.Children.Add(check);
    }

    protected override void Build(LibrarySnapshot snapshot)
    {
        var stock = Shell.Stock;
        SubtitleBlock.Text = (stock.Message.Length > 0 ? stock.Message : "Choose a stockroom to see current quantities.") +
            (Shell.Library.IsOffline ? " Offline copy: quantities are not checked." : "");
        FilterBar.Children.Clear();
        var chips = new WrapPanel();
        int used = snapshot.Parts.Count(p => snapshot.UnitsUsing(p).Count > 0);
        int outOfStock = snapshot.Parts.Count(p => p.AvailableQuantity is <= 0m);
        int unknown = snapshot.Parts.Count(p => p.AvailableQuantity is null);
        int noBin = snapshot.Parts.Count(p => p.LocationValue.Length == 0 && p.InventoryLocation.Length == 0);
        chips.Children.Add(FilterChip($"Used on Units ({used})", _filter == "used", () => Set("used"), "parts"));
        chips.Children.Add(FilterChip($"All Parts ({snapshot.Parts.Count})", _filter == "all", () => Set("all"), "parts"));
        chips.Children.Add(FilterChip($"Out of Stock ({outOfStock})", _filter == "out", () => Set("out"), "parts"));
        chips.Children.Add(FilterChip($"Stock Unknown ({unknown})", _filter == "unknown", () => Set("unknown"), "parts"));
        chips.Children.Add(FilterChip($"No Bin ({noBin})", _filter == "nobin", () => Set("nobin"), "parts"));
        FilterBar.Children.Add(chips);

        IEnumerable<PartRecord> parts = _filter switch
        {
            "used" => snapshot.Parts.Where(p => snapshot.UnitsUsing(p).Count > 0),
            "out" => snapshot.Parts.Where(p => p.AvailableQuantity is <= 0m),
            "unknown" => snapshot.Parts.Where(p => p.AvailableQuantity is null),
            "nobin" => snapshot.Parts.Where(p => p.LocationValue.Length == 0 && p.InventoryLocation.Length == 0),
            _ => snapshot.Parts
        };
        var terms = SearchIndex.Words(_text);
        if (terms.Length > 0)
            parts = parts.Where(p =>
            {
                var words = SearchIndex.Words(string.Join(' ', p.Description, p.PartNumber, p.StockroomDescription, p.Manufacturer, p.Keywords, p.LocationValue, p.InventoryLocation));
                return terms.All(t => words.Any(w => SearchIndex.Match(t, w) > 0));
            });
        var list = parts.OrderBy(p => p.Description, StringComparer.CurrentCultureIgnoreCase).ToList();
        if (list.Count == 0) { Body.Children.Add(Ui.Card(Ui.Empty("", "No parts match", snapshot.Parts.Count == 0 ? "Add parts in Plant setup → Parts, or import them from the stockroom by Item ID." : "Choose another filter."))); return; }

        var table = new StackPanel();
        FrameworkElement? target = null;
        foreach (var part in list)
        {
            var row = Row(part, snapshot);
            table.Children.Add(row);
            if (part.Id == _expanded) { var detail = Detail(part, snapshot); table.Children.Add(detail); target = row; }
        }
        Body.Children.Add(Ui.Card(table));
        if (_scrollToExpanded && target is not null) { _scrollToExpanded = false; Dispatcher.InvokeAsync(() => target.BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded); }
    }

    private void Set(string filter) { _filter = filter; Refresh(); }

    private FrameworkElement Row(PartRecord part, LibrarySnapshot snapshot)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
        var text = new StackPanel();
        text.Children.Add(Ui.Text(string.IsNullOrWhiteSpace(part.Description) ? part.PartNumber : part.Description, "GcH3"));
        text.Children.Add(Ui.Text(UnitItem.Join(" · ", string.IsNullOrWhiteSpace(part.PartNumber) ? "" : "Item " + part.PartNumber, part.Manufacturer), "GcCaption"));
        grid.Children.Add(text);
        var bin = Ui.Text(part.InventoryLocationLabel + part.InventoryLocationDisplay, "GcBody"); bin.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(bin, 1); grid.Children.Add(bin);
        int units = snapshot.UnitsUsing(part).Count;
        var usage = Ui.Text(units == 0 ? "Not used" : units == 1 ? "1 unit" : $"{units} units", "GcMuted"); usage.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(usage, 2); grid.Children.Add(usage);
        var (label, level) = part.AvailableQuantity switch
        {
            null => ("Unknown", Level.Unknown),
            <= 0m => ("Out of stock", Level.Bad),
            { } n => ($"{PartRecord.FormatQuantity(n)} available", Level.Good)
        };
        var chip = Ui.Chip(label, level); chip.Margin = new Thickness(0); chip.HorizontalAlignment = HorizontalAlignment.Left; chip.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(chip, 3); grid.Children.Add(chip);
        string id = part.Id;
        return Tiles.Row(grid, () => { _expanded = _expanded == id ? null : id; Refresh(); });
    }

    private UIElement Detail(PartRecord part, LibrarySnapshot snapshot)
    {
        var panel = new StackPanel { Margin = new Thickness(10, 2, 10, 12) };
        var border = new Border { Background = Ui.Res("SurfaceAlt"), CornerRadius = new CornerRadius(8), Padding = new Thickness(14), Child = panel, Margin = new Thickness(0, 0, 0, 8) };
        if (!string.IsNullOrWhiteSpace(part.StockroomDescription)) panel.Children.Add(Ui.Text(part.StockroomDescription, "GcBody", new Thickness(0, 0, 0, 6)));
        if (!string.IsNullOrWhiteSpace(part.NotesDisplay)) panel.Children.Add(Ui.Text(part.NotesDisplay.Trim(), "GcMuted", new Thickness(0, 0, 0, 6)));
        var units = snapshot.UnitsUsing(part);
        panel.Children.Add(Ui.Text(units.Count == 0 ? "No unit uses this part yet. Choose it from a unit's Spare parts tab." : "Used On", "GcOverline"));
        var wrap = new WrapPanel();
        foreach (var unit in units)
        {
            string id = unit.Id;
            var button = Ui.Btn(unit.Title, "GcGhost", (_, _) => Shell.OpenUnit(id, "parts"), "");
            button.Margin = new Thickness(0, 0, 6, 6);
            wrap.Children.Add(button);
        }
        panel.Children.Add(wrap);
        if (!string.IsNullOrWhiteSpace(part.DocumentPath))
        {
            string path = Shell.Library.Data.Resolve(part.DocumentPath);
            var doc = Ui.Btn("Open Part Document", "GcGhost", (_, _) => Ui.Open(Shell.Owner, path), "");
            doc.HorizontalAlignment = HorizontalAlignment.Left;
            panel.Children.Add(doc);
        }
        return border;
    }
}
