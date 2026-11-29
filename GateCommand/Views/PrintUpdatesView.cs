namespace GateCommand.Views;

/// <summary>Prints reported (from a phone or a PC) as not matching the equipment, and the one-time phone setup.</summary>
internal sealed class PrintUpdatesView : PageBase
{
    private bool _showDone;
    private bool _showSetup;
    private TextBox? _formBox, _sheetBox;

    public PrintUpdatesView(IShell shell) : base(shell, "Prints to Update",
        "Reports that an electrical print doesn't match the equipment. Upload the corrected PDF and DWG, then click Mark Updated.")
    {
        Actions.Children.Add(Ui.Btn("Phone Reporting Setup…", "GcGhost", (_, _) => { _showSetup = !_showSetup; Refresh(); }, ""));
    }

    protected override void Build(LibrarySnapshot snapshot)
    {
        var file = Shell.PrintRequests;
        FilterBar.Children.Clear();
        if (file is null) { Body.Children.Add(Ui.Card(Ui.Empty("", "The list could not be read", "Check the connection to the shared library, then reload."))); return; }
        bool configured = PrintRequestLinks.UnitEntry(file.Settings.FormLink) is not null && file.Settings.ResponsesSheetId.Length > 0;

        var open = file.Requests.Where(r => !r.Resolved).OrderByDescending(r => r.SubmittedUtc).ToList();
        var done = file.Requests.Where(r => r.Resolved).OrderByDescending(r => r.ResolvedUtc).ToList();
        var chips = new WrapPanel();
        chips.Children.Add(FilterChip($"Open ({open.Count})", !_showDone, () => { _showDone = false; Refresh(); }, "prints"));
        chips.Children.Add(FilterChip($"Updated ({done.Count})", _showDone, () => { _showDone = true; Refresh(); }, "prints"));
        FilterBar.Children.Add(chips);

        if (!configured || _showSetup) Body.Children.Add(SetupCard(file.Settings, configured));
        else if (file.Settings.LastFetchError.Length > 0) Body.Children.Add(Ui.Chip(file.Settings.LastFetchError, Level.Warn));

        var list = _showDone ? done : open;
        if (list.Count == 0)
        {
            Body.Children.Add(Ui.Card(Ui.Empty(_showDone ? "" : "", _showDone ? "Nothing marked updated yet" : "No prints need updating",
                _showDone ? "Prints marked updated appear here." : configured
                    ? "When someone taps Report a print problem in a unit's QR folder, or uses Report Print Problem on a unit's drawing, it appears here."
                    : "People at a PC can already report from a unit's drawing (More → Report Print Problem). Set up phone reporting to add the link to every QR folder.")));
            return;
        }
        var rows = new StackPanel();
        foreach (var request in list) rows.Children.Add(Row(request, snapshot));
        Body.Children.Add(Ui.Card(rows));
    }

