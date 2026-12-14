using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Net.Http.Json;

namespace SafetyGateSupport.Services;

internal sealed class OperatorDriveClient(HttpClient http, Func<CancellationToken, Task<string>> authorize)
{
    private const int MultipartLimit = 5 * 1024 * 1024;
    internal const string FolderMime = "application/vnd.google-apps.folder";
    internal const string DocMime = "application/vnd.google-apps.document";
    private const string Api = "https://www.googleapis.com/drive/v3/";
    private const string Upload = "https://www.googleapis.com/upload/drive/v3/";
    private const string Fields = "id,name,parents,driveId,mimeType,trashed,md5Checksum,version,webViewLink,resourceKey,size";
    private const string FileQuery = "?supportsAllDrives=true&fields=" + Fields;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal sealed record Item(string Id, string[]? Parents, string? DriveId, string MimeType,
        bool Trashed, string? Md5Checksum, string? Version, string? WebViewLink)
    {
        public string? ETag { get; init; }
        public string? ResourceKey { get; init; }
        public string? Name { get; init; }
        public string? Size { get; init; }
    }

    internal sealed record Change(string FileId, bool Removed, string[]? Parents, string? Md5Checksum);
    private sealed record ChangeFile(string[]? Parents, string? Md5Checksum);
    private sealed record ChangeEntry(string? FileId, bool Removed, ChangeFile? File);
    private sealed record ChangeList(ChangeEntry[]? Changes, string? NextPageToken, string? NewStartPageToken);
    private sealed record StartToken(string StartPageToken);
    /// <summary>Drive no longer accepts a saved change position; start over from the current one.</summary>
    internal sealed class ChangeTokenExpiredException() : IOException("The saved Drive change position expired.");

    private sealed record FileList(Item[] Files, string? NextPageToken, bool IncompleteSearch);
    private sealed record GeneratedIds(string[] Ids);

    internal Task<Item> GetAsync(string id, CancellationToken token) =>
        ReadAsync<Item>(HttpMethod.Get, Api + "files/" + Uri.EscapeDataString(id) + FileQuery, null, token);

