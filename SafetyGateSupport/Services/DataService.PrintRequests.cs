using System.IO;
using System.Text.Json;
using SafetyGateSupport.Models;

namespace SafetyGateSupport.Services;

public partial class DataService
{
    public string PrintRequestsFile => Path.Combine(SharedRoot, "Data", "print-requests.json");

    /// <summary>Reads the shared list of prints reported as needing an update. A missing file is an empty list.</summary>
    public PrintRequestFile LoadPrintRequests()
    {
        for (int attempt = 0; ; attempt++)
        {
            if (!File.Exists(PrintRequestsFile)) return new();
            try
            {
                using var stream = new FileStream(PrintRequestsFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return JsonSerializer.Deserialize<PrintRequestFile>(stream, _read) ?? new();
            }
            catch (FileNotFoundException) { return new(); }
            catch (IOException) when (attempt < 4) { Thread.Sleep(120 * (attempt + 1)); }
            catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
            {
                throw new LibraryReadException(PrintRequestsFile, error);
            }
        }
    }

    /// <summary>Reads, changes and saves the shared list under the library write lock.</summary>
    public PrintRequestFile UpdatePrintRequests(Action<PrintRequestFile> change)
    {
        using var lease = AcquireAssetWriteLock();
        var file = LoadPrintRequests();
        change(file);
        file.Requests = file.Requests.OrderBy(r => r.Resolved).ThenByDescending(r => r.SubmittedUtc).ToList();
        SaveJsonWithBackup(PrintRequestsFile, file);
        return file;
    }

    public PrintRequest AddPrintRequest(SafetySystem unit, string unitLabel, string text, string reporter)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("Describe what doesn't match the print.");
        var request = new PrintRequest
        {
            UnitId = unit.Id, UnitLabel = unitLabel, Text = text.Trim(),
            Reporter = string.IsNullOrWhiteSpace(reporter) ? Environment.UserName : reporter.Trim(), Source = "Desktop"
        };
        UpdatePrintRequests(file => file.Requests.Add(request));
        LogAudit("Print reported as needing an update", unit.GateId, unit.Id, details: request.Text);
        return request;
    }

    public void ResolvePrintRequest(string id, string note)
    {
        PrintRequest? resolved = null;
        UpdatePrintRequests(file =>
        {
            resolved = file.Requests.FirstOrDefault(r => r.Id == id) ?? throw new InvalidOperationException("This report no longer exists. Reload the list.");
            resolved.Resolved = true; resolved.ResolvedBy = Environment.UserName; resolved.ResolvedUtc = DateTimeOffset.UtcNow; resolved.ResolvedNote = note.Trim();
        });
        LogAudit("Print update marked done", unitId: resolved!.UnitId, details: resolved.Text);
    }

    public void ReopenPrintRequest(string id) => UpdatePrintRequests(file =>
    {
        var request = file.Requests.FirstOrDefault(r => r.Id == id) ?? throw new InvalidOperationException("This report no longer exists. Reload the list.");
        request.Resolved = false; request.ResolvedBy = ""; request.ResolvedUtc = null; request.ResolvedNote = "";
    });

    public void SavePrintRequestSettings(string formLink, string sheetLink)
    {
        string link = formLink.Trim();
        if (PrintRequestLinks.UnitEntry(link) is null)
            throw new InvalidOperationException("Paste the form's pre-filled link, with UNIT typed in the unit question.");
        string sheet = PrintRequestLinks.SheetId(sheetLink) ?? throw new InvalidOperationException("Paste the link of the Google Sheet that collects the form's responses.");
        UpdatePrintRequests(file => { file.Settings.FormLink = link; file.Settings.ResponsesSheetId = sheet; file.Settings.LastFetchError = ""; });
        LogAudit("Phone print reporting set up");
    }
}