    private UIElement Row(PrintRequest request, LibrarySnapshot snapshot)
    {
        var unit = snapshot.Find(request.UnitId);
        var grid = new Grid { Margin = new Thickness(0, 6, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(7), Background = Ui.LevelSoft(request.Resolved ? Level.Good : Level.Warn), VerticalAlignment = VerticalAlignment.Top };
        icon.Child = Ui.Icon(request.Source == "Phone" ? "" : "", 13, Ui.LevelBrush(request.Resolved ? Level.Good : Level.Warn));
        grid.Children.Add(icon);

        var text = new StackPanel { Margin = new Thickness(6, 0, 12, 0) };
        text.Children.Add(Ui.Text(unit?.Title ?? request.UnitLabel, "GcH3"));
        text.Children.Add(Ui.Text(request.Text, "GcBody", new Thickness(0, 2, 0, 2)));
        string who = request.Reporter.Length > 0 ? request.Reporter : "Someone";
        string meta = $"{who} · {(request.Source == "Phone" ? "from a phone" : "from a PC")} · {TimeText.Ago(request.SubmittedUtc.UtcDateTime)}";
        if (request.Resolved) meta += $" · marked updated by {request.ResolvedBy} {TimeText.Ago((request.ResolvedUtc ?? request.SubmittedUtc).UtcDateTime)}";
        text.Children.Add(Ui.Text(meta, "GcCaption"));
        if (!request.Resolved && unit is not null && NewPrintSince(snapshot, unit, request) is { } uploaded)
            text.Children.Add(Ui.Chip($"A new print was uploaded {TimeText.Ago(uploaded.UtcDateTime)}", Level.Good, ""));
        if (unit is null) text.Children.Add(Ui.Chip("This unit isn't in the library. Check the unit name in the report.", Level.Info));
        Grid.SetColumn(text, 1); grid.Children.Add(text);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (unit is not null)
        {
            string id = unit.Id;
            actions.Children.Add(Ui.Btn("Open Drawing", "GcGhost", (_, _) => Shell.OpenUnit(id, "drawing"), ""));
        }
        if (!request.Resolved)
        {
            var mark = Ui.Btn("Mark Updated", "PrimaryButton", (_, _) => _ = ResolveAsync(request), "");
            mark.Margin = new Thickness(8, 0, 0, 0); mark.IsEnabled = Shell.Library.CanEdit;
            actions.Children.Add(mark);
        }
        else
        {
            var reopen = Ui.Btn("Reopen", "GcGhost", (_, _) => _ = ReopenAsync(request), "");
            reopen.IsEnabled = Shell.Library.CanEdit;
            actions.Children.Add(reopen);
        }
        Grid.SetColumn(actions, 2); grid.Children.Add(actions);
        return new Border { Child = grid, BorderBrush = Ui.Res("Line"), BorderThickness = new Thickness(0, 0, 0, 0.5), Padding = new Thickness(4, 6, 4, 6) };
    }

    /// <summary>The newest paired upload of a drawing on this unit, if it came after the report.</summary>
    internal static DateTimeOffset? NewPrintSince(LibrarySnapshot snapshot, UnitItem unit, PrintRequest request)
    {
        // Pair records on the asset's drawing collections carry the time both files were uploaded together.
        DateTimeOffset? newest = snapshot.Resources
            .Where(r => r.GateId.Equals(unit.Gate.Id, StringComparison.OrdinalIgnoreCase) && AssignedDrawings.IsDrawing(r) && r.AppliesTo(unit.Id))
            .SelectMany(r => r.DrawingPairs.Where(p => r.StorageMode != "Asset" ||
                r.FileScope(p.Pdf) is { } scope && (scope.Count == 0 || scope.Contains(unit.Id, StringComparer.OrdinalIgnoreCase))))
            .Select(p => p.UploadedTogetherUtc).Where(t => t is not null).Max();
        return newest > request.SubmittedUtc ? newest : null;
    }

    private async Task ResolveAsync(PrintRequest request)
    {
        if (!Shell.RequireEditable("marking prints updated")) return;
        var data = Shell.Library.Primary;
        try
        {
            await Task.Run(() => data.ResolvePrintRequest(request.Id, ""));
            Shell.Notify("Marked updated.", Level.Good);
            await Shell.RefreshPrintRequestsAsync();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MessageBox.Show(Shell.Owner, error.Message, "Gate Command", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task ReopenAsync(PrintRequest request)
    {
        var data = Shell.Library.Primary;
        try { await Task.Run(() => data.ReopenPrintRequest(request.Id)); await Shell.RefreshPrintRequestsAsync(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MessageBox.Show(Shell.Owner, error.Message, "Gate Command", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private UIElement SetupCard(PrintRequestSettings settings, bool configured)
    {
        var panel = new StackPanel { Margin = new Thickness(4) };
        panel.Children.Add(Ui.Text(configured ? "Phone Reporting" : "Set Up Phone Reporting", "GcH2"));
        panel.Children.Add(Ui.Text(configured
            ? "Each unit's QR folder has a Report a print problem page and a link in its unit guide. The publishing PC collects the answers every few minutes."
            : "Takes about three minutes, once. Afterwards every unit's QR folder gets a Report a print problem page. People tap it, the form opens with the unit filled in, and they submit without signing in.",
            "GcMuted", new Thickness(0, 6, 0, 14)));
        panel.Children.Add(Ui.Text(
            "1.  Signed in with the Google account that publishes the QR folders, create a Google Form named Report a print problem.\n" +
            "2.  Add three questions: Unit (short answer), What doesn't match the print? (paragraph, required), Your name (short answer).\n" +
            "3.  In Settings → Responses, turn off sign-in and email collection, so people can answer without signing in.\n" +
            "4.  On the Responses tab, click Link to Sheets and create a new spreadsheet. Copy that spreadsheet's link.\n" +
            "5.  Click ⋮ → Get pre-filled link, type UNIT in the Unit question, click Get link, then Copy link.\n" +
            "6.  Paste both links below and click Save. Then click Publish updates now in Publish & Print QR.",
            "GcBody", new Thickness(0, 0, 0, 14)));
        _formBox = new TextBox { Text = settings.FormLink, ToolTip = "The pre-filled link from step 5" };
        _sheetBox = new TextBox { Text = settings.ResponsesSheetId.Length > 0 ? "https://docs.google.com/spreadsheets/d/" + settings.ResponsesSheetId : "", ToolTip = "The response spreadsheet's link from step 4" };
        panel.Children.Add(Ui.Text("Pre-filled form link", "GcOverline"));
        panel.Children.Add(_formBox);
        panel.Children.Add(Ui.Text("Response spreadsheet link", "GcOverline", new Thickness(0, 12, 0, 8)));
        panel.Children.Add(_sheetBox);
        var save = Ui.Btn("Save", "PrimaryButton", (_, _) => _ = SaveAsync());
        save.HorizontalAlignment = HorizontalAlignment.Left; save.Margin = new Thickness(0, 14, 0, 0); save.IsEnabled = Shell.Library.CanEdit;
        panel.Children.Add(save);
        if (settings.LastFetchError.Length > 0) panel.Children.Add(Ui.Chip(settings.LastFetchError, Level.Warn));
        var card = Ui.Card(panel, new Thickness(0, 0, 0, 16));
        return card;
    }

    private async Task SaveAsync()
    {
        if (!Shell.RequireEditable("phone reporting setup") || _formBox is null || _sheetBox is null) return;
        var data = Shell.Library.Primary; string form = _formBox.Text, sheet = _sheetBox.Text;
        try
        {
            await Task.Run(() => data.SavePrintRequestSettings(form, sheet));
            _showSetup = false;
            Shell.Notify("Phone reporting is set up. Publish updates now to add the link to every QR folder.", Level.Good);
            await Shell.RefreshPrintRequestsAsync();
            Shell.OpenPublishing();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MessageBox.Show(Shell.Owner, error.Message, "Phone Reporting Setup", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
}
