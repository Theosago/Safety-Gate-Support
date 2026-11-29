using System.Globalization;

namespace GateCommand.Views;

/// <summary>Who changed what in the shared library, newest first.</summary>
internal sealed class ActivityView : PageBase
{
    private List<AuditEntry>? _entries;
    private string _text;
    private string _who = "";

    public ActivityView(IShell shell, string? filter) : base(shell, "Activity", "Every recorded change to the shared library: uploads, links, photos, parts and setup.")
    {
        _text = filter ?? "";
        var search = SearchField("Filter by action, file, person or PC", text => { _text = text; Refresh(); });
        search.Text = _text;
        Actions.Children.Add(Labeled("Filter", search));
    }

    public override void Refresh()
    {
        if (_entries is null && Shell.Library.Current is not null) { _ = LoadAsync(); return; }
        base.Refresh();
    }

    private async Task LoadAsync()
    {
        Body.Children.Clear();
        Body.Children.Add(Ui.Text("Reading the activity log…", "GcMuted"));
        var data = Shell.Library.Data;
        _entries = await Task.Run(() => data.LoadRecentAudit(2000));
        base.Refresh();
    }

    protected override void Build(LibrarySnapshot snapshot)
    {
        var entries = _entries ?? new List<AuditEntry>();
        FilterBar.Children.Clear();
        var people = new WrapPanel();
        people.Children.Add(FilterChip("Everyone", _who.Length == 0, () => { _who = ""; Refresh(); }, "who"));
        foreach (var user in entries.GroupBy(e => e.User, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Take(8))
        {
            string name = user.Key;
            people.Children.Add(FilterChip($"{name} ({user.Count()})", _who.Equals(name, StringComparison.OrdinalIgnoreCase), () => { _who = name; Refresh(); }, "who"));
        }
        FilterBar.Children.Add(people);

        IEnumerable<AuditEntry> shown = entries;
        if (_who.Length > 0) shown = shown.Where(e => e.User.Equals(_who, StringComparison.OrdinalIgnoreCase));
        var terms = SearchIndex.Words(_text);
        if (terms.Length > 0)
            shown = shown.Where(e =>
            {
                var unit = snapshot.Find(e.UnitId);
                var words = SearchIndex.Words(string.Join(' ', e.Action, e.Details, e.User, e.Machine, unit?.Title));
                return terms.All(t => words.Any(w => SearchIndex.Match(t, w) > 0));
            });
        var list = shown.Take(400).ToList();
        if (list.Count == 0) { Body.Children.Add(Ui.Card(Ui.Empty("", "Nothing recorded", "No changes match this filter."))); return; }
        Body.Children.Add(Ui.Card(Timeline(list, snapshot, showUnit: true, open: id => Shell.OpenUnit(id))));
    }

    /// <summary>A vertical timeline of audit entries, grouped by day.</summary>
    internal static UIElement Timeline(IReadOnlyList<AuditEntry> entries, LibrarySnapshot? snapshot, bool showUnit, bool compact = false, Action<string>? open = null)
    {
        var panel = new StackPanel();
        DateTime? day = null;
        foreach (var entry in entries)
        {
            var local = entry.TimestampUtc.ToLocalTime();
            if (!compact && day != local.Date)
            {
                day = local.Date;
                string label = day == DateTime.Today ? "Today" : day == DateTime.Today.AddDays(-1) ? "Yesterday" : local.ToString("dddd, MMMM d, yyyy", CultureInfo.CurrentCulture);
                panel.Children.Add(Ui.Text(label.ToUpperInvariant(), "GcOverline", new Thickness(0, panel.Children.Count == 0 ? 0 : 14, 0, 6)));
            }
            var grid = new Grid { Margin = new Thickness(0, 0, 0, compact ? 8 : 10) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(compact ? 70 : 76) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var time = Ui.Text(compact ? TimeText.Ago(entry.TimestampUtc) : local.ToString("t", CultureInfo.CurrentCulture), "GcCaption");
            time.ToolTip = local.ToString("F", CultureInfo.CurrentCulture);
            grid.Children.Add(time);
            var dot = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = Ui.Res(ActionLevelBrush(entry.Action)), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 5, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
            Grid.SetColumn(dot, 1); grid.Children.Add(dot);
            var text = new StackPanel();
            text.Children.Add(Ui.Text(entry.Action, "GcH3"));
            var unit = snapshot?.Find(entry.UnitId);
            string where = showUnit && unit is not null ? unit.Title : showUnit && entry.GateId.Length > 0 ? snapshot?.Gates.FirstOrDefault(g => g.Id == entry.GateId)?.AssetDisplay ?? "" : "";
            string details = UnitItem.Join(" · ", where, entry.Details);
            if (details.Length > 0)
            {
                var block = Ui.Text(details, "GcMuted");
                if (compact) { block.TextWrapping = TextWrapping.NoWrap; block.TextTrimming = TextTrimming.CharacterEllipsis; block.FontSize = 12; }
                text.Children.Add(block);
            }
            text.Children.Add(Ui.Text($"{entry.User} on {entry.Machine}", "GcCaption"));
            Grid.SetColumn(text, 2); grid.Children.Add(text);
            if (open is not null && unit is not null) { string id = unit.Id; panel.Children.Add(Tiles.Row(grid, () => open(id), "Open " + unit.Title)); }
            else panel.Children.Add(grid);
        }
        return panel;
    }

    private static string ActionLevelBrush(string action) =>
        action.Contains("delet", StringComparison.OrdinalIgnoreCase) || action.Contains("remov", StringComparison.OrdinalIgnoreCase) ? "GcBad"
        : action.Contains("upload", StringComparison.OrdinalIgnoreCase) || action.Contains("drawing", StringComparison.OrdinalIgnoreCase) || action.Contains("replac", StringComparison.OrdinalIgnoreCase) ? "AccentBrush"
        : action.Contains("migrat", StringComparison.OrdinalIgnoreCase) ? "GcWarn" : "InkSubtle";
}
