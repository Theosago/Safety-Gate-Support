using System.Security.Cryptography;
using System.Text.Json;

namespace GateCommand.Core;

public enum Severity { Problem, Warning, Tip }
public enum FixAction { None, OpenUnit, OpenUnitDrawings, OpenUnitParts, LinkMaintainX, OpenSetup, OpenPublishing }

public sealed record Finding(Severity Severity, string Category, string Title, string Detail, string? UnitId = null, FixAction Action = FixAction.OpenUnit)
{
    public string SeverityLabel => Severity switch { Severity.Problem => "Problem", Severity.Warning => "Warning", _ => "Tip" };
    public string ActionLabel => Action switch
    {
        FixAction.OpenUnit => "Open unit",
        FixAction.OpenUnitDrawings => "Open drawing",
        FixAction.OpenUnitParts => "Open parts",
        FixAction.LinkMaintainX => "Link in MaintainX",
        FixAction.OpenSetup => "Open Plant Setup",
        FixAction.OpenPublishing => "Open QR publishing",
        _ => ""
    };
}

public sealed record DoctorReport(DateTime RunUtc, IReadOnlyList<Finding> Findings, int UnitsChecked, int FilesChecked)
{
    public int Problems => Findings.Count(f => f.Severity == Severity.Problem);
    public int Warnings => Findings.Count(f => f.Severity == Severity.Warning);
    public int Tips => Findings.Count(f => f.Severity == Severity.Tip);

    private static string FilePath => Path.Combine(AppState.Folder, "doctor-report.json");
    public void Save()
    {
        try { Directory.CreateDirectory(AppState.Folder); File.WriteAllText(FilePath, JsonSerializer.Serialize(this)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
    public static DoctorReport? LoadLast()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<DoctorReport>(File.ReadAllText(FilePath)) : null; }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }
}

/// <summary>
/// A read-only check of the shared library. It never changes files or records; every finding points
/// at the normal place in the app (or Plant setup) where a person fixes it.
/// </summary>
public static class LibraryDoctor
{
    private const long MaxHashBytes = 150L * 1024 * 1024;

