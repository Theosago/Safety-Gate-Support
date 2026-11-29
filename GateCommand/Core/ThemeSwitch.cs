namespace GateCommand.Core;

/// <summary>Applies the engine's light/dark palette plus Gate Command's own status colours.</summary>
public static class ThemeSwitch
{
    private static readonly Dictionary<string, (string Light, string Dark)> Palette = new()
    {
        ["GcRail"] = ("#0B1A27", "#08121B"),
        ["GcRailHover"] = ("#14293A", "#112333"),
        ["GcRailActive"] = ("#1C3A50", "#183447"),
        ["GcRailInk"] = ("#C9D7E3", "#C3D2DF"),
        ["GcRailMuted"] = ("#7F97AB", "#6F889C"),
        ["GcGood"] = ("#15803D", "#4ADE80"),
        ["GcGoodSoft"] = ("#E7F6EC", "#14321F"),
        ["GcWarn"] = ("#B45309", "#FBBF5A"),
        ["GcWarnSoft"] = ("#FDF3E3", "#3A2C14"),
        ["GcBad"] = ("#B42318", "#F87171"),
        ["GcBadSoft"] = ("#FDEDEB", "#3A1C1E"),
        ["GcInfo"] = ("#1D5FA8", "#7DB4F0"),
        ["GcInfoSoft"] = ("#E8F0FA", "#16283E"),
        ["GcNeutralSoft"] = ("#EEF2F5", "#1F3041"),
        ["GcViewer"] = ("#E6EBF0", "#0B141C"),
    };

    public static bool IsDark { get; private set; }

    public static void Apply(bool dark)
    {
        IsDark = dark;
        ThemeService.Apply(dark);
        foreach (var (key, value) in Palette)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? value.Dark : value.Light));
            brush.Freeze();
            Application.Current.Resources[key] = brush;
        }
    }
}
