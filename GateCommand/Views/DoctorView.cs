namespace GateCommand.Views;

/// <summary>Shows the Library Doctor's read-only findings and sends each one to the place it is fixed.</summary>
internal sealed class DoctorView : PageBase
{
    private CancellationTokenSource? _running;
    private string _progress = "";
    private string _category = "";
    private bool _showTips = true;

    public DoctorView(IShell shell) : base(shell, "Library Doctor",
        "A read-only check of the shared library. Nothing is changed: each finding opens the place where it is fixed.")
    {
        Actions.Children.Add(Ui.Btn("Run check now", "PrimaryButton", (_, _) => _ = RunAsync(), ""));
    }

    public override bool CanLeave() { _running?.Cancel(); return true; }

    private async Task RunAsync()
    {
        if (_running is not null || Shell.Library.Current is not { } snapshot) return;
        if (Shell.Health is not { } health) { Shell.Notify("The library is still being read. Try again in a moment.", Level.Info); return; }
        var source = new CancellationTokenSource(); _running = source;
        var data = Shell.Library.Data;
        var progress = new Progress<string>(text => { _progress = text; Refresh(); });
        try
        {
            var report = await Task.Run(() => LibraryDoctor.Run(data, snapshot, health, progress, source.Token), source.Token);
            report.Save();
            Shell.Notify(report.Problems + report.Warnings == 0 ? "No problems or warnings found." : $"{report.Problems} problems and {report.Warnings} warnings found.", report.Problems > 0 ? Level.Bad : Level.Good);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Shell.Notify("The check stopped: " + error.Message, Level.Warn); }
        finally { _running = null; _progress = ""; Refresh(); }
    }

    protected override void Build(LibrarySnapshot snapshot)
    {
        FilterBar.Children.Clear();
        if (_running is not null)
        {
            var panel = new StackPanel { Margin = new Thickness(6) };
            panel.Children.Add(Ui.Text("Checking the library…", "GcH3"));
            panel.Children.Add(Ui.Text(_progress, "GcMuted", new Thickness(0, 4, 0, 10)));
            panel.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 4 });
            Body.Children.Add(Ui.Card(panel));
            return;
        }
        var report = DoctorReport.LoadLast();
        if (report is null)
        {
            Body.Children.Add(Ui.Card(Ui.Empty("", "Not checked yet", "Run the check to find units without drawings, PDFs without DWGs, missing photos and files, publishing failures, unlinked MaintainX assets and duplicated prints.")));
            return;
        }
        SubtitleBlock.Text = $"Checked {report.UnitsChecked} units and {report.FilesChecked} files {TimeText.Ago(report.RunUtc)}. Read-only: nothing was changed.";

        var summary = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Columns = 3, Margin = new Thickness(0, 0, -14, 18) };
        summary.Children.Add(Tiles.Kpi(Ui.LevelGlyph(Level.Bad), report.Problems.ToString(), "Problems", "Things that stop someone finding or trusting a file.", report.Problems > 0 ? Level.Bad : Level.Good, () => { _category = ""; Refresh(); }));
        summary.Children.Add(Tiles.Kpi(Ui.LevelGlyph(Level.Warn), report.Warnings.ToString(), "Warnings", "Missing pieces worth fixing soon.", report.Warnings > 0 ? Level.Warn : Level.Good, () => { _category = ""; Refresh(); }));
        summary.Children.Add(Tiles.Kpi(Ui.LevelGlyph(Level.Info), report.Tips.ToString(), "Tips", "Clean-ups that make the library easier to keep current.", Level.Info, () => { _showTips = !_showTips; Refresh(); }));
        Body.Children.Add(summary);

        var chips = new WrapPanel();
        chips.Children.Add(FilterChip($"All ({report.Findings.Count})", _category.Length == 0, () => { _category = ""; Refresh(); }, "doctor"));
        foreach (var group in report.Findings.GroupBy(f => f.Category).OrderBy(g => g.Key))
        {
            string name = group.Key;
            chips.Children.Add(FilterChip($"{name} ({group.Count()})", _category == name, () => { _category = name; Refresh(); }, "doctor"));
        }
        var tips = new CheckBox { Content = "Show tips", IsChecked = _showTips, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 6) };
        tips.Checked += (_, _) => { _showTips = true; Refresh(); };
        tips.Unchecked += (_, _) => { _showTips = false; Refresh(); };
        chips.Children.Add(tips);
        FilterBar.Children.Add(chips);

        var shown = report.Findings.Where(f => (_category.Length == 0 || f.Category == _category) && (_showTips || f.Severity != Severity.Tip)).ToList();
        if (shown.Count == 0) { Body.Children.Add(Ui.Card(Ui.Empty("", "Nothing to show", report.Findings.Count == 0 ? "The library looks healthy." : "No findings match this filter."))); return; }
        var list = new StackPanel();
        foreach (var finding in shown.Take(500)) list.Children.Add(FindingRow(finding, snapshot));
        Body.Children.Add(Ui.Card(list));
    }

    private UIElement FindingRow(Finding finding, LibrarySnapshot snapshot)
    {
        var level = Ui.SeverityLevel(finding.Severity);
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(7), Background = Ui.LevelSoft(level), VerticalAlignment = VerticalAlignment.Top };
        icon.Child = Ui.Icon(Ui.LevelGlyph(level), 13, Ui.LevelBrush(level));
        grid.Children.Add(icon);
        var text = new StackPanel { Margin = new Thickness(6, 0, 12, 0) };
        text.Children.Add(Ui.Text(finding.Title, "GcH3"));
        text.Children.Add(Ui.Text(finding.Detail, "GcMuted", new Thickness(0, 2, 0, 0)));
        text.Children.Add(Ui.Text(finding.Category + " · " + finding.SeverityLabel, "GcCaption", new Thickness(0, 3, 0, 0)));
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        if (finding.Action != FixAction.None)
        {
            var fix = Ui.Btn(finding.ActionLabel, "GcGhost", (_, _) => Fix(Shell, finding), "");
            fix.VerticalAlignment = VerticalAlignment.Center;
            fix.IsEnabled = finding.UnitId is null || snapshot.Find(finding.UnitId) is not null;
            Grid.SetColumn(fix, 2); grid.Children.Add(fix);
        }
        return new Border { Child = grid, BorderBrush = Ui.Res("Line"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(4, 8, 4, 8) };
    }

    internal static void Fix(IShell shell, Finding finding)
    {
        var unit = shell.Library.Current?.Find(finding.UnitId);
        switch (finding.Action)
        {
            case FixAction.OpenUnit when unit is not null: shell.OpenUnit(unit.Id); break;
            case FixAction.OpenUnitDrawings when unit is not null: shell.OpenUnit(unit.Id, "drawing"); break;
            case FixAction.OpenUnitParts when unit is not null: shell.OpenUnit(unit.Id, "parts"); break;
            case FixAction.LinkMaintainX when unit is not null: shell.OpenMaintainX(unit); break;
            case FixAction.OpenPublishing: shell.OpenPublishing(unit?.Id); break;
            case FixAction.OpenSetup: shell.OpenSetup(unit?.Id); break;
            default: if (unit is not null) shell.OpenUnit(unit.Id); else shell.Navigate("doctor"); break;
        }
    }
}
