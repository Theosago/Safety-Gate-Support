namespace GateCommand.Core;

/// <summary>Applies the engine's light/dark palette plus Gate Command's own status colours.</summary>
public static class ThemeSwitch
{
    // Apple-style light and dark appearances. Shared semantic keys are overridden too, so the
    // tool windows reused from Safety Gate Support match. Its dark navigation keys are left alone.
    private static readonly Dictionary<string, (string Light, string Dark)> Palette = new()
    {
        ["AppBackground"] = ("#F5F5F7", "#1C1C1E"),
        ["Surface"] = ("#FFFFFF", "#2C2C2E"),
        ["SurfaceAlt"] = ("#FAFAFC", "#323234"),
        ["SurfaceHover"] = ("#F2F2F5", "#3A3A3C"),
        ["SurfacePressed"] = ("#E8E8ED", "#444446"),
        ["Line"] = ("#E0E0E5", "#3D3D40"),
        ["LineStrong"] = ("#C7C7CC", "#545458"),
        ["Ink"] = ("#1D1D1F", "#F5F5F7"),
        ["InkMuted"] = ("#6E6E73", "#AEAEB2"),
        ["InkSubtle"] = ("#86868B", "#8E8E93"),
        ["AccentBrush"] = ("#0071E3", "#0A84FF"),
        ["AccentHover"] = ("#0077ED", "#409CFF"),
        ["AccentPressed"] = ("#006EDB", "#0071E3"),
        ["AccentSoft"] = ("#E8F2FD", "#1A3352"),
        ["AccentInk"] = ("#0066CC", "#64A8FF"),
        ["OnAccent"] = ("#FFFFFF", "#FFFFFF"),
        ["Danger"] = ("#D70015", "#FF453A"),
        ["DangerSoft"] = ("#FFE9EA", "#3E2022"),
        ["FocusRing"] = ("#7FB7F5", "#3D8FE6"),
        ["TooltipBackground"] = ("#1D1D1F", "#F5F5F7"),
        ["TooltipInk"] = ("#F5F5F7", "#1D1D1F"),
        ["GcRail"] = ("#EBEBEF", "#252527"),
        ["GcRailHover"] = ("#DEDEE3", "#333336"),
        ["GcRailActive"] = ("#D4D4DA", "#3D3D41"),
        ["GcRailInk"] = ("#1D1D1F", "#F5F5F7"),
        ["GcRailMuted"] = ("#86868B", "#8E8E93"),
        ["GcRailIcon"] = ("#0071E3", "#0A84FF"),
        ["GcGood"] = ("#248A3D", "#30D158"),
        ["GcGoodSoft"] = ("#E3F5E8", "#173A22"),
        ["GcWarn"] = ("#C93400", "#FF9F0A"),
        ["GcWarnSoft"] = ("#FFF1E0", "#3D2C12"),
        ["GcBad"] = ("#D70015", "#FF453A"),
        ["GcBadSoft"] = ("#FFE9EA", "#3E2022"),
        ["GcInfo"] = ("#0066CC", "#64A8FF"),
        ["GcInfoSoft"] = ("#E5F0FC", "#1A3352"),
        ["GcNeutralSoft"] = ("#EEEEF1", "#3A3A3C"),
        ["GcViewer"] = ("#E8E8ED", "#161618"),
        ["GcButtonFill"] = ("#E8E8ED", "#3A3A3C"),
        ["GcButtonHover"] = ("#DCDCE1", "#48484A"),
        ["GcTrack"] = ("#E3E3E8", "#1C1C1E"),
        ["GcSegmentOn"] = ("#FFFFFF", "#5A5A5E"),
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
