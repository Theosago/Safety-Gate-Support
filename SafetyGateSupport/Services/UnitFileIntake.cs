using System.IO;
using SafetyGateSupport.Models;

namespace SafetyGateSupport.Services;

/// <summary>What a file (or matched pair of files) being added to a unit is.</summary>
public enum IntakeKind { Unknown, Drawing, SignalColumn, Plc, Scanner, Manual, GuidePdf, Photo }

/// <summary>One row of the Add Files list: a single file, or a PDF + DWG / .signal + PDF pair.</summary>
public sealed class IntakeItem
{
    public required IReadOnlyList<string> Files { get; init; }
    public IntakeKind Kind { get; set; }
    /// <summary>The current library file this replaces (archived on save), or null to add it as new.</summary>
    public string? Replaces { get; set; }
    public string Name => string.Join(" + ", Files.Select(Path.GetFileName));
}

public sealed record IntakeCandidate(string Path, string Name);
public sealed record IntakeOutcome(IntakeItem Item, bool Saved, string Message);
public sealed record IntakeProgress(int Done, int Total, string Name);

/// <summary>
/// One way to add files to a unit: the user drops or picks any mix of files, each is recognised
/// (drawing pair, signal column pair, PLC backup, scanner configuration, manual, guide PDF, photo),
/// a same-name current file is offered as the one it replaces, and everything is saved in one go.
/// </summary>
public static class UnitFileIntake
{
    private static readonly string[] ImageTypes = [".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tif", ".tiff", ".heic"];
    private static readonly string[] WordTypes = [".doc", ".docx"];
    private static readonly string[] PlcHints = ["plc", "directsoft", "dsl", "program", "ladder", "backup"];
    private static readonly string[] ScannerHints = ["scanner", "uam", "hokuyo", "lidar", "area sensor"];
    private static readonly string[] PlcTypes = [".prj", ".ecd", ".esp", ".lad", ".zap13", ".zap14", ".zap15", ".zap16", ".zap17", ".zap18", ".zap19", ".ap13", ".ap14", ".ap15", ".ap16", ".ap17", ".ap18", ".ap19"];

    public static string Label(IntakeKind kind) => kind switch
    {
        IntakeKind.Drawing => "Electrical drawing",
        IntakeKind.SignalColumn => "Signal column configuration",
        IntakeKind.Plc => "PLC backup",
        IntakeKind.Scanner => "Scanner configuration",
        IntakeKind.Manual => "Manual or document",
        IntakeKind.GuidePdf => "Extra print in the phone guide",
        IntakeKind.Photo => "Identification photo",
        _ => "What is this?"
    };

    private static string Extension(string path) => Path.GetExtension(path).ToLowerInvariant();
    private static string BaseName(string path) => Path.GetFileNameWithoutExtension(path);
    private static bool Has(IReadOnlyList<string> files, string extension) => files.Any(f => Extension(f) == extension);
    private static bool NameHas(string path, string[] hints) =>
        hints.Any(hint => Path.GetFileNameWithoutExtension(path).Contains(hint, StringComparison.OrdinalIgnoreCase));

    /// <summary>Groups matching pairs and guesses what each file is.</summary>
    public static List<IntakeItem> Classify(IEnumerable<string> paths)
    {
        var files = paths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new List<IntakeItem>();
        string? PdfFor(string path) => files.FirstOrDefault(f => !used.Contains(f) && Extension(f) == ".pdf" &&
            BaseName(f).Equals(BaseName(path), StringComparison.OrdinalIgnoreCase));

        foreach (string path in files.Where(f => Extension(f) is ".dwg" or ".signal"))
        {
            used.Add(path);
            var pair = new List<string> { path };
            if (PdfFor(path) is { } pdf) { used.Add(pdf); pair.Insert(0, pdf); }
            items.Add(new() { Files = pair, Kind = Extension(path) == ".dwg" ? IntakeKind.Drawing : IntakeKind.SignalColumn });
        }
        bool photoTaken = false;
        foreach (string path in files.Where(f => !used.Contains(f)))
        {
            string extension = Extension(path);
            var kind = extension switch
            {
                _ when ImageTypes.Contains(extension) => photoTaken ? IntakeKind.Unknown : IntakeKind.Photo,
                _ when WordTypes.Contains(extension) => IntakeKind.Manual,
                // A PDF is nearly always a manual, even "Hokuyo UAM manual.pdf"; the row can be switched.
                ".pdf" => IntakeKind.Manual,
                _ when NameHas(path, ScannerHints) => IntakeKind.Scanner,
                _ when PlcTypes.Contains(extension) || NameHas(path, PlcHints) => IntakeKind.Plc,
                _ => IntakeKind.Unknown
            };
            if (kind == IntakeKind.Photo) photoTaken = true;
            items.Add(new() { Files = [path], Kind = kind });
        }
        return items;
    }

