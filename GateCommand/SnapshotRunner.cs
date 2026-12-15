using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GateCommand.Views;

namespace GateCommand;

/// <summary>
/// Builds an isolated sample library from the bundled starter data, drives every page, saves
/// screenshots for design review, and checks the behaviour that matters. Never touches the
/// real profile, shared library, Google Drive, MaintainX or the stockroom.
/// </summary>
internal static class SnapshotRunner
{
    private static readonly List<string> Failures = [];
    private static string _output = "";

    public static async Task<int> RunAsync(string output)
    {
        _output = Path.GetFullPath(output);
        Active = true;
        Directory.CreateDirectory(Path.Combine(_output, "compact"));
        string root = Path.Combine(Path.GetTempPath(), "gatecommand-snapshot-" + Guid.NewGuid().ToString("N")[..8]);
        AppState.UseFolder(Path.Combine(root, "Profile"));
        Log("Sample library: " + root);

        var data = new DataService(initializeSharedDefaults: false, localSettingsDirectory: Path.Combine(root, "Settings"));
        data.Settings.SharedRoot = Path.Combine(root, "Shared");
        data.InitializeSharedData();
        var fixture = BuildFixture(data);

        var state = new AppState { PinnedUnitIds = [fixture.Unit.Id, fixture.Other.Id], RecentUnitIds = fixture.Recent };
        state.Save();
        ThemeSwitch.Apply(false);

        var shell = Open(data, state);
        await WaitAsync(() => shell.Library.Current is not null && shell.Health is not null, "library and health scan");
        await shell.BackgroundWork;
        shell.Stock.UseSnapshot(fixture.Stock, "Huntingdon: sample quantities for design review");
        await Idle();

        // ===== Behaviour checks =====
        var snapshot = shell.Library.Current!;
        var health = shell.Health!;
        Check(snapshot.Items.Count >= 50, $"Starter library loads its units ({snapshot.Items.Count}).");
        Check(health.For(fixture.Unit.Id)?.PdfCount == 1, "The uploaded drawing is found for the unit it was uploaded on.");
        Check(health.For(fixture.Sibling.Id)?.PdfCount == 1, "A shared drawing also appears on every unit it covers.");
        Check(health.For(fixture.Unit.Id)?.PublishLevel == Level.Good, "QR publish state is read from publishing.json.");
        Check(health.For(fixture.Failed.Id)?.PublishLevel == Level.Bad, "A failed publish is reported as a problem.");
        Check(health.For(fixture.Unit.Id)?.MaintainXAssetId == 4012, "MaintainX links are read from the shared mapping.");
        var hits = shell.Index.Query("1225 10");
        Check(hits.FirstOrDefault()?.UnitId == fixture.Unit.Id, $"Searching \"1225 10\" puts {fixture.Unit.UnitDisplay} of Asset 1225 first (got {hits.FirstOrDefault()?.Title}).");
        Check(shell.Index.Query("asset 1225 unti 10").Any(h => h.UnitId == fixture.Unit.Id), "Search tolerates a typo (\"unti\").");
        Check(shell.Index.Query("control panel schematic").Any(h => h.Kind == HitKind.Drawing), "Drawings are searchable by file name words.");
        Check(shell.Index.Query("doctor").Any(h => h.Kind == HitKind.Command), "Commands are searchable.");
        var report = DoctorReport.LoadLast();
        Check(report is not null, "The Library Doctor ran automatically after loading.");
        Check(report?.Findings.Any(f => f.Title.StartsWith("Same print stored", StringComparison.Ordinal)) == true, "The Doctor finds the identical print stored on two assets.");
        Check(report?.Findings.Any(f => f.Severity == Severity.Problem && f.UnitId == fixture.Failed.Id) == true, "The Doctor reports the failed publish as a problem.");
        Check(report?.Findings.Any(f => f.Category == "Drawings" && f.Title.Contains("no electrical drawing")) == true, "The Doctor lists units without drawings.");
        var meta = shell.Library.Mirror.ReadMeta();
        Check(meta is not null && meta.Files > 50, $"The offline copy was saved ({meta?.Files} files).");
        string mirroredPdf = Path.Combine(shell.Library.Mirror.LibraryRoot, Path.GetRelativePath(data.SharedRoot, fixture.PdfPath));
        Check(File.Exists(mirroredPdf), "The current drawing PDF is in the offline copy.");
        Check(!Directory.EnumerateFiles(shell.Library.Mirror.LibraryRoot, "*.dwg", SearchOption.AllDirectories).Any(), "DWGs are not copied offline (PDFs are what technicians read).");
        Check(!Directory.EnumerateFiles(shell.Library.Mirror.LibraryRoot, "*", SearchOption.AllDirectories).Any(f => f.Contains(Path.DirectorySeparatorChar + "Archive" + Path.DirectorySeparatorChar)), "Archived revisions stay out of the offline copy.");

        // ===== Phone print reports =====
        Check(PrintRequestLinks.UnitEntry(SampleForm) == "entry.111111", "The unit question is found in the pre-filled form link.");
        string? link = PrintRequestLinks.ReportLink(data.LoadPrintRequests().Settings, fixture.Unit.Id, "Asset 1225 / Unit 10");
        Check(link is not null && link.Contains("entry.111111=Asset%201225", StringComparison.Ordinal) && link.Contains("ref%20" + PrintRequestLinks.UnitCode(fixture.Unit.Id), StringComparison.Ordinal),
            "Each unit gets its own form link with the unit filled in.");
        Check(fixture.Parsed.Count == 1 && fixture.Parsed[0].UnitId == fixture.Unit.Id && fixture.Parsed[0].Reporter == "Mike" && fixture.Parsed[0].Source == "Phone",
            "A phone answer in the response sheet is matched to its unit (blank rows are ignored).");
        Check(PrintRequestLinks.ParseResponses("Timestamp,Unit,What doesn't match the print?,Your name\n" +
            $"11/28/2026 7:42:10,\"Asset 1225 / Unit 10 (ref {PrintRequestLinks.UnitCode(fixture.Unit.Id)})\",\"Photo-eye PE2 is wired to TB1-14, the print shows TB1-12\",Mike\n", data.LoadSystems())
            .Single().Id == fixture.Parsed[0].Id, "Reading the same answer again does not create a duplicate report.");
        byte[] reportPdf = OperatorPublishingPdf.ReportPage(new OperatorPublicationUnit(fixture.Gate, fixture.Unit, "Asset 1225", "Unit 10"), link!, "https://drive.google.com/drive/folders/sample");
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(reportPdf))
            Check(pdf.NumberOfPages == 1 && pdf.GetPage(1).Text.Contains("Tap here to report the print", StringComparison.Ordinal) && Encoding.Latin1.GetString(reportPdf).Contains("/URI", StringComparison.Ordinal),
                "The QR folder's Report a print problem page has the tap target and the unit's link.");
        Check(shell.PrintRequests?.Requests.Count(r => !r.Resolved) == 2 && shell.OpenPrintRequests(fixture.Unit.Id).Count == 1, "Gate Command lists the open print reports.");

