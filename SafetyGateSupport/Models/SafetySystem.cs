namespace SafetyGateSupport.Models;

// A SafetySystem record now represents one UNIT. Gate-level information lives in gates.json.
// Legacy gate fields are retained for migration/backward compatibility and are synchronized from SafetyGate.
public class SafetySystem
{
    [System.Text.Json.Serialization.JsonExtensionData] public Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public List<string>? ManualIds { get; set; }
    public List<string>? ReplacementPartIds { get; set; }
    public string GateId { get; set; } = "";
    public string? UnitNumber { get; set; }
    /// <summary>The asset has no separate units; this record stands for the whole asset.</summary>
    public bool IsWholeAsset { get; set; }
    public string DisplayName { get; set; } = "";
    public int? SelectedPhotoSourcePage { get; set; }
    public string MobileSupportUrl { get; set; } = "";
    public string MobileOfflineInstructions { get; set; } = "";
    public string PrimaryPhoto { get; set; } = "";
    public string SystemFolder { get; set; } = "";
    public string PhotosFolder { get; set; } = "";
    public string NotesFolder { get; set; } = "";

    // Legacy fields retained so old shared JSON remains readable.
    public string Category { get; set; } = "906 / Outside";
    public string? AssetNumber { get; set; }
    public string GateBrand { get; set; } = "Safe2Cross";
    public string EquipmentType { get; set; } = "";
    public List<int> SourceHeaderPages { get; set; } = new();
    public string DrawingsFolder { get; set; } = "";
    public string LightConfigFolder { get; set; } = "";
    public string ScannerConfigFolder { get; set; } = "";
    public string ManualsFolder { get; set; } = "";
    public string PartsFolder { get; set; } = "";
    public bool ShowElectricalDrawings { get; set; } = true;
    public bool ShowLightConfiguration { get; set; } = true;
    public bool ShowScannerConfiguration { get; set; } = true;
    public bool ShowManuals { get; set; } = true;
    public bool ShowPartsBom { get; set; } = true;
    public bool ShowPhotos { get; set; } = true;
    public List<string> DataWarnings { get; set; } = new();
    public RepairInfo Repair { get; set; } = new();

    public string AssetKey => string.IsNullOrWhiteSpace(AssetNumber) ? "Unassigned" : AssetNumber;
    public string AssetDisplay => AssetKey == "Unassigned" ? "Unassigned" : $"Asset {AssetKey}";
    public string GateBrandDisplay => string.IsNullOrWhiteSpace(GateBrand) ? "Unspecified" : GateBrand.Trim();
    public string GateDisplay => $"{AssetDisplay} - {GateBrandDisplay}";
    public string UnitDisplay => IsWholeAsset ? "Whole asset" : $"Unit {(string.IsNullOrWhiteSpace(UnitNumber) ? "Unknown" : UnitNumber)}";
    public string AdminDisplay => $"{GateDisplay} / {UnitDisplay}";
}

public class RepairInfo
{
    public string RepairNeeded { get; set; } = "";
    public string RepairWork { get; set; } = "";
    public string PartsUsed { get; set; } = "";
}
