using System.Windows.Controls.Primitives;

namespace GateCommand.Views;

/// <summary>The plant at a glance: what needs attention, recent units and recent changes.</summary>
internal sealed class HomeView : PageBase
{
    public HomeView(IShell shell) : base(shell, TimeText.Greeting(), "")
    {
        Actions.Children.Add(Ui.Btn("Browse All Units", "PrimaryButton", (_, _) => Shell.Navigate("units"), ""));
    }

    protected override void Build(LibrarySnapshot snapshot)
    {
        var health = Shell.Health;
        string user = Environment.UserName;
        SubtitleBlock.Text = $"{snapshot.Items.Count} units on {snapshot.AssetCount} assets in {snapshot.Areas.Count} areas" +
            (Shell.Library.IsOffline ? " · offline copy" : $" · read {TimeText.Ago(snapshot.LoadedUtc)}") + $" · signed in as {user}";

        // ===== Figures =====
        var figures = Tiles.Responsive(200, 5);
        int withoutDrawing = health?.Units.Values.Count(h => h.MissingDrawing) ?? -1;
        int reported = Shell.PrintRequests?.Requests.Count(r => !r.Resolved) ?? 0;
        figures.Children.Add(Tiles.Kpi("\uE70F", reported.ToString(), "Prints to Update",
            reported == 0 ? "No prints are reported as not matching the equipment." : "Reported from phones and PCs as not matching the equipment.",
            reported > 0 ? Level.Warn : Level.Good, () => Shell.Navigate("prints")));
        figures.Children.Add(withoutDrawing < 0
            ? Tiles.Kpi("", "…", "Electrical Drawings", "Checking drawing folders…", Level.Unknown, () => Shell.Navigate("units"))
            : Tiles.Kpi("", withoutDrawing.ToString(), withoutDrawing == 1 ? "Unit Without a Drawing" : "Units Without a Drawing",
                withoutDrawing == 0 ? "Every unit that needs an electrical print has one." : "Click to see which units still need a PDF + DWG pair.",
                withoutDrawing == 0 ? Level.Good : Level.Warn, () => Shell.Navigate("units", "status:nodrawing")));

        if (health is null || !health.PublishingConfigured)
            figures.Children.Add(Tiles.Kpi("", "—", "QR Labels", health is null ? "Checking publishing…" : "Publish unit guides to Google Drive for operators' phones.", Level.Unknown, () => Shell.OpenPublishing()));
        else
        {
            int published = health.Units.Values.Count(h => h.PublishLevel == Level.Good);
            int failed = health.Units.Values.Count(h => h.PublishLevel == Level.Bad);
            figures.Children.Add(Tiles.Kpi("", $"{published}/{health.Units.Count}", "QR Guides Published",
                failed > 0 ? $"{failed} failed to publish. Open publishing to retry." : "Drawings publish automatically after uploads.",
                failed > 0 ? Level.Bad : published == health.Units.Count ? Level.Good : Level.Info, () => Shell.Navigate("units", "status:unpublished")));
        }

        var orders = Shell.WorkOrders;
        if (!WorkOrderService.HasKey || orders.LoadedUtc is null)
            figures.Children.Add(Tiles.Kpi("", "—", "Work Orders", WorkOrderService.HasKey ? (orders.Busy ? "Loading from MaintainX…" : "Link units to MaintainX assets to see open work.") : "Connect MaintainX to see open work for each unit.", Level.Unknown, () => Shell.Navigate("workorders")));
        else
            figures.Children.Add(Tiles.Kpi("", orders.OpenCount.ToString(), "Open Work Orders",
                orders.OverdueCount > 0 ? $"{orders.OverdueCount} overdue across {orders.LinkedUnits} linked units." : $"Across {orders.LinkedUnits} linked units. None overdue.",
                orders.OverdueCount > 0 ? Level.Bad : Level.Info, () => Shell.Navigate("workorders")));

        var report = DoctorReport.LoadLast();
        figures.Children.Add(report is null
            ? Tiles.Kpi("", "—", "Library Doctor", "Run a read-only check for missing files and broken links.", Level.Unknown, () => Shell.Navigate("doctor"))
            : Tiles.Kpi("", (report.Problems + report.Warnings).ToString(), report.Problems + report.Warnings == 1 ? "Library Issue" : "Library Issues",
                report.Problems + report.Warnings == 0 ? $"All clear · checked {TimeText.Ago(report.RunUtc)}" : $"{Plural(report.Problems, "problem")}, {Plural(report.Warnings, "warning")}, {Plural(report.Tips, "tip")} · {TimeText.Ago(report.RunUtc)}",
                report.Problems > 0 ? Level.Bad : report.Warnings > 0 ? Level.Warn : Level.Good, () => Shell.Navigate("doctor")));
        Body.Children.Add(figures);

        // ===== Two columns =====
        var columns = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star), MinWidth = 300 });
        var left = new StackPanel { Margin = new Thickness(0, 0, 24, 0) };
        var right = new StackPanel();
        Grid.SetColumn(right, 1);
        columns.Children.Add(left); columns.Children.Add(right);
        Body.Children.Add(columns);

        var pinned = Shell.State.PinnedUnitIds.Select(snapshot.Find).Where(i => i is not null).Cast<UnitItem>().ToList();
        var recent = Shell.State.RecentUnitIds.Select(snapshot.Find).Where(i => i is not null && !pinned.Contains(i)).Cast<UnitItem>().Take(8).ToList();
        if (pinned.Count > 0)
        {
            left.Children.Add(Section("Pinned Units"));
            left.Children.Add(UnitWrap(pinned));
        }
        left.Children.Add(Section(pinned.Count > 0 ? "Recently Opened" : "Recently Opened", pinned.Count > 0 ? null : new Thickness(0, 26, 0, 12)));
        if (recent.Count == 0)
            left.Children.Add(Ui.Card(Ui.Empty("", "Units you open appear here", "Press Ctrl+K and type an asset number (for example 1225 10), or browse the photo gallery. Pin the units you look after to keep them at the top.")));
        else left.Children.Add(UnitWrap(recent));

        left.Children.Add(Section("Areas"));
        var areas = new WrapPanel();
        foreach (var area in snapshot.Areas)
        {
            int count = snapshot.Items.Count(i => i.Area.Equals(area, StringComparison.OrdinalIgnoreCase));
            var content = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };
            content.Children.Add(Ui.Text(area, "GcH3"));
            content.Children.Add(Ui.Text(count == 1 ? "1 unit" : $"{count} units", "GcCaption"));
            var button = new Button { Content = content, Margin = new Thickness(0, 0, 12, 12), MinWidth = 150 };
            button.SetResourceReference(StyleProperty, "GcCardButton");
            string name = area;
            button.Click += (_, _) => Shell.Navigate("units", "area:" + name);
            areas.Children.Add(button);
        }
        left.Children.Add(areas);

        // Needs attention.
        right.Children.Add(Section("Needs Attention"));
        var attention = new StackPanel();
        var findings = report?.Findings.Where(f => f.Severity != Severity.Tip).Take(6).ToList() ?? new List<Finding>();
        foreach (var request in Shell.PrintRequests?.Requests.Where(r => !r.Resolved).OrderByDescending(r => r.SubmittedUtc).Take(3) ?? Enumerable.Empty<PrintRequest>())
        {
            var row = new DockPanel();
            var icon = Ui.Icon("\uE70F", 14, Ui.Res("GcWarn"));
            icon.VerticalAlignment = VerticalAlignment.Top; icon.Margin = new Thickness(0, 2, 10, 0);
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            var text = new StackPanel();
            text.Children.Add(Ui.Text((snapshot.Find(request.UnitId)?.Title ?? request.UnitLabel) + ": print needs updating", "GcH3"));
            var detail = Ui.Text(request.Text, "GcCaption"); detail.TextWrapping = TextWrapping.Wrap; detail.TextTrimming = TextTrimming.None; detail.MaxHeight = 34;
            text.Children.Add(detail);
            row.Children.Add(text);
            string unitId = request.UnitId;
            attention.Children.Add(Tiles.Row(row, () => { if (snapshot.Find(unitId) is not null) Shell.OpenUnit(unitId, "drawing"); else Shell.Navigate("prints"); }));
        }
        if (report is null) attention.Children.Add(Ui.Text("The Library Doctor has not run on this PC yet. It runs automatically after the library loads.", "GcMuted"));
        else if (findings.Count == 0) attention.Children.Add(Ui.Chip("Nothing needs attention", Level.Good));
        foreach (var finding in findings)
        {
            var row = new DockPanel();
            var icon = Ui.Icon(Ui.LevelGlyph(Ui.SeverityLevel(finding.Severity)), 14, Ui.LevelBrush(Ui.SeverityLevel(finding.Severity)));
            icon.VerticalAlignment = VerticalAlignment.Top; icon.Margin = new Thickness(0, 2, 10, 0);
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            var text = new StackPanel();
            text.Children.Add(Ui.Text(finding.Title, "GcH3"));
            var detail = Ui.Text(finding.Detail, "GcCaption"); detail.TextWrapping = TextWrapping.Wrap; detail.TextTrimming = TextTrimming.None; detail.MaxHeight = 34;
            text.Children.Add(detail);
            row.Children.Add(text);
            attention.Children.Add(Tiles.Row(row, () => DoctorView.Fix(Shell, finding)));
        }
        if (report is not null && report.Findings.Count > findings.Count)
        {
            var all = Ui.Btn($"See All {report.Findings.Count} Findings", "GcGhost", (_, _) => Shell.Navigate("doctor"), "");
            all.HorizontalAlignment = HorizontalAlignment.Left; all.Margin = new Thickness(-4, 6, 0, 0);
            attention.Children.Add(all);
        }
        right.Children.Add(Ui.Card(attention));

        // Latest activity.
        right.Children.Add(Section("Latest Changes"));
        var activity = new StackPanel();
        right.Children.Add(Ui.Card(activity));
        _ = FillActivityAsync(activity, snapshot);

        // Offline copy.
        right.Children.Add(Section("On This PC"));
        right.Children.Add(Ui.Card(OfflinePanel()));
    }

    private static string Plural(int count, string word) => count == 1 ? $"1 {word}" : $"{count} {word}s";

    private WrapPanel UnitWrap(IEnumerable<UnitItem> items)
    {
        var wrap = new WrapPanel();
        foreach (var item in items)
        {
            string id = item.Id;
            wrap.Children.Add(Tiles.Unit(item, Shell.Health?.For(id), Shell.WorkOrders.ForUnit(id).Count, Shell.State.IsPinned(id), () => Shell.OpenUnit(id), 214, 128, Shell.OpenPrintRequests(id).Count));
        }
        return wrap;
    }

    private async Task FillActivityAsync(StackPanel panel, LibrarySnapshot snapshot)
    {
        var data = Shell.Library.Data;
        var entries = await Task.Run(() => data.LoadRecentAudit(8));
        panel.Children.Clear();
        if (entries.Count == 0) { panel.Children.Add(Ui.Text("No changes recorded yet.", "GcMuted")); return; }
        panel.Children.Add(ActivityView.Timeline(entries, snapshot, showUnit: true, compact: true, open: id => Shell.OpenUnit(id)));
        var all = Ui.Btn("Open Activity", "GcGhost", (_, _) => Shell.Navigate("activity"), "");
        all.HorizontalAlignment = HorizontalAlignment.Left; all.Margin = new Thickness(-4, 4, 0, 0);
        panel.Children.Add(all);
    }

    private UIElement OfflinePanel()
    {
        var panel = new StackPanel();
        var meta = Shell.Library.IsOffline ? Shell.Library.OfflineMeta : Shell.Library.Mirror.ReadMeta();
        panel.Children.Add(Ui.Text("Offline Copy", "GcH3"));
        panel.Children.Add(Ui.Text(meta is null
            ? "Not saved yet. Gate Command keeps drawings, photos, notes and parts on this PC after the library loads, so prints still open at the gate without the network."
            : $"{meta.Files} files ({TimeText.Size(meta.Bytes)}) saved {TimeText.Ago(meta.SyncedUtc)}. Used automatically, read-only, when the shared library cannot be reached.", "GcMuted", new Thickness(0, 4, 0, 10)));
        var keep = new CheckBox { Content = "Keep an offline copy on this PC", IsChecked = Shell.State.OfflineCopy, Margin = new Thickness(0, 0, 0, 6) };
        keep.Checked += (_, _) => { Shell.State.OfflineCopy = true; Shell.State.Save(); };
        keep.Unchecked += (_, _) => { Shell.State.OfflineCopy = false; Shell.State.Save(); };
        var manuals = new CheckBox { Content = "Include manuals (up to 600 MB)", IsChecked = Shell.State.OfflineManuals };
        manuals.Checked += (_, _) => { Shell.State.OfflineManuals = true; Shell.State.Save(); };
        manuals.Unchecked += (_, _) => { Shell.State.OfflineManuals = false; Shell.State.Save(); };
        panel.Children.Add(keep); panel.Children.Add(manuals);
        return panel;
    }
}
