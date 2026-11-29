using System.Globalization;

namespace GateCommand.Core;

/// <summary>One gate unit together with its asset, ready for display.</summary>
public sealed class UnitItem
{
    public UnitItem(SafetyGate gate, SafetySystem unit, string photoPath)
    {
        Gate = gate; Unit = unit; PhotoPath = photoPath;
    }

    public SafetyGate Gate { get; }
    public SafetySystem Unit { get; }
    public string PhotoPath { get; }
    public string Id => Unit.Id;
    public string Area => string.IsNullOrWhiteSpace(Gate.Category) ? "No area" : Gate.Category;
    public string AssetLabel => Gate.AssetDisplay;
    public string UnitLabel => Unit.UnitDisplay;
    public string Title => Unit.IsWholeAsset ? Gate.AssetDisplay : $"{Gate.AssetDisplay} · {Unit.UnitDisplay}";
    public string Subtitle => Join(" · ", Gate.Location, Gate.ManufacturerDisplay == "Unspecified" ? "" : Gate.ManufacturerDisplay, Gate.Model);
    public string AreaAndLocation => Join(" · ", Area, Gate.Location);
    public string Initials => (Gate.AssetKey == "Unassigned" ? "?" : Gate.AssetKey) + (Unit.IsWholeAsset ? "" : "/" + (Unit.UnitNumber ?? "?"));

    internal static string Join(string separator, params string?[] parts) =>
        string.Join(separator, parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));

    internal static int Number(string? text) =>
        int.TryParse(new string((text ?? "").TakeWhile(char.IsDigit).ToArray()), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : int.MaxValue;
}

/// <summary>An immutable read of the shared library. Views never modify these lists in place.</summary>
public sealed class LibrarySnapshot
{
    private readonly Dictionary<string, UnitItem> _byId;
    private readonly ILookup<string, UnitItem> _byGate;
    private Dictionary<string, List<UnitItem>>? _partUsage;

    public LibrarySnapshot(DataService data, List<SafetyGate> gates, List<SafetySystem> units, List<ResourceDefinition> resources,
        List<PartRecord> parts, List<ManualRecord> manuals, List<HelpItem> help, List<string> categories, SharedContent content)
    {
        Gates = gates; Units = units; Resources = resources; Parts = parts; Manuals = manuals; Help = help; Categories = categories; Content = content;
        SharedRoot = data.SharedRoot;
        var gateById = gates.GroupBy(g => g.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var areaOrder = categories.Select((name, index) => (name, index)).GroupBy(x => x.name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().index, StringComparer.OrdinalIgnoreCase);
        Items = units
            .Where(u => gateById.ContainsKey(u.GateId))
            .Select(u =>
            {
                string photo = "";
                try { if (!string.IsNullOrWhiteSpace(u.PrimaryPhoto)) photo = data.Resolve(u.PrimaryPhoto); }
                catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { }
                return new UnitItem(gateById[u.GateId], u, photo);
            })
            .OrderBy(i => areaOrder.TryGetValue(i.Gate.Category ?? "", out int a) ? a : int.MaxValue)
            .ThenBy(i => UnitItem.Number(i.Gate.AssetNumber)).ThenBy(i => i.Gate.AssetNumber, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => UnitItem.Number(i.Unit.UnitNumber)).ThenBy(i => i.Unit.UnitNumber, StringComparer.OrdinalIgnoreCase)
            .ToList();
        OrphanUnits = units.Where(u => !gateById.ContainsKey(u.GateId)).ToList();
        _byId = Items.ToDictionary(i => i.Id, StringComparer.OrdinalIgnoreCase);
        _byGate = Items.ToLookup(i => i.Gate.Id, StringComparer.OrdinalIgnoreCase);
        Areas = Items.Select(i => i.Area).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        LoadedUtc = DateTime.UtcNow;
    }

    public string SharedRoot { get; }
    public DateTime LoadedUtc { get; }
    public IReadOnlyList<SafetyGate> Gates { get; }
    public IReadOnlyList<SafetySystem> Units { get; }
    public IReadOnlyList<ResourceDefinition> Resources { get; }
    public IReadOnlyList<PartRecord> Parts { get; }
    public IReadOnlyList<ManualRecord> Manuals { get; }
    public IReadOnlyList<HelpItem> Help { get; }
    public IReadOnlyList<string> Categories { get; }
    public SharedContent Content { get; }
    public IReadOnlyList<UnitItem> Items { get; }
    public IReadOnlyList<SafetySystem> OrphanUnits { get; }
    public IReadOnlyList<string> Areas { get; }
    public int AssetCount => Items.Select(i => i.Gate.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    public UnitItem? Find(string? unitId) => unitId is not null && _byId.TryGetValue(unitId, out var item) ? item : null;
    public IReadOnlyList<UnitItem> UnitsOf(string gateId) => _byGate[gateId].ToList();

    public IReadOnlyList<PartRecord> PartsFor(SafetySystem unit) => DataService.ReplacementPartsFor(unit, Parts).ToList();

    public IReadOnlyList<ManualRecord> ManualsFor(SafetySystem unit)
    {
        var ids = DataService.ManualIdsFor(unit, Manuals).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Manuals.Where(m => ids.Contains(m.Id)).OrderBy(m => m.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public IReadOnlyList<UnitItem> UnitsUsing(PartRecord part)
    {
        _partUsage ??= BuildPartUsage();
        return _partUsage.TryGetValue(part.Id, out var units) ? units : [];
    }

    private Dictionary<string, List<UnitItem>> BuildPartUsage()
    {
        var map = new Dictionary<string, List<UnitItem>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in Items)
            foreach (var part in DataService.ReplacementPartsFor(item.Unit, Parts))
            {
                if (!map.TryGetValue(part.Id, out var list)) map[part.Id] = list = [];
                list.Add(item);
            }
        return map;
    }
}
