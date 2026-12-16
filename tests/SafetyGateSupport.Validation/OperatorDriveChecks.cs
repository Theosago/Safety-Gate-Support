using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using SafetyGateSupport.Models;
using SafetyGateSupport.Services;
using SafetyGateSupport.TestFixtures;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Actions;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using ZXing;

namespace SafetyGateSupport.Validation;

internal static class OperatorDriveChecks
{
    internal static IEnumerable<(string Name, Action Check)> Cases =>
    [
        ("Drive publishing creates and updates unit folders, guides and original electrical PDFs in place", () => PublishLibraryAsync().GetAwaiter().GetResult()),
        ("The previous pilot's Drive folder, drawing and notes IDs survive upgrade and a renamed upload", () => ImportPilotAsync().GetAwaiter().GetResult()),
        ("Shared drawing coverage updates every linked Drive guide and clears removed drawings", () => SharedDrawingPublicationAsync().GetAwaiter().GetResult()),
        ("A shared supplemental PDF appears in exactly the selected units and updates their guides in place", () => SharedGuidePdfAsync().GetAwaiter().GetResult()),
        ("Removing a guide PDF affects one unit, archives the last copy and rebuilds the Drive guide in place", () => RemoveGuidePdfAsync().GetAwaiter().GetResult()),
        ("Spare parts follow unit assignments and keep each item's last confirmed scan in the original Drive PDF", () => SparePartsAsync().GetAwaiter().GetResult()),
        ("Operator notes sync to and from the phone document while preserving previous edits", SharedNotesSyncAsyncTest),
        ("Light column configurations add a drawn chart and their PDF sheet to covered units' QR guides only", () => LightColumnAsync().GetAwaiter().GetResult()),
        ("Batch QR sheets contain every stable unit URL across multiple print pages", CheckQrLabels),
        ("A save waits for a busy library lock instead of failing, and background work skips its turn", LibraryLockWaits),
        ("Automatic publishing skips an unchanged library and reads every unit again after a shared change", () => AutomaticPublishingSkipsUnchangedAsync().GetAwaiter().GetResult()),
        ("An asset can be marked as having no print, from the record or when it is added, and the mark can be cleared", NoPrintAssets),
        ("A whole asset's identification photo is saved at once and keeps the rest of the unit record", WholeAssetPhoto),
        ("The QR folder holds one guide and a Files folder with the drawing + DWG, signal column, PLC and scanner files", () => SimplifiedFolderAsync().GetAwaiter().GetResult()),
        ("Files edited or added on Drive come back into the library; old revisions are archived", () => TwoWayFilesAsync().GetAwaiter().GetResult()),
        ("Upgrading a QR folder from the old layout keeps every Drive ID and leaves only the guide and Files", () => UpgradeOldLayoutAsync().GetAwaiter().GetResult()),
        ("Add Files recognises pairs, PLC, scanner and manual files, replaces same-name revisions and saves the rest when a row has a problem", AddFilesIntake),
        ("Export for MaintainX writes assets with units as sub-assets, parts linked by name, and a folder of files per asset", MaintainXExportFiles),
        ("Larger electrical PDFs open a resumable upload and preserve their file ID on update", () => ResumablePdfAsync().GetAwaiter().GetResult())
    ];