    public static DoctorReport Run(DataService data, LibrarySnapshot snapshot, HealthReport health, IProgress<string>? progress, CancellationToken token)
    {
        var findings = new List<Finding>();
        int files = 0;

        // Records that point nowhere.
        foreach (var orphan in snapshot.OrphanUnits)
            findings.Add(new(Severity.Problem, "Records", "Unit belongs to a missing asset",
                $"Unit {orphan.UnitNumber ?? "?"} ({orphan.Id}) refers to an asset record that no longer exists, so it is hidden everywhere.", null, FixAction.OpenSetup));
        foreach (var gate in snapshot.Gates.Where(g => snapshot.UnitsOf(g.Id).Count == 0))
            findings.Add(new(Severity.Tip, "Records", $"{gate.AssetDisplay} has no units", "The asset record exists but no unit uses it.", null, FixAction.OpenSetup));

        // Legacy storage blocks paired drawing uploads.
        foreach (var gate in snapshot.Gates)
        {
            bool legacy = snapshot.Resources.Any(r => r.GateId.Equals(gate.Id, StringComparison.OrdinalIgnoreCase) && r.StorageMode != "Asset" && AssignedDrawings.IsDrawing(r));
            if (legacy || (string.IsNullOrWhiteSpace(gate.AssetFolder) && snapshot.UnitsOf(gate.Id).Count > 0))
                findings.Add(new(Severity.Tip, "Drawings", $"{gate.AssetDisplay}: asset folders not organized",
                    "Paired PDF + DWG uploads need the organized asset layout. Use Plant setup → Library & software → Organize asset folders.",
                    snapshot.UnitsOf(gate.Id).FirstOrDefault()?.Id, FixAction.OpenSetup));
        }

        var checkedPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int index = 0;
        foreach (var item in snapshot.Items)
        {
            token.ThrowIfCancellationRequested();
            progress?.Report($"Checking {item.Title} ({++index} of {snapshot.Items.Count})…");
            var unitHealth = health.For(item.Id);

            // Identification photo.
            if (string.IsNullOrWhiteSpace(item.Unit.PrimaryPhoto))
                findings.Add(new(Severity.Tip, "Photos", $"{item.Title}: no identification photo", "Technicians confirm the unit from its photo. Add one from the unit page.", item.Id));
            else if (item.PhotoPath.Length > 0 && !File.Exists(item.PhotoPath))
                findings.Add(new(Severity.Warning, "Photos", $"{item.Title}: photo file is missing", "The record points to " + item.Unit.PrimaryPhoto + ", which is not on the shared library.", item.Id));

            // Drawings.
            if (unitHealth is not null)
            {
                if (unitHealth.DrawingsUnavailable)
                    findings.Add(new(Severity.Problem, "Drawings", $"{item.Title}: drawing folder unreachable", "The folder for this unit's electrical drawings could not be read.", item.Id, FixAction.OpenUnitDrawings));
                else if (unitHealth.MissingDrawing)
                    findings.Add(new(Severity.Warning, "Drawings", $"{item.Title}: no electrical drawing", "Upload the PDF and DWG pair from the unit's Drawing tab.", item.Id, FixAction.OpenUnitDrawings));

                foreach (var drawing in unitHealth.Drawings.Where(d => d.Resource is not null && Path.GetExtension(d.Path).Equals(".pdf", StringComparison.OrdinalIgnoreCase)))
                {
                    if (!checkedPairs.Add(drawing.Path)) continue;
                    files++;
                    try
                    {
                        var status = DrawingPairStatus.Check(data, item.Gate, drawing.Resource!, drawing.Path, token);
                        if (status.NeedsAttention && status.Message.Contains("missing", StringComparison.OrdinalIgnoreCase))
                            findings.Add(new(Severity.Warning, "Drawings", $"{item.Title}: {Path.GetFileName(drawing.Path)}", status.Message, item.Id, FixAction.OpenUnitDrawings));
                        else if (status.NeedsAttention && !status.Message.StartsWith("PDF/DWG companions found", StringComparison.Ordinal))
                            findings.Add(new(Severity.Tip, "Drawings", $"{item.Title}: {Path.GetFileName(drawing.Path)}", status.Message, item.Id, FixAction.OpenUnitDrawings));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        findings.Add(new(Severity.Warning, "Drawings", $"{item.Title}: {Path.GetFileName(drawing.Path)} unreadable", error.Message, item.Id, FixAction.OpenUnitDrawings));
                    }
                    try
                    {
                        var info = new FileInfo(drawing.Path);
                        if (info.Exists && info.Length <= MaxHashBytes)
                        {
                            using var stream = new FileStream(drawing.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                            hashes[drawing.Path] = Convert.ToHexString(SHA256.HashData(stream));
                        }
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }

                // QR publishing.
                if (unitHealth.PublishLevel == Level.Bad)
                    findings.Add(new(Severity.Problem, "QR publishing", $"{item.Title}: publishing failed", unitHealth.PublishDetail ?? "The last publish attempt failed.", item.Id, FixAction.OpenPublishing));
                else if (health.PublishingConfigured && unitHealth.PublishLevel == Level.Warn)
                    findings.Add(new(Severity.Tip, "QR publishing", $"{item.Title}: not published for operators", "This unit has no QR folder yet. Publish all units from Publish & print QR.", item.Id, FixAction.OpenPublishing));
                if (!string.IsNullOrWhiteSpace(unitHealth.NotesError))
                    findings.Add(new(Severity.Warning, "QR publishing", $"{item.Title}: phone notes not syncing", unitHealth.NotesError!, item.Id, FixAction.OpenPublishing));
                if (!string.IsNullOrWhiteSpace(unitHealth.SparePartsError))
                    findings.Add(new(Severity.Warning, "QR publishing", $"{item.Title}: spare-parts PDF not updated", unitHealth.SparePartsError!, item.Id, FixAction.OpenPublishing));

                if (health.MaintainXInUse && unitHealth.MaintainXAssetId is null)
                    findings.Add(new(Severity.Tip, "MaintainX", $"{item.Title}: not linked to MaintainX", "Link the unit to its MaintainX asset so its work orders show here.", item.Id, FixAction.LinkMaintainX));
            }

            // Parts the unit lists but the catalog no longer has.
            if (item.Unit.ReplacementPartIds is { Count: > 0 } partIds)
            {
                int missing = partIds.Count(id => !snapshot.Parts.Any(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)));
                if (missing > 0)
                    findings.Add(new(Severity.Warning, "Parts", $"{item.Title}: {missing} listed part{(missing == 1 ? "" : "s")} no longer in the catalog",
                        "Choose the unit's spare parts again to clear entries that were deleted from the catalog.", item.Id, FixAction.OpenUnitParts));
            }
        }

        // Identical prints stored more than once (often uploaded separately before shared links existed).
        foreach (var group in hashes.GroupBy(p => p.Value).Where(g => g.Count() > 1))
        {
            var paths = group.Select(g => g.Key).ToList();
            var owners = snapshot.Items.Where(i => health.For(i.Id)?.Drawings.Any(d => paths.Contains(d.Path, StringComparer.OrdinalIgnoreCase)) == true).ToList();
            findings.Add(new(Severity.Tip, "Drawings", $"Same print stored {paths.Count} times: {Path.GetFileName(paths[0])}",
                "Identical PDF content exists in separate files for " + string.Join(", ", owners.Select(o => o.Title).Distinct().Take(6)) +
                ". Consider uploading it once and linking every unit it covers, so a revision only has to be made once.",
                owners.FirstOrDefault()?.Id, FixAction.OpenUnitDrawings));
        }

        // Catalog quality.
        progress?.Report("Checking parts and manuals…");
        foreach (var part in snapshot.Parts)
        {
            if (snapshot.UnitsUsing(part).Count == 0) continue;
            if (part.LocationValue.Length == 0)
                findings.Add(new(Severity.Tip, "Parts", $"{part.Description}: no bin location", "Operators and the QR spare-parts sheet show where to find each part. Import it from the stockroom or add the bin in Plant setup → Parts.", snapshot.UnitsUsing(part)[0].Id, FixAction.OpenSetup));
        }
        foreach (var manual in snapshot.Manuals)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(manual.FilePath)) continue;
            files++;
            try
            {
                if (!File.Exists(data.Resolve(manual.FilePath)))
                    findings.Add(new(Severity.Warning, "Manuals", $"Manual file missing: {manual.Title}", manual.FilePath + " is not on the shared library.", null, FixAction.OpenSetup));
            }
            catch (Exception error) when (error is ArgumentException or IOException) { }
        }

        var ordered = findings.OrderBy(f => f.Severity).ThenBy(f => f.Category, StringComparer.CurrentCulture).ThenBy(f => f.Title, StringComparer.CurrentCulture).ToList();
        return new DoctorReport(DateTime.UtcNow, ordered, snapshot.Items.Count, files);
    }
}