    internal async Task<Item?> GetPendingAsync(string id, CancellationToken token)
    {
        try { return await GetAsync(id, token); }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    internal async Task CheckUnchangedAsync(Item previous, CancellationToken token)
    {
        var current = await GetAsync(previous.Id, token);
        if (current.Version != previous.Version || current.Md5Checksum != previous.Md5Checksum ||
            current.Trashed != previous.Trashed || current.DriveId != previous.DriveId ||
            !(current.Parents ?? []).SequenceEqual(previous.Parents ?? []))
            throw new IOException("The Drive file changed during sync. Sync will retry.");
    }

    internal Task<Item> CreateFolderAsync(string id, Item parent, string name, CancellationToken token) =>
        ReadAsync<Item>(HttpMethod.Post, Api + "files" + FileQuery,
            JsonContent.Create(new { id, name, mimeType = FolderMime, parents = new[] { parent.Id } }), token);

    internal static string FolderLink(Item folder) => folder.WebViewLink ??
        $"https://drive.google.com/drive/folders/{folder.Id}" +
        (folder.ResourceKey is null ? "" : "?resourcekey=" + Uri.EscapeDataString(folder.ResourceKey));

    internal static string PdfLink(Item file) => file.WebViewLink ??
        $"https://drive.google.com/file/d/{file.Id}/view" +
        (file.ResourceKey is null ? "" : "?resourcekey=" + Uri.EscapeDataString(file.ResourceKey));

    internal async Task<Item?> FindAsync(Item parent, string name, CancellationToken token)
    {
        string query = $"'{QueryLiteral(parent.Id)}' in parents and name = '{QueryLiteral(name)}' and trashed = false";
        var matches = await ListAsync(parent.DriveId, query, token);
        if (matches.Count > 1) throw new InvalidOperationException($"Multiple Drive items named {name}. Resolve the duplicate names to resume.");
        return matches.Count == 0 ? null : await GetAsync(matches[0].Id, token);
    }

    /// <summary>Every file and folder directly inside a folder (not in the trash).</summary>
    internal Task<List<Item>> ListChildrenAsync(Item parent, CancellationToken token) =>
        ListAsync(parent.DriveId, $"'{QueryLiteral(parent.Id)}' in parents and trashed = false", token);

    /// <summary>Moves an item into another folder and optionally renames it. The file ID and its links stay the same.</summary>
    internal Task<Item> MoveAsync(Item item, string parent, string? name, CancellationToken token)
    {
        string remove = string.Join(",", (item.Parents ?? []).Where(id => id != parent));
        string url = Api + "files/" + Uri.EscapeDataString(item.Id) + FileQuery + "&addParents=" + Uri.EscapeDataString(parent) +
            (remove.Length == 0 ? "" : "&removeParents=" + Uri.EscapeDataString(remove));
        return ReadAsync<Item>(HttpMethod.Patch, url, JsonContent.Create(name is null ? new Dictionary<string, object>() : new() { ["name"] = name }), token);
    }

    internal Task<Item> RenameAsync(string id, string name, CancellationToken token) =>
        ReadAsync<Item>(HttpMethod.Patch, Api + "files/" + Uri.EscapeDataString(id) + FileQuery, JsonContent.Create(new { name }), token);

    internal Task<Item> TrashAsync(string id, CancellationToken token) =>
        ReadAsync<Item>(HttpMethod.Patch, Api + "files/" + Uri.EscapeDataString(id) + FileQuery, JsonContent.Create(new { trashed = true }), token);

    /// <summary>Downloads a stored (non-Google) file's bytes.</summary>
    internal async Task<byte[]> DownloadAsync(string id, long maxBytes, CancellationToken token)
    {
        using var response = await SendAsync(HttpMethod.Get, Api + "files/" + Uri.EscapeDataString(id) + "?alt=media&supportsAllDrives=true", null, token);
        if (response.Content.Headers.ContentLength > maxBytes) throw new IOException("The Drive file is too large to sync.");
        var bytes = await response.Content.ReadAsByteArrayAsync(token);
        if (bytes.LongLength > maxBytes) throw new IOException("The Drive file is too large to sync.");
        return bytes;
    }

    internal async Task<string> StartPageTokenAsync(string? driveId, CancellationToken token) =>
        (await ReadAsync<StartToken>(HttpMethod.Get, Api + "changes/startPageToken?supportsAllDrives=true" +
            (driveId is null ? "" : "&driveId=" + Uri.EscapeDataString(driveId)), null, token)).StartPageToken;

    /// <summary>Files changed in Drive since the saved position, and the position to save next.</summary>
    internal async Task<(List<Change> Changes, string Next)> ChangesAsync(string pageToken, string? driveId, CancellationToken token)
    {
        var changes = new List<Change>();
        string? page = pageToken;
        while (true)
        {
            string url = Api + "changes?pageToken=" + Uri.EscapeDataString(page) + "&pageSize=1000&spaces=drive&supportsAllDrives=true" +
                "&includeItemsFromAllDrives=true&fields=nextPageToken,newStartPageToken,changes(fileId,removed,file(parents,md5Checksum))" +
                (driveId is null ? "" : "&driveId=" + Uri.EscapeDataString(driveId));
            ChangeList list;
            try { list = await ReadAsync<ChangeList>(HttpMethod.Get, url, null, token); }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.BadRequest)
            { throw new ChangeTokenExpiredException(); }
            foreach (var change in list.Changes ?? [])
                if (change.FileId is not null) changes.Add(new(change.FileId, change.Removed, change.File?.Parents, change.File?.Md5Checksum));
            if (list.NewStartPageToken is not null) return (changes, list.NewStartPageToken);
            page = list.NextPageToken ?? throw new IOException("Drive did not return the next change position.");
        }
    }

    internal async Task<IReadOnlyDictionary<string, Item>> ListNotesAsync(Item root, IEnumerable<string> folders,
        CancellationToken token)
    {
        var notes = new Dictionary<string, Item>(StringComparer.Ordinal);
        foreach (var batch in folders.Distinct(StringComparer.Ordinal).Chunk(20))
        {
            var parents = string.Join(" or ", batch.Select(id => $"'{QueryLiteral(id)}' in parents"));
            string query = $"trashed = false and mimeType = '{DocMime}' and ({parents})";
            foreach (var item in await ListAsync(root.DriveId, query, token)) notes[item.Id] = item;
        }
        return notes;
    }

    private async Task<List<Item>> ListAsync(string? driveId, string query, CancellationToken token)
    {
        string corpus = driveId is null
            ? "corpora=user"
            : "corpora=drive&includeItemsFromAllDrives=true&driveId=" + Uri.EscapeDataString(driveId);
        string url = Api + "files?" + corpus + "&supportsAllDrives=true&pageSize=100"
            + "&q=" + Uri.EscapeDataString(query)
            + "&fields=nextPageToken,incompleteSearch,files(" + Fields + ")";
        var files = new List<Item>();
        string? page = null;
        do
        {
            var results = await ReadAsync<FileList>(HttpMethod.Get,
                url + (page is null ? "" : "&pageToken=" + Uri.EscapeDataString(page)), null, token);
            if (results.IncompleteSearch) throw new IOException("Drive search was incomplete. Sync will retry.");
            files.AddRange(results.Files);
            page = results.NextPageToken;
        } while (!string.IsNullOrEmpty(page));
        return files;
    }

    internal async Task<string> GenerateIdAsync(CancellationToken token) =>
        (await ReadAsync<GeneratedIds>(HttpMethod.Get, Api + "files/generateIds?count=1&space=drive", null, token)).Ids.Single();

