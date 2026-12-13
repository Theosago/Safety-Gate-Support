using System.IO;
using SafetyGateSupport.Models;

namespace SafetyGateSupport.Services;

public partial class DataService
{
    /// <summary>
    /// Creates an asset that has no numbered units (any equipment, not only safety gates): the asset
    /// record with its organized folder, one whole-asset unit with explicit empty part and manual lists,
    /// and the default file collections. Same records Plant Setup's + Asset creates.
    /// </summary>
    public (SafetyGate Gate, SafetySystem Unit) CreateWholeAsset(string area, string assetNumber, string manufacturer, string equipmentType, string location, bool noPrint = false)
    {
        area = area.Trim(); assetNumber = assetNumber.Trim();
        if (!IsReady) throw new InvalidOperationException("Connect the shared library first.");
        if (!LoadCategories().Contains(area, StringComparer.OrdinalIgnoreCase)) throw new InvalidOperationException("Choose an existing area. New areas are added in Plant Setup.");
        if (assetNumber.Length == 0) throw new InvalidOperationException("Enter the asset number.");
        var gates = LoadGates();
        if (gates.FirstOrDefault(g => g.AssetNumber.Trim().Equals(assetNumber, StringComparison.OrdinalIgnoreCase) && g.Category.Equals(area, StringComparison.OrdinalIgnoreCase)) is { } existing)
            throw new InvalidOperationException($"{existing.AssetDisplay} already exists in {area}.");

        string maker = string.IsNullOrWhiteSpace(manufacturer) ? "Unspecified" : manufacturer.Trim();
        var gate = new SafetyGate
        {
            Id = Guid.NewGuid().ToString("N"), Category = area, AssetNumber = assetNumber, Manufacturer = maker,
            Model = "", EquipmentType = equipmentType.Trim(), Location = location.Trim(), NoPrint = noPrint
        };
        string folder = AssetFileLayout.SuggestedRoot(gate);
        if (gates.Any(g => g.AssetFolder.Equals(folder, StringComparison.OrdinalIgnoreCase))) folder += " - " + AssetFileLayout.SafeName(area + " - " + maker);
        if (gates.Any(g => g.AssetFolder.Equals(folder, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Another asset already uses that folder name. Use a distinct asset number.");
        gate.AssetFolder = folder;
        gates.Add(gate);
        SaveGates(gates);
        WriteAssetFileIndex(gate);
        LogAudit("Gate saved", gate.Id, details: gate.Display);

        string id = Guid.NewGuid().ToString("N"), label = AssetFileLayout.SafeName("Whole asset");
        var unit = new SafetySystem
        {
            Id = id, GateId = gate.Id, UnitNumber = null, IsWholeAsset = true, SystemFolder = folder,
            PhotosFolder = folder + "/Photos/" + label, NotesFolder = folder + "/Notes/" + label,
            ReplacementPartIds = [], ManualIds = [], ShowLightConfiguration = false, ShowScannerConfiguration = false
        };
        EnsureUnitFolders(gate, unit);
        var units = LoadSystems(gates);
        units.Add(unit);
        SynchronizeLegacyFields(gates, units);
        SaveSystems(units);

        var resources = LoadResources();
        foreach (string category in new[] { "Electrical Drawings", "Light Configurations", "Scanner Configurations" })
            if (!resources.Any(r => r.GateId == gate.Id && r.StorageMode == "Asset" && AssetFileLayout.Category(r) == category)) resources.Add(AssetFileLayout.Create(gate, category));
        ResourceDefinition Make(string text, string kind, int sort, string keywords) => new()
        {
            Id = Guid.NewGuid().ToString("N"), GateId = gate.Id, Label = text, Kind = kind, AppliesToUnitIds = [unit.Id], IsVisible = true,
            AllowUserUpload = false, LaunchAction = "None", ArchiveMode = "SameExtension", SortOrder = sort, Keywords = keywords,
            RelativeFolder = kind == "Photos" ? unit.PhotosFolder : ""
        };
        resources.Add(Make("Photos", "Photos", 60, "photos images pictures"));
        resources.Add(Make("Manuals", "Manuals", 40, "manual documentation"));
        resources.Add(Make("Parts / BOM", "Parts", 50, "parts bom"));
        SaveResources(resources);
        LogAudit("Unit created", gate.Id, unit.Id, details: unit.UnitDisplay);
        return (gate, unit);
    }
}
