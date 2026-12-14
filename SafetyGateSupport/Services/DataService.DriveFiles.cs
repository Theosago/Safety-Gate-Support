using System.IO;
using SafetyGateSupport.Models;

namespace SafetyGateSupport.Services;

/// <summary>
/// The library side of two-way file sync with each unit's Google Drive "Files" folder. The shared
/// library stays the source of truth: an edit made on Drive becomes a new current revision here and
/// the previous file is archived, exactly like a replacement made in the app.
/// </summary>
public partial class DataService
{
    /// <summary>Replaces a current library file with the revision saved on Google Drive. The old file is archived.</summary>
    internal string ApplyDriveRevision(string gateId, string resourceId, string fileName, byte[] bytes)
    {
        using var lease = AcquireAssetWriteLock();
        var (gate, resources, resource, folder) = DriveTarget(gateId, resourceId);
        string target = Path.Combine(folder, fileName);
        if (!File.Exists(target)) throw new IOException($"{fileName} is no longer a current file in the library.");
        string archive = ResourceArchiveFolder(resource, gate);
        Directory.CreateDirectory(archive);
        string backup = UniquePath(archive, $"{Path.GetFileNameWithoutExtension(fileName)} - {DateTime.Now:yyyy-MM-dd HHmmssfff}{Path.GetExtension(fileName)}");
        File.Copy(target, backup, false);
        WriteVerified(target, bytes);

        // When both halves of a drawing (or signal) pair have now been revised, record them as a matched
        // pair again. A DWG edited alone keeps the "PDF may be out of date" warning until its PDF follows.
        var pair = resource.DrawingPairs.FirstOrDefault(p => p.Contains(fileName));
        if (pair is not null)
        {
            string pdf = Path.Combine(folder, pair.Pdf), dwg = Path.Combine(folder, pair.Dwg);
            if (File.Exists(pdf) && File.Exists(dwg))
            {
                string pdfHash = AssetStorageMigration.Hash(pdf), dwgHash = AssetStorageMigration.Hash(dwg);
                if (pdfHash != pair.PdfHash && dwgHash != pair.DwgHash)
                {
                    pair.PdfHash = pdfHash; pair.DwgHash = dwgHash;
                    pair.UploadedTogetherUtc = DateTimeOffset.UtcNow;
                    pair.ReviewNote = "Both files were updated from Google Drive.";
                    SaveResources(resources);
                }
            }
        }
        WriteAssetFileIndex(gate);
        LogAudit("File updated from Google Drive", gate.Id, resourceId: resource.Id, details: fileName + "; previous revision archived");
        return target;
    }

    /// <summary>
    /// Both the library and Drive changed the same file. The library revision stays current; the Drive
    /// revision is kept beside the archive so nobody's work is lost.
    /// </summary>
    internal string SaveDriveConflictCopy(string gateId, string resourceId, string fileName, byte[] bytes)
    {
        using var lease = AcquireAssetWriteLock();
        var (gate, _, resource, _) = DriveTarget(gateId, resourceId);
        string archive = ResourceArchiveFolder(resource, gate);
        Directory.CreateDirectory(archive);
        string copy = UniquePath(archive, $"{Path.GetFileNameWithoutExtension(fileName)} - Google Drive edit not applied {DateTime.Now:yyyy-MM-dd HHmm}{Path.GetExtension(fileName)}");
        WriteVerified(copy, bytes);
        LogAudit("Google Drive edit kept as a copy", gate.Id, resourceId: resource.Id,
            details: $"{fileName} changed in the library and on Google Drive. The library version stays current; the Drive version was saved as {Path.GetFileName(copy)} in the archive.");
        return copy;
    }

    /// <summary>
    /// A file someone added to a unit's Drive subfolder. PLC and scanner files are added on their own;
    /// drawings (PDF + DWG) and signal configurations (.signal + PDF) are only added as matching pairs.
    /// Returns the library paths that were created.
    /// </summary>
    internal IReadOnlyList<string> AddDriveFiles(string unitId, string category, IReadOnlyList<(string Name, byte[] Bytes)> files)
    {
        var gates = LoadGates();
        var unit = LoadSystems(gates).FirstOrDefault(u => u.Id.Equals(unitId, StringComparison.OrdinalIgnoreCase))
            ?? throw new IOException("The unit is no longer in the library.");
        var gate = GateFor(unit, gates) ?? throw new IOException("The unit's asset is no longer in the library.");
        string staging = Path.Combine(Path.GetTempPath(), "SafetyGateSupport", "Drive import", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var paths = files.Select(file =>
            {
                string path = Path.Combine(staging, AssetFileLayout.SafeName(Path.GetFileNameWithoutExtension(file.Name)) + Path.GetExtension(file.Name));
                File.WriteAllBytes(path, file.Bytes);
                return path;
            }).ToArray();
            var created = new List<string>();
            if (category == "Electrical Drawings")
            {
                if (paths is not [_, _] || !paths.Any(IsExtension(".pdf")) || !paths.Any(IsExtension(".dwg")))
                    throw new InvalidOperationException("Add a drawing to the Drive folder as a PDF and DWG with the same name.");
                var view = (LoadResources().FirstOrDefault(r => r.GateId == gate.Id && r.StorageMode == "Asset" && AssetFileLayout.Category(r) == category)
                    ?? AssetFileLayout.Create(gate, category)).ForUnit(unit.Id);
                var result = SaveDrawingPair(view, gate, unit, paths, unitIds: [unit.Id]);
                created.Add(result.PdfPath); created.Add(result.DwgPath);
            }
            else if (category == SignalCategory)
            {
                string? signal = paths.FirstOrDefault(IsExtension(".signal")), pdf = paths.FirstOrDefault(IsExtension(".pdf"));
                if (paths.Length != 2 || signal is null || pdf is null)
                    throw new InvalidOperationException("Add a signal column configuration to the Drive folder as a .signal file and its PDF with the same name.");
                var result = SaveSignalPair(gate, unit, signal, pdf, unitIds: [unit.Id]);
                created.Add(result.Signal); created.Add(result.Pdf);
            }
            else foreach (string path in paths) created.Add(AssignAssetFile(gate, unit, path, category));
            LogAudit("File added from Google Drive", gate.Id, unit.Id, details: string.Join(", ", created.Select(Path.GetFileName)));
            return created;
        }
        finally { try { Directory.Delete(staging, recursive: true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } }

        static Func<string, bool> IsExtension(string extension) => path => Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase);
    }

    private (SafetyGate Gate, List<ResourceDefinition> Resources, ResourceDefinition Resource, string Folder) DriveTarget(string gateId, string resourceId)
    {
        var gate = LoadGates().FirstOrDefault(g => g.Id.Equals(gateId, StringComparison.OrdinalIgnoreCase))
            ?? throw new IOException("The asset is no longer in the library.");
        var resources = LoadResources();
        var resource = resources.FirstOrDefault(r => r.Id == resourceId)
            ?? throw new IOException("The file's collection is no longer in the library.");
        return (gate, resources, resource, ResourceCurrentFolder(resource, gate));
    }

    private static string UniquePath(string folder, string name)
    {
        string path = Path.Combine(folder, name);
        for (int i = 2; File.Exists(path); i++)
            path = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
        return path;
    }

    private static void WriteVerified(string destination, byte[] bytes)
    {
        string temp = Path.Combine(Path.GetDirectoryName(destination)!, ".drive-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllBytes(temp, bytes);
            if (!File.ReadAllBytes(temp).AsSpan().SequenceEqual(bytes)) throw new IOException("File verification failed; the library file was not changed.");
            File.Move(temp, destination, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
