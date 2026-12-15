using System.IO;
using Microsoft.Win32;
using SafetyGateSupport;

namespace GateCommand.Views;

/// <summary>
/// The one way to add files to a unit. Drop or browse any mix of files: each row says what the file
/// was recognised as and whether it replaces a current file, problems show on the row before saving,
/// and one button saves everything with progress.
/// </summary>
internal sealed class AddFilesPanel : DockPanel
{
    private readonly IShell _shell;
    private readonly UnitItem _item;
    private readonly DataService _data;
    private readonly Window _owner;
    private readonly IReadOnlyList<UnitItem> _siblings;
    private readonly List<IntakeItem> _items = new();
    private readonly Dictionary<IntakeKind, IReadOnlyList<IntakeCandidate>> _candidates = new();
    private readonly Dictionary<IntakeItem, string> _rowMessages = new();
    private readonly StackPanel _rows = new();
    private readonly TextBlock _status;
    private readonly Button _save, _cancel, _browse;
    private readonly RadioButton _thisUnit, _everyUnit, _chooseUnits;
    private IReadOnlyList<string> _chosenUnits;
    private IReadOnlyList<ResourceDefinition>? _resources;
    private bool _saving;

    /// <summary>Raised when the panel should close; true when anything was saved.</summary>
    internal event Action<bool>? Finished;
    internal bool IsSaving => _saving;

