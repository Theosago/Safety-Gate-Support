namespace GateCommand.Core;

/// <summary>Reads current stockroom quantities once per session (and on request) through the engine's reader.</summary>
public sealed class StockService
{
    private CancellationTokenSource? _running;

    public StockroomService.Snapshot? Snapshot { get; private set; }
    public string Message { get; private set; } = "";
    public bool Busy => _running is not null;
    public event Action? Changed;

    public static StockroomPlant? Plant(DataService data) => StockroomPlant.Find(data.Settings.StockroomPlantId);

    public static void SetPlant(DataService data, StockroomPlant plant)
    {
        data.Settings.StockroomPlantId = plant.Id;
        data.SaveLocalSettings();
    }

    /// <summary>Copies the last stock read onto freshly loaded part records.</summary>
    public void Apply(IEnumerable<PartRecord> parts)
    {
        foreach (var part in parts)
        {
            var row = Snapshot is null ? null : StockroomService.Find(Snapshot, part, plantScoped: true);
            part.SetInventory(row?.Quantity, row?.Location ?? "");
        }
    }

    /// <summary>Uses quantities supplied by a test or snapshot run instead of the plant stockroom.</summary>
    internal void UseSnapshot(StockroomService.Snapshot snapshot, string message)
    {
        Snapshot = snapshot; Message = message; Changed?.Invoke();
    }

    public int OutOfStock(IEnumerable<PartRecord> parts) => Snapshot is null ? 0 : parts.Count(p => p.AvailableQuantity is <= 0m);

    public async Task RefreshAsync(DataService data, IReadOnlyList<PartRecord> parts)
    {
        if (_running is not null) return;
        var plant = Plant(data);
        if (plant is null) { Message = "Choose a stockroom plant to see current quantities."; Changed?.Invoke(); return; }
        var ids = parts.Select(p => p.PartNumber).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (ids.Length == 0) { Message = "No parts have Item IDs to check."; Changed?.Invoke(); return; }
        var source = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        _running = source;
        Message = $"Checking the {plant.Name} stockroom…"; Changed?.Invoke();
        try
        {
            var snapshot = await Task.Run(() => StockroomWebViewReader.FetchCatalogAsync(plant.Url, ids, source.Token), source.Token);
            Snapshot = snapshot;
            Apply(parts);
            int matched = parts.Count(p => StockroomService.Find(snapshot, p, plantScoped: true) is not null);
            Message = $"{plant.Name}: {matched} of {ids.Length} items found · checked {snapshot.CheckedUtc.LocalDateTime:t}";
        }
        catch (OperationCanceledException) { Message = $"The {plant.Name} stockroom did not answer in time. Quantities are unknown."; }
        catch (Exception error) { Message = $"{plant.Name} stockroom unavailable ({error.Message}). Quantities are unknown."; }
        finally { _running = null; source.Dispose(); Changed?.Invoke(); }
    }
}
