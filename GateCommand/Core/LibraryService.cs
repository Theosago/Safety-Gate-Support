using System.Windows.Threading;

namespace GateCommand.Core;

/// <summary>
/// Loads the shared library through the engine, falls back to the offline copy when the shared
/// library cannot be reached, and notices when coworkers change shared records.
/// </summary>
public sealed class LibraryService
{
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromSeconds(12) };
    private string _fingerprint = "";
    private bool _checking, _loading;

    public LibraryService(DataService primary)
    {
        Primary = primary;
        Data = primary;
        _watch.Tick += async (_, _) => await CheckForChangesAsync();
    }

    public DataService Primary { get; }
    /// <summary>The engine instance currently being read: the shared library, or the offline copy.</summary>
    public DataService Data { get; private set; }
    public LibrarySnapshot? Current { get; private set; }
    public OfflineMirror Mirror { get; } = new();
    public bool IsOffline { get; private set; }
    public OfflineMirror.Meta? OfflineMeta { get; private set; }
    public string? LastError { get; private set; }
    public bool IsLoading => _loading;
    /// <summary>True when edits are allowed: connected to the real shared library.</summary>
    public bool CanEdit => Current is not null && !IsOffline;

    public event Action? Loaded;
    /// <summary>Raised when shared records changed on disk; the argument describes the latest activity.</summary>
    public event Action<string>? ChangedExternally;
    public event Action? MirrorUpdated;
    /// <summary>Raised when the shared list of prints to update changed (for example a phone report arrived).</summary>
    public event Action? PrintRequestsChanged;
    private long _printStamp;

    private static long PrintStamp(string root)
    {
        try { var info = new FileInfo(Path.Combine(root, "Data", "print-requests.json")); return info.Exists ? info.LastWriteTimeUtc.Ticks ^ info.Length : 0; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return 0; }
    }

    public void StartWatching() => _watch.Start();
    public void StopWatching() => _watch.Stop();

    public async Task<bool> LoadAsync()
    {
        if (_loading) return Current is not null;
        _loading = true;
        try
        {
            try
            {
                var snapshot = await Task.Run(() =>
                {
                    if (!Primary.IsReady) return null;
                    Primary.EnsureSharedDefaults();
                    return Read(Primary);
                });
                if (snapshot is not null)
                {
                    Data = Primary; IsOffline = false; OfflineMeta = null; Current = snapshot; LastError = null;
                    _fingerprint = await Task.Run(() => Fingerprint(Primary.SharedRoot));
                    _printStamp = await Task.Run(() => PrintStamp(Primary.SharedRoot));
                    Loaded?.Invoke();
                    return true;
                }
                LastError = await Task.Run(() => Directory.Exists(Primary.SharedRoot))
                    ? "The shared folder is reachable but has no Safety Gate library yet."
                    : $"The shared library ({Primary.SharedRoot}) cannot be reached.";
            }
            catch (Exception error) { LastError = error.Message; }

            var offline = Mirror.Open();
            if (offline is not null)
            {
                try
                {
                    var snapshot = await Task.Run(() => Read(offline));
                    Data = offline; IsOffline = true; OfflineMeta = Mirror.ReadMeta(); Current = snapshot;
                    Loaded?.Invoke();
                    return true;
                }
                catch (Exception error) { LastError += " The offline copy could not be read either: " + error.Message; }
            }
            Current = null; IsOffline = false; Data = Primary;
            Loaded?.Invoke();
            return false;
        }
        finally { _loading = false; }
    }

    public async Task<OfflineMirror.Meta?> RefreshMirrorAsync(bool includeManuals, CancellationToken token)
    {
        if (IsOffline || Current is not { } snapshot) return null;
        var meta = await Mirror.SyncAsync(Primary, snapshot, includeManuals, token);
        MirrorUpdated?.Invoke();
        return meta;
    }

    private static LibrarySnapshot Read(DataService data)
    {
        var gates = data.LoadGates();
        return new LibrarySnapshot(data, gates, data.LoadSystems(gates), data.LoadResources(), data.LoadParts(),
            data.LoadManualRecords(), data.LoadHelpItems(), data.LoadCategories(), data.LoadSharedContent());
    }

    // Shared JSON records plus the publishing state. Polling is used because change
    // notifications are unreliable on mapped network drives.
    private static string Fingerprint(string root)
    {
        try
        {
            var parts = new List<string>();
            string data = Path.Combine(root, "Data");
            if (!Directory.Exists(data)) return "";
            foreach (string file in Directory.GetFiles(data, "*.json").Order(StringComparer.OrdinalIgnoreCase))
            {
                if (Path.GetFileName(file).Equals("print-requests.json", StringComparison.OrdinalIgnoreCase)) continue;
                var info = new FileInfo(file);
                parts.Add($"{info.Name}:{info.Length}:{info.LastWriteTimeUtc.Ticks}");
            }
            return string.Join("|", parts);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return ""; }
    }

    private async Task CheckForChangesAsync()
    {
        if (_checking || _loading || IsOffline || Current is null) return;
        _checking = true;
        try
        {
            string root = Primary.SharedRoot;
            long stamp = await Task.Run(() => PrintStamp(root));
            if (stamp != _printStamp) { _printStamp = stamp; PrintRequestsChanged?.Invoke(); }
            string latest = await Task.Run(() => Fingerprint(root));
            if (latest.Length == 0 || latest == _fingerprint) return;
            _fingerprint = latest;
            string who = await Task.Run(() =>
            {
                var entry = Primary.LoadRecentAudit(1).FirstOrDefault();
                return entry is null ? "Shared records changed." : $"{entry.User} on {entry.Machine}: {entry.Action}";
            });
            ChangedExternally?.Invoke(who);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        finally { _checking = false; }
    }

    /// <summary>Call after this app saved shared records, so its own change does not look external.</summary>
    public async Task AcknowledgeOwnChangeAsync()
    {
        _fingerprint = await Task.Run(() => Fingerprint(Primary.SharedRoot));
        _printStamp = await Task.Run(() => PrintStamp(Primary.SharedRoot));
    }
}
