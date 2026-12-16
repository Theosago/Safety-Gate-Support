using System.IO;
using System.Text;
using SafetyGateSupport.Models;

namespace SafetyGateSupport.Services;

public sealed record MaintainXExportProgress(int Done, int Total, string Name);
public sealed record MaintainXExportResult(string Folder, int Assets, int Parts, int Files, IReadOnlyList<string> Skipped, int UnitsMissingSomething = 0);

/// <summary>
/// Writes the library out in MaintainX's import formats, for importing by hand:
/// "1 MaintainX assets.csv" (each asset, with its units as sub-assets), "2 MaintainX parts.csv"
/// (parts linked to those assets by name), and an "Attachments" folder with one folder per asset or
/// unit holding exactly the files to attach there. Nothing in the library is changed.
/// </summary>
public static class MaintainXExport
{
    public const string AssetsFile = "1 MaintainX assets.csv";
    public const string PartsFile = "2 MaintainX parts.csv";
    public const string ChecklistFile = "3 Attachment checklist.csv";
    public const string MissingFile = "4 Missing items.csv";
    public const string AttachmentsFolder = "Attachments";

    private sealed record Row(string Name, string Parent, string Description, string Type, string Model, string Location);

    public static MaintainXExportResult Export(DataService data, string destination, IProgress<MaintainXExportProgress>? progress = null,
        CancellationToken token = default)
    {
        string folder = Path.Combine(destination, $"MaintainX export {DateTime.Now:yyyy-MM-dd HHmm}");
        for (int i = 2; Directory.Exists(folder); i++) folder = Path.Combine(destination, $"MaintainX export {DateTime.Now:yyyy-MM-dd HHmm} ({i})");
        Directory.CreateDirectory(folder);

        var items = OperatorPublicationSources.ListUnits(data);
        var resources = data.LoadResources();
        var manuals = data.LoadManualRecords();
        var parts = data.LoadParts();
        var rows = new List<Row>();
        var checklist = new List<string[]>();
        var skipped = new List<string>();
        var nameFor = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // unit id -> MaintainX asset name
        var assetDone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var plcDone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missing = new List<string[]>();
        int unitsMissing = 0;
        int files = 0;

        for (int i = 0; i < items.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var item = items[i];
            var gate = item.Gate;
            string assetName = Clean(item.AssetFolder);
            bool whole = item.Unit.IsWholeAsset;
            progress?.Report(new(i, items.Length, $"{assetName} · {item.Unit.UnitDisplay}"));

            // The asset row (once), then each numbered unit as its sub-asset. A whole asset is one row.
            if (assetDone.Add(gate.Id))
                rows.Add(new(assetName, "", Describe(gate, null), gate.EquipmentType.Trim(), gate.Model.Trim(), Location(gate)));
            string unitName = whole ? assetName : Clean($"{item.AssetFolder} - {item.UnitFolder}");
            if (!whole) rows.Add(new(unitName, assetName, Describe(gate, item.Unit), Clean(item.Unit.EquipmentType), gate.Model.Trim(), Location(gate)));
            nameFor[item.Unit.Id] = unitName;

            string assetDir = Path.Combine(folder, AttachmentsFolder, Safe(assetName));
            string unitDir = whole ? assetDir : Path.Combine(assetDir, Safe(item.UnitFolder));

            void Copy(string source, string targetDir, string what, string asset, string? name = null)
            {
                if (!File.Exists(source)) { skipped.Add($"{asset}: {what} {Path.GetFileName(source)} was not found"); return; }
                Directory.CreateDirectory(targetDir);
                string target = Unique(Path.Combine(targetDir, name ?? Path.GetFileName(source)));
                File.Copy(source, target);
                files++;
                checklist.Add([asset, what, Path.GetRelativePath(folder, target)]);
            }

            // What this unit has, for the missing-items list.
            var unitFiles = OperatorPublicationSources.ReadFiles(data, item, resources, token);
            bool Has(string category, string? extension = null) => unitFiles.Any(f => f.Category == category &&
                (extension is null || Path.GetExtension(f.Path).Equals(extension, StringComparison.OrdinalIgnoreCase)));
            bool photo = !string.IsNullOrWhiteSpace(item.Unit.PrimaryPhoto) && File.Exists(data.Resolve(item.Unit.PrimaryPhoto));
            bool manualsAssigned = DataService.ManualIdsFor(item.Unit, manuals).Count > 0;
            bool partsAssigned = DataService.ReplacementPartsFor(item.Unit, parts).Any();
            var gaps = new List<string>();
            string Mark(bool present, string label, bool notNeeded = false)
            {
                if (present) return "Yes";
                if (notNeeded) return "Not needed";
                gaps.Add(label);
                return "MISSING";
            }
            string[] status =
            [
                Mark(Has("Electrical Drawings", ".pdf"), "drawing PDF", gate.NoPrint),
                Mark(Has("Electrical Drawings", ".dwg"), "drawing DWG", gate.NoPrint),
                Mark(Has(DataService.SignalCategory, ".signal"), "signal column config"),
                Mark(Has("PLC"), "PLC backup"),
                Mark(Has("Scanner Configurations"), "scanner config"),
                Mark(photo, "photo"),
                Mark(manualsAssigned, "manuals"),
                Mark(partsAssigned, "spare parts")
            ];
            if (gaps.Count > 0) unitsMissing++;
            missing.Add([assetName, whole ? "Whole asset" : item.UnitFolder, .. status, gaps.Count == 0 ? "Nothing missing" : string.Join(", ", gaps)]);

            if (!string.IsNullOrWhiteSpace(item.Unit.PrimaryPhoto))
                Copy(data.Resolve(item.Unit.PrimaryPhoto), unitDir, "Identification photo", unitName,
                    "Identification photo" + Path.GetExtension(item.Unit.PrimaryPhoto));
            foreach (var file in unitFiles)
            {
                // A PLC backup belongs to the whole asset, so it goes on the asset (once), not on every unit.
                if (file.Category == "PLC")
                {
                    if (plcDone.Add(gate.Id + "|" + file.Path)) Copy(file.Path, assetDir, "PLC backup", assetName);
                    continue;
                }
                Copy(file.Path, unitDir, file.Folder, unitName);
            }
            foreach (var manual in manuals.Where(m => DataService.ManualIdsFor(item.Unit, manuals).Contains(m.Id, StringComparer.OrdinalIgnoreCase)))
                if (!string.IsNullOrWhiteSpace(manual.FilePath))
                    Copy(data.Resolve(manual.FilePath), Path.Combine(unitDir, "Manuals"), "Manual", unitName);
        }

        // Parts, linked to every asset or unit that lists them.
        var partRows = new List<string[]>();
        foreach (var part in parts)
        {
            var linked = items.Where(item => DataService.ReplacementPartsFor(item.Unit, [part]).Any())
                .Select(item => nameFor.GetValueOrDefault(item.Unit.Id)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            string name = Clean(FirstText(part.Description, part.StockroomDescription, part.PartNumber, "Part"));
            var description = new List<string>();
            if (part.PartNumber.Trim().Length > 0) description.Add("Part number: " + part.PartNumber.Trim());
            if (part.Manufacturer.Trim().Length > 0) description.Add("Manufacturer: " + part.Manufacturer.Trim());
            if (part.StockroomDescription.Trim().Length > 0 && part.StockroomDescription.Trim() != name) description.Add("Stockroom: " + part.StockroomDescription.Trim());
            if (part.Notes.Trim().Length > 0) description.Add(part.Notes.Trim());
            partRows.Add([
                name, Clean(part.PartNumber), Clean(part.Site), Clean(part.BinLocation),
                part.ReportedQuantity?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "",
                string.Join("|", linked.Select(n => n.Replace("|", "/"))), Limit(string.Join(". ", description), 4096)
            ]);
        }

        WriteCsv(Path.Combine(folder, AssetsFile), ["Asset", "Parent Asset", "Description", "Asset Type", "Model", "Location"],
            rows.Select(r => new[] { r.Name, r.Parent, r.Description, r.Type, r.Model, r.Location }));
        WriteCsv(Path.Combine(folder, PartsFile), ["Part name", "Part number", "Location Name", "Area", "Quantity", "Assets", "Description"], partRows);
        WriteCsv(Path.Combine(folder, ChecklistFile), ["Attach to asset", "File type", "File"], checklist);
        WriteCsv(Path.Combine(folder, MissingFile),
            ["Asset", "Unit", "Drawing PDF", "Drawing DWG", "Signal column config", "PLC backup", "Scanner config", "Photo", "Manuals", "Spare parts", "Missing"],
            missing.OrderBy(row => row[^1] == "Nothing missing").ToList());
        File.WriteAllText(Path.Combine(folder, "Read me first.txt"), ReadMe(rows.Count, partRows.Count, files, skipped), Encoding.UTF8);
        progress?.Report(new(items.Length, items.Length, ""));
        return new(folder, rows.Count, partRows.Count, files, skipped, unitsMissing);
    }

    private static string Describe(SafetyGate gate, SafetySystem? unit)
    {
        var parts = new List<string>();
        if (gate.Manufacturer.Trim().Length > 0) parts.Add("Manufacturer: " + gate.Manufacturer.Trim());
        if (unit is not null && !string.IsNullOrWhiteSpace(unit.DisplayName)) parts.Add(unit.DisplayName.Trim());
        if (gate.Category.Trim().Length > 0) parts.Add("Area: " + gate.Category.Trim());
        if (gate.PlcModel.Trim().Length > 0) parts.Add("PLC: " + gate.PlcModel.Trim() + (gate.PlcAddress.Trim().Length > 0 ? " at " + gate.PlcAddress.Trim() : ""));
        if (unit is null && gate.NoPrint) parts.Add("No electrical print for this equipment.");
        return Limit(string.Join(". ", parts), 4096);
    }

    private static string Location(SafetyGate gate) => Clean(FirstText(gate.Location, gate.Category, ""));
    private static string FirstText(params string[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "";
    private static string Clean(string? value) => Limit((value ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim(), 255);
    private static string Limit(string value, int length) => value.Length <= length ? value : value[..length];

    private static string Safe(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']).ToHashSet();
        string safe = new string(name.Select(c => invalid.Contains(c) ? '-' : c).ToArray()).Trim().TrimEnd('.');
        return safe.Length == 0 ? "Unnamed" : safe;
    }

    private static string Unique(string path)
    {
        string candidate = path;
        for (int i = 2; File.Exists(candidate); i++)
            candidate = Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)} ({i}){Path.GetExtension(path)}");
        return candidate;
    }

    private static void WriteCsv(string path, string[] header, IEnumerable<string[]> rows)
    {
        static string Field(string value) =>
            value.IndexOfAny([',', '"', '\n', '\r']) >= 0 || value.StartsWith(' ') || value.EndsWith(' ') ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
        var text = new StringBuilder();
        text.AppendLine(string.Join(",", header.Select(Field)));
        foreach (var row in rows) text.AppendLine(string.Join(",", row.Select(Field)));
        File.WriteAllText(path, text.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));   // BOM so Excel keeps the characters
    }

    private static string ReadMe(int assets, int parts, int files, IReadOnlyList<string> skipped)
    {
        var text = new StringBuilder();
        text.AppendLine("MAINTAINX IMPORT — exported from Gate Command " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
        text.AppendLine();
        text.AppendLine($"{assets} asset rows, {parts} parts, {files} files to attach.");
        text.AppendLine($"\"{MissingFile}\" lists what each asset or unit is still missing (drawing, signal column, PLC,");
        text.AppendLine("scanner, photo, manuals, spare parts), with the units missing something at the top.");
        text.AppendLine();
        text.AppendLine("Do these in order:");
        text.AppendLine();
        text.AppendLine($"1. Assets: in MaintainX open Assets, New Asset > Import, and upload \"{AssetsFile}\".");
        text.AppendLine("   Each asset comes first, then its units as sub-assets (Parent Asset). A whole asset is one row.");
        text.AppendLine("   Check the column matching screen, then import. Every import creates NEW assets: if any of these");
        text.AppendLine("   are already in MaintainX, delete those rows from the file first or you will get duplicates.");
        text.AppendLine();
        text.AppendLine($"2. Parts: in Parts, import \"{PartsFile}\" AFTER the assets. The Assets column links each part");
        text.AppendLine("   to its assets by exact name (separated by |). A name that doesn't match creates a new asset,");
        text.AppendLine("   so import the assets first and don't rename them in between.");
        text.AppendLine();
        text.AppendLine($"3. Files: open the \"{AttachmentsFolder}\" folder. Each folder is named exactly like its asset in MaintainX.");
        text.AppendLine("   Files directly in an asset's folder (like its PLC backup) go on the asset; each unit's subfolder");
        text.AppendLine("   goes on that unit's sub-asset.");
        text.AppendLine("   Open that asset in MaintainX, edit it, and drag the folder's files into its attachments.");
        text.AppendLine("   The identification photo can also be set as the asset's picture.");
        text.AppendLine($"   \"{ChecklistFile}\" lists every file and the asset it goes on, so you can tick them off.");
        if (skipped.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("Files listed in the library but not found on Q: (not exported):");
            foreach (var line in skipped) text.AppendLine("  - " + line);
        }
        return text.ToString();
    }
}