        // ===== Any equipment, by asset number only =====
        string firstArea = data.LoadCategories().First();
        var (conveyorGate, conveyor) = data.CreateWholeAsset(firstArea, "9301", "", "Conveyor", "North dock");
        bool duplicateRefused = false;
        try { data.CreateWholeAsset(firstArea, "9301", "", "", ""); } catch (InvalidOperationException) { duplicateRefused = true; }
        await shell.ReloadAsync();
        await shell.BackgroundWork;
        var added = shell.Library.Current!.Find(conveyor.Id);
        Check(added is not null && added.Title == "Asset 9301" && added.Unit.IsWholeAsset, "An asset with only an asset number appears as \"Asset 9301\" with no unit number.");
        Check(added is not null && shell.Library.Current!.PartsFor(added.Unit).Count == 0, "A new non-gate asset starts with no spare parts (no Safe2Cross parts).");
        Check(!string.IsNullOrWhiteSpace(conveyorGate.AssetFolder) && data.LoadResources().Count(r => r.GateId == conveyorGate.Id && r.StorageMode == "Asset") == 3,
            "The new asset gets its organized folder and drawing collections, so PDF + DWG uploads work right away.");
        Check(duplicateRefused, "Adding the same asset number twice in one area is refused.");
        Check(shell.Index.Query("9301 conveyor").FirstOrDefault()?.UnitId == conveyor.Id, "The new asset is searchable by number and type.");

