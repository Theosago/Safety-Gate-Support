using Microsoft.Win32;

namespace GateCommand.Views;

/// <summary>Every manual and document in the library, plus help topics and common problems.</summary>
internal sealed class DocumentsView : PageBase
{
    private string _text = "";

    public DocumentsView(IShell shell) : base(shell, "Manuals & Files", "Manuals, vendor documents, help topics and common problems shared across the plant.")
    {
        var search = SearchField("Title, manufacturer or model", text => { _text = text; Refresh(); });
        Actions.Children.Add(Labeled("Filter", search));
        Actions.Children.Add(Ui.Btn("Software & Configuration…", "GcGhost", (_, _) =>
        {
            if (!Shell.RequireEditable("the software library")) return;
            new SafetyGateSupport.SupportLibraryWindow(Shell.Library.Primary) { Owner = Shell.Owner }.ShowDialog();
        }, ""));
        var import = Ui.Btn("Import Documents…", "PrimaryButton", (_, _) => _ = ImportAsync(), "");
        import.Margin = new Thickness(8, 0, 0, 0);
        Actions.Children.Add(import);
    }

    protected override void Build(LibrarySnapshot snapshot)
    {
        var terms = SearchIndex.Words(_text);
        bool Matches(params string?[] fields)
        {
            if (terms.Length == 0) return true;
            var words = SearchIndex.Words(string.Join(' ', fields));
            return terms.All(t => words.Any(w => SearchIndex.Match(t, w) > 0));
        }
        var manuals = snapshot.Manuals.Where(m => Matches(m.Title, m.Manufacturer, m.Model, m.Keywords)).OrderBy(m => m.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
        var usage = snapshot.Items.SelectMany(i => snapshot.ManualsFor(i.Unit).Select(m => m.Id)).GroupBy(id => id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        Body.Children.Add(Section($"Manuals ({manuals.Count})", new Thickness(0, 0, 0, 12)));
        if (manuals.Count == 0) Body.Children.Add(Ui.Card(Ui.Empty("", "No manuals", snapshot.Manuals.Count == 0 ? "Import PDF or Word documents to start the library." : "No manual matches this filter.")));
        else
        {
            var list = new StackPanel();
            foreach (var manual in manuals)
            {
                string path = string.IsNullOrWhiteSpace(manual.FilePath) ? "" : Shell.Library.Data.Resolve(manual.FilePath);
                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.Children.Add(Ui.Icon(Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase) ? "" : "", 18, Ui.Res("AccentBrush")));
                var text = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
                text.Children.Add(Ui.Text(manual.Title, "GcH3"));
                text.Children.Add(Ui.Text(UnitItem.Join(" · ", manual.Manufacturer, manual.Model, Path.GetFileName(path)), "GcCaption"));
                Grid.SetColumn(text, 1); grid.Children.Add(text);
                int count = usage.GetValueOrDefault(manual.Id);
                var used = Ui.Text(count == 0 ? "Not assigned" : count == 1 ? "1 unit" : $"{count} units", "GcMuted"); used.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(used, 2); grid.Children.Add(used);
                var row = Tiles.Row(grid, () => { if (path.Length > 0) Ui.Open(Shell.Owner, path); }, path);
                list.Children.Add(row);
            }
            Body.Children.Add(Ui.Card(list));
        }

        var help = snapshot.Help.Where(h => h.Visible && Matches(h.Title, h.Keywords, h.Section, h.Body)).OrderBy(h => h.Section).ThenBy(h => h.SortOrder).ToList();
        if (help.Count == 0) return;
        foreach (var section in help.GroupBy(h => h.Section))
        {
            Body.Children.Add(Section(section.Key));
            var wrap = new WrapPanel();
            foreach (var item in section)
            {
                var stack = new StackPanel { Margin = new Thickness(16, 14, 16, 14) };
                stack.Children.Add(Ui.Text(item.Title, "GcH3"));
                var body = Ui.Text(item.Body, "GcMuted", new Thickness(0, 4, 0, 0)); body.MaxHeight = 58; body.TextTrimming = TextTrimming.WordEllipsis;
                stack.Children.Add(body);
                var button = new Button { Content = stack, Width = 300, Margin = new Thickness(0, 0, 14, 14), VerticalContentAlignment = VerticalAlignment.Top };
                button.SetResourceReference(StyleProperty, "GcCardButton");
                var topic = item;
                button.Click += (_, _) =>
                {
                    try { new SafetyGateSupport.HelpWindow(topic, Shell.Library.Data) { Owner = Shell.Owner }.ShowDialog(); }
                    catch (Exception error) { Shell.Notify("The topic could not open: " + error.Message, Level.Warn); }
                };
                wrap.Children.Add(button);
            }
            Body.Children.Add(wrap);
        }
    }

    private async Task ImportAsync()
    {
        if (!Shell.RequireEditable("importing documents")) return;
        var dialog = new OpenFileDialog { Title = "Import manuals and documents", Filter = "Documents (*.pdf;*.doc;*.docx)|*.pdf;*.doc;*.docx|All files|*.*", Multiselect = true };
        if (dialog.ShowDialog(Shell.Owner) != true) return;
        try
        {
            var data = Shell.Library.Primary; var files = dialog.FileNames;
            var result = await Task.Run(() => SupportLibraryService.ImportDocuments(data, files));
            string message = $"{result.Added} added, {result.Existing} already in the library.";
            if (result.Errors.Count > 0) MessageBox.Show(Shell.Owner, message + "\n\n" + string.Join("\n", result.Errors), "Import documents", MessageBoxButton.OK, MessageBoxImage.Warning);
            else Shell.Notify(message + " Assign them from each unit's Manuals & files tab.", Level.Good);
            await Shell.ReloadAsync();
        }
        catch (Exception error) { MessageBox.Show(Shell.Owner, "Documents were not imported: " + error.Message, "Gate Command"); }
    }
}
