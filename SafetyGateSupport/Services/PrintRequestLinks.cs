using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SafetyGateSupport.Models;

namespace SafetyGateSupport.Services;

/// <summary>Builds each unit's report link and reads the Google Form's response sheet.</summary>
public static class PrintRequestLinks
{
    private const string Placeholder = "UNIT";
    private static readonly Regex Reference = new(@"ref\s*([0-9a-fA-F]{8})", RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));

    /// <summary>The form question that receives the unit: the query parameter whose value is UNIT.</summary>
    public static string? UnitEntry(string? prefilled)
    {
        if (!Uri.TryCreate(prefilled?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !uri.Host.EndsWith("google.com", StringComparison.OrdinalIgnoreCase)) return null;
        foreach (string pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = pair.IndexOf('=');
            if (equals <= 0) continue;
            string value = Uri.UnescapeDataString(pair[(equals + 1)..].Replace('+', ' '));
            if (value.Trim().Equals(Placeholder, StringComparison.OrdinalIgnoreCase)) return pair[..equals];
        }
        return null;
    }

    public static string? SheetId(string? link)
    {
        var match = Regex.Match(link ?? "", @"/spreadsheets/d/([A-Za-z0-9_-]{20,})", RegexOptions.None, TimeSpan.FromMilliseconds(200));
        if (match.Success) return match.Groups[1].Value;
        string bare = (link ?? "").Trim();
        return Regex.IsMatch(bare, "^[A-Za-z0-9_-]{25,}$", RegexOptions.None, TimeSpan.FromMilliseconds(200)) ? bare : null;
    }

    /// <summary>A short, stable reference for a unit (any ID format): the first 8 hex digits of a hash of its ID.</summary>
    public static string UnitCode(string unitId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(unitId.Trim().ToLowerInvariant())))[..8];

    /// <summary>The unit's own link: the pre-filled form with this unit's name and reference.</summary>
    public static string? ReportLink(PrintRequestSettings settings, string unitId, string unitLabel)
    {
        string? entry = UnitEntry(settings.FormLink);
        if (entry is null) return null;
        string value = Uri.EscapeDataString($"{unitLabel} (ref {UnitCode(unitId)})");
        var uri = new Uri(settings.FormLink.Trim());
        var parts = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.StartsWith(entry + "=", StringComparison.Ordinal) ? entry + "=" + value : pair);
        return uri.GetLeftPart(UriPartial.Path) + "?" + string.Join("&", parts);
    }

    /// <summary>Turns the response sheet (exported as CSV) into reports. Rows already known are skipped by Id.</summary>
    public static List<PrintRequest> ParseResponses(string csv, IEnumerable<SafetySystem> units)
    {
        var rows = Csv(csv);
        var result = new List<PrintRequest>();
        if (rows.Count < 2) return result;
        var header = rows[0].Select(h => h.Trim().ToLowerInvariant()).ToArray();
        int time = Array.FindIndex(header, h => h.Contains("timestamp"));
        int unit = Array.FindIndex(header, h => h.Contains("unit") || h.Contains("gate") || h.Contains("equipment"));
        int name = Array.FindIndex(header, h => h.Contains("name") || h.Contains("who"));
        int text = Array.FindIndex(header, (h) => h.Contains("update") || h.Contains("wrong") || h.Contains("match") || h.Contains("what") || h.Contains("describe"));
        if (text < 0) text = Enumerable.Range(0, header.Length).FirstOrDefault(i => i != time && i != unit && i != name, -1);
        if (text < 0) return result;
        var byCode = units.GroupBy(u => UnitCode(u.Id)).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single());
        foreach (var row in rows.Skip(1))
        {
            string Cell(int index) => index >= 0 && index < row.Count ? row[index].Trim() : "";
            string description = Cell(text), unitText = Cell(unit), stamp = Cell(time);
            if (description.Length == 0) continue;
            var match = Reference.Match(unitText);
            byCode.TryGetValue(match.Success ? match.Groups[1].Value.ToLowerInvariant() : "", out var found);
            string label = Regex.Replace(unitText, @"\s*\(ref\s*[0-9a-fA-F]{8}\)\s*", "", RegexOptions.None, TimeSpan.FromMilliseconds(200)).Trim();
            result.Add(new PrintRequest
            {
                Id = "form-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(stamp + "\n" + unitText + "\n" + description)))[..16],
                UnitId = found?.Id ?? "", UnitLabel = label.Length > 0 ? label : "Unit not given",
                Text = description, Reporter = Cell(name), Source = "Phone", SubmittedUtc = ParseTime(stamp)
            });
        }
        return result;
    }

    private static DateTimeOffset ParseTime(string text)
    {
        string[] formats = ["M/d/yyyy H:mm:ss", "M/d/yyyy HH:mm:ss", "d/M/yyyy H:mm:ss", "yyyy-MM-dd H:mm:ss", "yyyy-MM-ddTHH:mm:ss"];
        if (DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var exact)) return new DateTimeOffset(exact).ToUniversalTime();
        if (DateTime.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out var loose)) return new DateTimeOffset(loose).ToUniversalTime();
        return DateTimeOffset.UtcNow;
    }

    internal static List<List<string>> Csv(string text)
    {
        var rows = new List<List<string>>(); var row = new List<string>(); var cell = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else cell.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { row.Add(cell.ToString()); cell.Clear(); }
            else if (c == '\n' || c == '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(cell.ToString()); cell.Clear(); rows.Add(row); row = [];
            }
            else cell.Append(c);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row); }
        return rows.Where(r => r.Any(v => v.Length > 0)).ToList();
    }

    /// <summary>Downloads new form answers into the shared list. Called by the publisher (either app) every few minutes.</summary>
    internal static async Task FetchAsync(DataService data, Func<string, CancellationToken, Task<string>> exportCsv, CancellationToken token)
    {
        var settings = data.LoadPrintRequests().Settings;
        if (string.IsNullOrWhiteSpace(settings.ResponsesSheetId)) return;
        try
        {
            string csv = await exportCsv(settings.ResponsesSheetId, token);
            var incoming = ParseResponses(csv, data.LoadSystems());
            var current = data.LoadPrintRequests();
            var known = current.Requests.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            var fresh = incoming.Where(r => !known.Contains(r.Id)).ToList();
            // Only write when something changed, so other PCs are not told the library changed every few minutes.
            if (fresh.Count == 0 && current.Settings.LastFetchError.Length == 0) return;
            data.UpdatePrintRequests(file =>
            {
                var ids = file.Requests.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
                foreach (var request in fresh.Where(r => !ids.Contains(r.Id))) file.Requests.Add(request);
                file.Settings.LastFetchUtc = DateTimeOffset.UtcNow; file.Settings.LastFetchError = "";
            });
            foreach (var request in fresh) data.LogAudit("Print reported from a phone", unitId: request.UnitId, details: request.Text);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (error is LibraryReadException) throw;
            string message = "Phone reports could not be read from the response sheet: " + error.Message;
            if (data.LoadPrintRequests().Settings.LastFetchError != message)
                data.UpdatePrintRequests(file => file.Settings.LastFetchError = message);
        }
    }
}
