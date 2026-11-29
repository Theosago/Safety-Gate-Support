using System.Text.Json;

namespace GateCommand.Core;

/// <summary>
/// A read-only local copy of what technicians need at the gate: shared records, identification photos,
/// current electrical PDFs, shared notes, part photos and (optionally) manuals. Built from the shared
/// library after each successful load; opened only when the shared library cannot be reached.
/// The copy is never written back to the shared library.
/// </summary>
public sealed class OfflineMirror
{
    public sealed record Meta(string SourceRoot, DateTime SyncedUtc, int Files, long Bytes, int Failed);

    private static readonly string[] SkippedDrawingExtensions = [".dwg", ".dxf"];
    private const long ManualBudgetBytes = 600L * 1024 * 1024;

    public string Root => Path.Combine(AppState.Folder, "Offline");
    public string LibraryRoot => Path.Combine(Root, "Library");
    private string MetaPath => Path.Combine(Root, "mirror.json");

    public Meta? ReadMeta()
    {
        try { return File.Exists(MetaPath) ? JsonSerializer.Deserialize<Meta>(File.ReadAllText(MetaPath)) : null; }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Opens the local copy as a separate, isolated engine instance (its own settings folder).</summary>
    public DataService? Open()
    {
        if (ReadMeta() is null) return null;
        if (!File.Exists(Path.Combine(LibraryRoot, "Data", "systems.json")) || !File.Exists(Path.Combine(LibraryRoot, "Data", "categories.json"))) return null;
        var data = new DataService(initializeSharedDefaults: false, localSettingsDirectory: Path.Combine(Root, "Settings"));
        data.Settings.SharedRoot = LibraryRoot;
        return data;
    }

    public Task<Meta> SyncAsync(DataService source, LibrarySnapshot snapshot, bool includeManuals, CancellationToken token) => Task.Run(() =>
    {
        string src = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source.SharedRoot));
        string dst = Path.TrimEndingDirectorySeparator(Path.GetFullPath(LibraryRoot));
        if (src.Equals(dst, StringComparison.OrdinalIgnoreCase) || dst.StartsWith(src + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The offline copy cannot be inside the shared library.");

        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? full)
        {
            if (string.IsNullOrWhiteSpace(full)) return;
            try
            {
                full = Path.GetFullPath(full);
                if (full.StartsWith(src + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) wanted.Add(Path.GetRelativePath(src, full));
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        string Resolve(string relative) => string.IsNullOrWhiteSpace(relative) ? "" : source.Resolve(relative);

        string dataFolder = Path.Combine(src, "Data");
        foreach (string file in Directory.GetFiles(dataFolder, "*.json")) Add(file);
        string audit = Path.Combine(dataFolder, "audit-log.jsonl");
        if (File.Exists(audit) && new FileInfo(audit).Length < 32L * 1024 * 1024) Add(audit);

        foreach (var item in snapshot.Items)
        {
            token.ThrowIfCancellationRequested();
            Add(item.PhotoPath);
            try { Add(source.SystemNotesPath(item.Unit)); } catch (Exception error) when (error is IOException or ArgumentException) { }
            try
            {
                var listing = AssignedDrawings.List(source, item.Gate, item.Unit, snapshot.Resources, token);
                foreach (var file in listing.Files)
                    if (!SkippedDrawingExtensions.Contains(Path.GetExtension(file.Path), StringComparer.OrdinalIgnoreCase)) Add(file.Path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        foreach (var part in snapshot.Parts) Add(Resolve(part.PhotoPath));
        foreach (var help in snapshot.Help) foreach (string photo in help.Photos) Add(Resolve(photo));
        if (includeManuals)
        {
            long budget = 0;
            foreach (var path in snapshot.Manuals.Select(m => Resolve(m.FilePath)).Concat(snapshot.Parts.Select(p => Resolve(p.DocumentPath))))
            {
                if (path.Length == 0) continue;
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists || budget + info.Length > ManualBudgetBytes) continue;
                    budget += info.Length; Add(path);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
            }
        }

        int copiedOrCurrent = 0, failed = 0; long bytes = 0;
        foreach (string relative in wanted)
        {
            token.ThrowIfCancellationRequested();
            string from = Path.Combine(src, relative), to = Path.Combine(dst, relative);
            try
            {
                var info = new FileInfo(from);
                if (!info.Exists) continue;
                bytes += info.Length; copiedOrCurrent++;
                var existing = new FileInfo(to);
                if (existing.Exists && existing.Length == info.Length && existing.LastWriteTimeUtc == info.LastWriteTimeUtc) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                string temp = to + ".gcpart";
                File.Copy(from, temp, true);
                File.SetLastWriteTimeUtc(temp, info.LastWriteTimeUtc);
                File.Move(temp, to, true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failed++; }
        }

        // Remove files that are no longer current (for example a replaced drawing), so the offline
        // copy never shows a print that has been superseded on the shared library.
        if (Directory.Exists(dst))
        {
            foreach (string file in Directory.EnumerateFiles(dst, "*", SearchOption.AllDirectories).ToList())
            {
                if (wanted.Contains(Path.GetRelativePath(dst, file))) continue;
                try { File.Delete(file); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }

        var meta = new Meta(src, DateTime.UtcNow, copiedOrCurrent, bytes, failed);
        Directory.CreateDirectory(Root);
        string metaTemp = MetaPath + ".tmp";
        File.WriteAllText(metaTemp, JsonSerializer.Serialize(meta));
        File.Move(metaTemp, MetaPath, true);
        return meta;
    }, token);
}
