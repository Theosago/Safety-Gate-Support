namespace GateCommand.Views;

/// <summary>Adds any piece of equipment by asset number. It starts as a whole asset with no numbered units.</summary>
internal sealed class AddAssetDialog : Window
{
    private readonly ComboBox _area = new() { MinWidth = 200 };
    private readonly TextBox _asset = new();
    private readonly TextBox _what = new() { ToolTip = "For example Conveyor, Roll-up door, Press" };
    private readonly TextBox _maker = new();
    private readonly TextBox _location = new();
    private readonly CheckBox _noPrint = new()
    {
        Content = "This equipment has no electrical print",
        ToolTip = "It won't be listed as missing a drawing. You can still upload one later.",
        Margin = new Thickness(0, 14, 0, 0)
    };
    private readonly Button _add;

    public AddAssetDialog(IReadOnlyList<string> areas, string preferredArea)
    {
        Title = "Add Asset";
        Width = 460; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "AppBackground");
        FontFamily = (FontFamily)Application.Current.FindResource("GcFont");

        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(Ui.Text("Add Asset", "GcH2"));
        panel.Children.Add(Ui.Text("Any equipment with an asset number. It doesn't need unit numbers; if it turns out to have several units, number them later in Plant Setup.", "GcMuted", new Thickness(0, 6, 0, 16)));
        _area.ItemsSource = areas;
        _area.SelectedItem = areas.FirstOrDefault(a => a.Equals(preferredArea, StringComparison.OrdinalIgnoreCase)) ?? areas.FirstOrDefault();
        Field(panel, "Area", _area);
        Field(panel, "Asset number", _asset);
        Field(panel, "What is it? (optional)", _what);
        Field(panel, "Manufacturer (optional)", _maker);
        Field(panel, "Location (optional)", _location);
        panel.Children.Add(_noPrint);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90 };
        _add = new Button { Content = "Add Asset", IsDefault = true, MinWidth = 100, Margin = new Thickness(8, 0, 0, 0), IsEnabled = false };
        _add.SetResourceReference(StyleProperty, "PrimaryButton");
        _add.Click += (_, _) => DialogResult = true;
        buttons.Children.Add(cancel); buttons.Children.Add(_add);
        panel.Children.Add(buttons);
        Content = panel;
        _asset.TextChanged += (_, _) => Validate();
        _area.SelectionChanged += (_, _) => Validate();
        Loaded += (_, _) => _asset.Focus();
    }

    private static void Field(StackPanel panel, string label, Control field)
    {
        panel.Children.Add(Ui.Text(label, "GcOverline", new Thickness(0, panel.Children.Count > 2 ? 10 : 0, 0, 6)));
        panel.Children.Add(field);
    }

    private void Validate() => _add.IsEnabled = _asset.Text.Trim().Length > 0 && _area.SelectedItem is string;

    public string Area => _area.SelectedItem as string ?? "";
    public string AssetNumber => _asset.Text.Trim();
    public string What => _what.Text.Trim();
    public string Manufacturer => _maker.Text.Trim();
    public string Location => _location.Text.Trim();
    public bool NoPrint => _noPrint.IsChecked == true;
}