    internal AddFilesPanel(IShell shell, UnitItem item, DataService data, Window owner, IReadOnlyList<UnitItem> siblings)
    {
        _shell = shell; _item = item; _data = data; _owner = owner; _siblings = siblings;
        _chosenUnits = [item.Id];
        AllowDrop = true;
        DragOver += (_, e) => { e.Effects = Dropped(e).Length > 0 && !_saving ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        Drop += (_, e) => { if (!_saving) Add(Dropped(e)); e.Handled = true; };

        // ----- Drop zone -----
        var zone = new Grid { Height = 72, Margin = new Thickness(0, 0, 0, 12) };
        zone.Children.Add(new System.Windows.Shapes.Rectangle
        {
            RadiusX = 10, RadiusY = 10, StrokeThickness = 1.5, StrokeDashArray = [5, 4],
            Stroke = Ui.Res("InkSubtle"), Fill = Ui.Res("SurfaceAlt")
        });
        var zoneText = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        zoneText.Children.Add(Ui.Icon("", 20, Ui.Res("AccentBrush")));
        zoneText.Children.Add(Ui.Text("Drop files here, or", "GcH3", new Thickness(10, 0, 10, 0)));
        _browse = Ui.Btn("Browse…", "GcGhost", (_, _) => Browse());
        zoneText.Children.Add(_browse);
        zone.Children.Add(zoneText);
        SetDock(zone, Dock.Top); Children.Add(zone);

        var hint = Ui.Text("Drawings need the PDF and DWG with the same name; signal column configurations need the .signal and its PDF. " +
            "A file with the same name as a current one replaces it, and the old one is archived.", "GcMuted", new Thickness(0, 0, 0, 12));
        hint.TextWrapping = TextWrapping.Wrap;
        SetDock(hint, Dock.Top); Children.Add(hint);

        // ----- Footer: which units, and save -----
        var footer = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        _thisUnit = new RadioButton { Content = "This unit", IsChecked = true, Margin = new Thickness(0, 0, 18, 0), GroupName = "AddFilesUnits" };
        _everyUnit = new RadioButton { Content = $"Every unit on {item.AssetLabel} ({siblings.Count})", Margin = new Thickness(0, 0, 18, 0), GroupName = "AddFilesUnits" };
        _chooseUnits = new RadioButton { Content = "Choose units…", GroupName = "AddFilesUnits" };
        _thisUnit.Checked += (_, _) => { _chosenUnits = [item.Id]; Render(); };
        _everyUnit.Checked += (_, _) => { _chosenUnits = siblings.Select(u => u.Id).ToArray(); Render(); };
        _chooseUnits.Click += (_, _) => ChooseUnits();
        if (siblings.Count > 1)
        {
            var units = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            units.Children.Add(Ui.Text("New files go on:", "GcH3", new Thickness(0, 0, 14, 0)));
            units.Children.Add(_thisUnit); units.Children.Add(_everyUnit); units.Children.Add(_chooseUnits);
            footer.Children.Add(units);
            var note = Ui.Text("Replacements keep the units the old file already covers. A PLC backup always covers the whole asset; the photo is for this unit only.",
                "GcCaption", new Thickness(0, 4, 0, 0));
            note.TextWrapping = TextWrapping.Wrap;
            footer.Children.Add(note);
        }
        var buttons = new DockPanel { Margin = new Thickness(0, 12, 0, 0), LastChildFill = true };
        _save = Ui.Btn("Add Files", "PrimaryButton", async (_, _) => await SaveAsync());
        _cancel = Ui.Btn("Cancel", "GcGhost", (_, _) => { if (!_saving) Finished?.Invoke(false); });
        _cancel.Margin = new Thickness(0, 0, 8, 0);
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        right.Children.Add(_cancel); right.Children.Add(_save);
        SetDock(right, Dock.Right); buttons.Children.Add(right);
        _status = Ui.Text("", "GcMuted"); _status.VerticalAlignment = VerticalAlignment.Center; _status.TextWrapping = TextWrapping.Wrap;
        buttons.Children.Add(_status);
        footer.Children.Add(buttons);
        SetDock(footer, Dock.Bottom); Children.Add(footer);

        _rows.Margin = new Thickness(0, 0, 12, 0);   // room for the scrollbar
        Children.Add(new ScrollViewer { Content = _rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, MinHeight = 120 });
        Render();
    }

    private static string[] Dropped(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] paths ? paths.Where(File.Exists).ToArray() : [];

    private void Browse()
    {
        var dialog = new OpenFileDialog { Title = "Add files to " + _item.Title, Multiselect = true, Filter = "All files|*.*" };
        if (dialog.ShowDialog(_owner) == true) Add(dialog.FileNames);
    }

    /// <summary>Adds files to the list. A file whose partner is already listed joins that row.</summary>
    internal async void Add(IEnumerable<string> paths)
    {
        var incoming = paths.Where(File.Exists).ToList();
        if (incoming.Count == 0) return;
        // Re-classify together with single rows already listed, so a PDF dropped after its DWG pairs up.
        var singles = _items.Where(i => i.Files.Count == 1 && i.Kind is IntakeKind.Drawing or IntakeKind.SignalColumn or IntakeKind.Manual or IntakeKind.Unknown).ToList();
        foreach (var single in singles) _items.Remove(single);
        var known = _items.SelectMany(i => i.Files).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fresh = UnitFileIntake.Classify(singles.SelectMany(i => i.Files).Concat(incoming).Where(p => !known.Contains(Path.GetFullPath(p))));
        foreach (var single in singles)
            if (fresh.FirstOrDefault(f => f.Files.SequenceEqual(single.Files, StringComparer.OrdinalIgnoreCase)) is { } same && single.Kind != same.Kind &&
                UnitFileIntake.Choices(same).Contains(single.Kind)) same.Kind = single.Kind;   // keep a choice the user already made
        _items.AddRange(fresh);
        Render();
        try
        {
            if (_resources is null)
            {
                var data = _data;
                _resources = await Task.Run(data.LoadResources);
            }
            foreach (var item in fresh) await SuggestAsync(item);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { _status.Text = "Current files could not be read: " + error.Message; }
        Render();
    }

    private async Task<IReadOnlyList<IntakeCandidate>> CandidatesAsync(IntakeKind kind)
    {
        if (_candidates.TryGetValue(kind, out var known)) return known;
        var data = _data; var gate = _item.Gate; var unit = _item.Unit; var resources = _resources ?? [];
        var found = await Task.Run(() => UnitFileIntake.Candidates(data, gate, unit, resources, kind));
        _candidates[kind] = found;
        return found;
    }

    private async Task SuggestAsync(IntakeItem item) =>
        item.Replaces = UnitFileIntake.SuggestReplacement(item, await CandidatesAsync(item.Kind));

    private void ChooseUnits()
    {
        var eligible = _siblings.Select(u => u.Unit).ToList();
        var picker = new DrawingUnitsWindow(_item.Gate, eligible, "New files from this list", _chosenUnits, "Use these units") { Owner = _owner };
        if (picker.ShowDialog() == true && picker.UnitIds.Count > 0) _chosenUnits = picker.UnitIds;
        else if (_chosenUnits.Count == 1 && _chosenUnits[0] == _item.Id) _thisUnit.IsChecked = true;
        Render();
    }

    private static string Glyph(IntakeKind kind) => kind switch
    {
        IntakeKind.Drawing => "",
        IntakeKind.SignalColumn => "",
        IntakeKind.Plc => "",
        IntakeKind.Scanner => "",
        IntakeKind.Manual => "",
        IntakeKind.GuidePdf => "",
        IntakeKind.Photo => "",
        _ => ""
    };

    private void Render()
    {
        _rows.Children.Clear();
        if (_items.Count == 0)
            _rows.Children.Add(Ui.Text("No files yet. Drop drawings, signal column files, PLC backups, scanner configurations, manuals or a photo above.", "GcMuted", new Thickness(4, 8, 4, 8)));
        foreach (var item in _items.ToList()) _rows.Children.Add(Row(item));

        var problems = _items.Select(i => UnitFileIntake.Problem(i, _item.Gate, _items)).Count(p => p is not null);
        _save.Content = _items.Count <= 1 ? "Add File" : $"Add {_items.Count} Files";
        _save.IsEnabled = !_saving && _items.Count > 0 && problems == 0 && _shell.Library.CanEdit;
        _cancel.IsEnabled = _browse.IsEnabled = !_saving;
        _thisUnit.IsEnabled = _everyUnit.IsEnabled = _chooseUnits.IsEnabled = !_saving;
        if (_chooseUnits.IsChecked == true)
            _chooseUnits.Content = $"Choose units… ({DrawingUnitsWindow.UnitNames(_siblings.Select(u => u.Unit), _chosenUnits)})";
        if (!_saving && _status.Text.Length == 0 || _status.Tag as string == "auto")
        {
            _status.Tag = "auto";
            _status.Text = problems > 0 ? (problems == 1 ? "Fix the highlighted row to continue." : $"Fix the {problems} highlighted rows to continue.") : "";
        }
    }

    private FrameworkElement Row(IntakeItem item)
    {
        string? problem = UnitFileIntake.Problem(item, _item.Gate, _items);
        _rowMessages.TryGetValue(item, out var message);
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        // Columns share the panel's width, so nothing is cut off on a smaller window.
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star), MinWidth = 120 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 150, MaxWidth = 240 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 150, MaxWidth = 280 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });

