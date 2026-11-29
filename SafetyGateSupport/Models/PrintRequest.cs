using System.Text.Json;
using System.Text.Json.Serialization;

namespace SafetyGateSupport.Models;

/// <summary>Someone reported that a unit's electrical print does not match the equipment.</summary>
public class PrintRequest
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string UnitId { get; set; } = "";
    /// <summary>The unit as the reporter saw it (kept even if the unit is later renamed or deleted).</summary>
    public string UnitLabel { get; set; } = "";
    public string Text { get; set; } = "";
    public string Reporter { get; set; } = "";
    /// <summary>Phone (QR folder form) or Desktop.</summary>
    public string Source { get; set; } = "Desktop";
    public DateTimeOffset SubmittedUtc { get; set; } = DateTimeOffset.UtcNow;
    public bool Resolved { get; set; }
    public string ResolvedBy { get; set; } = "";
    public DateTimeOffset? ResolvedUtc { get; set; }
    public string ResolvedNote { get; set; } = "";
    [JsonExtensionData] public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>Phone reporting setup: a Google Form whose answers go to a Google Sheet.</summary>
public class PrintRequestSettings
{
    /// <summary>The form's pre-filled link, with UNIT typed in the unit question.</summary>
    public string FormLink { get; set; } = "";
    public string ResponsesSheetId { get; set; } = "";
    public DateTimeOffset? LastFetchUtc { get; set; }
    public string LastFetchError { get; set; } = "";
    [JsonExtensionData] public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public class PrintRequestFile
{
    public PrintRequestSettings Settings { get; set; } = new();
    public List<PrintRequest> Requests { get; set; } = [];
    [JsonExtensionData] public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}