    internal Task<Item> CreatePdfAsync(string id, string parent, string name, byte[] bytes, CancellationToken token) =>
        CreateFileAsync(id, parent, name, bytes, PdfMime, token);

    internal Task<Item> UpdatePdfAsync(string id, byte[] bytes, string? etag, CancellationToken token) =>
        UpdateFileAsync(id, bytes, etag, PdfMime, token);

    internal const string PdfMime = "application/pdf";
    internal static string MimeFor(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".pdf" => PdfMime,
        ".zip" => "application/zip",
        ".txt" or ".csv" => "text/plain",
        _ => "application/octet-stream"
    };

    internal async Task<Item> CreateFileAsync(string id, string parent, string name, byte[] bytes, string mime, CancellationToken token)
    {
        using var metadata = JsonContent.Create(new { id, name, mimeType = mime, parents = new[] { parent } });
        if (bytes.Length > MultipartLimit)
            return await ResumableAsync(HttpMethod.Post, Upload + "files", metadata, bytes, mime, token);
        using var body = new MultipartContent("related");
        body.Add(metadata);
        body.Add(FileContent(bytes, mime));
        return await ReadAsync<Item>(HttpMethod.Post, Upload + "files" + FileQuery + "&uploadType=multipart", body, token);
    }

    internal Task<Item> UpdateFileAsync(string id, byte[] bytes, string? etag, string mime, CancellationToken token)
    {
        string url = Upload + "files/" + Uri.EscapeDataString(id);
        return bytes.Length > MultipartLimit
            ? ResumableAsync(HttpMethod.Patch, url, JsonContent.Create(new { }), bytes, mime, token, etag)
            : ReadAsync<Item>(HttpMethod.Patch, url + FileQuery + "&uploadType=media", FileContent(bytes, mime), token, etag);
    }

    private async Task<Item> ResumableAsync(HttpMethod method, string url, HttpContent metadata, byte[] bytes, string mime,
        CancellationToken token, string? etag = null)
    {
        using var response = await SendAsync(method, url + FileQuery + "&uploadType=resumable", metadata, token, etag,
            request =>
            {
                request.Headers.TryAddWithoutValidation("X-Upload-Content-Type", mime);
                request.Headers.TryAddWithoutValidation("X-Upload-Content-Length", bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
            });
        if (response.Headers.Location is not { IsAbsoluteUri: true } session ||
            session.Scheme != Uri.UriSchemeHttps || session.Host != "www.googleapis.com")
            throw new IOException("Drive did not provide a usable upload session.");
        return await ReadAsync<Item>(HttpMethod.Put, session.AbsoluteUri, FileContent(bytes, mime), token);
    }

    internal async Task<Item> NotesAsync(Item unit, string? id, CancellationToken token)
    {
        const string name = "Operator notes";
        const string mimeType = DocMime;
        var notes = id is null ? await FindAsync(unit, name, token) : await GetAsync(id, token);
        notes ??= await ReadAsync<Item>(HttpMethod.Post, Api + "files" + FileQuery,
            JsonContent.Create(new { name, mimeType, parents = new[] { unit.Id } }), token);
        if (notes.Trashed || notes.MimeType != mimeType || notes.DriveId != unit.DriveId ||
            notes.Parents?.Contains(unit.Id) != true)
            throw new InvalidOperationException("Expected an Operator notes Google Doc in the unit folder.");
        return notes;
    }

    /// <summary>Downloads a Google Sheet as CSV (first sheet), using the signed-in Drive access.</summary>
    internal async Task<string> ExportCsvAsync(string fileId, CancellationToken token)
    {
        using var response = await SendAsync(HttpMethod.Get, Api + "files/" + Uri.EscapeDataString(fileId) + "/export?mimeType=text%2Fcsv", null, token);
        return await response.Content.ReadAsStringAsync(token);
    }

    private async Task<T> ReadAsync<T>(HttpMethod method, string url, HttpContent? content, CancellationToken token, string? etag = null)
    {
        using var response = await SendAsync(method, url, content, token, etag);
        var result = await response.Content.ReadFromJsonAsync<T>(Json, token)
            ?? throw new IOException("Drive returned an empty response.");
        return result is Item item ? (T)(object)(item with { ETag = response.Headers.ETag?.ToString() }) : result;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, HttpContent? content,
        CancellationToken token, string? etag = null, Action<HttpRequestMessage>? configure = null)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await authorize(token));
        if (etag is not null) request.Headers.TryAddWithoutValidation("If-Match", etag);
        configure?.Invoke(request);
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.IsSuccessStatusCode) return response;
        var status = response.StatusCode;
        response.Dispose();
        throw new HttpRequestException($"Google Drive returned HTTP {(int)status} for {method}. Check the linked item and folder access for the signed-in account.", null, status);
    }

    private static ByteArrayContent FileContent(byte[] bytes, string mime) =>
        new(bytes) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } };

    private static string QueryLiteral(string value) => value.Replace("\\", "\\\\").Replace("'", "\\'");
}
