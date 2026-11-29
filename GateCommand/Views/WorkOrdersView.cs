namespace GateCommand.Views;

/// <summary>Plant-wide, read-only MaintainX work orders for every linked unit.</summary>
internal sealed class WorkOrdersView : PageBase
{
    private string _filter = "all";

    public WorkOrdersView(IShell shell) : base(shell, "Work orders",
        "Open, in-progress and on-hold MaintainX work orders for linked units. Read-only: create, assign and complete them in MaintainX.")
    {
        var refresh = Ui.Btn("Refresh", "GcGhost", async (_, _) => { if (Shell.Owner is ShellWindow window) await window.LoadWorkOrdersAsync(); }, "");
        Actions.Children.Add(refresh);
    }

    public override void Refresh()
    {
        base.Refresh();
        if (Shell.Library.Current is not null && !Shell.Library.IsOffline && WorkOrderService.HasKey && Shell.WorkOrders.LoadedUtc is null && !Shell.WorkOrders.Busy && Shell.Owner is ShellWindow window)
            _ = window.LoadWorkOrdersAsync();
    }

    protected override void Build(LibrarySnapshot snapshot)
    {
        var service = Shell.WorkOrders;
        var health = Shell.Health;
        FilterBar.Children.Clear();
        if (Shell.Library.IsOffline)
        {
            Body.Children.Add(Ui.Card(Ui.Empty("", "Not available offline", "MaintainX work orders are read live. Reconnect to the shared library and network.")));
            return;
        }
        if (!WorkOrderService.HasKey)
        {
            var panel = new StackPanel { Margin = new Thickness(6) };
            panel.Children.Add(Ui.Text("Connect MaintainX", "GcH2"));
            panel.Children.Add(Ui.Text("Gate Command reads work orders with a plant-approved MaintainX API key that can view assets and work orders. The key is stored only for your Windows account on this PC.", "GcMuted", new Thickness(0, 6, 0, 10)));
            panel.Children.Add(Ui.Text("1.  Open a unit and choose Work orders.\n2.  In MaintainX settings, enter the unit's numeric MaintainX asset ID and the API key.\n3.  Choose Connect and load, and confirm the asset name.\n\nOther units can then be linked with just their asset ID; coworkers reuse the links with their own keys.", "GcBody"));
            var first = Shell.State.RecentUnitIds.Select(snapshot.Find).FirstOrDefault(i => i is not null) ?? snapshot.Items.FirstOrDefault();
            if (first is not null)
            {
                var start = Ui.Btn($"Set up with {first.Title}…", "PrimaryButton", (_, _) => Shell.OpenMaintainX(first), "");
                start.HorizontalAlignment = HorizontalAlignment.Left; start.Margin = new Thickness(0, 14, 0, 0);
                panel.Children.Add(start);
            }
            Body.Children.Add(Ui.Card(panel));
            return;
        }
        if (service.Busy && service.LoadedUtc is null) { Body.Children.Add(Ui.Card(Ui.Empty("", "Loading work orders…", "Reading each linked asset from MaintainX."))); return; }

        var linked = health?.Units.Values.Count(h => h.MaintainXAssetId is not null) ?? service.LinkedUnits;
        var orders = service.Orders;
        SubtitleBlock.Text = service.LoadedUtc is { } when
            ? $"{orders.Count} open across {linked} linked units · read {TimeText.Ago(when)}. Read-only: create, assign and complete in MaintainX."
            : "Open, in-progress and on-hold MaintainX work orders for linked units.";

        int overdue = orders.Count(o => o.Overdue), high = orders.Count(o => o.HighPriority);
        var chips = new WrapPanel();
        chips.Children.Add(FilterChip($"All ({orders.Count})", _filter == "all", () => { _filter = "all"; Refresh(); }, "wo"));
        chips.Children.Add(FilterChip($"Overdue ({overdue})", _filter == "overdue", () => { _filter = "overdue"; Refresh(); }, "wo"));
        chips.Children.Add(FilterChip($"High priority ({high})", _filter == "high", () => { _filter = "high"; Refresh(); }, "wo"));
        chips.Children.Add(FilterChip("On hold", _filter == "hold", () => { _filter = "hold"; Refresh(); }, "wo"));
        FilterBar.Children.Add(chips);

        foreach (string error in service.Errors) Body.Children.Add(Ui.Chip(error, Level.Warn));

        IEnumerable<UnitWorkOrder> shown = _filter switch
        {
            "overdue" => orders.Where(o => o.Overdue),
            "high" => orders.Where(o => o.HighPriority),
            "hold" => orders.Where(o => o.Order.Status == "ON_HOLD"),
            _ => orders
        };
        var list = shown.ToList();
        if (list.Count == 0)
            Body.Children.Add(Ui.Card(Ui.Empty("", linked == 0 ? "No units are linked yet" : "Nothing open here", linked == 0 ? "Open a unit, choose Work orders and enter its MaintainX asset ID." : "No work orders match this filter.")));
        else
        {
            var table = new StackPanel();
            table.Children.Add(HeaderRow());
            foreach (var group in list.GroupBy(o => o.Unit.Id))
                foreach (var order in group) table.Children.Add(OrderRow(order));
            Body.Children.Add(Ui.Card(table));
        }

        if (health is not null && linked > 0)
        {
            var unlinked = snapshot.Items.Where(i => health.For(i.Id) is { MaintainXAssetId: null }).ToList();
            if (unlinked.Count > 0)
            {
                Body.Children.Add(Section($"Not linked to MaintainX ({unlinked.Count})"));
                var wrap = new WrapPanel();
                foreach (var item in unlinked.Take(60))
                {
                    var link = Ui.Btn(item.Title, "GcGhost", (_, _) => Shell.OpenMaintainX(item), "");
                    link.Margin = new Thickness(0, 0, 8, 8);
                    wrap.Children.Add(link);
                }
                Body.Children.Add(wrap);
            }
        }
    }

