using System.Windows.Input;

namespace GateCommand.Views;

/// <summary>"This print doesn't match the equipment": a short note added to Prints to Update.</summary>
internal sealed class ReportPrintDialog : Window
{
    private readonly TextBox _description = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 110, VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto };
    private readonly TextBox _reporter = new() { Text = Environment.UserName };
    private readonly Button _report;

    public ReportPrintDialog(UnitItem unit)
    {
        Title = "Report Print Problem";
        Width = 480; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "AppBackground");
        FontFamily = (FontFamily)Application.Current.FindResource("GcFont");

        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(Ui.Text("Report Print Problem", "GcH2"));
        panel.Children.Add(Ui.Text($"{unit.Title}. Describe what on the drawing doesn't match the equipment. It goes on the Prints to Update list for the engineering team.", "GcMuted", new Thickness(0, 6, 0, 16)));
        panel.Children.Add(Ui.Text("What doesn't match?", "GcOverline"));
        panel.Children.Add(_description);
        panel.Children.Add(Ui.Text("Your name", "GcOverline", new Thickness(0, 14, 0, 8)));
        panel.Children.Add(_reporter);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90 };
        _report = new Button { Content = "Report", IsDefault = false, MinWidth = 90, Margin = new Thickness(8, 0, 0, 0), IsEnabled = false };
        _report.SetResourceReference(StyleProperty, "PrimaryButton");
        _report.Click += (_, _) => { DialogResult = true; };
        buttons.Children.Add(cancel); buttons.Children.Add(_report);
        panel.Children.Add(buttons);
        Content = panel;
        _description.TextChanged += (_, _) => _report.IsEnabled = _description.Text.Trim().Length > 0;
        _description.KeyDown += (_, e) => { if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control && _report.IsEnabled) DialogResult = true; };
        Loaded += (_, _) => _description.Focus();
    }

    public string Description => _description.Text.Trim();
    public string Reporter => _reporter.Text.Trim();
}
