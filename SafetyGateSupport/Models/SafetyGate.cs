namespace SafetyGateSupport.Models;

public class SafetyGate
{
    [System.Text.Json.Serialization.JsonExtensionData] public Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Category { get; set; } = "906 / Outside";
    public string AssetNumber { get; set; } = "";
    public string Manufacturer { get; set; } = "Safe2Cross";
    public string Model { get; set; } = "";
    public string Location { get; set; } = "";
    public string EquipmentType { get; set; } = "";
    public string AssetFolder { get; set; } = "";
    public string PlcAddress { get; set; } = "";
    public string PlcModel { get; set; } = "";
    public string PlcNotes { get; set; } = "";
    public string Keywords { get; set; } = "";
    /// <summary>Equipment that has no electrical print: it is not counted or flagged as missing a drawing.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool NoPrint { get; set; }

    public string AssetKey => string.IsNullOrWhiteSpace(AssetNumber) ? "Unassigned" : AssetNumber.Trim();
    public string AssetDisplay => AssetKey == "Unassigned" ? "Unassigned" : $"Asset {AssetKey}";
    public string ManufacturerDisplay => string.IsNullOrWhiteSpace(Manufacturer) ? "Unspecified" : Manufacturer.Trim();
    public string Display => $"{AssetDisplay} - {ManufacturerDisplay}";
    public string DetailLine => string.Join(" • ", new[] { Category, Model, Location }.Where(x => !string.IsNullOrWhiteSpace(x)));
}