    /// <summary>The kinds a row can be switched to in its dropdown.</summary>
    public static IReadOnlyList<IntakeKind> Choices(IntakeItem item)
    {
        if (Has(item.Files, ".dwg")) return [IntakeKind.Drawing];
        if (Has(item.Files, ".signal")) return [IntakeKind.SignalColumn];
        string extension = Extension(item.Files[0]);
        if (ImageTypes.Contains(extension)) return [IntakeKind.Photo, IntakeKind.Plc, IntakeKind.Scanner];
        if (WordTypes.Contains(extension)) return [IntakeKind.Manual, IntakeKind.Plc, IntakeKind.Scanner];
        if (extension == ".pdf") return [IntakeKind.Manual, IntakeKind.GuidePdf, IntakeKind.Plc, IntakeKind.Scanner];
        return [IntakeKind.Plc, IntakeKind.Scanner];
    }

    /// <summary>Why a row can't be saved yet, or null when it's ready.</summary>
    public static string? Problem(IntakeItem item, SafetyGate gate, IReadOnlyList<IntakeItem> all)
    {
        if (item.Kind == IntakeKind.Unknown) return "Choose what this file is.";
        if (item.Kind == IntakeKind.Drawing && !(Has(item.Files, ".pdf") && Has(item.Files, ".dwg")))
            return "A drawing needs its PDF and DWG with the same name. Add the other file too.";
        if (item.Kind == IntakeKind.SignalColumn && !(Has(item.Files, ".pdf") && Has(item.Files, ".signal")))
            return "Add the PDF that goes with this .signal file (same name).";
        if (item.Kind is IntakeKind.Drawing or IntakeKind.SignalColumn or IntakeKind.Scanner && string.IsNullOrWhiteSpace(gate.AssetFolder))
            return "This asset still uses the older folder layout. Organize asset folders in Plant setup first.";
        if (item.Kind == IntakeKind.Photo && all.Count(i => i.Kind == IntakeKind.Photo) > 1)
            return "A unit has one identification photo. Remove the extra images or choose another type.";
        if (item.Kind == IntakeKind.GuidePdf && Extension(item.Files[0]) != ".pdf") return "Only a PDF can go in the phone guide.";
        var missing = item.Files.FirstOrDefault(f => !File.Exists(f));
        return missing is null ? null : $"{Path.GetFileName(missing)} can no longer be found.";
    }

    private static string? Category(IntakeKind kind) => kind switch
    {
        IntakeKind.Drawing => "Electrical Drawings",
        IntakeKind.SignalColumn => DataService.SignalCategory,
        IntakeKind.Plc => "PLC",
        IntakeKind.Scanner => "Scanner Configurations",
        _ => null
    };

