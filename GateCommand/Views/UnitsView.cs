namespace GateCommand.Views;

/// <summary>Photo gallery of every unit, filterable by area, status and text.</summary>
internal sealed class UnitsView : PageBase
{
    private string _area = "";
    private string _status = "all";
    private string _text = "";
    private readonly WrapPanel _areaChips = new();
    private readonly WrapPanel _statusChips = new();

    public UnitsView(IShell shell, string? argument) : base(shell, "Units", "")
    {
        if (argument?.StartsWith("area:", StringComparison.Ordinal) == true) _area = argument[5..];
        else if (argument?.StartsWith("status:", StringComparison.Ordinal) == true) _status = argument[7..];
        else if (!string.IsNullOrWhiteSpace(shell.State.LastArea)) _area = shell.State.LastArea;
        var search = SearchField("Filter by asset, unit, location or model", text => { _text = text; Refresh(); });
        Actions.Children.Add(Labeled("Filter", search));
        var add = Ui.Btn("Add Asset…", "PrimaryButton", (_, _) => (Shell as ShellWindow)?.AddAsset(_area), "\uE710");
        add.IsEnabled = shell.Library.CanEdit;
        Actions.Children.Add(add);
        FilterBar.Children.Add(_areaChips);
        FilterBar.Children.Add(_statusChips);
    }

    protected override void Build(LibrarySnapshot snapshot)
    {
        BuildChips(snapshot);
        var health = Shell.Health;
        var terms = SearchIndex.Words(_text);
        IEnumerable<UnitItem> items = snapshot.Items;
        if (_area.Length > 0) items = items.Where(i => i.Area.Equals(_area, StringComparison.OrdinalIgnoreCase));
        items = _status switch
        {
            "nodrawing" => items.Where(i => health?.For(i.Id) is { MissingDrawing: true }),
            "unpublished" => items.Where(i => health?.For(i.Id) is { PublishLevel: Level.Warn or Level.Bad }),
            "orders" => items.Where(i => Shell.WorkOrders.ForUnit(i.Id).Count > 0),
            "pinned" => items.Where(i => Shell.State.IsPinned(i.Id)),
            "prints" => items.Where(i => Shell.OpenPrintRequests(i.Id).Count > 0),
            "nophoto" => items.Where(i => i.PhotoPath.Length == 0),
            _ => items
        };
        if (terms.Length > 0)
            items = items.Where(i =>
            {
                var words = SearchIndex.Words(string.Join(' ', i.Title, i.Area, i.Gate.Location, i.Gate.Manufacturer, i.Gate.Model, i.Gate.Keywords, i.Unit.DisplayName));
                return terms.All(t => words.Any(w => SearchIndex.Match(t, w) > 0));
            });
        var list = items.ToList();
        SubtitleBlock.Text = list.Count == snapshot.Items.Count
            ? $"{snapshot.Items.Count} units on {snapshot.AssetCount} assets. Click a photo to open the unit."
            : $"Showing {list.Count} of {snapshot.Items.Count} units.";

        if (list.Count == 0)
        {
            Body.Children.Add(Ui.Card(Ui.Empty("", "No units match", "Clear the filter or choose another area.")));
            return;
        }
        foreach (var group in list.GroupBy(i => i.Area))
        {
            if (_area.Length == 0) Body.Children.Add(Section(group.Key, Body.Children.Count == 0 ? new Thickness(0, 0, 0, 12) : null));
            var wrap = new WrapPanel();
            foreach (var item in group)
            {
                string id = item.Id;
                wrap.Children.Add(Tiles.Unit(item, health?.For(id), Shell.WorkOrders.ForUnit(id).Count, Shell.State.IsPinned(id), () => Shell.OpenUnit(id), printReports: Shell.OpenPrintRequests(id).Count));
            }
            Body.Children.Add(wrap);
        }
    }

    private void BuildChips(LibrarySnapshot snapshot)
    {
        _areaChips.Children.Clear(); _statusChips.Children.Clear();
        _areaChips.Children.Add(FilterChip("All Areas", _area.Length == 0, () => SetArea(""), "areas"));
        foreach (var area in snapshot.Areas)
        {
            string name = area;
            _areaChips.Children.Add(FilterChip(area, area.Equals(_area, StringComparison.OrdinalIgnoreCase), () => SetArea(name), "areas"));
        }
        foreach (var (key, label) in new[] { ("all", "All Units"), ("nodrawing", "Needs a Drawing"), ("unpublished", "QR Not Published"), ("orders", "Open Work Orders"), ("prints", "Print Reported"), ("pinned", "Pinned"), ("nophoto", "No Photo") })
        {
            string value = key;
            _statusChips.Children.Add(FilterChip(label, _status == key, () => { _status = value; Refresh(); }, "status"));
        }
    }

    private void SetArea(string area)
    {
        _area = area;
        Shell.State.LastArea = area; Shell.State.Save();
        Refresh();
    }
}