        // ===== Pages =====
        await Capture(shell, "01-overview", () => shell.Navigate("home"));
        await Capture(shell, "02-units", () => shell.Navigate("units"));
        await Capture(shell, "03-unit-drawing", () => shell.OpenUnit(fixture.Unit.Id), settle: 4500);
        if (shell.Host.Content is UnitView unitView)
        {
            Check(unitView.Viewer.Current?.Path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) == true, "The unit page opens on its electrical PDF.");
            await Capture(shell, "04-unit-parts", () => unitView.SelectTab("parts"));
            await Capture(shell, "05-unit-documents", () => unitView.SelectTab("documents"));
            await Capture(shell, "06-unit-equipment", () => unitView.SelectTab("equipment"));
            await Capture(shell, "07-unit-history", () => unitView.SelectTab("history"), settle: 1500);
            unitView.SelectTab("drawing");

            // Add Files: a drawing revision, a PLC backup, a manual, a file it can't place and a DWG without its PDF.
            string incoming = Path.Combine(Path.GetTempPath(), "GateCommand snapshot files", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(incoming);
            string Put(string name) { string path = Path.Combine(incoming, name); File.WriteAllBytes(path, [1, 2, 3]); return path; }
            var drawingName = Path.GetFileNameWithoutExtension(unitView.Viewer.Current?.Path ?? "Unit wiring.pdf");
            var addFiles = new[] { Put(drawingName + ".pdf"), Put(drawingName + ".dwg"), Put("Gate PLC backup.zip"), Put("Hokuyo UAM manual.pdf"), Put("readings.bin"), Put("Spare sheet.dwg") };
            await Capture(shell, "21-add-files", () => unitView.OpenAddFiles(addFiles), settle: 3000);
            unitView.CloseAddFiles();

            var work = shell.BeginWork("Updating Google Drive…");
            work.Report("Updating Google Drive · 3 of 12 · Asset 1225 / Unit 10", 0.25);
            await Capture(shell, "22-progress", () => { }, settle: 700);
            Check(shell.WorkBar.Visibility == Visibility.Visible && shell.WorkText.Text.Contains("3 of 12"), "The progress bar shows while slow work runs.");
            work.Dispose();
            await Idle();
            Check(shell.WorkBar.Visibility == Visibility.Collapsed, "The progress bar hides when the work is done.");
        }
        else Check(false, "The unit page opened.");
        await Capture(shell, "08-palette", () => shell.OpenPalette("1225"));
        await Capture(shell, "09-palette-commands", () => shell.OpenPalette(""));
        shell.Palette.Visibility = Visibility.Collapsed;
        await Capture(shell, "10-doctor", () => shell.Navigate("doctor"));
        await Capture(shell, "11-workorders", () => shell.Navigate("workorders"));
        await Capture(shell, "12-parts", () => shell.Navigate("parts"));
        await Capture(shell, "13-documents", () => shell.Navigate("documents"));
        await Capture(shell, "14-activity", () => shell.Navigate("activity"), settle: 1500);
        await Capture(shell, "19-prints-to-update", () => shell.Navigate("prints"));
        await Capture(shell, "20-new-asset", () => shell.OpenUnit(conveyor.Id), settle: 1500);
        data.ResolvePrintRequest(fixture.Parsed[0].Id, "");
        await shell.RefreshPrintRequestsAsync();
        Check(shell.OpenPrintRequests(fixture.Unit.Id).Count == 0 && shell.PrintRequests?.Requests.Single(r => r.Id == fixture.Parsed[0].Id).Resolved == true, "Mark Updated closes the report for everyone.");
        data.ReopenPrintRequest(fixture.Parsed[0].Id);
        await shell.RefreshPrintRequestsAsync();
        shell.SetTheme(true);
        await Capture(shell, "15-overview-dark", () => shell.Navigate("home"));
        await Capture(shell, "16-unit-dark", () => shell.OpenUnit(fixture.Unit.Id), settle: 4500);
        shell.SetTheme(false);
        shell.Close();