    /// <summary>Current files on this unit that a row of this kind could replace.</summary>
    public static IReadOnlyList<IntakeCandidate> Candidates(DataService data, SafetyGate gate, SafetySystem unit,
        IReadOnlyList<ResourceDefinition> resources, IntakeKind kind)
    {
        if (Category(kind) is not { } category) return [];
        var found = new List<IntakeCandidate>();
        foreach (var resource in data.ResourcesFor(gate, unit, resources)
            .Where(r => r.StorageMode == "Asset" && AssetFileLayout.Category(r) == category))
        {
            if (!Directory.Exists(data.ResourceCurrentFolder(resource, gate))) continue;
            foreach (string path in data.GetResourceFiles(resource, gate))
            {
                string name = Path.GetFileName(path);
                if (name.StartsWith('.')) continue;
                if (kind == IntakeKind.Drawing && !(Extension(path) == ".pdf" && resource.DrawingPairs.Any(p => p.Pdf.Equals(name, StringComparison.OrdinalIgnoreCase)))) continue;
                if (kind == IntakeKind.SignalColumn && Extension(path) != ".signal") continue;
                found.Add(new(path, name));
            }
        }
        return found.DistinctBy(c => c.Path, StringComparer.OrdinalIgnoreCase).OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>A current file with the same name is taken to be the previous revision.</summary>
    public static string? SuggestReplacement(IntakeItem item, IReadOnlyList<IntakeCandidate> candidates)
    {
        string key = item.Kind switch
        {
            IntakeKind.Drawing => item.Files.First(f => Extension(f) == ".pdf" || Extension(f) == ".dwg"),
            IntakeKind.SignalColumn => item.Files.First(f => Extension(f) == ".signal"),
            _ => item.Files[0]
        };
        return item.Kind switch
        {
            IntakeKind.Drawing or IntakeKind.SignalColumn => candidates.FirstOrDefault(c => BaseName(c.Path).Equals(BaseName(key), StringComparison.OrdinalIgnoreCase))?.Path,
            IntakeKind.Plc or IntakeKind.Scanner => candidates.FirstOrDefault(c => c.Name.Equals(Path.GetFileName(key), StringComparison.OrdinalIgnoreCase))?.Path,
            _ => null
        };
    }

    /// <summary>
    /// Saves every row. A row that fails is reported and the rest still save. New files go to
    /// <paramref name="unitIds"/>; replacements keep the units the old file already covered.
    /// Returns the outcomes and the units whose files changed (for publishing).
    /// </summary>
    public static (IReadOnlyList<IntakeOutcome> Outcomes, IReadOnlyCollection<string> Affected) Save(DataService data, SafetyGate gate,
        SafetySystem unit, IReadOnlyList<IntakeItem> items, IReadOnlyCollection<string> unitIds, IProgress<IntakeProgress>? progress = null)
    {
        var outcomes = new List<IntakeOutcome>();
        var affected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targets = unitIds.Count == 0 ? [unit.Id] : unitIds.ToList();
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            progress?.Report(new(i, items.Count, item.Name));
            try
            {
                if (Problem(item, gate, items) is { } problem) throw new InvalidOperationException(problem);
                string message = SaveOne(data, gate, unit, item, targets, affected);
                outcomes.Add(new(item, true, message));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or NotSupportedException or ArgumentException)
            {
                outcomes.Add(new(item, false, error.Message));
            }
        }
        progress?.Report(new(items.Count, items.Count, ""));
        return (outcomes, affected);
    }

