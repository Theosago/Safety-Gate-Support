using System.IO;
using System.Security.Cryptography;

namespace SafetyGateSupport.Services;

/// <summary>
/// The unit's Drive "Files" folder: the actual engineering files (drawing PDF + DWG, signal column
/// configuration, PLC backup, scanner configuration), kept in step with the shared library both ways.
/// </summary>
internal sealed partial class OperatorDrivePublisher
{
    internal const string FilesFolderName = "Files";
    internal const string SparePartsName = "Spare parts.pdf";
    internal const string NoDrawingName = "Electrical drawing - none assigned.pdf";
    private const string ElectricalFolder = "Electrical drawing";
    private const string GoogleTypes = "application/vnd.google-apps.";

    // Set when a pass brought a Drive edit into the library, so the next pass rebuilds the guides.
    private bool _pulledFromDrive;

    private sealed record UnitFolders(OperatorDriveClient.Item Files, IReadOnlyDictionary<string, OperatorDriveClient.Item> Subfolders);

    /// <summary>Creates Files and its subfolders, and moves the previous layout's loose items into it (same file IDs).</summary>
    private async Task<UnitFolders> FilesFolderAsync(OperatorDriveClient.Item unit, OperatorUnitPublication entry,
        string sharedRoot, OperatorPublishingState state, CancellationToken token)
    {
        var files = await EnsureFolderAsync(unit, FilesFolderName, entry.FilesFolder,
            reserved => { entry.FilesFolder = reserved; state.Save(sharedRoot); }, token);
        var subfolders = new Dictionary<string, OperatorDriveClient.Item>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, name) in OperatorPublicationSources.FileFolders)
            subfolders[name] = await EnsureFolderAsync(files, name, entry.FileFolders.GetValueOrDefault(name),
                reserved => { entry.FileFolders[name] = reserved; state.Save(sharedRoot); }, token);

        if (entry.Layout < 2)
        {
            await MoveIfInAsync(entry.SpareParts?.Id, unit, files, SparePartsName, token);
            await MoveIfInAsync(entry.NotesId, unit, files, null, token);
            await MoveIfInAsync(entry.Electrical?.Id, unit, subfolders[ElectricalFolder], null, token);
        }
        return new(files, subfolders);
    }

    private async Task MoveIfInAsync(string? id, OperatorDriveClient.Item from, OperatorDriveClient.Item to, string? name, CancellationToken token)
    {
        if (id is null || await Drive.GetPendingAsync(id, token) is not { Trashed: false } item) return;
        if (item.Parents?.Contains(from.Id) == true) await Drive.MoveAsync(item, to.Id, name, token);
    }

    private static string Key(string sharedRoot, string path) =>
        Path.GetRelativePath(sharedRoot, path).Replace(Path.DirectorySeparatorChar, '/');

    private static string Md5(byte[] bytes) => Convert.ToHexStringLower(MD5.HashData(bytes));

    /// <summary>
    /// Brings the unit's Files subfolders in line with the library, and the library in line with edits made
    /// on Drive. Returns true when anything was uploaded, moved, removed or brought back into the library.
    /// </summary>
    private async Task<bool> SyncFilesAsync(DataService data, OperatorPublicationUnit item, OperatorPublicationSources sources,
        OperatorUnitPublication entry, UnitFolders folders, string sharedRoot, OperatorPublishingState state, CancellationToken token)
    {
        bool changed = false;
        var wanted = (sources.Files ?? []).ToList();
        string? primaryKey = sources.Primary is null ? null : Key(sharedRoot, sources.Primary.Path);
        if (primaryKey is not null && !wanted.Any(f => Key(sharedRoot, f.Path).Equals(primaryKey, StringComparison.OrdinalIgnoreCase)))
            wanted.Add(new(ElectricalFolder, sources.Primary!.Path, "", "Electrical Drawings"));

        // The published electrical PDF keeps its Drive file, and every saved link to it, across revisions.
        var retired = new List<string>();
        if (primaryKey is not null && entry.Electrical is { } electrical)
        {
            var holder = entry.Files.FirstOrDefault(pair => pair.Value.Id == electrical.Id);
            if (entry.Files.TryGetValue(primaryKey, out var occupant) && occupant.Id != electrical.Id) retired.Add(occupant.Id);
            if (holder.Key is not null) entry.Files.Remove(holder.Key);
            entry.Files[primaryKey] = holder.Value ?? new(electrical.Id, ElectricalFolder, electrical.Checksum, electrical.PendingChecksum, electrical.Link);
        }

        var children = new Dictionary<string, List<OperatorDriveClient.Item>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, folder) in folders.Subfolders) children[name] = await Drive.ListChildrenAsync(folder, token);
        var claimed = new HashSet<string>(entry.Files.Values.Select(f => f.Id), StringComparer.Ordinal);

        foreach (var file in wanted)
        {
            token.ThrowIfCancellationRequested();
            string key = Key(sharedRoot, file.Path), name = Path.GetFileName(file.Path);
            var folder = folders.Subfolders[file.Folder];
            var info = new FileInfo(file.Path);
            if (info.Length > OperatorPublicationSources.MaximumSyncedFileBytes)
                throw new IOException($"{name} is larger than 200 MB and cannot be kept on Google Drive.");
            byte[] library = await File.ReadAllBytesAsync(file.Path, token);
            string local = Md5(library);
            entry.Files.TryGetValue(key, out var record);

            OperatorDriveClient.Item? remote = record is null ? null : await Drive.GetPendingAsync(record.Id, token);
            if (remote is not null && !remote.Trashed && remote.Parents?.Contains(folder.Id) != true &&
                (remote.Parents ?? []).Any(parent => parent == folders.Files.Id || parent == entry.Folder?.Id || folders.Subfolders.Values.Any(f => f.Id == parent)))
            {
                remote = await Drive.MoveAsync(remote, folder.Id, null, token);   // still ours, just in another of the unit's folders
                changed = true;
            }
            if (remote is { Trashed: true } || remote is not null && remote.Parents?.Contains(folder.Id) != true) remote = null;
            // Saving from some programs replaces the Drive file with a new one of the same name.
            remote ??= children[file.Folder].FirstOrDefault(child => !claimed.Contains(child.Id) &&
                string.Equals(child.Name, name, StringComparison.OrdinalIgnoreCase) && child.MimeType != OperatorDriveClient.FolderMime);
            if (remote is not null) claimed.Add(remote.Id);

            if (remote is null)
            {
                string id = record?.Id is { } reserved && record.Checksum is null ? reserved : await Drive.GenerateIdAsync(token);
                Save(key, new(id, file.Folder, null, local));
                var created = await Drive.CreateFileAsync(id, folder.Id, name, library, OperatorDriveClient.MimeFor(name), token);
                if (created.Id != id || created.Md5Checksum != local) throw new IOException($"Drive did not confirm the uploaded {name}.");
                Save(key, new(id, file.Folder, local, Link: OperatorDriveClient.PdfLink(created)));
                claimed.Add(id);
                changed = true;
                continue;
            }

            if (remote.MimeType.StartsWith(GoogleTypes, StringComparison.Ordinal) || remote.Md5Checksum is null)
                throw new IOException($"{name} in the Drive {file.Folder} folder was converted to a Google file. Remove it there to resume.");
            string onDrive = remote.Md5Checksum, link = OperatorDriveClient.PdfLink(remote);
            string? agreed = record?.Checksum;
            if (onDrive == local)
                Save(key, new(remote.Id, file.Folder, local, Link: link));
            else if (agreed is not null && local == agreed && file.ResourceId.Length > 0)
            {
                // Edited on Drive: the edit becomes the library's current revision; the old one is archived.
                var bytes = await DownloadVerifiedAsync(remote, token);
                await Task.Run(() => data.ApplyDriveRevision(item.Gate.Id, file.ResourceId, name, bytes), token);
                _pulledFromDrive = true;
                Save(key, new(remote.Id, file.Folder, onDrive, Link: link));
                changed = true;
            }
            else
            {
                if (agreed is not null && onDrive != agreed && onDrive != record?.PendingChecksum && file.ResourceId.Length > 0)
                {
                    // Changed in both places: the library stays current and the Drive edit is kept as a copy.
                    var bytes = await DownloadVerifiedAsync(remote, token);
                    await Task.Run(() => data.SaveDriveConflictCopy(item.Gate.Id, file.ResourceId, name, bytes), token);
                }
                await Drive.CheckUnchangedAsync(remote, token);
                Save(key, new(remote.Id, file.Folder, agreed, local, link));
                var updated = await Drive.UpdateFileAsync(remote.Id, library, remote.ETag, OperatorDriveClient.MimeFor(name), token);
                if (updated.Md5Checksum != local) throw new IOException($"Drive did not confirm the updated {name}.");
                Save(key, new(remote.Id, file.Folder, local, Link: link));
                changed = true;
            }
            if (remote.Name is not null && !remote.Name.Equals(name, StringComparison.Ordinal))
            {
                await Drive.RenameAsync(remote.Id, name, token);
                changed = true;
            }
        }

        // Files no longer assigned to this unit leave its Drive folder (the library keeps them).
        var keep = wanted.Select(f => Key(sharedRoot, f.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, record) in entry.Files.Where(pair => !keep.Contains(pair.Key)).ToList())
        {
            entry.Files.Remove(key);
            if (record.Id != entry.Electrical?.Id) retired.Add(record.Id);
        }
        foreach (string id in retired.Distinct())
        {
            if (await Drive.GetPendingAsync(id, token) is { Trashed: false }) await Drive.TrashAsync(id, token);
            changed = true;
        }
        state.Save(sharedRoot);

        // Files someone added on Drive become library files for this unit.
        var known = entry.Files.Values.Select(f => f.Id).Concat(retired).ToHashSet(StringComparer.Ordinal);
        if (entry.Electrical is not null) known.Add(entry.Electrical.Id);
        foreach (var (category, folderName) in OperatorPublicationSources.FileFolders)
        {
            var added = children[folderName].Where(child => !known.Contains(child.Id) && !claimed.Contains(child.Id) &&
                child.MimeType != OperatorDriveClient.FolderMime && !child.MimeType.StartsWith(GoogleTypes, StringComparison.Ordinal) &&
                child.Name is { Length: > 0 } name && !name.StartsWith('.') && child.Md5Checksum is not null &&
                entry.SkippedDriveFiles.GetValueOrDefault(child.Id) != child.Md5Checksum).ToList();
            if (added.Count == 0) continue;
            var groups = category is "Electrical Drawings" or DataService.SignalCategory
                ? added.GroupBy(child => Path.GetFileNameWithoutExtension(child.Name!), StringComparer.OrdinalIgnoreCase).Select(g => g.ToList())
                : added.Select(child => new List<OperatorDriveClient.Item> { child });
            foreach (var group in groups)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var downloads = new List<(OperatorDriveClient.Item Item, byte[] Bytes)>();
                    foreach (var child in group) downloads.Add((child, await DownloadVerifiedAsync(child, token)));
                    var created = await Task.Run(() => data.AddDriveFiles(item.Unit.Id, category, downloads.Select(d => (d.Item.Name!, d.Bytes)).ToList()), token);
                    _pulledFromDrive = true;
                    foreach (string path in created)
                    {
                        var match = downloads.FirstOrDefault(d => Path.GetExtension(d.Item.Name!).Equals(Path.GetExtension(path), StringComparison.OrdinalIgnoreCase));
                        if (match.Item is null) continue;
                        downloads.Remove(match);
                        string name = Path.GetFileName(path);
                        if (match.Item.Name != name) await Drive.RenameAsync(match.Item.Id, name, token);
                        Save(Key(sharedRoot, path), new(match.Item.Id, folderName, match.Item.Md5Checksum, Link: OperatorDriveClient.PdfLink(match.Item)));
                    }
                    changed = true;
                }
                catch (Exception error) when (error is InvalidOperationException or IOException && error is not OperationCanceledException)
                {
                    // Not brought in (for example a drawing without its DWG). Leave it on Drive and say why once.
                    foreach (var child in group) entry.SkippedDriveFiles[child.Id] = child.Md5Checksum!;
                    state.Save(sharedRoot);
                    data.LogAudit("Google Drive file not added", item.Gate.Id, item.Unit.Id,
                        details: $"{string.Join(", ", group.Select(c => c.Name))} in {folderName}: {error.Message}");
                }
            }
        }
        return changed;

        void Save(string key, DriveSyncedFile record)
        {
            entry.Files[key] = record;
            if (key.Equals(primaryKey, StringComparison.OrdinalIgnoreCase) || record.Id == entry.Electrical?.Id)
                entry.Electrical = new(record.Id, record.Checksum, record.PendingChecksum, record.Link ?? entry.Electrical?.Link);
            state.Save(sharedRoot);
        }
    }

    private async Task<byte[]> DownloadVerifiedAsync(OperatorDriveClient.Item remote, CancellationToken token)
    {
        var bytes = await Drive.DownloadAsync(remote.Id, OperatorPublicationSources.MaximumSyncedFileBytes, token);
        if (Md5(bytes) != remote.Md5Checksum) throw new IOException("The Drive file changed while it was downloading. Sync will retry.");
        return bytes;
    }

    /// <summary>
    /// One request per check: asks Drive what changed since last time and marks the units whose files were
    /// edited or added there. Returns true when any unit needs its files compared.
    /// </summary>
    private async Task<bool> CheckDriveChangesAsync(OperatorPublishingState state, string sharedRoot, CancellationToken token)
    {
        if (state.Root is not { Pending: false } bound) return false;
        try
        {
            if (state.ChangesToken is null)
            {
                var root = await Drive.GetAsync(bound.Id, token);
                state.ChangesDriveId = root.DriveId;
                state.ChangesToken = await Drive.StartPageTokenAsync(root.DriveId, token);
                // Compare every unit once, so nothing edited before this point is missed.
                foreach (var unit in state.Units.Values.Where(u => u.Layout >= 2)) unit.FilesChanged = true;
                state.Save(sharedRoot);
                return state.Units.Values.Any(u => u.FilesChanged);
            }
            var (changes, next) = await Drive.ChangesAsync(state.ChangesToken, state.ChangesDriveId, token);
            bool any = false;
            foreach (var unit in state.Units.Values.Where(u => u.Layout >= 2))
            {
                var ours = unit.Files.Values.ToDictionary(f => f.Id, f => f.Checksum, StringComparer.Ordinal);
                var folders = unit.FileFolders.Values.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
                bool touched = changes.Any(change =>
                    ours.TryGetValue(change.FileId, out var checksum) ? change.Removed || change.Md5Checksum != checksum
                    : folders.Contains(change.FileId) || (change.Parents ?? []).Any(folders.Contains));
                if (touched && !unit.FilesChanged) { unit.FilesChanged = true; any = true; }
            }
            if (any || next != state.ChangesToken)
            {
                state.ChangesToken = next;
                state.Save(sharedRoot);
            }
            return state.Units.Values.Any(u => u.FilesChanged);
        }
        catch (OperatorDriveClient.ChangeTokenExpiredException)
        {
            state.ChangesToken = null;
            state.Save(sharedRoot);
            return false;
        }
    }
}
