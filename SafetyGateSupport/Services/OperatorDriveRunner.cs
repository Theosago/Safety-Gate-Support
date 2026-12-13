using System.IO;
using System.Net.Http;
using System.Windows.Media.Imaging;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Responses;
using SafetyGateSupport.Models;

namespace SafetyGateSupport.Services;

internal static class OperatorDriveRunner
{
    internal const string QueuedMessage = "Drive publication queued.";
    internal const string PublishedMessage = "Google Drive is up to date.";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };
    private static readonly SemaphoreSlim Mutex = new(1);
    private static GoogleCredential? _serviceAccount;
    private static UserCredential? _signedIn;
    private static bool _needsSignIn;
    private static DateTimeOffset _lastPrintRequestFetch = DateTimeOffset.MinValue;

    internal static bool HasSavedClient => OperatorDriveSignIn.HasClient;
    internal static bool CanPublish => !_needsSignIn && (_signedIn is not null || HasSavedClient ||
        File.Exists(Environment.GetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS")));
    internal static string Status { get; private set; } = "";

    internal static bool IsSupported(DataService data) => !data.IsHomePreview && !data.IsOnboardingDemo;

    internal static async Task<string> RunAsync(DataService data, bool publishNow = false, string? requestedRoot = null,
        IProgress<OperatorPublishProgress>? progress = null, CancellationToken token = default, bool? syncSharedNotes = null,
        string? stockroomPlantId = null, bool sparePartsOnly = false)
    {
        if (!IsSupported(data)) return "";
        string root = Path.GetFullPath(data.SharedRoot);
        if (!publishNow && !syncSharedNotes.HasValue && stockroomPlantId is null)
        {
            if (!CanPublish || !File.Exists(OperatorPublishingState.StatePath(root)) &&
                !File.Exists(OperatorPublishingState.LegacyPath)) return "";
            if (!await Mutex.WaitAsync(0, token)) return "";
        }
        else await Mutex.WaitAsync(token);

        try
        {
            Status = await Task.Run(async () =>
            {
                if (!data.IsReady || !Path.GetFullPath(data.SharedRoot).Equals(root, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Connect the shared library before publishing.");
                var path = OperatorPublishingState.StatePath(root);
                var state = OperatorPublishingState.Load(root);
                if (!publishNow && state.Root is null && !File.Exists(OperatorPublishingState.LegacyPath)) return "";
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                state = OperatorPublishingState.Load(root);
                if (state.ImportPilot(root)) state.Save(root);
                var drive = new OperatorDriveClient(Http, AccessTokenAsync);
                if (publishNow)
                {
                    if (!CanPublish) throw new InvalidOperationException("Sign in with Google to publish.");
                    if (requestedRoot is not null && state.Root is not null && state.Root.Id != requestedRoot)
                        throw new InvalidOperationException("Keep the current Drive folder to preserve the printed QR codes.");
                    if (requestedRoot is not null && state.Root is null)
                    {
                        var folder = await drive.GetAsync(requestedRoot, token);
                        if (folder.Trashed || folder.MimeType != OperatorDriveClient.FolderMime)
                            throw new InvalidOperationException("Choose an active folder in Google Drive.");
                        state.Root = new(folder.Id, OperatorDriveClient.FolderLink(folder));
                    }
                    state.PublishAll = true;
                    state.Save(root);
                }
                if (syncSharedNotes.HasValue)
                {
                    state.SyncSharedNotes = syncSharedNotes.Value;
                    state.NotesError = null;
                    state.Save(root);
                }
                // Phone reports that a print needs updating: pulled from the form's response sheet every few minutes.
                if (CanPublish && !sparePartsOnly && (publishNow || DateTimeOffset.UtcNow - _lastPrintRequestFetch > TimeSpan.FromMinutes(2)))
                {
                    _lastPrintRequestFetch = DateTimeOffset.UtcNow;
                    using var fetchTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    fetchTimeout.CancelAfter(TimeSpan.FromSeconds(40));
                    try { await PrintRequestLinks.FetchAsync(data, drive.ExportCsvAsync, fetchTimeout.Token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                }
                if (!CanPublish || !state.PublishAll && !state.Units.Values.Any(unit => !unit.Paused)) return "";
                var stockroom = stockroomPlantId is not null ? StockroomPlant.Find(stockroomPlantId)
                    ?? throw new InvalidOperationException("Choose a stockroom plant for the QR spare-parts list.")
                    : StockroomPlant.Find(state.StockroomPlantId) ?? StockroomPlant.Find(data.Settings.StockroomPlantId);
                if (stockroom is not null && state.StockroomPlantId != stockroom.Id)
                {
                    state.StockroomPlantId = stockroom.Id;
                    state.Save(root);
                }
                var publisher = new OperatorDrivePublisher(drive, LoadPhotoAsync);
                OperatorPublishSummary? summary = sparePartsOnly ? null :
                    await publisher.RunAsync(data, root, state, publishNow, progress, token, automatic: !publishNow);
                if (state.SyncSharedNotes && !sparePartsOnly)
                {
                    using var notesTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    notesTimeout.CancelAfter(TimeSpan.FromSeconds(45));
                    var notes = new OperatorNotesSynchronizer(drive, new(Http, AccessTokenAsync));
                    try { await notes.RunAsync(data, root, state, notesTimeout.Token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        state.NotesError = "Notes sync timed out. It will continue on the next check.";
                        state.Save(root);
                    }
                }
                await publisher.PublishSparePartsAsync(data, root, state, StockroomWebViewReader.FetchCatalogAsync,
                    DateTimeOffset.UtcNow, token, forceScan: publishNow || stockroomPlantId is not null);
                if (!sparePartsOnly) return summary!.Message;
                var issue = state.SparePartsCatalogError ?? state.Units.Values.FirstOrDefault(unit => unit.SparePartsError is not null)?.SparePartsError;
                if (issue is not null) throw new IOException(issue);
                var scan = stockroom is null ? null : state.StockroomScans.GetValueOrDefault(stockroom.Id);
                return scan?.Message ?? "Spare-parts PDFs are up to date.";
            }, token);
        }
        catch (OperationCanceledException) when (!sparePartsOnly) { Status = "Publishing stopped. Pending units will be retried automatically."; }
        catch (Exception error) when (!sparePartsOnly) { Status = error.Message; }
        finally { Mutex.Release(); }
        return Status;
    }

    internal static async Task<string> AfterDrawingSavedAsync(DataService data, IReadOnlyCollection<string> unitIds)
    {
        if (!IsSupported(data)) return "";
        OperatorDrivePublisher.RequestFullPass();
        try
        {
            bool enabled = await Task.Run(() =>
            {
                string root = Path.GetFullPath(data.SharedRoot);
                var state = OperatorPublishingState.Load(root);
                state.ImportPilot(root);
                return unitIds.Any(id => IsPublishingUnit(state, id));
            });
            if (!enabled) return "";
            if (CanPublish) _ = RunAsync(data);
            return QueuedMessage;
        }
        catch (Exception error) { return "Drive publication status unavailable. " + error.Message; }
    }

    private static bool IsPublishingUnit(OperatorPublishingState state, string unitId) =>
        state.PublishAll || state.Units.TryGetValue(unitId, out var unit) && !unit.Paused;

    internal static async Task<string?> DrawingStatusAsync(DataService data, IReadOnlyCollection<string> unitIds)
    {
        try
        {
            return await Task.Run<string?>(() =>
            {
                var state = OperatorPublishingState.Load(data.SharedRoot);
                var pending = unitIds.Where(id => IsPublishingUnit(state, id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (pending.Count == 0) return null;
                using var lease = data.TryAcquireAssetWriteLock(TimeSpan.FromSeconds(1));
                if (lease is null) return null;
                var items = OperatorPublicationSources.ListUnits(data).Where(item => pending.Contains(item.Unit.Id)).ToArray();
                var resources = data.LoadResources();
                bool allCurrent = items.Length == pending.Count;
                foreach (var item in items)
                {
                    if (!state.Units.TryGetValue(item.Unit.Id, out var entry) || item.Gate.Id != entry.GateId)
                    {
                        allCurrent = false;
                        continue;
                    }
                    if (entry.Error is not null) return $"{item.Unit.UnitDisplay} · {entry.Error}";
                    var current = OperatorPublicationSources.Read(data, item, resources, entry, default);
                    allCurrent &= current.Fingerprint == entry.Fingerprint;
                }
                return allCurrent ? PublishedMessage : null;
            });
        }
        catch (IOException) { return null; }
        catch (Exception error) { return error.Message; }
    }

    internal static async Task SaveGuidePdfAsync(DataService data, string root, string gateId, IReadOnlyCollection<string> unitIds,
        string source, SharedGuidePdf? previous)
    {
        if (!IsSupported(data)) throw new InvalidOperationException("Use a connected plant library to add a guide PDF.");
        await Task.Run(() => OperatorPublishingState.SaveGuidePdf(data, root, gateId, unitIds, source, previous));
        OperatorDrivePublisher.RequestFullPass();
        _ = RunAsync(data);
    }

    internal static async Task RemoveGuidePdfAsync(DataService data, string gateId, string unitId, string path)
    {
        if (!IsSupported(data)) throw new InvalidOperationException("Use a connected plant library to remove a guide PDF.");
        string root = Path.GetFullPath(data.SharedRoot);
        await Task.Run(() => OperatorPublishingState.RemoveGuidePdf(data, root, gateId, unitId, path, DateTimeOffset.Now));
        OperatorDrivePublisher.RequestFullPass();
        // The unit guide on Drive is rebuilt without the PDF at the next publish.
        _ = RunAsync(data);
    }

    internal static async Task SignInAsync(string? path, CancellationToken token)
    {
        await Mutex.WaitAsync(token);
        try
        {
            var previous = _signedIn;
            _signedIn = await OperatorDriveSignIn.ConnectAsync(path, token);
            previous?.Flow.Dispose();
            _needsSignIn = false;
            Status = "Connected to Google Drive.";
        }
        finally { Mutex.Release(); }
    }

    private static async Task<string> AccessTokenAsync(CancellationToken token)
    {
        _signedIn ??= await OperatorDriveSignIn.LoadAsync(token);
        if (_signedIn is not null)
        {
            try { return await _signedIn.GetAccessTokenForRequestAsync(cancellationToken: token); }
            catch (TokenResponseException error) when (error.Error?.Error is "invalid_grant" or "invalid_client" or "unauthorized_client")
            {
                _needsSignIn = true;
                throw new DriveAuthenticationException("Google sign-in has expired. Open Publish & print QR and reconnect to Google.");
            }
        }
        if (_serviceAccount is null)
        {
            string? path = Environment.GetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS");
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                throw new DriveAuthenticationException("Open Publish & print QR and sign in with Google.");
            _serviceAccount = CredentialFactory.FromFile<ServiceAccountCredential>(path)
                .ToGoogleCredential().CreateScoped(OperatorDriveSignIn.Scope);
        }
        return await _serviceAccount.UnderlyingCredential.GetAccessTokenForRequestAsync(cancellationToken: token);
    }

    private static async Task<UnitGuidePhoto?> LoadPhotoAsync(string path, CancellationToken token)
    {
        var photo = await IdentificationPhotoLoader.LoadAsync(path, 1600, token);
        if (photo.Source is null) return null;
        var jpeg = new JpegBitmapEncoder { QualityLevel = 88 };
        jpeg.Frames.Add(BitmapFrame.Create(photo.Source));
        using var output = new MemoryStream();
        jpeg.Save(output);
        return new(output.ToArray(), photo.Source.PixelWidth, photo.Source.PixelHeight);
    }
}