    private static string SaveOne(DataService data, SafetyGate gate, SafetySystem unit, IntakeItem item, List<string> targets, HashSet<string> affected)
    {
        string first = item.Files[0];
        switch (item.Kind)
        {
            case IntakeKind.Drawing:
            {
                var resources = data.LoadResources();
                var drawings = data.ResourcesFor(gate, unit, resources).Where(r => AssignedDrawings.IsDrawing(r) && r.StorageMode == "Asset").ToList();
                if (item.Replaces is { } old)
                {
                    var resource = drawings.FirstOrDefault(r => Path.GetFullPath(data.ResourceCurrentFolder(r, gate))
                        .Equals(Path.GetDirectoryName(Path.GetFullPath(old)), StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException("The drawing being replaced is no longer on this unit. Reload and try again.");
                    var record = resources.First(r => r.Id == resource.Id);
                    var scope = record.FileScope(Path.GetFileName(old)) ?? throw new InvalidOperationException("The drawing being replaced is no longer current.");
                    var covered = data.AssetFileUnits(gate, record).Where(u => scope.Count == 0 || scope.Contains(u.Id, StringComparer.OrdinalIgnoreCase)).Select(u => u.Id).ToArray();
                    var result = data.SaveDrawingPair(resource, gate, unit, item.Files, old, unitIds: covered, expectedReplacementUnits: covered);
                    affected.UnionWith(result.UnitIds);
                    return $"Replaced {Path.GetFileName(old)}; the previous pair is archived.";
                }
                var view = drawings.FirstOrDefault() ?? AssetFileLayout.Create(gate, "Electrical Drawings").ForUnit(unit.Id);
                var saved = data.SaveDrawingPair(view, gate, unit, item.Files, unitIds: targets);
                affected.UnionWith(saved.UnitIds);
                return saved.Reused ? "Already in the library; linked to the chosen units." : "Drawing added.";
            }
            case IntakeKind.SignalColumn:
            {
                string signal = item.Files.First(f => Extension(f) == ".signal"), pdf = item.Files.First(f => Extension(f) == ".pdf");
                var units = item.Replaces is null ? targets : data.SignalPairUnits(gate, item.Replaces).Linked.ToList();
                data.SaveSignalPair(gate, unit, signal, pdf, item.Replaces, units);
                affected.UnionWith(units);
                return item.Replaces is null ? "Configuration added." : $"Replaced {Path.GetFileName(item.Replaces)}; the previous pair is archived.";
            }
            case IntakeKind.Plc or IntakeKind.Scanner:
            {
                string category = Category(item.Kind)!;
                if (item.Replaces is { } old)
                {
                    var view = data.ResourcesFor(gate, unit, data.LoadResources())
                        .FirstOrDefault(r => r.StorageMode == "Asset" && AssetFileLayout.Category(r) == category)
                        ?? throw new InvalidOperationException("The file being replaced is no longer on this unit.");
                    data.ReplaceAssetFile(view, gate, old, first);
                    affected.UnionWith(item.Kind == IntakeKind.Plc ? data.LoadSystems().Where(u => u.GateId == gate.Id).Select(u => u.Id) : targets);
                    return $"Replaced {Path.GetFileName(old)}; the previous file is archived.";
                }
                string path = data.AssignAssetFile(gate, unit, first, category);
                if (item.Kind == IntakeKind.Scanner && (targets.Count != 1 || !targets[0].Equals(unit.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    var view = data.LoadResources().First(r => r.GateId == gate.Id && r.StorageMode == "Asset" && AssetFileLayout.Category(r) == category).ForUnit(unit.Id);
                    data.SetAssetFileUnits(view, gate, Path.GetFileName(path), targets);
                }
                affected.UnionWith(item.Kind == IntakeKind.Plc ? data.LoadSystems().Where(u => u.GateId == gate.Id).Select(u => u.Id) : targets);
                return item.Kind == IntakeKind.Plc ? "PLC backup added for the whole asset." : "Scanner configuration added.";
            }
            case IntakeKind.Manual:
            {
                var (_, _, errors) = SupportLibraryService.ImportDocuments(data, [first]);
                if (errors.Count > 0) throw new InvalidOperationException(errors[0]);
                var manuals = data.LoadManualRecords();
                var manual = manuals.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.FilePath) && SameBytes(data.Resolve(m.FilePath), first))
                    ?? throw new IOException("The document was imported but could not be found in the manual list.");
                foreach (var target in data.LoadSystems().Where(u => targets.Contains(u.Id, StringComparer.OrdinalIgnoreCase)))
                {
                    var ids = DataService.ManualIdsFor(target, manuals);
                    if (!ids.Contains(manual.Id, StringComparer.OrdinalIgnoreCase)) data.SaveUnitManuals(target.Id, [.. ids, manual.Id]);
                }
                return "Manual added.";
            }
            case IntakeKind.GuidePdf:
                OperatorPublishingState.SaveGuidePdf(data, Path.GetFullPath(data.SharedRoot), gate.Id, targets, first, null);
                OperatorDrivePublisher.RequestFullPass();
                affected.UnionWith(targets);
                return "Added to the phone guide.";
            case IntakeKind.Photo:
                data.SaveIdentificationPhoto(unit.Id, first);
                return "Identification photo saved.";
            default:
                throw new InvalidOperationException("Choose what this file is.");
        }
    }

    private static bool SameBytes(string left, string right)
    {
        try
        {
            var a = new FileInfo(left); var b = new FileInfo(right);
            if (!a.Exists || !b.Exists || a.Length != b.Length) return false;
            return File.ReadAllBytes(left).AsSpan().SequenceEqual(File.ReadAllBytes(right));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}