    private static void LibraryLockWaits()
    {
        using var library = new Fixture();
        using var holding = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            using var lease = library.Data.AcquireAssetWriteLock();
            holding.Set();
            Thread.Sleep(600);
        });
        Require(holding.Wait(TimeSpan.FromSeconds(10)), "The background save never took the library lock.");
        Require(library.Data.TryAcquireAssetWriteLock(TimeSpan.FromMilliseconds(50)) is null,
            "Background work should give up quickly while someone else holds the library lock.");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using (library.Data.AcquireAssetWriteLock())
            Require(clock.Elapsed >= TimeSpan.FromMilliseconds(300), "The second save should have waited for the first to finish.");
        holder.GetAwaiter().GetResult();

        // A lock held longer than the allowed wait is still reported, with nothing changed.
        var previous = DataService.AssetLockWait;
        DataService.AssetLockWait = TimeSpan.FromMilliseconds(150);
        holding.Reset();
        using var release = new ManualResetEventSlim();
        var stuck = Task.Run(() => { using var lease = library.Data.AcquireAssetWriteLock(); holding.Set(); release.Wait(TimeSpan.FromSeconds(10)); });
        try
        {
            Require(holding.Wait(TimeSpan.FromSeconds(10)), "The long save never took the library lock.");
            bool reported = false;
            try { using var lease = library.Data.AcquireAssetWriteLock(); }
            catch (IOException error) { reported = error.Message.Contains("still busy", StringComparison.Ordinal); }
            Require(reported, "A save that cannot get the lock in time should explain that the library is busy.");
        }
        finally { DataService.AssetLockWait = previous; release.Set(); stuck.GetAwaiter().GetResult(); }
        using (library.Data.AcquireAssetWriteLock()) { }
    }

    private static async Task AutomaticPublishingSkipsUnchangedAsync()
    {
        using var library = new Fixture();
        using var drive = new FakeDrive();
        using var http = new HttpClient(drive);
        var publisher = new OperatorDrivePublisher(new(http, _ => Task.FromResult("fixture")), (_, _) => Task.FromResult<UnitGuidePhoto?>(null));
        var state = new OperatorPublishingState { PublishAll = true };
        var yieldBefore = OperatorDrivePublisher.YieldBetweenUnits;
        OperatorDrivePublisher.YieldBetweenUnits = TimeSpan.Zero;
        try
        {
            library.AddPair(library.Units[0], "Asset 1066 Unit 2", 0);
            var first = await publisher.RunAsync(library.Data, library.Root, state, false, null, default, automatic: true);
            Require(first.Issues == 0 && first.Published == 2, "The first automatic check should publish both units.");
            Require(await SettlesAsync(), "An unchanged library should soon skip the per-unit pass entirely, without publishing anything again.");
            var manual = await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
            Require(manual.Current == 2, "A manual check still reads every unit.");

            // A drawing saved on any PC changes the shared records, so the next automatic check reads every unit.
            library.AddPair(library.Units[1], "Asset 1066 Unit 3", 0);
            var changed = await publisher.RunAsync(library.Data, library.Root, state, false, null, default, automatic: true);
            Require(changed.Issues == 0 && changed.Published >= 1 && changed.Published + changed.Current == 2,
                "A shared change should be picked up by the next automatic check.");
            Require(await SettlesAsync(), "The library should settle again after the change.");

            // A drawing saved on this PC asks for a full pass even before the records are compared.
            OperatorDrivePublisher.RequestFullPass();
            var requested = await publisher.RunAsync(library.Data, library.Root, state, false, null, default, automatic: true);
            Require(requested.Current == 2, "A requested full pass should read every unit.");
        }
        finally { OperatorDrivePublisher.YieldBetweenUnits = yieldBefore; }

        async Task<bool> SettlesAsync()
        {
            for (int i = 0; i < 5; i++)
            {
                var run = await publisher.RunAsync(library.Data, library.Root, state, false, null, default, automatic: true);
                if (run.Published != 0 || run.Issues != 0) return false;
                if (run is { Current: 0 }) return true;
            }
            return false;
        }
    }

    private sealed record FilesFixture(Fixture Library, FakeDrive Drive, OperatorDrivePublisher Publisher, OperatorPublishingState State,
        DataService.PairUploadResult Drawing, string Plc, string Scanner, (string Signal, string Pdf) Signal) : IDisposable
    {
        internal OperatorUnitPublication Entry(int unit) => State.Units[Library.Units[unit].Id];
        internal Task<OperatorPublishSummary> RunAsync() => Publisher.RunAsync(Library.Data, Library.Root, State, false, null, default, automatic: true);
        public void Dispose() { Drive.Dispose(); Library.Dispose(); }
    }

    private static FilesFixture BuildFilesFixture()
    {
        var library = new Fixture();
        var drive = new FakeDrive();
        var publisher = new OperatorDrivePublisher(new(new HttpClient(drive), _ => Task.FromResult("fixture")), (_, _) => Task.FromResult<UnitGuidePhoto?>(null));
        var drawing = library.AddPair(library.Units[0], "Unit 2 wiring", 0, unitIds: [library.Units[0].Id]);
        string source = Path.Combine(library.DirectoryPath, "sources");
        Directory.CreateDirectory(source);
        string plc = Path.Combine(source, "Gate PLC backup.zip"), scanner = Path.Combine(source, "Unit 2 scanner.uam");
        File.WriteAllBytes(plc, [1, 2, 3, 4]);
        File.WriteAllBytes(scanner, [9, 8, 7]);
        string plcPath = library.Data.AssignAssetFile(library.Gate, library.Units[0], plc, "PLC");
        string scannerPath = library.Data.AssignAssetFile(library.Gate, library.Units[0], scanner, "Scanner Configurations");
        string signal = Path.Combine(source, "Column.signal"), sheet = Path.Combine(source, "Column.pdf");
        File.WriteAllBytes(signal, SignalFixture());
        File.WriteAllBytes(sheet, DrawingPdfFixture.TextPage(0));
        var pair = library.Data.SaveSignalPair(library.Gate, library.Units[0], signal, sheet);
        return new(library, drive, publisher, new OperatorPublishingState { PublishAll = true }, drawing, plcPath, scannerPath, pair);
    }

    private static async Task SimplifiedFolderAsync()
    {
        using var f = BuildFilesFixture();
        var yieldBefore = OperatorDrivePublisher.YieldBetweenUnits;
        OperatorDrivePublisher.YieldBetweenUnits = TimeSpan.Zero;
        try
        {
            var run = await f.RunAsync();
            Require(run.Issues == 0 && run.Published == 2, "Publishing should succeed: " + string.Join("; ", f.State.Units.Values.Select(u => u.Error).OfType<string>()));
            var unit = f.Entry(0);
            Require(f.Drive.Children(unit.Folder!.Id).Select(i => i.Name).Order().SequenceEqual(["1 Unit guide.pdf", "Files"]),
                "The QR folder should hold one guide and one Files folder.");
            Require(f.Drive.Children(unit.FilesFolder!.Id).Where(i => i.MimeType == FakeDrive.Folder).Select(i => i.Name).Order()
                .SequenceEqual(["Electrical drawing", "PLC", "Scanner", "Signal column"]), "Files should have the four subfolders.");
            string[] Names(OperatorUnitPublication entry, string folder) => f.Drive.Children(entry.FileFolders[folder].Id).Select(i => i.Name).Order().ToArray();
            Require(Names(unit, "Electrical drawing").SequenceEqual(["Unit 2 wiring.dwg", "Unit 2 wiring.pdf"]) &&
                f.Drive.Items[unit.Electrical!.Id].Name == "Unit 2 wiring.pdf", "The drawing PDF and DWG should be in Electrical drawing.");
            Require(Names(unit, "PLC").SequenceEqual(["Gate PLC backup.zip"]) && Names(unit, "Scanner").SequenceEqual(["Unit 2 scanner.uam"]) &&
                Names(unit, "Signal column").SequenceEqual(["Column.pdf", "Column.signal"]), "PLC, scanner and signal column files should be in their folders.");
            Require(f.Drive.Items[f.Entry(0).Files.Values.Single(x => x.Folder == "PLC").Id].Bytes!.SequenceEqual(File.ReadAllBytes(f.Plc)),
                "The PLC backup should keep its exact bytes.");

            // The guide's "Send these files to my laptop" link fills in an email with the Files and top folder links.
            string mail = OperatorPublishingPdf.LaptopMailLink("Asset 1066 / Unit 2", "https://drive.google.com/drive/folders/files-id", "https://drive.google.com/drive/folders/root-id");
            string decoded = Uri.UnescapeDataString(mail);
            Require(mail.StartsWith("mailto:?subject=", StringComparison.Ordinal) && !mail.Contains(' ') &&
                decoded.Contains("Asset 1066 / Unit 2") && decoded.Contains("folders/files-id") && decoded.Contains("folders/root-id"),
                "The laptop email link should carry the unit name, its Files folder and the top folder.");
            string guideText = System.Text.Encoding.Latin1.GetString(f.Drive.Items[unit.Guide!.Id].Bytes!);
            Require(guideText.Contains("mailto:?subject=") && guideText.Contains(unit.FilesFolder!.Id),
                "The published guide should contain the laptop email link with this unit's Files folder.");
            var other = f.Entry(1);
            Require(Names(other, "PLC").SequenceEqual(["Gate PLC backup.zip"]) && Names(other, "Electrical drawing").Length == 0 &&
                Names(other, "Scanner").Length == 0, "The asset's PLC backup covers every unit; unit-specific files stay with their unit.");

            // A new library revision updates the same Drive file in place.
            string id = unit.Files.Values.Single(x => x.Folder == "Scanner").Id;
            string revised = Path.Combine(f.Library.DirectoryPath, "sources", "Unit 2 scanner.uam");
            File.WriteAllBytes(revised, [5, 5, 5, 5]);
            var resource = f.Library.Data.LoadResources().Single(r => r.StorageCategory == "Scanner Configurations").ForUnit(f.Library.Units[0].Id);
            f.Library.Data.ReplaceAssetFile(resource, f.Library.Gate, f.Scanner, revised);
            await f.RunAsync();
            Require(unit.Files.Values.Single(x => x.Folder == "Scanner").Id == id && f.Drive.Items[id].Bytes!.SequenceEqual(new byte[] { 5, 5, 5, 5 }),
                "A library revision should update the Drive copy in place.");
        }
        finally { OperatorDrivePublisher.YieldBetweenUnits = yieldBefore; }
    }

    private static void AddFilesIntake()
    {
        using var library = new Fixture();
        var unit = library.Units[0];
        var existing = library.AddPair(unit, "Unit 2 wiring", 0, unitIds: [unit.Id]);
        string folder = Path.Combine(library.DirectoryPath, "incoming");
        Directory.CreateDirectory(folder);
        string Put(string name, byte[] bytes) { string path = Path.Combine(folder, name); File.WriteAllBytes(path, bytes); return path; }
        string pdf = Put("Unit 2 wiring.pdf", DrawingPdfFixture.TextPage(90)), dwg = Put("Unit 2 wiring.dwg", [7, 7, 7, 7]);
        string signal = Put("Column.signal", SignalFixture()), sheet = Put("Column.pdf", DrawingPdfFixture.TextPage(0));
        string plc = Put("Gate PLC backup.zip", [1, 2, 3]), scanner = Put("Unit 2 scanner config.dat", [4, 5]);
        string manual = Put("Hokuyo UAM manual.pdf", DrawingPdfFixture.TextPage(180)), lone = Put("Loose sheet.dwg", [1]), odd = Put("notes.bin", [2]);

        var items = UnitFileIntake.Classify([pdf, dwg, signal, sheet, plc, scanner, manual, lone, odd]);
        IntakeItem Row(string file) => items.Single(i => i.Files.Contains(Path.GetFullPath(file), StringComparer.OrdinalIgnoreCase));
        Require(Row(dwg).Kind == IntakeKind.Drawing && Row(dwg).Files.Count == 2 && Row(signal).Kind == IntakeKind.SignalColumn && Row(signal).Files.Count == 2,
            "A PDF with its DWG, and a .signal with its PDF, should each become one row.");
        Require(Row(plc).Kind == IntakeKind.Plc && Row(scanner).Kind == IntakeKind.Scanner && Row(manual).Kind == IntakeKind.Manual && Row(odd).Kind == IntakeKind.Unknown,
            "PLC, scanner and manual files should be recognised; an unrecognised file should ask what it is.");
        Require(UnitFileIntake.Problem(Row(lone), library.Gate, items)?.Contains("PDF and DWG") == true &&
            UnitFileIntake.Problem(Row(odd), library.Gate, items) is not null && UnitFileIntake.Problem(Row(dwg), library.Gate, items) is null,
            "A DWG without its PDF and an unrecognised file should be flagged before saving.");

        var resources = library.Data.LoadResources();
        var drawingCandidates = UnitFileIntake.Candidates(library.Data, library.Gate, unit, resources, IntakeKind.Drawing);
        Row(dwg).Replaces = UnitFileIntake.SuggestReplacement(Row(dwg), drawingCandidates);
        Require(Row(dwg).Replaces?.Equals(existing.PdfPath, StringComparison.OrdinalIgnoreCase) == true,
            "A drawing with the same name as the current one should be set to replace it.");

        // Everything saves in one go; the problem rows report their reason and the rest still save.
        var both = library.Units.Select(u => u.Id).ToArray();
        var (outcomes, affected) = UnitFileIntake.Save(library.Data, library.Gate, unit, items, both);
        Require(outcomes.Count(o => o.Saved) == 5 && outcomes.Where(o => !o.Saved).Select(o => o.Item).ToHashSet().SetEquals([Row(lone), Row(odd)]),
            "The five valid rows should save and the two flagged rows should not: " + string.Join("; ", outcomes.Where(o => !o.Saved).Select(o => o.Item.Name + ": " + o.Message)));
        Require(File.ReadAllBytes(existing.DwgPath).SequenceEqual(new byte[] { 7, 7, 7, 7 }) &&
            Directory.GetFiles(Path.Combine(library.Root, "Assets", "Asset 1066", "Archive", "Electrical Drawings"), "Unit 2 wiring.*", SearchOption.AllDirectories).Length >= 2,
            "The drawing revision should replace the current pair and archive the old one.");
        var after = library.Data.LoadResources();
        string FileIn(string category, string name) => after.Where(r => r.GateId == library.Gate.Id && r.StorageCategory == category)
            .SelectMany(r => r.FileAssignments.Keys).FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? "";
        var scannerResource = after.Single(r => r.GateId == library.Gate.Id && r.StorageCategory == "Scanner Configurations");
        Require(FileIn("PLC", "Gate PLC backup.zip").Length > 0 && after.Single(r => r.StorageCategory == "PLC" && r.GateId == library.Gate.Id).FileScope("Gate PLC backup.zip") is { Count: 0 },
            "The PLC backup should be added for the whole asset.");
        Require(scannerResource.FileScope("Unit 2 scanner config.dat") is { } scope && (scope.Count == 0 || scope.Count == 2),
            "The scanner configuration should cover the units chosen for new files.");
        var units = library.Data.LoadSystems();
        var manuals = library.Data.LoadManualRecords();
        Require(units.Where(u => both.Contains(u.Id)).All(u => DataService.ManualIdsFor(u, manuals).Count == 1),
            "The manual should be added to every chosen unit's manual list in the same step.");
        var light = after.Single(r => r.GateId == library.Gate.Id && r.StorageCategory == DataService.SignalCategory);
        string savedSignal = Path.Combine(library.Data.ResourceCurrentFolder(light, library.Gate), "Column.signal");
        Require(File.Exists(savedSignal) && library.Data.SignalPairUnits(library.Gate, savedSignal).Linked.Count == 2,
            "The signal column configuration should be added for the chosen units.");
        Require(both.All(affected.Contains), "Publishing should be queued for the units whose files changed.");
    }

    private static void MaintainXExportFiles()
    {
        using var library = new Fixture();
        var unit = library.Units[0];
        var drawing = library.AddPair(unit, "Unit 2 wiring", 0, unitIds: [unit.Id]);
        string source = Path.Combine(library.DirectoryPath, "export sources");
        Directory.CreateDirectory(source);
        string Put(string name, byte[] bytes) { string path = Path.Combine(source, name); File.WriteAllBytes(path, bytes); return path; }
        library.Data.AssignAssetFile(library.Gate, unit, Put("Gate PLC backup.zip", [1, 2, 3]), "PLC");
        library.Data.AssignAssetFile(library.Gate, unit, Put("Unit 2 scanner.dat", [4, 5]), "Scanner Configurations");
        var (whole, wholeUnit) = library.Data.CreateWholeAsset("Assembly", "7701", "Acme", "Roll-up door", "Dock 4");
        library.Data.SaveIdentificationPhoto(wholeUnit.Id, Put("door.png", [137, 80, 78, 71]));
        var part = new PartRecord { PartNumber = "PE-100", Description = "Photo eye, \"retro\" 10m", BinLocation = "B-12", Site = "Main stockroom", ReportedQuantity = 4 };
        library.Data.SaveParts([part]);
        library.Data.SaveUnitsReplacementParts([unit.Id, wholeUnit.Id], [part.Id]);

        string output = Path.Combine(library.DirectoryPath, "export out");
        Directory.CreateDirectory(output);
        var result = MaintainXExport.Export(library.Data, output);
        var items = OperatorPublicationSources.ListUnits(library.Data);
        string assetName = items.First(i => i.Unit.Id == unit.Id).AssetFolder, unitFolder = items.First(i => i.Unit.Id == unit.Id).UnitFolder;
        string unitName = $"{assetName} - {unitFolder}";
        string wholeName = items.First(i => i.Unit.Id == wholeUnit.Id).AssetFolder;

        var assets = File.ReadAllLines(Path.Combine(result.Folder, MaintainXExport.AssetsFile));
        Require(assets[0] == "Asset,Parent Asset,Description,Asset Type,Model,Location", "The asset file should use MaintainX's column names.");
        int parentRow = Array.FindIndex(assets, l => l.StartsWith(assetName + ",,", StringComparison.Ordinal));
        int childRow = Array.FindIndex(assets, l => l.StartsWith($"{unitName},{assetName},", StringComparison.Ordinal));
        Require(parentRow > 0 && childRow > parentRow, "Each asset should come before its units, which name it as their parent.");
        Require(assets.Count(l => l.StartsWith(wholeName + ",", StringComparison.Ordinal)) == 1 && assets.Any(l => l.StartsWith(wholeName + ",,") && l.Contains("Dock 4")),
            "A whole asset should be one row with its location.");
        Require(assets.Skip(1).Select(l => l.Split(',')[0]).Distinct().Count() == assets.Length - 1, "Every asset name must be unique so parents link correctly.");

        var parts = File.ReadAllLines(Path.Combine(result.Folder, MaintainXExport.PartsFile));
        Require(parts.Length == 2 && parts[1].StartsWith("\"Photo eye, \"\"retro\"\" 10m\",PE-100,Main stockroom,B-12,4,", StringComparison.Ordinal) &&
            parts[1].Contains(unitName) && parts[1].Contains(wholeName) && parts[1].Contains('|'),
            "The part should keep its number, bin and count, quote commas safely, and link to both assets by name.");

        string attachments = Path.Combine(result.Folder, MaintainXExport.AttachmentsFolder);
        string unitDir = Path.Combine(attachments, assetName, unitFolder);
        Require(File.Exists(Path.Combine(attachments, assetName, "Gate PLC backup.zip")) && !File.Exists(Path.Combine(unitDir, "Gate PLC backup.zip")),
            "The PLC backup should go on the asset, once.");
        Require(File.Exists(Path.Combine(unitDir, Path.GetFileName(drawing.PdfPath))) && File.Exists(Path.Combine(unitDir, Path.GetFileName(drawing.DwgPath))) &&
            File.Exists(Path.Combine(unitDir, "Unit 2 scanner.dat")), "The unit's drawing, DWG and scanner file should be in its folder.");
        Require(File.Exists(Path.Combine(attachments, wholeName, "Identification photo.png")), "A whole asset's photo should be in its folder.");
        Require(File.Exists(Path.Combine(result.Folder, "Read me first.txt")) && result.Assets == assets.Length - 1 && result.Files >= 5,
            "The export should include the import steps and count what it wrote.");
        var gaps = File.ReadAllLines(Path.Combine(result.Folder, MaintainXExport.MissingFile));
        string unitLine = gaps.Single(l => l.StartsWith($"{assetName},{unitFolder},", StringComparison.Ordinal));
        string wholeLine = gaps.Single(l => l.StartsWith($"{wholeName},Whole asset,", StringComparison.Ordinal));
        Require(gaps[0].StartsWith("Asset,Unit,Drawing PDF,Drawing DWG,Signal column config,PLC backup,Scanner config,Photo,Manuals,Spare parts,Missing", StringComparison.Ordinal) &&
            unitLine.StartsWith($"{assetName},{unitFolder},Yes,Yes,MISSING,Yes,Yes,MISSING,MISSING,Yes,", StringComparison.Ordinal) &&
            wholeLine.StartsWith($"{wholeName},Whole asset,MISSING,MISSING,MISSING,MISSING,MISSING,Yes,MISSING,Yes,", StringComparison.Ordinal) &&
            unitLine.Contains("signal column config, photo, manuals"),
            "The missing-items list should show what each unit has and name what's missing: " + unitLine + " / " + wholeLine);
        Require(gaps.Count(l => l.EndsWith("Nothing missing")) == 0 && result.UnitsMissingSomething == gaps.Length - 1, "Every unit here is missing something.");
        Require(library.Data.LoadGates().Count == 2 && File.ReadAllBytes(drawing.PdfPath).Length > 0, "Exporting must not change the library.");
    }

    private static async Task UpgradeOldLayoutAsync()
    {
        using var library = new Fixture();
        using var drive = new FakeDrive();
        using var http = new HttpClient(drive);
        var publisher = new OperatorDrivePublisher(new(http, _ => Task.FromResult("fixture")), (_, _) => Task.FromResult<UnitGuidePhoto?>(null));
        var drawing = library.AddPair(library.Units[0], "Old wiring", 0);
        byte[] pdf = File.ReadAllBytes(drawing.PdfPath), guide = DrawingPdfFixture.TextPage(0), parts = DrawingPdfFixture.TextPage(90);
        string Md5Of(byte[] bytes) => Convert.ToHexStringLower(MD5.HashData(bytes));
        // A unit published by an earlier version: everything loose in the QR folder.
        var root = drive.Create("old-root", OperatorPublishingState.DefaultFolderName, FakeDrive.Folder, "root");
        var asset = drive.Create("old-asset", "Asset 1066", FakeDrive.Folder, root.Id);
        var unit = drive.Create("old-unit", "Unit 2", FakeDrive.Folder, asset.Id);
        var electrical = drive.Create("old-electrical", "01 Electrical drawing.pdf", "application/pdf", unit.Id, pdf);
        var oldGuide = drive.Create("old-guide", "02 Unit guide.pdf", "application/pdf", unit.Id, guide);
        var oldParts = drive.Create("old-parts", "03 Spare parts.pdf", "application/pdf", unit.Id, parts);
        var notes = drive.Create("old-notes", "Operator notes", FakeDrive.Doc, unit.Id);
        var state = new OperatorPublishingState { PublishAll = true, Root = new(root.Id) };
        state.Assets[library.Gate.Id] = new(asset.Id);
        state.Units[library.Units[0].Id] = new()
        {
            GateId = library.Gate.Id, Folder = new(unit.Id), Electrical = new(electrical.Id, Md5Of(pdf)), Guide = new(oldGuide.Id, Md5Of(guide)),
            SpareParts = new(oldParts.Id, Md5Of(parts)), NotesId = notes.Id, PrimaryPdf = library.Data.ToRelative(drawing.PdfPath)
        };
        var run = await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        var entry = state.Units[library.Units[0].Id];
        Require(run.Issues == 0, "Upgrading should succeed: " + entry.Error);
        Require(drive.Children(unit.Id).Select(i => i.Name).Order().SequenceEqual(["1 Unit guide.pdf", "Files"]) && entry.Guide!.Id == oldGuide.Id,
            "The old guide should be renamed in place and the loose items moved out of the QR folder.");
        Require(entry.Electrical!.Id == electrical.Id && drive.Items[electrical.Id].Parent == entry.FileFolders["Electrical drawing"].Id &&
            drive.Items[electrical.Id].Name == "Old wiring.pdf" && drive.Items[oldParts.Id].Parent == entry.FilesFolder!.Id &&
            drive.Items[oldParts.Id].Name == "Spare parts.pdf" && drive.Items[notes.Id].Parent == entry.FilesFolder.Id && entry.NotesId == notes.Id,
            "The drawing, spare parts and notes should keep their Drive IDs (and links) inside Files.");
    }

    private static async Task TwoWayFilesAsync()
    {
        using var f = BuildFilesFixture();
        var yieldBefore = OperatorDrivePublisher.YieldBetweenUnits;
        OperatorDrivePublisher.YieldBetweenUnits = TimeSpan.Zero;
        try
        {
            await f.RunAsync();
            await f.RunAsync();   // Starts following Drive's change list.
            var unit = f.Entry(0);
            var drawing = f.Library.Data.LoadResources().Single(r => r.StorageCategory == "Electrical Drawings");

            // Someone opens the DWG from Drive, edits it and saves it back.
            string dwgId = unit.Files.Values.Single(x => f.Drive.Items[x.Id].Name == "Unit 2 wiring.dwg").Id;
            byte[] before = File.ReadAllBytes(f.Drawing.DwgPath), edited = [.. before, 42];
            f.Drive.EditFile(dwgId, edited);
            var pulled = await f.RunAsync();
            string archive = Path.Combine(f.Library.Root, "Assets", "Asset 1066", "Archive", "Electrical Drawings");
            Require(pulled.Issues == 0 && File.ReadAllBytes(f.Drawing.DwgPath).SequenceEqual(edited) &&
                Directory.GetFiles(archive).Any(path => File.ReadAllBytes(path).SequenceEqual(before)),
                "A DWG saved on Drive should become the library's current DWG, with the previous one archived.");
            var status = DrawingPairStatus.Check(f.Library.Data, f.Library.Gate, drawing, f.Drawing.PdfPath, default);
            Require(status.NeedsAttention && status.Message.StartsWith("DWG changed", StringComparison.Ordinal),
                "A DWG edited alone should still say its PDF may be out of date.");

            // Then the matching PDF is saved too: the pair is recorded as matched again.
            byte[] pdf = DrawingPdfFixture.TextPage(90);
            f.Drive.EditFile(unit.Electrical!.Id, pdf);
            await f.RunAsync();
            drawing = f.Library.Data.LoadResources().Single(r => r.StorageCategory == "Electrical Drawings");
            Require(File.ReadAllBytes(f.Drawing.PdfPath).SequenceEqual(pdf) &&
                !DrawingPairStatus.Check(f.Library.Data, f.Library.Gate, drawing, f.Drawing.PdfPath, default).Message.StartsWith("DWG changed", StringComparison.Ordinal),
                "With both halves updated from Drive the pair should be recorded together.");

            // Saving from a program that replaces the file (new Drive ID, same name) is still recognised.
            string plcId = unit.Files.Values.Single(x => x.Folder == "PLC").Id;
            f.Drive.Items[plcId].Trashed = true;
            f.Drive.EditFile(plcId, f.Drive.Items[plcId].Bytes!);
            var replacement = f.Drive.UploadFile(unit.FileFolders["PLC"].Id, "Gate PLC backup.zip", [7, 7, 7]);
            await f.RunAsync();
            Require(File.ReadAllBytes(f.Plc).SequenceEqual(new byte[] { 7, 7, 7 }) && unit.Files.Values.Single(x => x.Folder == "PLC").Id == replacement.Id,
                "A same-name file that replaced the Drive copy should update the library.");
            Require(f.Drive.Items[f.Entry(1).Files.Values.Single(x => x.Folder == "PLC").Id].Bytes!.SequenceEqual(new byte[] { 7, 7, 7 }) ||
                (await f.RunAsync()).Issues == 0 && f.Drive.Items[f.Entry(1).Files.Values.Single(x => x.Folder == "PLC").Id].Bytes!.SequenceEqual(new byte[] { 7, 7, 7 }),
                "Other units' copies of the asset's PLC backup should follow the new revision.");

            // A new file added on Drive becomes a library file; a drawing without its DWG is left alone and reported once.
            f.Drive.UploadFile(unit.FileFolders["Scanner"].Id, "Spare scanner.uam", [3, 3]);
            f.Drive.UploadFile(unit.FileFolders["Electrical drawing"].Id, "Loose sheet.pdf", DrawingPdfFixture.TextPage(0));
            await f.RunAsync();
            var scanners = f.Library.Data.LoadResources().Single(r => r.StorageCategory == "Scanner Configurations").ForUnit(f.Library.Units[0].Id);
            Require(f.Library.Data.GetResourceFiles(scanners, f.Library.Gate).Any(path => Path.GetFileName(path) == "Spare scanner.uam"),
                "A scanner file added on Drive should be added to the unit in the library.");
            int notices() => f.Library.Data.LoadRecentAudit(500).Count(entry => entry.Action == "Google Drive file not added");
            int reported = notices();
            await f.RunAsync();
            Require(reported == 1 && notices() == 1 && !Directory.GetFiles(Path.GetDirectoryName(f.Drawing.PdfPath)!).Any(p => p.Contains("Loose sheet")),
                "A lone PDF should not be added as a drawing, and the reason should be recorded once.");
        }
        finally { OperatorDrivePublisher.YieldBetweenUnits = yieldBefore; }
    }

    private static void WholeAssetPhoto()
    {
        using var library = new Fixture();
        var (gate, unit) = library.Data.CreateWholeAsset("Assembly", "8800", "", "Conveyor", "");
        // Someone else changes the unit record after this PC loaded it; saving the photo must keep that change.
        var units = library.Data.LoadSystems();
        units.Single(u => u.Id == unit.Id).ReplacementPartIds = ["part-1"];
        library.Data.SaveSystems(units);
        string first = Path.Combine(library.DirectoryPath, "label.png");
        File.WriteAllBytes(first, [0x89, 0x50, 0x4E, 0x47, 1, 2, 3]);
        string saved = library.Data.SaveIdentificationPhoto(unit.Id, first);
        var stored = library.Data.LoadSystems().Single(u => u.Id == unit.Id);
        Require(stored.IsWholeAsset && stored.PrimaryPhoto == saved && File.Exists(library.Data.Resolve(saved)),
            "The whole asset's photo should be copied into the library and recorded without a separate save.");
        Require(stored.ReplacementPartIds?.SequenceEqual(["part-1"]) == true, "Saving the photo should keep other changes to the unit record.");
        Thread.Sleep(5);
        string second = Path.Combine(library.DirectoryPath, "label2.png");
        File.WriteAllBytes(second, [0x89, 0x50, 0x4E, 0x47, 4, 5, 6]);
        string replaced = library.Data.SaveIdentificationPhoto(unit.Id, second);
        Require(replaced != saved && !File.Exists(library.Data.Resolve(saved)) &&
            Directory.GetFiles(Path.Combine(Path.GetDirectoryName(library.Data.Resolve(saved))!, "Archive")).Length == 1,
            "Replacing the photo should archive the previous one.");
        Require(library.Data.LoadGates().Any(g => g.Id == gate.Id), "The asset should still exist.");
    }

    private static void NoPrintAssets()
    {
        using var library = new Fixture();
        var marked = library.Data.SetAssetNoPrint(library.Gate.Id, true);
        Require(marked.NoPrint && library.Data.LoadGates().Single(g => g.Id == library.Gate.Id).NoPrint, "The no-print mark should be saved on the asset.");
        library.Data.SaveGates(library.Data.LoadGates());
        Require(library.Data.LoadGates().Single(g => g.Id == library.Gate.Id).NoPrint, "Saving assets elsewhere should keep the mark.");
        library.Data.SetAssetNoPrint(library.Gate.Id, false);
        Require(!library.Data.LoadGates().Single(g => g.Id == library.Gate.Id).NoPrint, "The mark should clear.");
        Require(library.Data.LoadRecentAudit(10).Any(entry => entry.Action.Contains("no print", StringComparison.OrdinalIgnoreCase)),
            "Marking an asset should be in the activity history.");
        var (added, _) = library.Data.CreateWholeAsset("Assembly", "7701", "", "Roll-up door", "", noPrint: true);
        Require(library.Data.LoadGates().Single(g => g.Id == added.Id).NoPrint, "An asset added as having no print should keep that mark.");
        bool refused = false;
        try { library.Data.SetAssetNoPrint("missing-asset", true); }
        catch (InvalidOperationException) { refused = true; }
        Require(refused, "Marking an asset that no longer exists should be refused.");
    }

    private static async Task LightColumnAsync()
    {
        using var library = new Fixture();
        using var drive = new FakeDrive();
        using var http = new HttpClient(drive);
        var publisher = new OperatorDrivePublisher(new(http, _ => Task.FromResult("fixture")), (_, _) => Task.FromResult<UnitGuidePhoto?>(null));
        var state = new OperatorPublishingState { PublishAll = true };
        var first = library.Units[0];
        var second = library.Units[1];
        string signal = Path.Combine(library.DirectoryPath, "Column A.signal");
        File.WriteAllBytes(signal, SignalFixture());
        string sheet = Path.Combine(library.DirectoryPath, "column sheet.pdf");
        File.WriteAllBytes(sheet, DrawingPdfFixture.TextPage(90));
        var saved = library.Data.SaveSignalPair(library.Gate, first, signal, sheet);

        var run = await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        Require(run.Issues == 0, "Light column publishing failed: " + string.Join("; ", state.Units.Values.Select(u => u.Error).OfType<string>()));
        string guideId = state.Units[first.Id].Guide!.Id;
        using (var guide = PdfDocument.Open(drive.Items[guideId].Bytes!))
        {
            string chart = guide.GetPage(2).Text;
            Require(guide.NumberOfPages == 3 && guide.GetPage(1).Text.Contains("Light column") &&
                guide.GetPage(1).Text.Contains("Light column configuration sheet"), "The guide should list the light column chart and its sheet.");
            Require(chart.Contains("What the light means") && chart.Contains("Input 1 (white)") && chart.Contains("Gate open") &&
                chart.Contains("blink") && chart.Contains("sound"), "The chart should name the inputs, wires, states, blinking and sound.");
            Require(guide.GetPage(2).Letters.Count > 0 && guide.GetPage(3).Text.Length > 0, "The configuration sheet should follow the chart.");
        }
        using (var other = PdfDocument.Open(drive.Items[state.Units[second.Id].Guide!.Id].Bytes!))
            Require(!other.GetPage(1).Text.Contains("Light column"), "A unit without the configuration should not show it.");

        // A copy of the sheet already attached to the guide by hand is not added twice; the guide keeps its file ID.
        OperatorPublishingState.SaveGuidePdf(library.Data, library.Root, library.Gate.Id, [first.Id], saved.Pdf, null);
        var again = await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        using (var guide = PdfDocument.Open(drive.Items[guideId].Bytes!))
            Require(again.Issues == 0 && state.Units[first.Id].Guide!.Id == guideId && guide.NumberOfPages == 3 &&
                !guide.GetPage(1).Text.Contains("Light column configuration sheet"), "A hand-attached sheet should replace the automatic copy, not duplicate it.");
    }

    // A minimal schema-5, nine-segment configuration as the Siemens configurator writes it.
    internal static byte[] SignalFixture()
    {
        using var bytes = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(bytes, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            void Write(string name, object value)
            {
                using var stream = zip.CreateEntry(name).Open();
                JsonSerializer.Serialize(stream, value);
            }
            Write("configurator.conf", new Dictionary<string, object>
            {
                ["version"] = 5, ["device"] = new { Variant = 21, SegmentCount = 9, HasSound = true }, ["mode"] = 4,
                ["stages"] = Array.Empty<object>(),
                ["states"] = new object[] { new Dictionary<string, object> { ["<Name>k__BackingField"] = "Gate open", ["<PinCombination>k__BackingField"] = new { state = new[] { true, false, false, false, false, false } } } },
                ["<Pins>k__BackingField"] = new object[] { new Dictionary<string, object> { ["<Number>k__BackingField"] = 1, ["<Name>k__BackingField"] = "Input 1", ["<Color>k__BackingField"] = "WH", ["<Description>k__BackingField"] = "" } }
            });
            for (int state = 0; state < 64; state++)
                Write($"state_config_{state}.json", new
                {
                    Segments = Enumerable.Range(0, 9).Select(segment => new
                    {
                        r = state == 2 ? 134 : 0, g = state is 1 or 2 ? (state == 1 ? 255 : 120) : 0, b = 0,
                        brightness = state is 1 or 2 && segment < 3 ? 255 : 0, lightEffect = state == 2 ? 50 : 10
                    }).ToArray(),
                    Sound = new { mode = state == 4 ? 2 : 0, volume = state == 4 ? 15 : 0, frequency01 = 0, frequency02 = 0, frequency03 = 0, repeatCount = 0, repeatPause = 0, cyclePause = 0, holdTime = 0 }
                });
        }
        return bytes.ToArray();
    }

    private static async Task PublishLibraryAsync()
    {
        using var library = new Fixture();
        using var drive = new FakeDrive();
        using var http = new HttpClient(drive);
        var photo = new UnitGuidePhoto(Convert.FromBase64String("/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjL/wAARCAAQABgDASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwD1GiiioMAooooA/9k="), 24, 16);
        string photoPath = Path.Combine(library.Root, "fixture-identification.jpg");
        File.WriteAllBytes(photoPath, photo.Jpeg);
        library.Units[0].PrimaryPhoto = library.Data.ToRelative(photoPath);
        library.Data.SaveSystems([.. library.Units]);
        var publisher = new OperatorDrivePublisher(new(http, _ => Task.FromResult("fixture")),
            (path, _) => Task.FromResult<UnitGuidePhoto?>(path == photoPath ? photo : null));
        var state = new OperatorPublishingState { PublishAll = true };
        var first = library.AddPair(library.Units[0], "Wiring A", 0);
        string attachment = Path.Combine(OperatorPublishingState.AttachmentsPath(library.Root, library.Units[0].Id), "Signal column configuration.pdf");
        OperatorPublishingState.WriteFile(attachment, DrawingPdfFixture.TextPage(90, 90));
        drive.LoseNextFolderReply = true;
        bool interrupted = false;
        try { await publisher.RunAsync(library.Data, library.Root, state, false, null, default); }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.ServiceUnavailable) { interrupted = true; }
        Require(interrupted && state.Root?.Pending == true, "A lost folder confirmation should retain the reserved ID for retry.");
        state = OperatorPublishingState.Load(library.Root);
        string reservedRoot = state.Root!.Id;
        var initial = await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        Require(initial.Published == 2 && state.Root.Id == reservedRoot && !state.Root.Pending && drive.FolderWithName(OperatorPublishingState.DefaultFolderName).Id == reservedRoot,
            "The app should create the root once and reuse it after a lost response.");

        var unit = state.Units[library.Units[0].Id];
        var other = state.Units[library.Units[1].Id];
        Require(unit.Folder!.Id != other.Folder!.Id && other.Electrical is null && other.Guide is not null,
            "Every unit should have a separate QR folder and guide, including units without an electrical PDF.");
        Require(drive.Items[unit.Electrical!.Id].Bytes!.SequenceEqual(File.ReadAllBytes(first.PdfPath)),
            "The electrical PDF should retain the original PDF bytes.");
        using (var guide = PdfDocument.Open(drive.Items[unit.Guide!.Id].Bytes!))
        {
            Require(guide.GetPage(1).GetImages().Count() == 1, "The cover should include the unit identification photo.");
            Require(guide.NumberOfPages == 3, "The guide should contain a cover, the drawing and the explicitly attached PDF.");
            Require(guide.GetPage(1).Text.Contains("1066", StringComparison.Ordinal) &&
                guide.GetPage(1).Text.Contains("Gränges", StringComparison.Ordinal) &&
                guide.GetPage(1).Text.Contains("Signal column", StringComparison.Ordinal) &&
                guide.GetPage(2).Text.Contains("ELECTRICAL SCHEMATIC", StringComparison.Ordinal), "The cover and source page text should be readable.");
            using var standalone = PdfDocument.Open(File.ReadAllBytes(first.PdfPath));
            Require(guide.GetPage(2).Width == standalone.GetPage(1).Width && guide.GetPage(2).Height == standalone.GetPage(1).Height,
                "The standalone drawing page dimensions should be preserved in the guide.");
            using var supplemental = PdfDocument.Open(File.ReadAllBytes(attachment));
            Require(guide.GetPage(3).Rotation.Equals(supplemental.GetPage(1).Rotation),
                "An attached drawing should keep its page rotation.");
            Require(guide.TryGetBookmarks(out var bookmarks) && bookmarks.Roots.Count == 3, "Each included document should have a bookmark.");
        }
        using (var emptyUnitGuide = PdfDocument.Open(drive.Items[other.Guide!.Id].Bytes!))
            Require(emptyUnitGuide.NumberOfPages == 1 && emptyUnitGuide.GetPage(1).Text.Contains("No electrical PDF"),
                "The other unit must never receive the first unit's drawing or attachments.");

        string originalFolder = unit.Folder.Id, originalElectrical = unit.Electrical.Id, originalGuide = unit.Guide.Id;
        string originalNotes = unit.NotesId!;
        int requestCount = drive.Requests;
        var unchanged = await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        Require(unchanged.Current == 2 && drive.Requests == requestCount, "Polling unchanged units should avoid Drive API requests.");

        var second = library.AddPair(library.Units[0], "Wiring B", 180, first.PdfPath);
        drive.LoseNextPdfReply = true;
        var pending = await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        Require(pending.Issues == 1 && OperatorPublishingState.Load(library.Root).Units[library.Units[0].Id].Electrical?.PendingChecksum is not null,
            "Persist the expected revision before uploading so restart can recover a lost confirmation.");
        state = OperatorPublishingState.Load(library.Root);
        var revised = await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        unit = state.Units[library.Units[0].Id];
        Require(revised.Published == 1 && unit.Folder!.Id == originalFolder && unit.Electrical!.Id == originalElectrical &&
            unit.Guide!.Id == originalGuide && unit.NotesId == originalNotes &&
            drive.Items[originalElectrical].Bytes!.SequenceEqual(File.ReadAllBytes(second.PdfPath)), "A normal renamed pair upload should update the existing Drive files in place.");
        Require(drive.Children(originalFolder).Select(f => f.Name).Order().SequenceEqual(["1 Unit guide.pdf", "Files"]),
            "The QR folder should hold only the unit guide and the Files folder, with no duplicates.");
        Require(drive.Children(unit.FilesFolder!.Id).Count(f => f.MimeType == FakeDrive.Doc) == 1 &&
            drive.Children(unit.FileFolders["Electrical drawing"].Id).Select(f => f.Name).Order().SequenceEqual(["Wiring B.dwg", "Wiring B.pdf"]),
            "Files should hold the notes and the current drawing PDF and DWG only.");

        // Changed on Drive and in the library: the library stays current and the Drive edit is kept on Q.
        var third = library.AddPair(library.Units[0], "Wiring C", 90, second.PdfPath);
        byte[] driveEdit = DrawingPdfFixture.TextPage(270);
        drive.Items[originalElectrical].Bytes = driveEdit;
        var conflict = await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        string archive = Path.Combine(library.Root, "Assets", "Asset 1066", "Archive", "Electrical Drawings");
        Require(conflict.Issues == 0 && drive.Items[originalElectrical].Bytes!.SequenceEqual(File.ReadAllBytes(third.PdfPath)) &&
            Directory.GetFiles(archive).Any(path => path.Contains("Google Drive edit not applied") && File.ReadAllBytes(path).SequenceEqual(driveEdit)),
            "A conflicting Drive edit should be kept on Q while the library revision stays current.");
    }

    private static async Task ImportPilotAsync()
    {
        using var library = new Fixture();
        using var drive = new FakeDrive();
        using var http = new HttpClient(drive);
        var publisher = new OperatorDrivePublisher(new(http, _ => Task.FromResult("fixture")), (_, _) => Task.FromResult<UnitGuidePhoto?>(null));
        var drawing = library.AddPair(library.Units[0], "Pilot wiring", 0);
        byte[] first = File.ReadAllBytes(drawing.PdfPath);
        var root = drive.Create("pilot-root", "Pilot Drive root", FakeDrive.Folder, null, driveId: "shared-drive");
        var asset = drive.Create("pilot-asset", "Asset 1066", FakeDrive.Folder, root.Id, driveId: root.DriveId);
        var unit = drive.Create("pilot-unit", "Unit 2", FakeDrive.Folder, asset.Id, driveId: root.DriveId);
        var pdf = drive.Create("pilot-pdf", "Pilot wiring.pdf", "application/pdf", unit.Id, first, root.DriveId);
        var notes = drive.Create("pilot-notes", "Operator notes", FakeDrive.Doc, unit.Id, driveId: root.DriveId);
        string legacyPath = Path.Combine(library.DirectoryPath, "operator-drive-pilot.json");
        File.WriteAllText(legacyPath, JsonSerializer.Serialize(new
        {
            SharedRoot = library.Root, GateId = library.Gate.Id, UnitId = library.Units[0].Id,
            Asset = "Asset 1066", Unit = "Unit 2", RelativePdf = library.Data.ToRelative(drawing.PdfPath),
            DriveRoot = root.Id, FileId = pdf.Id, LastHash = Convert.ToHexStringLower(MD5.HashData(first)),
            FolderId = unit.Id, FolderLink = $"https://drive.google.com/drive/folders/{unit.Id}", NotesId = notes.Id
        }));

        // Simulate replacing the pre-existing, unpaired source during upgrade, before the new publisher first runs.
        var records = library.Data.LoadResources();
        records[0].DrawingPairs.Clear();
        library.Data.SaveResources(records);
        var replacement = library.AddPair(library.Units[0], "Pilot wiring rev B", 180, drawing.PdfPath);
        var state = new OperatorPublishingState { PublishAll = true };
        Require(state.ImportPilot(library.Root, legacyPath) && !state.ImportPilot(library.Root, legacyPath), "Import should only run once.");
        var summary = await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        var imported = state.Units[library.Units[0].Id];
        Require(summary.Issues == 0 && state.Root!.Id == root.Id && imported.Folder!.Id == unit.Id
            && imported.Electrical!.Id == pdf.Id && imported.NotesId == notes.Id &&
            drive.Items[pdf.Id].Bytes!.SequenceEqual(File.ReadAllBytes(replacement.PdfPath)),
            "Upgrade and an unpaired-source rename should keep the old folder, file and notes IDs.");
        Require(state.Units[library.Units[1].Id].Folder!.Id != unit.Id, "Bulk publish should create additional folders under the existing root.");
        Require(drive.Items[pdf.Id].Parent == imported.FileFolders["Electrical drawing"].Id && drive.Items[notes.Id].Parent == imported.FilesFolder!.Id &&
            drive.Children(unit.Id).Select(f => f.Name).Order().SequenceEqual(["1 Unit guide.pdf", "Files"]),
            "Upgrading should move the existing drawing and notes into Files with the same IDs, leaving only the guide and Files.");
    }

    private static void SharedNotesSyncAsyncTest() => VerifySharedNotesAsync().GetAwaiter().GetResult();

    private static async Task VerifySharedNotesAsync()
    {
        using var library = new Fixture();
        using var handler = new FakeDrive();
        using var http = new HttpClient(handler);
        Func<CancellationToken, Task<string>> authorize = _ => Task.FromResult("fixture");
        var drive = new OperatorDriveClient(http, authorize);
        var sync = new OperatorNotesSynchronizer(drive, new OperatorNotesClient(http, authorize));
        var publisher = new OperatorDrivePublisher(drive, (_, _) => Task.FromResult<UnitGuidePhoto?>(null));
        var state = new OperatorPublishingState { PublishAll = true, SyncSharedNotes = true };
        var unit = library.Units[0];
        library.Data.EnsureUnitFolders(library.Gate, unit);
        library.Data.SaveSystems([.. library.Units]);
        library.Data.SaveSystemNotes(unit, "Existing desktop note");
        var result = await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        Require(result.Published == 2, "The unit folders and the Google notes documents should exist.");
        var entry = state.Units[unit.Id];
        string doc = entry.NotesId!;
        handler.EditNotes(doc, "Existing phone note");

        handler.NotesApiEnabled = false;
        await sync.RunAsync(library.Data, library.Root, state, default);
        Require(state.NotesError?.StartsWith("Enable the Google Docs API") == true &&
            library.Data.LoadSystemNotes(unit) == "Existing desktop note", "Missing API setup should preserve both versions.");
        handler.NotesApiEnabled = true;
        await sync.RunAsync(library.Data, library.Root, state, default);
        string common = "Existing desktop note\n\nExisting phone note";
        Require(handler.Items[doc].Notes == common && library.Data.LoadSystemNotes(unit) == common &&
            state.NotesError is null, "First sync should include the pre-existing Q and Drive notes.");

        handler.EditNotes(doc, common + "\nPhone update");
        await sync.RunAsync(library.Data, library.Root, state, default);
        string received = common + "\nPhone update";
        Require(library.Data.LoadSystemNotes(unit) == received, "A phone edit did not reach the Q notes file.");
        string archive = Path.Combine(Path.GetDirectoryName(library.Data.SystemNotesPath(unit))!, "Archive");
        Require(Directory.GetFiles(archive).Any(path => File.ReadAllText(path) == common), "Sync should retain the previous Q notes.");

        string deskUpdate = received + "\nDesktop update";
        library.Data.SaveSystemNotes(unit, deskUpdate);
        handler.LoseNextNotesReply = true;
        await sync.RunAsync(library.Data, library.Root, state, default);
        Require(entry.NotesCheckpoint?.Transfer is not null && handler.Items[doc].Notes == deskUpdate,
            "A write with a lost reply should hold the intended notes until checked.");
        state = OperatorPublishingState.Load(library.Root);
        entry = state.Units[unit.Id];
        await sync.RunAsync(library.Data, library.Root, state, default);
        Require(entry.NotesCheckpoint?.Transfer is null && entry.NotesError is null, "Rechecking a write should clear its pending state.");

        library.Data.SaveSystemNotes(unit, deskUpdate + "\nDesktop added 🛠");
        handler.EditNotes(doc, deskUpdate + "\nPhone added ✅");
        await sync.RunAsync(library.Data, library.Root, state, default);
        string bothAdded = deskUpdate + "\nDesktop added 🛠\nPhone added ✅";
        Require(handler.Items[doc].Notes == bothAdded && library.Data.LoadSystemNotes(unit) == bothAdded,
            "Independent note additions should keep both users' lines.");

        library.Data.SaveSystemNotes(unit, "Rewritten on desktop");
        handler.EditNotes(doc, "Rewritten on phone");
        await sync.RunAsync(library.Data, library.Root, state, default);
        Require(entry.NotesError?.Contains("edited in both places") == true &&
            handler.Items[doc].Notes == "Rewritten on phone" && library.Data.LoadSystemNotes(unit) == "Rewritten on desktop",
            "Overlapping edits should leave both originals intact.");
        Require(!library.Data.TryUpdateSystemNotes(unit, bothAdded, "Stale desktop draft"),
            "A stale desktop editor should not replace newer notes.");
    }

    private static async Task SharedDrawingPublicationAsync()
    {
        using var library = new Fixture();
        using var drive = new FakeDrive();
        using var http = new HttpClient(drive);
        var publisher = new OperatorDrivePublisher(new(http, _ => Task.FromResult("fixture")), (_, _) => Task.FromResult<UnitGuidePhoto?>(null));
        var state = new OperatorPublishingState { PublishAll = true };
        var units = library.Units;
        var ids = units.Select(u => u.Id).ToArray();
        var shared = library.AddPair(units[0], "Common print", 0, unitIds: [ids[0]]);
        var first = await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        Require(first.Published == 2, "Both QR folders should be created, including the unit without a drawing.");
        var left = state.Units[ids[0]];
        var right = state.Units[ids[1]];
        string leftFolder = left.Folder!.Id, rightFolder = right.Folder!.Id;
        string leftPdf = left.Electrical!.Id;
        string leftGuide = left.Guide!.Id, rightGuide = right.Guide!.Id;
        Require(right.Electrical is null, "A revision should link a new unit only when selected.");
        shared = library.AddPair(units[0], "Common print now shared", 270, shared.PdfPath,
            unitIds: ids, expectedReplacementUnits: [ids[0]]);
        var expanded = await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        string rightPdf = right.Electrical!.Id;
        byte[] sharedPdf = File.ReadAllBytes(shared.PdfPath);
        Require(shared.UnitIds.ToHashSet().SetEquals(ids) && expanded.Published == 2 && left.Electrical.Id == leftPdf &&
            drive.Items[leftPdf].Bytes!.SequenceEqual(sharedPdf) && drive.Items[rightPdf].Bytes!.SequenceEqual(sharedPdf),
            "Adding a unit during replacement should publish the revised pair to both units and retain the original PDF link.");
        var extra = library.AddPair(units[0], "Extra print", 90, unitIds: [ids[0]]);
        var extraResult = await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        Require(extraResult.Published == 1 && extraResult.Current == 1, "The extra print should update only its unit.");
        using (var leftDoc = PdfDocument.Open(drive.Items[leftGuide].Bytes!))
        using (var rightDoc = PdfDocument.Open(drive.Items[rightGuide].Bytes!))
            Require(leftDoc.NumberOfPages == 3 && rightDoc.NumberOfPages == 2, "A unit-specific print appeared in a different unit's guide.");

        var revision = library.AddPair(units[1], "Common print revised", 180, shared.PdfPath);
        var batch = await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        byte[] revisedPdf = File.ReadAllBytes(revision.PdfPath);
        Require(batch.Published == 2 && drive.Items[leftPdf].Bytes!.SequenceEqual(revisedPdf) &&
            drive.Items[rightPdf].Bytes!.SequenceEqual(revisedPdf) && left.Guide.Id == leftGuide && right.Guide.Id == rightGuide,
            "A single shared replacement should update both Drive PDFs and guides in place.");

        var record = library.Data.LoadResources().Single(r => r.StorageCategory == "Electrical Drawings");
        var affected = library.Data.SetAssetFileUnits(record, library.Gate, Path.GetFileName(revision.PdfPath), [ids[1]]);
        var moved = await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        Require(affected.ToHashSet().SetEquals(ids) && moved.Issues == 0 && drive.Items[leftPdf].Bytes!.SequenceEqual(File.ReadAllBytes(extra.PdfPath)) &&
            drive.Items[rightPdf].Bytes!.SequenceEqual(revisedPdf), "Unlinking the main shared drawing should promote the other assigned print for the affected unit.");

        library.Data.SetAssetFileUnits(record, library.Gate, Path.GetFileName(extra.PdfPath), [ids[1]]);
        var unlinked = await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        using var emptyPdf = PdfDocument.Open(drive.Items[leftPdf].Bytes!);
        using var emptyGuide = PdfDocument.Open(drive.Items[leftGuide].Bytes!);
        Require(unlinked.Issues == 0 && emptyPdf.GetPage(1).Text.Contains("No electrical drawing is assigned") &&
            emptyGuide.NumberOfPages == 1 && left.Folder.Id == leftFolder && right.Folder.Id == rightFolder,
            "Removing the last drawing should clear the obsolete PDF and retain the unit's QR link.");
    }

    private static async Task SharedGuidePdfAsync()
    {
        using var library = new Fixture();
        using var drive = new FakeDrive();
        using var http = new HttpClient(drive);
        var publisher = new OperatorDrivePublisher(new(http, _ => Task.FromResult("fixture")), (_, _) => Task.FromResult<UnitGuidePhoto?>(null));
        var state = new OperatorPublishingState { PublishAll = true };
        var first = library.Units[0];
        var second = library.Units[1];
        var third = new SafetySystem { Id = "unit4", GateId = library.Gate.Id, UnitNumber = "4" };
        library.Data.SaveSystems([first, second, third]);
        library.AddPair(first, "Primary wiring", 0);
        await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        var firstGuide = state.Units[first.Id].Guide!.Id;
        var secondGuide = state.Units[second.Id].Guide!.Id;
        var firstPdf = state.Units[first.Id].Electrical!.Id;
        string pdf = Path.Combine(library.DirectoryPath, "Shared supplemental print.pdf");
        File.WriteAllBytes(pdf, DrawingPdfFixture.TextPage(90));
        OperatorPublishingState.SaveGuidePdf(library.Data, library.Root, library.Gate.Id, [first.Id, second.Id], pdf, null);

        var left = OperatorPublishingState.GuidePdfsFor(library.Root, library.Gate.Id, first.Id).Single();
        var right = OperatorPublishingState.GuidePdfsFor(library.Root, library.Gate.Id, second.Id).Single();
        Require(left.Path == right.Path && File.ReadAllBytes(left.Path).SequenceEqual(File.ReadAllBytes(pdf)) &&
            left.UnitIds.SequenceEqual([first.Id, second.Id]) &&
            !OperatorPublishingState.GuidePdfsFor(library.Root, library.Gate.Id, third.Id).Any(),
            "The desktop listing should show one shared original for the selected units only.");
        var initial = await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        using (var leftDocument = PdfDocument.Open(drive.Items[firstGuide].Bytes!))
        using (var rightDocument = PdfDocument.Open(drive.Items[secondGuide].Bytes!))
            Require(initial.Published == 2 && initial.Current == 1 &&
                leftDocument.GetPage(1).Text.Contains("Primary wiring") &&
                leftDocument.GetPage(1).Text.Contains("Shared supplemental print") &&
                rightDocument.GetPage(1).Text.Contains("Shared supplemental print") &&
                state.Units[second.Id].Electrical is null,
                "The guide index should list the actual names in both units with no extra standalone electrical file.");

        var previous = OperatorPublishingState.LoadGuidePdfs(library.Root, library.Gate.Id).Single();
        File.WriteAllBytes(pdf, DrawingPdfFixture.TextPage(180));
        OperatorPublishingState.SaveGuidePdf(library.Data, library.Root, library.Gate.Id, previous.UnitIds, pdf, previous);
        var revised = await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        Require(revised.Published == 2 && revised.Current == 1 && File.Exists(left.Path) &&
            state.Units[first.Id].Guide!.Id == firstGuide && state.Units[second.Id].Guide!.Id == secondGuide &&
            state.Units[first.Id].Electrical!.Id == firstPdf, "Revising the shared PDF should preserve earlier bytes and the Drive IDs.");
    }

    private static async Task RemoveGuidePdfAsync()
    {
        using var library = new Fixture();
        using var drive = new FakeDrive();
        using var http = new HttpClient(drive);
        var publisher = new OperatorDrivePublisher(new(http, _ => Task.FromResult("fixture")), (_, _) => Task.FromResult<UnitGuidePhoto?>(null));
        var state = new OperatorPublishingState { PublishAll = true };
        var first = library.Units[0];
        var second = library.Units[1];
        library.AddPair(first, "Primary wiring", 0);
        string pdf = Path.Combine(library.DirectoryPath, "Shared supplemental print.pdf");
        File.WriteAllBytes(pdf, DrawingPdfFixture.TextPage(90));
        OperatorPublishingState.SaveGuidePdf(library.Data, library.Root, library.Gate.Id, [first.Id, second.Id], pdf, null);
        // An attachment saved by the earlier one-unit pilot lives in a per-unit folder.
        string legacy = Path.Combine(OperatorPublishingState.AttachmentsPath(library.Root, first.Id), "Pilot leftover.pdf");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.WriteAllBytes(legacy, DrawingPdfFixture.TextPage(0));
        await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        var firstGuide = state.Units[first.Id].Guide!.Id;
        Require(OperatorPublishingState.GuidePdfsFor(library.Root, library.Gate.Id, first.Id).Count() == 2, "Fixture should list the shared and pilot PDFs.");

        var shared = OperatorPublishingState.GuidePdfsFor(library.Root, library.Gate.Id, first.Id).Single(p => p.UnitIds.Count == 2);
        var now = new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero);
        OperatorPublishingState.RemoveGuidePdf(library.Data, library.Root, library.Gate.Id, first.Id, shared.Path, now);
        Require(OperatorPublishingState.GuidePdfsFor(library.Root, library.Gate.Id, first.Id).Select(p => Path.GetFileName(p.Path)).SequenceEqual(["Pilot leftover.pdf"]) &&
            OperatorPublishingState.GuidePdfsFor(library.Root, library.Gate.Id, second.Id).Single().UnitIds.SequenceEqual([second.Id]) &&
            File.Exists(shared.Path), "Removing from one unit should leave the shared file with the other unit.");

        OperatorPublishingState.RemoveGuidePdf(library.Data, library.Root, library.Gate.Id, first.Id, legacy, now);
        OperatorPublishingState.RemoveGuidePdf(library.Data, library.Root, library.Gate.Id, second.Id, shared.Path, now);
        string removed = OperatorPublishingState.RemovedGuideFolder(library.Root);
        Require(!OperatorPublishingState.GuidePdfsFor(library.Root, library.Gate.Id, first.Id).Any() &&
            !OperatorPublishingState.GuidePdfsFor(library.Root, library.Gate.Id, second.Id).Any() &&
            !OperatorPublishingState.LoadGuidePdfs(library.Root, library.Gate.Id).Any() &&
            !File.Exists(shared.Path) && !File.Exists(legacy) &&
            Directory.EnumerateFiles(removed, "*.pdf", SearchOption.AllDirectories).Select(Path.GetFileName).Order()
                .SequenceEqual(["Pilot leftover.pdf", "Shared supplemental print.pdf"]),
            "The last copies should move to Removed Guide PDFs rather than being deleted.");

        await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        using var document = PdfDocument.Open(drive.Items[firstGuide].Bytes!);
        Require(state.Units[first.Id].Guide!.Id == firstGuide && document.GetPage(1).Text.Contains("Primary wiring") &&
            !document.GetPage(1).Text.Contains("Shared supplemental print") && !document.GetPage(1).Text.Contains("Pilot leftover"),
            "The Drive guide should be rebuilt in place without the removed PDFs.");
    }

    private static async Task SparePartsAsync()
    {
        using var library = new Fixture();
        using var drive = new FakeDrive();
        using var http = new HttpClient(drive);
        var publisher = new OperatorDrivePublisher(new(http, _ => Task.FromResult("fixture")), (_, _) => Task.FromResult<UnitGuidePhoto?>(null));
        const string motor = "001224", sensor = "001225", latch = "LP-65";
        library.Data.SaveParts([
            new() { Id = "motor", PartNumber = motor, Description = "Gate motor" },
            new() { Id = "sensor", PartNumber = sensor, Description = "Safety sensor", ReportedQuantity = 88 },
            new() { Id = "latch", PartNumber = latch, Description = "Door latch", ReportedQuantity = 77 }
        ]);
        var first = library.Units[0];
        var second = library.Units[1];
        first.ReplacementPartIds = ["motor", "sensor"];
        second.ReplacementPartIds = ["latch"];
        library.Data.SaveSystems([first, second]);
        var state = new OperatorPublishingState { PublishAll = true, StockroomPlantId = "02" };
        await publisher.RunAsync(library.Data, library.Root, state, false, null, default);
        string firstFolder = state.Units[first.Id].Folder!.Id, firstGuide = state.Units[first.Id].Guide!.Id;
        var initial = new DateTimeOffset(new DateTime(2026, 11, 22, 13, 0, 0, DateTimeKind.Local));
        var nextDay = initial.AddHours(12);
        int scans = 0;
        Task<StockroomService.Snapshot> Read(string url, IReadOnlyCollection<string> ids, CancellationToken token)
        {
            Require(url == StockroomPlant.Find("02")!.Url && ids.ToHashSet().SetEquals([motor, sensor, latch]),
                "The published units should only scan their Item IDs at the selected stockroom.");
            scans++;
            if (scans == 3) throw new HttpRequestException("Plant network unavailable.");
            return Task.FromResult(scans switch
            {
                1 => new StockroomService.Snapshot([new("1224", 7, "", "BIN-A", "Available"), new(sensor, 0, "", "BIN-B", "Available")], initial),
                _ => new([new(motor, 4, "", "BIN-A", "Available"),
                    new(sensor, 90, "", "BIN-C", "Available"), new(sensor, 95, "", "BIN-D", "Available")], nextDay)
            });
        }
        await publisher.PublishSparePartsAsync(library.Data, library.Root, state, Read, initial, default);
        string firstParts = state.Units[first.Id].SpareParts!.Id, secondParts = state.Units[second.Id].SpareParts!.Id;
        string PdfText(string id)
        {
            using var pdf = PdfDocument.Open(drive.Items[id].Bytes!);
            return pdf.GetPage(1).Text;
        }
        string left = PdfText(firstParts), right = PdfText(secondParts);
        Require(left.Contains("Last successful stockroom scan") && left.Contains(OperatorSpareParts.ScanTime(initial)) &&
            left.Contains("Huntingdon stockroom") && left.Contains(motor) && left.Contains("BIN-A") && left.Contains("7 in stock") &&
            left.Contains("0 in stock") && !left.Contains(latch), "The PDF should contain the assigned IDs, confirmed bins, zero stock and scan time.");
        Require(right.Contains(latch) && right.Contains("Quantity unknown") && right.Contains("No confirmed count yet") &&
            !right.Contains(motor) && !right.Contains("77 in stock"), "An unconfirmed catalog snapshot was shown as stock or leaked to the other unit.");

        // Reload from Q to exercise the same persisted state used by the scheduled process.
        state = OperatorPublishingState.Load(library.Root);
        await publisher.PublishSparePartsAsync(library.Data, library.Root, state, Read, initial.AddHours(6), default);
        Require(scans == 1, "Routine publishing should reuse the same day's stockroom scan.");
        await publisher.PublishSparePartsAsync(library.Data, library.Root, state, Read, nextDay, default);
        left = PdfText(firstParts);
        Require(left.Contains("4 in stock") && left.Contains("0 in stock") && left.Contains(OperatorSpareParts.ScanTime(nextDay)) &&
            left.Contains(OperatorSpareParts.ScanTime(initial)) && !left.Contains("90 in stock") && state.Units[first.Id].SpareParts!.Id == firstParts &&
            state.Units[first.Id].Folder!.Id == firstFolder && state.Units[first.Id].Guide!.Id == firstGuide,
            "A partial scan should update the matched count, date older counts individually and preserve the Drive IDs.");

        int requests = drive.Requests;
        await publisher.PublishSparePartsAsync(library.Data, library.Root, state, Read, nextDay.AddHours(1), default, forceScan: true);
        Require(scans == 3 && drive.Requests == requests && PdfText(firstParts) == left &&
            state.StockroomScans["02"].Message?.Contains("Plant network unavailable") == true,
            "A same-day manual retry should run and keep the previous PDF and its dates if the scan fails.");
    }

    private static async Task ResumablePdfAsync()
    {
        using var drive = new FakeDrive();
        using var http = new HttpClient(drive);
        var client = new OperatorDriveClient(http, _ => Task.FromResult("fixture"));
        var payload = new byte[6 * 1024 * 1024];
        Random.Shared.NextBytes(payload);
        var created = await client.CreatePdfAsync("large-pdf", "root", "Large drawing.pdf", payload, default);
        Require(created.Id == "large-pdf" && drive.Items[created.Id].Bytes!.SequenceEqual(payload),
            "A large PDF should send the complete payload through a Drive upload session.");
        payload[^1] ^= 1;
        var updated = await client.UpdatePdfAsync(created.Id, payload, created.ETag, default);
        Require(updated.Id == created.Id && drive.Items[created.Id].Bytes!.SequenceEqual(payload),
            "Resumable updates must upload to the original ID.");
    }

    private static void CheckQrLabels()
    {
        var labels = Enumerable.Range(1, 11).Select(i => new UnitQrLabel("Asset 1066", $"Unit {i}", "Mérida",
            $"https://drive.google.com/drive/folders/stable{i}")).ToArray();
        byte[] bytes = OperatorPublishingPdf.QrLabels(labels);
        using var pdf = PdfDocument.Open(bytes);
        Require(pdf.NumberOfPages == 2 && pdf.GetPage(1).Width == 612 && pdf.GetPage(1).Height == 792,
            "All labels should fit across two US Letter print sheets.");
        Require(pdf.GetPage(1).GetAnnotations().Count() == 8 && pdf.GetPage(2).GetAnnotations().Count() == 3 &&
            pdf.GetPage(2).Text.Contains("Unit 11") && pdf.GetPage(2).Text.Contains("Mérida"), "Each label needs a clickable URL and explicit unit name.");
        var destinations = new List<string>();
        foreach (var page in pdf.GetPages())
        {
            foreach (var annotation in page.GetAnnotations())
            {
                string url = ((UriAction)annotation.Action!).Uri;
                destinations.Add(url);
                Require(DecodePrintedQr(page, annotation.Rectangle) == url, "The vector QR must scan to its unit folder.");
            }
        }
        Require(destinations.SequenceEqual(labels.Select(label => label.Url)), "The sheets should contain each unit URL once, in order.");
    }

    private static string? DecodePrintedQr(Page page, PdfRectangle bounds)
    {
        const double scale = 3;
        int size = (int)Math.Ceiling(bounds.Width * scale);
        byte[] raster = Enumerable.Repeat((byte)255, size * size).ToArray();
        foreach (var path in page.Paths)
        {
            if (!path.IsFilled || path.FillColor is null || path.FillColor.ToRGBValues() != (0d, 0d, 0d) ||
                path.GetBoundingRectangle() is not { } black || black.Left < bounds.Left || black.Right > bounds.Right ||
                black.Bottom < bounds.Bottom || black.Top > bounds.Top) continue;
            int left = (int)Math.Round((black.Left - bounds.Left) * scale);
            int right = (int)Math.Round((black.Right - bounds.Left) * scale);
            int top = (int)Math.Round((bounds.Top - black.Top) * scale);
            int bottom = (int)Math.Round((bounds.Top - black.Bottom) * scale);
            for (int y = top; y < bottom; y++) Array.Fill(raster, (byte)0, y * size + left, right - left);
        }
        var decoder = new BarcodeReaderGeneric { Options = new() { PossibleFormats = [BarcodeFormat.QR_CODE], PureBarcode = true } };
        return decoder.Decode(new RGBLuminanceSource(raster, size, size, RGBLuminanceSource.BitmapFormat.Gray8))?.Text;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class Fixture : IDisposable
    {
        internal string DirectoryPath { get; } = Directory.CreateTempSubdirectory("operator-publishing-").FullName;
        internal string Root => Data.SharedRoot;
        internal DataService Data { get; }
        internal SafetyGate Gate { get; }
        internal SafetySystem[] Units { get; }

        internal Fixture()
        {
            Data = new(false, Path.Combine(DirectoryPath, "settings"));
            Data.CreateBlankPlantLibrary(Path.Combine(DirectoryPath, "share"), "Assembly");
            Gate = new() { Id = "gate1", AssetNumber = "1066", AssetFolder = "Assets/Asset 1066", Category = "Assembly", Location = "West bay", Manufacturer = "Gränges" };
            Units = [new() { Id = "unit2", GateId = Gate.Id, UnitNumber = "2" }, new() { Id = "unit3", GateId = Gate.Id, UnitNumber = "3" }];
            Data.SaveGates([Gate]);
            Data.SaveSystems([.. Units]);
        }

        internal DataService.PairUploadResult AddPair(SafetySystem unit, string filename, int rotation, string? previous = null,
            IReadOnlyCollection<string>? unitIds = null, IReadOnlyCollection<string>? expectedReplacementUnits = null)
        {
            string pdf = Path.Combine(DirectoryPath, filename + ".pdf"), dwg = Path.Combine(DirectoryPath, filename + ".dwg");
            File.WriteAllBytes(pdf, DrawingPdfFixture.TextPage(rotation));
            File.WriteAllText(dwg, filename);
            var drawing = Data.LoadResources().FirstOrDefault(r => r.GateId == Gate.Id && r.StorageCategory == "Electrical Drawings")
                ?? AssetFileLayout.Create(Gate, "Electrical Drawings");
            return Data.SaveDrawingPair(drawing.ForUnit(unit.Id), Gate, unit, [pdf, dwg], previous, unitIds, expectedReplacementUnits);
        }

        public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
    }

    private sealed class FakeDrive : HttpMessageHandler
    {
        internal const string Folder = "application/vnd.google-apps.folder";
        internal const string Doc = "application/vnd.google-apps.document";
        internal sealed record Item(string Id, string Name, string MimeType, string? Parent, string? DriveId)
        {
            internal string Name { get; set; } = Name;
            internal string? Parent { get; set; } = Parent;
            internal bool Trashed { get; set; }
            internal byte[]? Bytes { get; set; }
            internal string Notes { get; set; } = "";
            internal int Revision { get; set; } = 1;
            internal string? Md5 => Bytes is null ? null : Convert.ToHexStringLower(MD5.HashData(Bytes));
            internal object Fields => new
            {
                id = Id, name = Name, mimeType = MimeType, driveId = DriveId, parents = Parent is null ? null : new[] { Parent },
                md5Checksum = Md5, version = Revision.ToString(), trashed = Trashed
            };
        }

        // Drive's change list: every create or edit gets the next position.
        private readonly List<(int Position, string Id)> _changes = new();
        private void Changed(Item item) => _changes.Add((_changes.Count + 1, item.Id));

        /// <summary>Someone edits a file on Drive (for example saving a DWG from AutoCAD).</summary>
        internal void EditFile(string id, byte[] bytes)
        {
            var item = Items[id];
            item.Bytes = bytes;
            item.Revision++;
            Changed(item);
        }

        /// <summary>Someone uploads a new file into a Drive folder.</summary>
        internal Item UploadFile(string parent, string name, byte[] bytes)
        {
            var item = Create("user-" + ++_nextId, name, "application/octet-stream", parent, bytes, Items[parent].DriveId);
            return item;
        }

        internal IEnumerable<Item> Children(string parent) => Items.Values.Where(item => item.Parent == parent && !item.Trashed);
        internal Dictionary<string, Item> Items { get; } = new();
        internal bool LoseNextFolderReply { get; set; }
        internal bool LoseNextPdfReply { get; set; }
        internal bool LoseNextNotesReply { get; set; }
        internal bool NotesApiEnabled { get; set; } = true;

        internal void EditNotes(string id, string text)
        {
            var item = Items[id];
            item.Notes = text;
            item.Revision++;
        }
        internal int Requests { get; private set; }
        private int _nextId;
        private Item? _upload;

        internal FakeDrive() => Create("root", "My Drive", Folder, null);

        internal Item FolderWithName(string name) => Items.Values.Single(item => item.MimeType == Folder && item.Name == name);

        internal Item Create(string id, string name, string mime, string? parent, byte[]? bytes = null, string? driveId = null)
        {
            var item = new Item(id, name, mime, parent, driveId) { Bytes = bytes };
            Items.Add(id, item);
            Changed(item);
            return item;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            Require(request.Headers.Authorization?.Parameter == "fixture", "Drive calls should carry publisher authentication.");
            string endpoint = request.RequestUri!.Segments[^1], query = Uri.UnescapeDataString(request.RequestUri.Query);
            if (request.RequestUri.Host == "docs.googleapis.com") return await NotesRequestAsync(request, endpoint, token);
            if (request.Method == HttpMethod.Get && endpoint == "generateIds")
                return Json(new { ids = new[] { "generated-" + ++_nextId } });
            if (request.Method == HttpMethod.Get && endpoint == "startPageToken")
                return Json(new { startPageToken = _changes.Count.ToString() });
            if (request.Method == HttpMethod.Get && endpoint == "changes")
            {
                int after = int.Parse(System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["pageToken"]!);
                var changed = _changes.Where(change => change.Position > after).Select(change => Items[change.Id]).ToArray();
                return Json(new
                {
                    changes = changed.Select(item => new { fileId = item.Id, removed = false, file = new { parents = item.Parent is null ? null : new[] { item.Parent }, md5Checksum = item.Md5 } }),
                    newStartPageToken = _changes.Count.ToString()
                });
            }
            if (request.Method == HttpMethod.Get && query.Contains("alt=media"))
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Items[endpoint].Bytes!) };
            if (request.Method == HttpMethod.Get && endpoint == "files")
            {
                var parents = Items.Values.Where(item => query.Contains($"'{item.Id}' in parents")).ToArray();
                string? driveId = parents.Select(parent => parent.DriveId).Distinct().Single();
                Require(driveId is null ? query.Contains("corpora=user") && !query.Contains("driveId=")
                    : query.Contains("corpora=drive") && query.Contains("driveId=" + driveId), "Use the correct Drive search corpus.");
                bool everything = !query.Contains("name = ") && !query.Contains("mimeType = ");
                var results = Items.Values.Where(item => !item.Trashed && parents.Any(parent => item.Parent == parent.Id) &&
                    (everything || query.Contains($"name = '{item.Name}'") || query.Contains($"mimeType = '{item.MimeType}'")));
                return Json(new { files = results.Select(item => item.Fields) });
            }
            if (request.Method == HttpMethod.Get) return Items.TryGetValue(endpoint, out var remote)
                ? Json(remote.Fields) : new(HttpStatusCode.NotFound);

            if (request.Method == HttpMethod.Put && query == "?upload_id=fixture")
            {
                Require(_upload is not null && request.Content!.Headers.ContentType?.MediaType is not null,
                    "A resumable upload should send the file bytes to the returned session URL.");
                var upload = _upload!;
                upload.Bytes = await request.Content!.ReadAsByteArrayAsync(token);
                Changed(upload);
                _upload = null;
                return Json(upload.Fields);
            }
            bool resumable = query.Contains("uploadType=resumable");
            if (resumable)
                Require(request.Headers.Contains("X-Upload-Content-Length") && request.Headers.Contains("X-Upload-Content-Type"),
                    "Drive upload session requests should include the PDF size and MIME type.");
            if (request.Method == HttpMethod.Patch && !request.RequestUri.AbsolutePath.StartsWith("/upload/", StringComparison.Ordinal))
            {
                // Metadata only: rename, move between folders, or move to the trash.
                var moved = Items[endpoint];
                var parameters = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
                if (parameters["addParents"] is { } add)
                {
                    Require(parameters["removeParents"] == moved.Parent, "A move should remove the item's current folder.");
                    moved.Parent = add;
                }
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                if (body.RootElement.TryGetProperty("name", out var renamed)) moved.Name = renamed.GetString()!;
                if (body.RootElement.TryGetProperty("trashed", out var trashed)) moved.Trashed = trashed.GetBoolean();
                moved.Revision++;
                Changed(moved);
                return Json(moved.Fields);
            }
            if (request.Method == HttpMethod.Patch)
            {
                Require(request.Headers.IfMatch.Any(), "Use the available Drive revision validator when updating a PDF.");
                if (resumable) return StartUpload(Items[endpoint]);
                var updated = Items[endpoint];
                updated.Bytes = await request.Content!.ReadAsByteArrayAsync(token);
                updated.Revision++;
                Changed(updated);
                if (LoseNextPdfReply)
                {
                    LoseNextPdfReply = false;
                    return new(HttpStatusCode.ServiceUnavailable);
                }
                return Json(updated.Fields);
            }

            var content = request.Content!;
            var metadata = content;
            byte[]? bytes = null;
            if (content is MultipartContent parts)
            {
                metadata = parts.First();
                bytes = await parts.Last().ReadAsByteArrayAsync(token);
            }
            using var document = JsonDocument.Parse(await metadata.ReadAsStringAsync(token));
            var entry = document.RootElement;
            string name = entry.GetProperty("name").GetString()!;
            string mime = entry.GetProperty("mimeType").GetString()!;
            var target = Items[entry.GetProperty("parents")[0].GetString()!];
            string id = entry.TryGetProperty("id", out var value) ? value.GetString()! : "generated-" + ++_nextId;
            var created = Create(id, name, mime, target.Id, bytes, target.DriveId);
            if (resumable) return StartUpload(created);
            if (mime == Folder && LoseNextFolderReply)
            {
                LoseNextFolderReply = false;
                return new(HttpStatusCode.ServiceUnavailable);
            }
            return Json(created.Fields);
        }

        private async Task<HttpResponseMessage> NotesRequestAsync(HttpRequestMessage request, string endpoint, CancellationToken token)
        {
            if (!NotesApiEnabled) return new(HttpStatusCode.Forbidden)
            {
                Content = JsonContent.Create(new { error = new { reason = "SERVICE_DISABLED" } })
            };
            string id = endpoint.Split(':')[0];
            var item = Items[id];
            Require(item.MimeType == Doc, "The Docs API should only edit the linked notes document.");
            if (request.Method == HttpMethod.Get)
                return Json(new
                {
                    documentId = id, revisionId = item.Revision.ToString(),
                    body = new
                    {
                        content = new[]
                        {
                            new { paragraph = new { elements = new[] { new { textRun = new { content = item.Notes + "\n" } } } } }
                        }
                    }
                });

            using var content = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            var body = content.RootElement;
            Require(body.GetProperty("writeControl").GetProperty("requiredRevisionId").GetString() == item.Revision.ToString(),
                "Assume the revision is current only if Google checks it.");
            string edited = item.Notes;
            foreach (var edit in body.GetProperty("requests").EnumerateArray())
            {
                if (edit.TryGetProperty("deleteContentRange", out var deletion))
                {
                    var range = deletion.GetProperty("range");
                    int start = range.GetProperty("startIndex").GetInt32(), end = range.GetProperty("endIndex").GetInt32();
                    edited = edited.Remove(start - 1, end - start);
                }
                else
                {
                    var insertion = edit.GetProperty("insertText");
                    edited = edited.Insert(insertion.GetProperty("location").GetProperty("index").GetInt32() - 1,
                        insertion.GetProperty("text").GetString()!);
                }
            }
            EditNotes(id, edited);
            if (LoseNextNotesReply)
            {
                LoseNextNotesReply = false;
                return new(HttpStatusCode.ServiceUnavailable);
            }
            return Json(new { documentId = id });
        }

        private HttpResponseMessage StartUpload(Item item)
        {
            _upload = item;
            return new(HttpStatusCode.OK)
            {
                Headers = { Location = new("https://www.googleapis.com/upload/drive/v3/files?upload_id=fixture") }
            };
        }

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(body),
            Headers = { ETag = new EntityTagHeaderValue("\"fixture-revision\"") }
        };
    }
}
