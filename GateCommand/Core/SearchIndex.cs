using System.Globalization;
using System.Text;

namespace GateCommand.Core;

public enum HitKind { Unit, Drawing, Part, Manual, Help, Command }

public sealed record SearchHit(HitKind Kind, string Title, string Detail, string? UnitId = null, string? Path = null, string? CommandId = null, object? Tag = null)
{
    public double Score { get; init; }
    public string KindLabel => Kind switch
    {
        HitKind.Unit => "Unit", HitKind.Drawing => "Drawing", HitKind.Part => "Part",
        HitKind.Manual => "Manual", HitKind.Help => "Help", _ => "Action"
    };
    public string Glyph => Kind switch
    {
        HitKind.Unit => "", HitKind.Drawing => "", HitKind.Part => "",
        HitKind.Manual => "", HitKind.Help => "", _ => ""
    };
}

/// <summary>
/// Typo-tolerant search over units, drawings, parts, manuals, help topics and app commands.
/// Every query word must match some word of an entry (exactly, as a prefix, inside it, or within
/// one or two typos); entries are ranked by how well the words matched.
/// </summary>
public sealed class SearchIndex
{
    private sealed record Entry(SearchHit Hit, string[] Words, string[] TitleWords, double Boost);

    private readonly List<Entry> _entries = [];

    public int Count => _entries.Count;

    public static SearchIndex Build(LibrarySnapshot? snapshot, HealthReport? health, IEnumerable<SearchHit> commands)
    {
        var index = new SearchIndex();
        foreach (var command in commands) index.Add(command, command.Title + " " + command.Detail, 0.4);
        if (snapshot is null) return index;

        foreach (var item in snapshot.Items)
        {
            var gate = item.Gate; var unit = item.Unit;
            string text = string.Join(' ', gate.AssetNumber, "asset", "unit", unit.UnitNumber, unit.IsWholeAsset ? "whole" : "", gate.Category,
                gate.Location, gate.Manufacturer, gate.Model, gate.EquipmentType, gate.Keywords, unit.DisplayName, gate.PlcModel, gate.PlcAddress);
            index.Add(new SearchHit(HitKind.Unit, item.Title, item.AreaAndLocation, item.Id), text, 1.0);

            if (health?.For(item.Id) is { } unitHealth)
                foreach (var drawing in unitHealth.Drawings)
                {
                    string name = System.IO.Path.GetFileName(drawing.Path);
                    index.Add(new SearchHit(HitKind.Drawing, name, item.Title, item.Id, drawing.Path),
                        name + " " + System.IO.Path.GetFileNameWithoutExtension(name).Replace('_', ' ').Replace('-', ' ') + " drawing print schematic " + gate.AssetNumber, 0.2);
                }
        }
        foreach (var part in snapshot.Parts)
        {
            string detail = UnitItem.Join(" · ", string.IsNullOrWhiteSpace(part.PartNumber) ? "" : "Item " + part.PartNumber, part.LocationValue.Length > 0 ? "Bin " + part.LocationValue : "");
            index.Add(new SearchHit(HitKind.Part, string.IsNullOrWhiteSpace(part.Description) ? part.PartNumber : part.Description, detail, Tag: part),
                string.Join(' ', part.PartNumber, part.Description, part.StockroomDescription, part.Manufacturer, part.Keywords, part.LocationValue, "part spare"), 0.1);
        }
        foreach (var manual in snapshot.Manuals)
            index.Add(new SearchHit(HitKind.Manual, manual.Title, UnitItem.Join(" · ", manual.Manufacturer, manual.Model), Tag: manual),
                string.Join(' ', manual.Title, manual.Manufacturer, manual.Model, manual.Keywords, "manual document"), 0.1);
        foreach (var help in snapshot.Help.Where(h => h.Visible))
            index.Add(new SearchHit(HitKind.Help, help.Title, help.Section, Tag: help), string.Join(' ', help.Title, help.Keywords, help.Section), 0);
        return index;
    }

    private void Add(SearchHit hit, string text, double boost) =>
        _entries.Add(new Entry(hit, Words(text), Words(hit.Title), boost));

    public IReadOnlyList<SearchHit> Query(string query, int limit = 30, Func<SearchHit, bool>? filter = null)
    {
        var terms = Words(query);
        if (terms.Length == 0) return [];
        var scored = new List<(Entry Entry, double Score)>();
        foreach (var entry in _entries)
        {
            if (filter is not null && !filter(entry.Hit)) continue;
            double total = 0;
            bool all = true;
            foreach (string term in terms)
            {
                double best = 0;
                foreach (string word in entry.Words) { best = Math.Max(best, Match(term, word)); if (best >= 3) break; }
                if (best == 0) { all = false; break; }
                total += best;
                if (entry.TitleWords.Any(w => Match(term, w) >= 2)) total += 0.6;
            }
            if (!all) continue;
            scored.Add((entry, total / terms.Length + entry.Boost));
        }
        return scored.OrderByDescending(s => s.Score).ThenBy(s => s.Entry.Hit.Kind).ThenBy(s => s.Entry.Hit.Title, StringComparer.CurrentCultureIgnoreCase)
            .Take(limit).Select(s => s.Entry.Hit with { Score = s.Score }).ToList();
    }

    internal static double Match(string term, string word)
    {
        if (word.Length == 0) return 0;
        if (word == term) return 3;
        if (word.StartsWith(term, StringComparison.Ordinal)) return 2.2;
        bool numeric = term.All(char.IsDigit);
        // Asset numbers such as 1225 should not match 12250 by containment, but may by prefix.
        if (!numeric && term.Length >= 3 && word.Contains(term, StringComparison.Ordinal)) return 1.3;
        if (numeric || term.Length < 4) return 0;
        int allowed = term.Length >= 8 ? 2 : 1;
        if (Math.Abs(word.Length - term.Length) <= allowed && Distance(term, word, allowed) <= allowed) return 0.9;
        if (word.Length > term.Length && Distance(term, word[..term.Length], allowed) <= allowed) return 0.7;
        return 0;
    }

    // Bounded Damerau-Levenshtein (optimal string alignment) distance.
    private static int Distance(string a, string b, int max)
    {
        int[,] d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            int rowMin = int.MaxValue;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                int value = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) value = Math.Min(value, d[i - 2, j - 2] + 1);
                d[i, j] = value; rowMin = Math.Min(rowMin, value);
            }
            if (rowMin > max) return max + 1;
        }
        return d[a.Length, b.Length];
    }

    internal static string[] Words(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var normalized = text.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(normalized.Length);
        foreach (char c in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            builder.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }
        return builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray();
    }
}
