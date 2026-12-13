using System.Text.Json;

namespace GateCommand.Core;

public enum Level { Good, Info, Warn, Bad, Unknown }

/// <summary>What Gate Command knows about one unit beyond its records: drawings on disk, QR state, MaintainX link.</summary>
public sealed class UnitHealth
{
    public required string UnitId { get; init; }
    public IReadOnlyList<AssignedDrawings.FileItem> Drawings { get; init; } = [];
    public bool DrawingsUnavailable { get; init; }
    public int PdfCount => Drawings.Count(d => Path.GetExtension(d.Path).Equals(".pdf", StringComparison.OrdinalIgnoreCase));
    public bool HasDrawing => Drawings.Count > 0;
    /// <summary>The asset is marked as having no electrical print.</summary>
    public bool NoPrint { get; init; }
    /// <summary>No drawing where one is expected: what the Home count, the Units filter and Library Doctor report.</summary>
    public bool MissingDrawing => !HasDrawing && !NoPrint;
    public string Publish { get; init; } = "QR not set up";
    public Level PublishLevel { get; init; } = Level.Unknown;
    public string? PublishDetail { get; init; }
    public string? FolderLink { get; init; }
    public string? NotesError { get; init; }
    public string? SparePartsError { get; init; }
    public long? MaintainXAssetId { get; init; }
    public string? MaintainXName { get; init; }

    public Level DrawingLevel => DrawingsUnavailable ? Level.Bad : HasDrawing ? Level.Good : NoPrint ? Level.Info : Level.Warn;
    public string DrawingText => DrawingsUnavailable ? "Drawing folder unreachable" : PdfCount switch
    {
        0 when !HasDrawing && NoPrint => "No print needed",
        0 when HasDrawing => "Drawing (non-PDF)",
        0 => "No drawing",
        1 => "1 drawing",
        int n => $"{n} drawings"
    };
}

public sealed record HealthReport(IReadOnlyDictionary<string, UnitHealth> Units, bool PublishingConfigured, bool MaintainXInUse, DateTime ScannedUtc)
{
    public UnitHealth? For(string unitId) => Units.TryGetValue(unitId, out var health) ? health : null;
}

public static class HealthScanner
{
    private static readonly JsonSerializerOptions Read = new() { PropertyNameCaseInsensitive = true };

    internal static Dictionary<string, MaintainXAsset> ReadMaintainXLinks(string sharedRoot)
    {
        string path = Path.Combine(sharedRoot, "Data", "maintainx-assets.json");
        try
        {
            if (!File.Exists(path)) return new(StringComparer.OrdinalIgnoreCase);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var links = JsonSerializer.Deserialize<Dictionary<string, MaintainXAsset>>(stream, Read);
            return links is null ? new(StringComparer.OrdinalIgnoreCase) : new(links, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return new(StringComparer.OrdinalIgnoreCase); }
    }

    /// <summary>
    /// True only when a drawing folder exists (or the library itself is gone) but cannot be read.
    /// A folder that was simply never created on a reachable library means "no drawing yet".
    /// </summary>
    internal static bool DrawingFoldersUnreachable(DataService data, UnitItem item, LibrarySnapshot snapshot)
    {
        try
        {
            if (!Directory.Exists(data.SharedRoot)) return true;
            foreach (var resource in data.ResourcesFor(item.Gate, item.Unit, snapshot.Resources).Where(AssignedDrawings.IsDrawing))
            {
                string folder = data.ResourceCurrentFolder(resource, item.Gate);
                if (Directory.Exists(folder)) return true;
            }
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return true; }
    }

    public static HealthReport Scan(DataService data, LibrarySnapshot snapshot, CancellationToken token)
    {
        string root = Path.GetFullPath(data.SharedRoot);
        OperatorPublishingState? publishing = null;
        try { if (File.Exists(OperatorPublishingState.StatePath(root))) publishing = OperatorPublishingState.Load(root); }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or InvalidDataException) { }
        bool configured = publishing?.Root is not null;
        var links = ReadMaintainXLinks(root);

        var results = new Dictionary<string, UnitHealth>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in snapshot.Items)
        {
            token.ThrowIfCancellationRequested();
            IReadOnlyList<AssignedDrawings.FileItem> drawings = [];
            bool unavailable = false;
            try
            {
                var listing = AssignedDrawings.List(data, item.Gate, item.Unit, snapshot.Resources, token);
                drawings = listing.Files;
                unavailable = listing.Unavailable.Count > 0 && listing.Files.Count == 0 && DrawingFoldersUnreachable(data, item, snapshot);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { unavailable = true; }

            string publish = "QR not set up"; Level level = Level.Unknown; string? detail = null, link = null, notesError = null, partsError = null;
            if (configured && publishing!.Units.TryGetValue(item.Id, out var unit))
            {
                link = unit.Folder?.Link;
                notesError = unit.NotesError; partsError = unit.SparePartsError;
                if (!string.IsNullOrWhiteSpace(unit.Error)) { publish = "Publishing failed"; level = Level.Bad; detail = unit.Error; }
                else if (unit.Paused) { publish = "Publishing paused"; level = Level.Info; }
                else if (unit.Folder is null) { publish = "Not published"; level = Level.Warn; }
                else if (unit.Folder.Pending) { publish = "Publishing…"; level = Level.Info; }
                else { publish = "QR published"; level = Level.Good; }
            }
            else if (configured) { publish = "Not published"; level = Level.Warn; }

            links.TryGetValue(item.Id, out var asset);
            results[item.Id] = new UnitHealth
            {
                UnitId = item.Id, Drawings = drawings, DrawingsUnavailable = unavailable, NoPrint = item.Gate.NoPrint,
                Publish = publish, PublishLevel = level, PublishDetail = detail, FolderLink = link,
                NotesError = notesError, SparePartsError = partsError,
                MaintainXAssetId = asset?.Id, MaintainXName = asset?.Name
            };
        }
        return new HealthReport(results, configured, links.Count > 0, DateTime.UtcNow);
    }
}