    private static Grid Columns()
    {
        var grid = new Grid();
        foreach (double width in new[] { 200d, 80d, -1d, 110d, 90d, 110d })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width < 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(width) });
        return grid;
    }

    private static UIElement HeaderRow()
    {
        var grid = Columns(); grid.Margin = new Thickness(10, 0, 10, 8);
        string[] names = ["UNIT", "NUMBER", "TITLE", "STATUS", "PRIORITY", "DUE"];
        for (int i = 0; i < names.Length; i++) { var text = Ui.Text(names[i], "GcOverline"); Grid.SetColumn(text, i); grid.Children.Add(text); }
        return grid;
    }

    private UIElement OrderRow(UnitWorkOrder order)
    {
        var grid = Columns();
        void Cell(UIElement element, int column) { Grid.SetColumn(element, column); grid.Children.Add(element); }
        Cell(Ui.Text(order.Unit.Title, "GcH3"), 0);
        Cell(Ui.Text(order.Order.NumberText, "GcMuted"), 1);
        var title = Ui.Text(order.Order.TitleText, "GcBody"); title.TextWrapping = TextWrapping.NoWrap; title.TextTrimming = TextTrimming.CharacterEllipsis; title.Margin = new Thickness(0, 0, 12, 0);
        Cell(title, 2);
        var status = Ui.Chip(order.Order.StatusText, order.Order.Status switch { "IN_PROGRESS" => Level.Info, "ON_HOLD" => Level.Warn, _ => Level.Unknown });
        status.HorizontalAlignment = HorizontalAlignment.Left; status.Margin = new Thickness(0);
        Cell(status, 3);
        var priority = Ui.Text(order.Order.PriorityText, "GcBody"); if (order.HighPriority) { priority.Foreground = Ui.Res("GcBad"); priority.FontWeight = FontWeights.SemiBold; }
        Cell(priority, 4);
        var due = Ui.Text(order.Order.DueText + (order.Overdue ? " · overdue" : ""), "GcBody"); if (order.Overdue) { due.Foreground = Ui.Res("GcBad"); due.FontWeight = FontWeights.SemiBold; }
        Cell(due, 5);
        string id = order.Unit.Id;
        return Tiles.Row(grid, () => Shell.OpenUnit(id), "Open " + order.Unit.Title);
    }
}