        // ===== Offline: the shared library is unreachable, the local copy opens read-only =====
        var unreachable = new DataService(initializeSharedDefaults: false, localSettingsDirectory: Path.Combine(root, "SettingsOffline"));
        unreachable.Settings.SharedRoot = Path.Combine(root, "Missing share");
        var offline = Open(unreachable, AppState.Load());
        await WaitAsync(() => offline.Library.Current is not null, "offline copy");
        await Idle();
        Check(offline.Library.IsOffline && !offline.Library.CanEdit, "With the shared library unreachable, the offline copy opens read-only.");
        Check(offline.Library.Current?.Find(fixture.Unit.Id) is not null, "Units are available offline.");
        await Capture(offline, "17-offline-overview", () => offline.Navigate("home"));
        await Capture(offline, "18-offline-unit", () => offline.OpenUnit(fixture.Unit.Id), settle: 4500);
        if (offline.Host.Content is UnitView offlineUnit)
            Check(offlineUnit.Viewer.Current is not null && File.Exists(offlineUnit.Viewer.Current.Path), "The drawing opens from the offline copy.");
        offline.Close();

        // ===== Data safety in the engine =====
        string systems = Path.Combine(data.SharedRoot, "Data", "systems.json");
        string original = File.ReadAllText(systems);
        File.WriteAllText(systems, "{ this is not valid JSON");
        bool refused = false;
        try { data.LoadSystems(); } catch (LibraryReadException) { refused = true; }
        Check(refused, "A damaged shared record is reported instead of being read as an empty list.");
        File.WriteAllText(systems, original);
        string units = File.ReadAllText(systems);
        var raw = JsonSerializer.Deserialize<List<Dictionary<string, JsonElement>>>(units)!;
        raw[0]["futureField"] = JsonSerializer.SerializeToElement("kept");
        File.WriteAllText(systems, JsonSerializer.Serialize(raw));
        data.SaveSystems(data.LoadSystems());
        Check(File.ReadAllText(systems).Contains("futureField", StringComparison.Ordinal), "Fields written by other app versions are kept when records are saved.");