        var icon = Ui.Icon(Glyph(item.Kind), 18, Ui.Res(item.Kind == IntakeKind.Unknown ? "InkSubtle" : "AccentBrush"));
        icon.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(icon);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 12, 0) };
        var name = Ui.Text(item.Name, "GcH3"); name.TextTrimming = TextTrimming.CharacterEllipsis; name.ToolTip = string.Join("\n", item.Files);
        text.Children.Add(name);
        if ((message ?? problem) is { } note)
        {
            var line = Ui.Text(note, "GcCaption"); line.TextWrapping = TextWrapping.Wrap;
            line.Foreground = Ui.LevelBrush(message is not null && problem is null ? Level.Bad : Level.Warn);
            text.Children.Add(line);
        }
        Grid.SetColumn(text, 1); grid.Children.Add(text);

        var kinds = new ComboBox { Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, IsEnabled = !_saving };
        var choices = UnitFileIntake.Choices(item).ToList();
        if (item.Kind == IntakeKind.Unknown) kinds.Items.Add(new ComboBoxItem { Content = UnitFileIntake.Label(IntakeKind.Unknown), Tag = IntakeKind.Unknown, IsEnabled = false });
        foreach (var kind in choices) kinds.Items.Add(new ComboBoxItem { Content = UnitFileIntake.Label(kind), Tag = kind });
        kinds.SelectedItem = kinds.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (IntakeKind)i.Tag == item.Kind);
        kinds.SelectionChanged += async (_, _) =>
        {
            if (kinds.SelectedItem is not ComboBoxItem { Tag: IntakeKind kind } || kind == item.Kind) return;
            item.Kind = kind;
            _rowMessages.Remove(item);
            await SuggestAsync(item);
            Render();
        };
        Grid.SetColumn(kinds, 2); grid.Children.Add(kinds);

        if (item.Kind is IntakeKind.Drawing or IntakeKind.SignalColumn or IntakeKind.Plc or IntakeKind.Scanner)
        {
            var action = new ComboBox { VerticalAlignment = VerticalAlignment.Center, IsEnabled = !_saving };
            action.Items.Add(new ComboBoxItem { Content = "Add as new", Tag = "" });
            var candidates = _candidates.GetValueOrDefault(item.Kind) ?? [];
            foreach (var candidate in candidates) action.Items.Add(new ComboBoxItem { Content = "Replace " + candidate.Name, Tag = candidate.Path, ToolTip = candidate.Path });
            action.SelectedItem = action.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == (item.Replaces ?? "")) ?? action.Items[0];
            action.IsEnabled = !_saving && candidates.Count > 0;
            action.SelectionChanged += (_, _) =>
            {
                if (action.SelectedItem is ComboBoxItem { Tag: string path }) item.Replaces = path.Length == 0 ? null : path;
            };
            Grid.SetColumn(action, 3); grid.Children.Add(action);
        }
        else
        {
            var scope = Ui.Text(item.Kind switch
            {
                IntakeKind.Photo => "Replaces this unit's photo",
                IntakeKind.Manual => "Added to the unit's manuals",
                IntakeKind.GuidePdf => "Shown in the phone guide",
                _ => ""
            }, "GcCaption");
            scope.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(scope, 3); grid.Children.Add(scope);
        }

        var remove = new Button { Content = "", ToolTip = "Remove from this list", IsEnabled = !_saving, VerticalAlignment = VerticalAlignment.Center };
        remove.SetResourceReference(StyleProperty, "GcIconButton");
        remove.Click += (_, _) => { _items.Remove(item); _rowMessages.Remove(item); Render(); };
        Grid.SetColumn(remove, 4); grid.Children.Add(remove);

        var card = new Border { Padding = new Thickness(12, 10, 8, 10), CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1) };
        card.SetResourceReference(Border.BackgroundProperty, "Surface");
        card.BorderBrush = problem is not null || message is not null ? Ui.LevelBrush(problem is not null ? Level.Warn : Level.Bad) : Ui.Res("Line");
        card.Child = grid;
        return card;
    }

    private async Task SaveAsync()
    {
        if (_saving || _items.Count == 0 || !_shell.RequireEditable("adding files")) return;
        // Check images can be read before anything is saved.
        foreach (var photo in _items.Where(i => i.Kind == IntakeKind.Photo))
            if ((await IdentificationPhotoLoader.LoadAsync(photo.Files[0])).Source is null)
            {
                _rowMessages[photo] = "This image could not be read. Try a JPG or PNG file.";
                _status.Tag = null; _status.Text = "One image could not be read.";
                Render();
                return;
            }

        _saving = true;
        _rowMessages.Clear();
        _status.Tag = null;
        Render();
        using var work = _shell.BeginWork("Adding files…");
        var progress = new Progress<IntakeProgress>(p =>
        {
            string text = p.Done < p.Total ? $"Saving {p.Done + 1} of {p.Total} · {p.Name}" : "Finishing…";
            work.Report(text, p.Total == 0 ? null : (double)p.Done / p.Total);
            _status.Text = text;
        });
        var data = _data; var gate = _item.Gate; var unit = _item.Unit; var items = _items.ToList(); var units = _chosenUnits.ToList();
        try
        {
            var (outcomes, affected) = await Task.Run(() => UnitFileIntake.Save(data, gate, unit, items, units, progress));
            if (affected.Count > 0) _ = OperatorDriveRunner.AfterDrawingSavedAsync(data, affected);
            var failed = outcomes.Where(o => !o.Saved).ToList();
            int saved = outcomes.Count - failed.Count;
            if (outcomes.Any(o => o.Saved && o.Item.Kind == IntakeKind.Photo)) PhotoCache.Clear();
            _saving = false;
            if (failed.Count == 0)
            {
                _shell.Notify(saved == 1 ? "File added. " + outcomes[0].Message : $"{saved} files added.", Level.Good);
                Finished?.Invoke(true);
                return;
            }
            // Keep only the rows that didn't save, each with its reason.
            foreach (var outcome in outcomes.Where(o => o.Saved)) _items.Remove(outcome.Item);
            foreach (var outcome in failed) _rowMessages[outcome.Item] = outcome.Message;
            _status.Text = saved == 0 ? "Nothing was saved. See the reason on each row." : $"{saved} saved. {failed.Count} could not be saved; see the reason on each row.";
            Render();
            if (saved > 0) await _shell.ReloadAsync();
        }
        catch (Exception error)
        {
            _saving = false;
            _status.Text = "The files were not saved: " + error.Message;
            Render();
        }
    }
}
