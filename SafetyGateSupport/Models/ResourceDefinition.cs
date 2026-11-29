using System.Text.Json.Serialization;
namespace SafetyGateSupport.Models;

public class ResourceDefinition
{
    [System.Text.Json.Serialization.JsonExtensionData] public Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string GateId { get; set; } = "";
    public string Label { get; set; } = "Resource";
    // ManagedFiles, Manuals, Parts, Photos, Folder, Url
    public string Kind { get; set; } = "ManagedFiles";
    public string RelativeFolder { get; set; } = "";
    public string Target { get; set; } = "";
    public List<string> AppliesToUnitIds { get; set; } = new();
    public bool IsVisible { get; set; } = true;
    private bool _allowUserUpload;
    public bool AllowUserUpload { get => _allowUserUpload || Kind.Equals("ManagedFiles", StringComparison.OrdinalIgnoreCase) && (LaunchAction is "Siemens" or "UAM" || Label.Contains("Drawing", StringComparison.OrdinalIgnoreCase) || StorageCategory is "Electrical Drawings" or "Light Configurations" or "Scanner Configurations"); set => _allowUserUpload = value; }
    // SameExtension, SameName, All, None
    public string ArchiveMode { get; set; } = "SameExtension";
    // None, Siemens, UAM
    public string LaunchAction { get; set; } = "None";
    public string Keywords { get; set; } = "";
    public string Description { get; set; } = "";
    public int SortOrder { get; set; } = 100;

    public List<DrawingFilePair> DrawingPairs { get; set; } = [];
    public string StorageCategory { get; set; } = "";
    public string StorageMode { get; set; } = "Legacy";
    public Dictionary<string, List<string>> FileAssignments { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonIgnore] public string ViewUnitId { get; private set; } = "";
    public ResourceDefinition ForUnit(string unitId)
    {
        if (StorageMode != "Asset") return this;
        var view = (ResourceDefinition)MemberwiseClone(); view.ViewUnitId = unitId; return view;
    }
    public List<string>? FileScope(string name) => FileAssignments.TryGetValue(name, out var scope)
        ? scope : FileAssignments.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
    public bool IncludesFile(string name) => StorageMode != "Asset" || ViewUnitId.Length == 0 ||
        FileScope(name) is { } scope && (scope.Count == 0 || scope.Contains(ViewUnitId, StringComparer.OrdinalIgnoreCase));

    public string AdminDisplay => $"{Label}  [{Kind}]";
    public bool AppliesTo(string unitId) => AppliesToUnitIds.Count == 0 || AppliesToUnitIds.Contains(unitId, StringComparer.OrdinalIgnoreCase);
}
