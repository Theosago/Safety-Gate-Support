using System.Text.Json;

namespace GateCommand.Core;

/// <summary>Per-Windows-user Gate Command preferences. Shared library data never lives here.</summary>
public sealed class AppState
{
    private static string? _folderOverride;
    public static string Folder => _folderOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GateCommand");
    /// <summary>Isolates snapshot and test runs from the real profile.</summary>
    public static void UseFolder(string folder) => _folderOverride = folder;
    private static string FilePath => Path.Combine(Folder, "state.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public List<string> RecentUnitIds { get; set; } = [];
    public List<string> PinnedUnitIds { get; set; } = [];
    public bool Dark { get; set; }
    public bool OfflineCopy { get; set; } = true;
    public bool OfflineManuals { get; set; } = true;
    public string LastArea { get; set; } = "";

    public static AppState Load()
    {
        try
        {
            if (File.Exists(FilePath)) return JsonSerializer.Deserialize<AppState>(File.ReadAllText(FilePath), Json) ?? new();
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            string temp = FilePath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
            File.Move(temp, FilePath, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public void Visited(string unitId)
    {
        RecentUnitIds.RemoveAll(id => id.Equals(unitId, StringComparison.OrdinalIgnoreCase));
        RecentUnitIds.Insert(0, unitId);
        if (RecentUnitIds.Count > 12) RecentUnitIds.RemoveRange(12, RecentUnitIds.Count - 12);
        Save();
    }

    public bool IsPinned(string unitId) => PinnedUnitIds.Contains(unitId, StringComparer.OrdinalIgnoreCase);

    public bool TogglePin(string unitId)
    {
        bool pinned = !IsPinned(unitId);
        PinnedUnitIds.RemoveAll(id => id.Equals(unitId, StringComparison.OrdinalIgnoreCase));
        if (pinned) PinnedUnitIds.Insert(0, unitId);
        Save();
        return pinned;
    }
}
