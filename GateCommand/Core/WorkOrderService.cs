using System.Net.Http;

namespace GateCommand.Core;

internal sealed record UnitWorkOrder(UnitItem Unit, MaintainXWorkOrder Order)
{
    public bool Overdue => Order.DueDate is { } due && due < DateTimeOffset.Now;
    public bool HighPriority => Order.Priority is "HIGH" or "URGENT" or "CRITICAL";
}

/// <summary>Read-only MaintainX work orders across every linked unit, using the engine's client and stored key.</summary>
internal sealed class WorkOrderService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(40) };

    public IReadOnlyList<UnitWorkOrder> Orders { get; private set; } = [];
    public IReadOnlyList<string> Errors { get; private set; } = [];
    public DateTime? LoadedUtc { get; private set; }
    public bool Busy { get; private set; }
    public int LinkedUnits { get; private set; }
    public event Action? Changed;

    public static bool HasKey
    {
        get
        {
            try { return !string.IsNullOrWhiteSpace(MaintainXCredentials.Load()); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { return false; }
        }
    }

    public int OpenCount => Orders.Count;
    public int OverdueCount => Orders.Count(o => o.Overdue);
    public IReadOnlyList<UnitWorkOrder> ForUnit(string unitId) => Orders.Where(o => o.Unit.Id.Equals(unitId, StringComparison.OrdinalIgnoreCase)).ToList();

    public async Task LoadAsync(DataService data, LibrarySnapshot snapshot, CancellationToken token)
    {
        if (Busy) return;
        Busy = true; Changed?.Invoke();
        try
        {
            string? key;
            try { key = MaintainXCredentials.Load(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { key = null; }
            var links = await Task.Run(() => HealthScanner.ReadMaintainXLinks(data.SharedRoot), token);
            var linked = snapshot.Items.Where(i => links.ContainsKey(i.Id)).ToList();
            LinkedUnits = linked.Count;
            if (string.IsNullOrWhiteSpace(key) || linked.Count == 0) { Orders = []; Errors = []; return; }

            var client = new MaintainXWorkOrderClient(Http);
            var byAsset = linked.GroupBy(i => links[i.Id].Id).ToList();
            var orders = new List<UnitWorkOrder>(); var errors = new List<string>();
            using var gate = new SemaphoreSlim(3);
            var tasks = byAsset.Select(async group =>
            {
                await gate.WaitAsync(token);
                try
                {
                    var current = await client.ListCurrentAsync(group.Key, key, token);
                    lock (orders) foreach (var order in current) orders.Add(new UnitWorkOrder(group.First(), order));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception error) { lock (errors) errors.Add($"{group.First().Title}: {error.Message}"); }
                finally { gate.Release(); }
            });
            await Task.WhenAll(tasks);
            Orders = orders.OrderByDescending(o => o.Overdue).ThenBy(o => o.Order.DueDate ?? DateTimeOffset.MaxValue).ThenBy(o => o.Unit.Title).ToList();
            Errors = errors.Distinct().ToList();
            LoadedUtc = DateTime.UtcNow;
        }
        finally { Busy = false; Changed?.Invoke(); }
    }
}