        Log(Failures.Count == 0 ? "ALL CHECKS PASSED" : $"{Failures.Count} CHECK(S) FAILED");
        foreach (string failure in Failures) Log("FAILED: " + failure);
        try { Directory.Delete(root, true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return Failures.Count == 0 ? 0 : 2;
    }

    private static ShellWindow Open(DataService data, AppState state)
    {
        var shell = new ShellWindow(data, state, isolated: true)
        {
            Width = 1440, Height = 900, WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0, ShowActivated = false
        };
        shell.Show();
        return shell;
    }

    private static void Check(bool condition, string description)
    {
        Log((condition ? "PASS  " : "FAIL  ") + description);
        if (!condition) Failures.Add(description);
    }

    public static bool Active { get; private set; }

    /// <summary>Records an unhandled UI exception as a failed check instead of stopping the run silently.</summary>
    public static void Unhandled(Exception error) => Check(false, "No unhandled UI errors (" + error.GetType().Name + ": " + error.Message + ")");

    private static void Log(string text)
    {
        Console.WriteLine("[gate-command] " + text);
        try { File.AppendAllText(Path.Combine(_output, "results.txt"), text + Environment.NewLine); }
        catch (IOException) { }
    }

    private static async Task Idle() => await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

    private static async Task WaitAsync(Func<bool> condition, string what, int seconds = 90)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Timed out waiting for " + what + ".");
            await Task.Delay(150);
        }
    }

    private static async Task Capture(ShellWindow shell, string name, Action action, int settle = 900)
    {
        try
        {
            action();
            await Idle();
            await Task.Delay(settle);
            await Idle();
            var root = shell.Root;
            int width = (int)Math.Ceiling(root.ActualWidth), height = (int)Math.Ceiling(root.ActualHeight);
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(root);
            Save(bitmap, Path.Combine(_output, name + ".png"), png: true);
            var compact = new TransformedBitmap(bitmap, new ScaleTransform(1100.0 / width, 1100.0 / width));
            Save(compact, Path.Combine(_output, "compact", name + ".jpg"), png: false);
            Log("Saved " + name);
        }
        catch (Exception error) { Check(false, $"Page {name} rendered without errors ({error.GetType().Name}: {error.Message})"); }
    }

    private static void Save(BitmapSource image, string path, bool png)
    {
        BitmapEncoder encoder = png ? new PngBitmapEncoder() : new JpegBitmapEncoder { QualityLevel = 72 };
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    // ===== Sample library =====
    private sealed record Fixture(SafetySystem Unit, SafetySystem Sibling, SafetySystem Other, SafetySystem Failed, string PdfPath, List<string> Recent, StockroomService.Snapshot Stock, SafetyGate Gate, List<PrintRequest> Parsed);

    private const string SampleForm = "https://docs.google.com/forms/d/e/1FAIpQLSdSampleReportForm/viewform?usp=pp_url&entry.111111=UNIT";
    private const string SampleSheet = "https://docs.google.com/spreadsheets/d/1AbCdEfGhIjKlMnOpQrStUvWxYz0123456789abc/edit#gid=0";

    private static Fixture BuildFixture(DataService data)
    {
        var gates = data.LoadGates();
        var units = data.LoadSystems(gates);
        var gate = gates.First(g => g.AssetNumber == "1225");
        var other = gates.First(g => g.AssetNumber is not "1225" && units.Count(u => u.GateId == g.Id) >= 1 && g.AssetNumber.Length > 0);
        foreach (var g in new[] { gate, other }) g.AssetFolder = AssetFileLayout.SuggestedRoot(g);
        data.SaveGates(gates);
        units = data.LoadSystems(gates);
        var onGate = units.Where(u => u.GateId == gate.Id).OrderBy(u => int.TryParse(u.UnitNumber, out int n) ? n : 99).ToList();
        var unit = onGate.FirstOrDefault(u => u.UnitNumber == "10") ?? onGate[0];
        var sibling = onGate.First(u => u.Id != unit.Id);
        var otherUnit = units.First(u => u.GateId == other.Id);

        string sources = Path.Combine(Path.GetDirectoryName(data.SharedRoot)!, "Sources");
        Directory.CreateDirectory(sources);
        string pdfA = Path.Combine(sources, "rev-a", "1225 Gate control panel schematic.pdf");
        string dwgA = Path.Combine(sources, "rev-a", "1225 Gate control panel schematic.dwg");
        string pdfB = Path.Combine(sources, "rev-b", "1225 Gate control panel schematic.pdf");
        string dwgB = Path.Combine(sources, "rev-b", "1225 Gate control panel schematic.dwg");
        WriteDrawing(pdfA, "A", "Asset 1225"); WriteDwg(dwgA, "A");
        WriteDrawing(pdfB, "B", "Asset 1225"); WriteDwg(dwgB, "B");

        // Revision A for every unit on the asset, then revision B replaces it (A is archived).
        var view = AssetFileLayout.Create(gate, "Electrical Drawings").ForUnit(unit.Id);
        data.SaveDrawingPair(view, gate, unit, [pdfA, dwgA], unitIds: onGate.Select(u => u.Id).ToList());
        var record = data.LoadResources().Single(r => r.Id == view.Id);
        string current = Path.Combine(data.ResourceCurrentFolder(record, gate), record.DrawingPairs.Single().Pdf);
        var saved = data.SaveDrawingPair(record.ForUnit(unit.Id), gate, unit, [pdfB, dwgB], replaceFile: current);
        // The same current print uploaded separately on another asset: the Doctor should notice.
        var otherView = AssetFileLayout.Create(other, "Electrical Drawings").ForUnit(otherUnit.Id);
        data.SaveDrawingPair(otherView, other, otherUnit, [pdfB, dwgB], unitIds: [otherUnit.Id]);

        data.SaveSystemNotes(unit, "Reset: key switch on the panel door, then press the blue RESET button for 2 s.\nUpper photo-eye was realigned 11/02 (bracket loosened by forklift).\nSpare arm and breakaway kit are in TOP T-05.");
        data.LogAudit("Shared notes updated", gate.Id, unit.Id, details: "Reset procedure and photo-eye note");

        // QR publishing state (as written by the publisher) and MaintainX links.
        var all = data.LoadSystems(data.LoadGates());
        string root = Path.GetFullPath(data.SharedRoot);
        var publishing = new OperatorPublishingState { Root = new DriveFolder("sample-root", "https://drive.google.com/drive/folders/sample-root") };
        var failed = all.First(u => u.GateId != gate.Id && u.Id != otherUnit.Id);
        int index = 0;
        foreach (var u in all.Take(48))
        {
            index++;
            publishing.Units[u.Id] = new OperatorUnitPublication
            {
                GateId = u.GateId,
                Folder = new DriveFolder("folder-" + index, "https://drive.google.com/drive/folders/sample-" + index),
                Error = u.Id == failed.Id ? "Google Drive refused the upload (403: the publishing account lost access to the folder)." : null
            };
        }
        if (!publishing.Units.ContainsKey(failed.Id)) publishing.Units[failed.Id] = new OperatorUnitPublication { GateId = failed.GateId, Error = "Google Drive refused the upload (403)." };
        if (!publishing.Units.ContainsKey(unit.Id)) publishing.Units[unit.Id] = new OperatorUnitPublication { GateId = gate.Id, Folder = new DriveFolder("folder-unit", "https://drive.google.com/drive/folders/sample-unit") };
        publishing.Save(root);
        var links = new Dictionary<string, MaintainXAsset>
        {
            [unit.Id] = new(4012, "Safety gate 1225 / Unit 10"),
            [sibling.Id] = new(4013, "Safety gate 1225 / Unit " + sibling.UnitNumber),
            [otherUnit.Id] = new(4100, "Safety gate " + other.AssetNumber)
        };
        File.WriteAllText(Path.Combine(root, "Data", "maintainx-assets.json"), JsonSerializer.Serialize(links));

        // Sample stock: most parts in stock, a few out, the rest unknown.
        var rows = new List<StockroomService.Row>();
        int n = 0;
        foreach (var part in data.LoadParts().Where(p => !string.IsNullOrWhiteSpace(p.PartNumber)))
        {
            n++;
            if (n % 7 == 0) continue;
            rows.Add(new StockroomService.Row(part.PartNumber, n % 9 == 0 ? 0 : (n * 3) % 17 + 1, "02", part.LocationValue.Length > 0 ? part.LocationValue : "TOP T-0" + (n % 9 + 1), "Available"));
        }
        var stock = new StockroomService.Snapshot(rows, DateTimeOffset.Now);

        // Phone reporting: the form's pre-filled link, one answer from the response sheet, and one report from a PC.
        data.SavePrintRequestSettings(SampleForm, SampleSheet);
        string csv = "Timestamp,Unit,What doesn't match the print?,Your name\r\n" +
            $"11/28/2026 7:42:10,\"Asset 1225 / Unit 10 (ref {PrintRequestLinks.UnitCode(unit.Id)})\",\"Photo-eye PE2 is wired to TB1-14, the print shows TB1-12\",Mike\r\n" +
            "11/28/2026 8:05:51,,,\r\n";
        var parsed = PrintRequestLinks.ParseResponses(csv, data.LoadSystems());
        data.UpdatePrintRequests(file => file.Requests.AddRange(parsed));
        data.AddPrintRequest(otherUnit, "Asset " + other.AssetNumber, "The signal column moved to the other post; the print still shows the old location.", "Dana");

        var recent = all.Where(u => u.GateId == gate.Id).Select(u => u.Id).Take(3).Concat(all.Skip(5).Take(4).Select(u => u.Id)).Distinct().ToList();
        return new Fixture(unit, sibling, otherUnit, failed, saved.PdfPath, recent, stock, gate, parsed);
    }

    private static void WriteDwg(string path, string revision)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[4096];
        Encoding.ASCII.GetBytes("AC1032").CopyTo(bytes, 0);
        Encoding.ASCII.GetBytes("Sample drawing revision " + revision).CopyTo(bytes, 64);
        File.WriteAllBytes(path, bytes);
    }

    /// <summary>A two-page vector schematic (ANSI B landscape) so the viewer has real line work and text to show.</summary>
    private static void WriteDrawing(string path, string revision, string asset)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var pages = new List<string> { SchematicPage(revision, asset, 1), TerminalPage(revision, asset, 2) };
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [" + string.Join(" ", pages.Select((_, i) => $"{5 + i * 2} 0 R")) + $"] /Count {pages.Count} >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold >>"
        };
        foreach (string content in pages)
        {
            int contentId = objects.Count + 2;
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 1224 792] /Resources << /Font << /F1 3 0 R /F2 4 0 R >> >> /Contents {contentId} 0 R >>");
            objects.Add($"<< /Length {Encoding.ASCII.GetByteCount(content)} >>\nstream\n{content}\nendstream");
        }
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (int i = 0; i < objects.Count; i++)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(pdf.ToString()));
            pdf.Append(i + 1).Append(" 0 obj\n").Append(objects[i]).Append("\nendobj\n");
        }
        int xref = Encoding.ASCII.GetByteCount(pdf.ToString());
        pdf.Append("xref\n0 ").Append(objects.Count + 1).Append("\n0000000000 65535 f \n");
        foreach (int offset in offsets) pdf.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        pdf.Append("trailer\n<< /Size ").Append(objects.Count + 1).Append(" /Root 1 0 R >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes(pdf.ToString()));
    }

    private static string Text(double x, double y, double size, string text, bool bold = false) =>
        string.Create(CultureInfo.InvariantCulture, $"BT /{(bold ? "F2" : "F1")} {size} Tf {x} {y} Td ({text.Replace("(", "\\(").Replace(")", "\\)")}) Tj ET\n");

    private static string Frame(string revision, string asset, int page, string title)
    {
        var s = new StringBuilder();
        s.Append("0.1 0.1 0.1 RG 2 w 24 24 1176 744 re S 1 w 36 36 1152 720 re S\n");
        // Grid references
        for (int i = 1; i < 8; i++) s.Append(string.Create(CultureInfo.InvariantCulture, $"{36 + i * 144} 756 m {36 + i * 144} 768 l S {36 + i * 144} 24 m {36 + i * 144} 36 l S\n"));
        // Title block
        s.Append("0.5 w 828 36 360 120 re S 828 96 m 1188 96 l S 828 66 m 1188 66 l S 1008 36 m 1008 96 l S\n");
        s.Append(Text(840, 132, 14, title, true));
        s.Append(Text(840, 112, 9, "GRANGES - SAFETY GATE ELECTRICAL"));
        s.Append(Text(840, 78, 9, asset.ToUpperInvariant() + "  /  SAFE2CROSS BARRIER GATE"));
        s.Append(Text(840, 46, 9, $"SHEET {page} OF 2"));
        s.Append(Text(1020, 78, 9, "REV " + revision + (revision == "B" ? "  -  ADD PHOTO-EYE PE2" : "  -  ISSUED FOR CONSTRUCTION")));
        s.Append(Text(1020, 46, 9, "SAMPLE DRAWING - NOT FOR USE"));
        return s.ToString();
    }

    private static string SchematicPage(string revision, string asset, int page)
    {
        var s = new StringBuilder(Frame(revision, asset, page, "GATE CONTROL PANEL SCHEMATIC"));
        // Power rails
        s.Append("1.5 w 90 700 m 90 200 l S 760 700 m 760 200 l S 0.8 w\n");
        s.Append(Text(70, 712, 10, "+24V DC", true)); s.Append(Text(745, 712, 10, "0V", true));
        string[] rungs = ["E-STOP ES1", "KEY SWITCH S2", "RESET PB3", "PHOTO-EYE PE1", revision == "B" ? "PHOTO-EYE PE2" : "SPARE", "ARM UP LS1", "ARM DOWN LS2", "BEACON H1"];
        for (int i = 0; i < rungs.Length; i++)
        {
            double y = 660 - i * 58;
            s.Append(string.Create(CultureInfo.InvariantCulture, $"90 {y} m 200 {y} l S 200 {y - 10} 40 20 re S 240 {y} m 470 {y} l S 470 {y} m 510 {y} l S\n"));
            s.Append(string.Create(CultureInfo.InvariantCulture, $"510 {y - 10} 40 20 re S 550 {y} m 760 {y} l S\n"));
            s.Append(Text(196, y + 14, 8, $"{i + 1:00}"));
            s.Append(Text(250, y + 6, 9, rungs[i], true));
            s.Append(Text(512, y + 14, 8, "K" + (i + 1)));
            s.Append(Text(580, y + 6, 8, $"PLC X{i:00}  /  TB1-{10 + i}"));
        }
        // PLC block
        s.Append("1 w 900 300 220 380 re S\n");
        s.Append(Text(915, 655, 12, "PLC  DL06", true));
        for (int i = 0; i < 12; i++) s.Append(Text(915, 625 - i * 26, 8, $"X{i:00}   {(i < rungs.Length ? rungs[i] : "SPARE")}"));
        return s.ToString();
    }

    private static string TerminalPage(string revision, string asset, int page)
    {
        var s = new StringBuilder(Frame(revision, asset, page, "TERMINALS AND FIELD WIRING"));
        s.Append(Text(80, 720, 12, "TERMINAL STRIP TB1", true));
        for (int i = 0; i < 24; i++)
        {
            double y = 690 - i * 24;
            s.Append(string.Create(CultureInfo.InvariantCulture, $"80 {y - 8} 60 18 re S 140 {y} m 420 {y} l S\n"));
            s.Append(Text(92, y - 3, 8, $"TB1-{i + 1}"));
            s.Append(Text(160, y + 3, 8, i % 3 == 0 ? "BRN 24V" : i % 3 == 1 ? "BLU 0V" : "BLK SIGNAL"));
        }
        s.Append(Text(520, 720, 12, "SIGNAL COLUMN 8WD4613 (M12, 8-PIN)", true));
        for (int i = 0; i < 8; i++) s.Append(Text(520, 690 - i * 22, 9, $"PIN {i + 1}  -  {(new[] { "WHT INPUT 1", "BRN 24V", "GRN INPUT 2", "YEL INPUT 3", "GRY INPUT 4", "PNK INPUT 5", "BLU 0V", "RED INPUT 6" })[i]}"));
        return s.ToString();
    }
}
