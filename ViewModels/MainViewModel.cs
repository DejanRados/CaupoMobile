using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;
using CaupoMobile.Models;
using CaupoMobile.Services;

namespace CaupoMobile.ViewModels;

public sealed class MainViewModel : BindableObject
{
    private const int ImageBatchSize = 10;
    private static readonly JsonSerializerOptions CatalogJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly SemaphoreSlim _catalogGate = new(1, 1);

    private Dictionary<int, CatalogArticle>? _catalog;
    private Dictionary<int, Artikl> _sviArtikli = new();
    private IReadOnlyList<Artikl> _prikazaniArtikli = Array.Empty<Artikl>();

    private HttpClient? _dataClient;
    private Task? _initialLoad;
    private long _receivedChanges;
    private long _coveredChanges;

    private int _selectedType;
    private string _searchText = string.Empty;
    private bool _isBusy;
    private bool _hasError;
    private string _statusMessage = string.Empty;

    public event Action? SessionExpired;

    public string Radnik => CaupoSession.Radnik;

    public IReadOnlyList<Artikl> PrikazaniArtikli
    {
        get => _prikazaniArtikli;
        private set
        {
            _prikazaniArtikli = value;
            OnPropertyChanged();
        }
    }

    public int SelectedType
    {
        get => _selectedType;
        set
        {
            if (_selectedType == value || value is < 0 or > 2)
                return;

            _selectedType = value;

            OnPropertyChanged();
            OnPropertyChanged(nameof(IsPice));
            OnPropertyChanged(nameof(IsHrana));
            OnPropertyChanged(nameof(IsOstalo));

            RefreshArticles();
        }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            string text = value?.Trim() ?? string.Empty;

            if (_searchText == text)
                return;

            _searchText = text;
            OnPropertyChanged();
            RefreshArticles();
        }
    }

    public bool IsPice => SelectedType == 0;
    public bool IsHrana => SelectedType == 1;
    public bool IsOstalo => SelectedType == 2;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (_isBusy == value) return;

            _isBusy = value;
            OnPropertyChanged();
        }
    }

    public bool HasError
    {
        get => _hasError;
        private set
        {
            if (_hasError == value) return;

            _hasError = value;
            OnPropertyChanged();
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set
        {
            if (_statusMessage == value) return;

            _statusMessage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasStatus));
        }
    }

    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusMessage);

    // =====================================================
    // POČETNO UČITAVANJE
    // =====================================================

    public async Task LoadAsync()
    {
        var client = CaupoSession.Client;
        var hub = CaupoSession.Updates;

        if (!CaupoSession.IsAuthenticated || client == null || hub == null)
        {
            Reset();
            return;
        }

        OnPropertyChanged(nameof(Radnik));

        if (ReferenceEquals(_dataClient, client) && _initialLoad != null)
        {
            await _initialLoad;
            return;
        }

        Reset();

        _dataClient = client;

        string? cacheFolder = GetCacheFolder(ConnectionSettings.Fingerprint);

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _initialLoad = completion.Task;

        IsBusy = true;
        HasError = false;
        StatusMessage = "Učitavanje artikala...";

        _ = RunUpdatesAsync(client, hub, cacheFolder, CaupoSession.Lifetime, completion);

        await completion.Task;
    }

    private bool IsCurrentSession(HttpClient client, HubConnection hub)
    {
        return ReferenceEquals(_dataClient, client) &&
               ReferenceEquals(CaupoSession.Client, client) &&
               ReferenceEquals(CaupoSession.Updates, hub);
    }

    // =====================================================
    // SIGNALR POVEZIVANJE I PONOVNO POVEZIVANJE
    // =====================================================

    private async Task RunUpdatesAsync(HttpClient client, HubConnection hub, string? cacheFolder,
        CancellationToken cancellationToken, TaskCompletionSource initialCompletion)
    {
        bool first = true;

        using var subscription = hub.On<CatalogChanges>("ArticlesChanged", changes =>
        {
            if (!IsCurrentSession(client, hub))
                return;

            long sequence = Interlocked.Increment(ref _receivedChanges);

            MainThread.BeginInvokeOnMainThread(async () =>
            {
                await ApplySignalAsync(client, hub, cacheFolder, changes, sequence, cancellationToken);
            });
        });

        try
        {
            while (!cancellationToken.IsCancellationRequested && IsCurrentSession(client, hub))
            {
                var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                Task OnClosed(Exception? ex)
                {
                    Debug.WriteLine($"[CAUPO SIGNALR] Veza prekinuta: {ex?.Message ?? "zatvorena"}");
                    disconnected.TrySetResult();
                    return Task.CompletedTask;
                }

                hub.Closed += OnClosed;

                try
                {
                    bool connected = false;

                    try
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        timeout.CancelAfter(TimeSpan.FromSeconds(5));

                        await hub.StartAsync(timeout.Token);
                        await hub.InvokeAsync("Ready", timeout.Token);

                        connected = true;

                        Debug.WriteLine("[CAUPO SIGNALR] Veza uspostavljena.");
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        Debug.WriteLine($"[CAUPO SIGNALR] Povezivanje nije uspjelo: {ex.Message}");
                    }

                    cancellationToken.ThrowIfCancellationRequested();

                    if (!IsCurrentSession(client, hub))
                        break;

                    if (first || connected)
                    {
                        await _catalogGate.WaitAsync(cancellationToken);

                        try
                        {
                            if (IsCurrentSession(client, hub))
                                await SynchronizeCatalogAsync(client, hub, cacheFolder, cancellationToken);
                        }
                        finally
                        {
                            _catalogGate.Release();
                        }
                    }
                    else
                    {
                        using var response = await client.GetAsync("api/v1/me", cancellationToken);
                        response.EnsureSuccessStatusCode();
                    }

                    if (first)
                    {
                        first = false;

                        if (IsCurrentSession(client, hub))
                            IsBusy = false;

                        initialCompletion.TrySetResult();
                    }

                    if (connected)
                        await disconnected.Task.WaitAsync(cancellationToken);
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
                {
                    ExpireSession(client, hub);
                    break;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[CAUPO SIGNALR] {ex}");

                    if (IsCurrentSession(client, hub) && _catalog == null)
                    {
                        HasError = true;
                        StatusMessage = "Nije moguće učitati artikle.";
                    }
                }
                finally
                {
                    hub.Closed -= OnClosed;

                    if (first)
                    {
                        first = false;

                        if (IsCurrentSession(client, hub))
                            IsBusy = false;

                        initialCompletion.TrySetResult();
                    }

                    if (!cancellationToken.IsCancellationRequested)
                    {
                        try
                        {
                            await hub.StopAsync(cancellationToken);
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"[CAUPO SIGNALR] Zaustavljanje veze: {ex.Message}");
                        }
                    }
                }

                if (IsCurrentSession(client, hub))
                    await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO SIGNALR] {ex}");
        }
        finally
        {
            if (IsCurrentSession(client, hub))
                IsBusy = false;

            initialCompletion.TrySetResult();
        }
    }

    private void ExpireSession(HttpClient client, HubConnection hub)
    {
        if (!IsCurrentSession(client, hub))
            return;

        CaupoSession.Clear();
        Reset();

        SessionExpired?.Invoke();
    }

    // =====================================================
    // PRIJEM POJEDINAČNIH I GRUPNIH PROMJENA
    // =====================================================

    private async Task ApplySignalAsync(HttpClient client, HubConnection hub, string? cacheFolder,
        CatalogChanges changes, long sequence, CancellationToken cancellationToken)
    {
        bool acquired = false;
        bool reconnect = false;

        try
        {
            await _catalogGate.WaitAsync(cancellationToken);
            acquired = true;

            if (!IsCurrentSession(client, hub) || sequence <= _coveredChanges)
                return;

            if (_catalog == null)
            {
                await SynchronizeCatalogAsync(client, hub, cacheFolder, cancellationToken);
                return;
            }

            var stopwatch = Stopwatch.StartNew();
            var catalog = new Dictionary<int, CatalogArticle>(_catalog);

            if (!ApplyChanges(catalog, changes.Updated, changes.Deleted))
                return;

            await PublishCatalogAsync(client, hub, cacheFolder, catalog, true, cancellationToken);

            if (IsCurrentSession(client, hub))
                Debug.WriteLine($"[CAUPO SIGNALR] Artikli: izmijenjeno={changes.Updated.Count}, uklonjeno={changes.Deleted.Length}, vrijeme={stopwatch.ElapsedMilliseconds} ms.");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            ExpireSession(client, hub);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO SIGNALR] Obrada promjene nije uspjela: {ex}");

            reconnect = IsCurrentSession(client, hub);
        }
        finally
        {
            if (acquired)
                _catalogGate.Release();
        }

        if (reconnect && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                await hub.StopAsync(cancellationToken);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[CAUPO SIGNALR] Ponovno povezivanje: {ex.Message}");
            }
        }
    }

    private static bool ApplyChanges(Dictionary<int, CatalogArticle> catalog, Dictionary<int, CatalogArticle> updated, int[] deleted)
    {
        bool changed = false;

        foreach (int id in deleted)
            changed |= catalog.Remove(id);

        foreach (var entry in updated)
        {
            ValidateCatalogEntry(entry.Key, entry.Value);

            if (catalog.TryGetValue(entry.Key, out var existing) &&
                string.Equals(existing.Version, entry.Value.Version, StringComparison.Ordinal))
                continue;

            catalog[entry.Key] = entry.Value;
            changed = true;
        }

        return changed;
    }

    // =====================================================
    // HTTP SINHRONIZACIJA KATALOGA
    // =====================================================

    private async Task SynchronizeCatalogAsync(HttpClient client, HubConnection hub, string? cacheFolder, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();

        string? cachePath = cacheFolder == null ? null : Path.Combine(cacheFolder, "catalog.json");

        var cachedCatalog = _catalog ?? await Task.Run(() => ReadCachedCatalogAsync(cachePath), cancellationToken);

        if (!IsCurrentSession(client, hub))
            return;

        bool hasLocalCatalog = cachedCatalog != null;
        bool changed = !hasLocalCatalog;

        var catalog = cachedCatalog == null
            ? new Dictionary<int, CatalogArticle>()
            : new Dictionary<int, CatalogArticle>(cachedCatalog);

        Debug.WriteLine($"[CAUPO CATALOG] Lokalno: {catalog.Count} artikala, priprema: {stopwatch.ElapsedMilliseconds} ms.");

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            long sequence = Volatile.Read(ref _receivedChanges);

            bool received = await Task.Run(() => SynchronizeOnceAsync(client, catalog, hasLocalCatalog, cancellationToken), cancellationToken);

            changed |= received;
            hasLocalCatalog = true;

            if (!IsCurrentSession(client, hub))
                return;

            if (sequence == Volatile.Read(ref _receivedChanges))
            {
                _coveredChanges = sequence;
                break;
            }

            Debug.WriteLine("[CAUPO CATALOG] Primljena promjena tokom sinhronizacije. Potvrđujem aktuelno stanje.");
        }

        Debug.WriteLine($"[CAUPO CATALOG] Ukupno lokalnih artikala: {catalog.Count}, vrijeme: {stopwatch.ElapsedMilliseconds} ms.");

        await PublishCatalogAsync(client, hub, cacheFolder, catalog, changed, cancellationToken);

        if (IsCurrentSession(client, hub))
            Debug.WriteLine($"[CAUPO MAIN] Ukupno vrijeme sinhronizacije: {stopwatch.ElapsedMilliseconds} ms.");
    }

    private static async Task<bool> SynchronizeOnceAsync(HttpClient client, Dictionary<int, CatalogArticle> catalog,
        bool hasLocalCatalog, CancellationToken cancellationToken)
    {
        string? localVersion = hasLocalCatalog ? GetCatalogVersion(catalog) : null;

        var response = await RequestCatalogAsync(client, new CatalogSyncRequest(localVersion, null), cancellationToken);

        if (response.NeedsVersions)
        {
            if (!hasLocalCatalog)
                throw new InvalidDataException("Server je zatražio verzije nepostojećeg kataloga.");

            var versions = catalog.ToDictionary(x => x.Key, x => x.Value.Version);

            Debug.WriteLine($"[CAUPO CATALOG] Katalog je promijenjen. Šaljem {versions.Count} pojedinačnih verzija.");

            response = await RequestCatalogAsync(client, new CatalogSyncRequest(localVersion, versions), cancellationToken);

            if (response.NeedsVersions)
                throw new InvalidDataException("Server nije završio sinhronizaciju kataloga.");
        }

        bool changed = ApplyChanges(catalog, response.Updated, response.Deleted);

        if (!string.Equals(response.Version, GetCatalogVersion(catalog), StringComparison.Ordinal))
            throw new InvalidDataException("Sinhronizovani katalog nije identičan katalogu servera.");

        Debug.WriteLine($"[CAUPO CATALOG] Primljeno artikala: {response.Updated.Count}, uklonjeno: {response.Deleted.Length}.");

        return changed;
    }

    private static async Task<CatalogSyncResponse> RequestCatalogAsync(HttpClient client, CatalogSyncRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();

        using var response = await client.PostAsJsonAsync("api/v1/artikli", request, CatalogJsonOptions, cancellationToken);

        response.EnsureSuccessStatusCode();

        byte[] payload = await response.Content.ReadAsByteArrayAsync(cancellationToken);

        var result = JsonSerializer.Deserialize<CatalogSyncResponse>(payload, CatalogJsonOptions)
            ?? throw new InvalidDataException("Server nije vratio katalog artikala.");

        if (!IsVersion(result.Version) || result.Updated == null || result.Deleted == null)
            throw new InvalidDataException("Neispravan odgovor servera za katalog artikala.");

        Debug.WriteLine($"[CAUPO CATALOG] HTTP {(int)response.StatusCode}, primljeno: {payload.Length} B, vrijeme: {stopwatch.ElapsedMilliseconds} ms.");

        return result;
    }

    // =====================================================
    // OBJAVLJIVANJE KATALOGA I ČUVANJE POSTOJEĆIH SLIKA
    // =====================================================

    private async Task PublishCatalogAsync(HttpClient client, HubConnection hub, string? cacheFolder,
        Dictionary<int, CatalogArticle> catalog, bool changed, CancellationToken cancellationToken)
    {
        var previousCatalog = _catalog;
        var previousArticles = _sviArtikli;

        var artikli = await Task.Run(() =>
        {
            var result = new Dictionary<int, Artikl>(catalog.Count);

            foreach (var entry in catalog)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (previousCatalog != null &&
                    previousCatalog.TryGetValue(entry.Key, out var existing) &&
                    string.Equals(existing.Version, entry.Value.Version, StringComparison.Ordinal) &&
                    previousArticles.TryGetValue(entry.Key, out var previous))
                {
                    result.Add(entry.Key, previous);
                    continue;
                }

                result.Add(entry.Key, DeserializeArticle(entry.Key, entry.Value));
            }

            return result;
        }, cancellationToken);

        if (!IsCurrentSession(client, hub))
            return;

        bool imagesChanged = previousCatalog == null;

        foreach (var entry in artikli)
        {
            if (!previousArticles.TryGetValue(entry.Key, out var previous))
            {
                imagesChanged |= !string.IsNullOrWhiteSpace(entry.Value.Slika);
                continue;
            }

            if (ReferenceEquals(entry.Value, previous))
                continue;

            if (string.Equals(entry.Value.SlikaVerzija, previous.SlikaVerzija, StringComparison.OrdinalIgnoreCase))
                entry.Value.Image = previous.Image;
            else
                imagesChanged = true;
        }

        if (!imagesChanged)
            imagesChanged = previousArticles.Any(x => !artikli.ContainsKey(x.Key) && !string.IsNullOrWhiteSpace(x.Value.Slika));

        if (changed && cacheFolder != null)
        {
            string cachePath = Path.Combine(cacheFolder, "catalog.json");

            byte[] data = await Task.Run(() => JsonSerializer.SerializeToUtf8Bytes(catalog, CatalogJsonOptions), cancellationToken);

            if (!IsCurrentSession(client, hub))
                return;

            if (await SaveCacheFileAsync(cachePath, data))
                Debug.WriteLine($"[CAUPO CATALOG] Spremljen katalog: {catalog.Count} artikala, {data.Length} B.");
        }

        if (!IsCurrentSession(client, hub))
            return;

        bool needsImages = imagesChanged || artikli.Values.Any(a => a.Image == null && !string.IsNullOrWhiteSpace(a.Slika));

        bool imagesLoaded = !needsImages || await LoadImagesAsync(client, hub, cacheFolder, artikli, cancellationToken);

        if (!IsCurrentSession(client, hub))
            return;

        _catalog = catalog;
        _sviArtikli = artikli;

        RefreshArticles();

        HasError = !imagesLoaded;
        StatusMessage = imagesLoaded ? string.Empty : "Slike nisu potpuno učitane.";

        Debug.WriteLine($"[CAUPO MAIN] Katalog spreman: {_sviArtikli.Count} artikala.");

        if (!needsImages)
            Debug.WriteLine("[CAUPO IMAGES] Slike nepromijenjene. Nema učitavanja.");
    }

    private static Artikl DeserializeArticle(int id, CatalogArticle entry)
    {
        var artikl = entry.Article.Deserialize<Artikl>(CatalogJsonOptions)
            ?? throw new InvalidDataException($"Neispravni podaci artikla {id}.");

        if (artikl.IdArtikla != id)
            throw new InvalidDataException($"Neispravan ID artikla {id}.");

        bool hasImage = !string.IsNullOrWhiteSpace(artikl.Slika);
        bool hasVersion = !string.IsNullOrWhiteSpace(artikl.SlikaVerzija);

        if (hasImage ? !IsVersion(artikl.SlikaVerzija) : hasVersion)
            throw new InvalidDataException($"Neispravni podaci slike artikla {id}.");

        return artikl;
    }

    // =====================================================
    // LOKALNI JSON KATALOG
    // =====================================================

    private static async Task<Dictionary<int, CatalogArticle>?> ReadCachedCatalogAsync(string? path)
    {
        if (path == null || !File.Exists(path))
            return null;

        try
        {
            byte[] data = await File.ReadAllBytesAsync(path);

            var catalog = JsonSerializer.Deserialize<Dictionary<int, CatalogArticle>>(data, CatalogJsonOptions)
                ?? throw new InvalidDataException("Lokalni katalog nije ispravan.");

            foreach (var entry in catalog)
                ValidateCatalogEntry(entry.Key, entry.Value);

            return catalog;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO CATALOG] Lokalni katalog nije moguće učitati: {ex.Message}");
            return null;
        }
    }

    private static void ValidateCatalogEntry(int id, CatalogArticle entry)
    {
        if (id <= 0 || entry == null || !IsVersion(entry.Version) ||
            entry.Article.ValueKind != JsonValueKind.Object ||
            !entry.Article.TryGetProperty("idArtikla", out var idProperty) ||
            !idProperty.TryGetInt32(out int articleId) || articleId != id)
        {
            throw new InvalidDataException($"Neispravan zapis kataloga za artikal {id}.");
        }

        if (!string.Equals(entry.Version, GetArticleVersion(entry.Article), StringComparison.Ordinal))
            throw new InvalidDataException($"Neispravna verzija artikla {id}.");
    }

    // =====================================================
    // VERZIJE ARTIKALA I KATALOGA
    // =====================================================

    private static string GetArticleVersion(JsonElement article)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);

        foreach (var property in article.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            var value = property.Value;

            writer.Write(property.Name);
            writer.Write((byte)value.ValueKind);

            switch (value.ValueKind)
            {
                case JsonValueKind.String:
                    writer.Write(value.GetString()!);
                    break;

                case JsonValueKind.Number:
                    writer.Write(value.GetDecimal().ToString("G29", CultureInfo.InvariantCulture));
                    break;

                case JsonValueKind.True:
                case JsonValueKind.False:
                case JsonValueKind.Null:
                    break;

                default:
                    throw new InvalidDataException($"Nepodržan tip svojstva artikla: {property.Name}.");
            }
        }

        writer.Flush();

        return Convert.ToHexString(SHA256.HashData(stream.ToArray()));
    }

    private static string GetCatalogVersion(Dictionary<int, CatalogArticle> catalog)
    {
        string identity = string.Concat(catalog.OrderBy(x => x.Key).Select(x => x.Value.Version));

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    // =====================================================
    // UČITAVANJE SAMO NEDOSTAJUĆIH SLIKA
    // =====================================================

    private async Task<bool> LoadImagesAsync(HttpClient client, HubConnection hub, string? cacheFolder,
        Dictionary<int, Artikl> artikli, CancellationToken cancellationToken)
    {
        var groups = artikli.Values
            .Where(a => !string.IsNullOrWhiteSpace(a.Slika))
            .GroupBy(a => a.SlikaVerzija!.ToUpperInvariant())
            .OrderBy(g => g.Any(a => a.VrstaArtikla == SelectedType) ? 0 : 1)
            .ToList();

        var missing = new List<IGrouping<string, Artikl>>();

        int reusedCount = 0;
        int cachedCount = 0;
        int downloadedCount = 0;
        int failedCount = 0;

        foreach (var group in groups)
        {
            var image = group.FirstOrDefault(a => a.Image != null)?.Image;

            if (image == null)
            {
                missing.Add(group);
                continue;
            }

            foreach (var artikl in group)
            {
                if (artikl.Image == null)
                    artikl.Image = image;
            }

            reusedCount++;
        }

        var pending = new List<IGrouping<string, Artikl>>();

        if (missing.Count > 0)
        {
            HashSet<string> cachedVersions = cacheFolder == null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : await Task.Run(() => ReadCachedVersions(cacheFolder), cancellationToken);

            if (!IsCurrentSession(client, hub))
                return false;

            foreach (var group in missing)
            {
                if (cacheFolder != null && cachedVersions.Contains(group.Key))
                {
                    var image = ImageSource.FromFile(Path.Combine(cacheFolder, group.Key + ".img"));

                    foreach (var artikl in group)
                        artikl.Image = image;

                    cachedCount++;
                }
                else
                {
                    pending.Add(group);
                }
            }
        }

        Debug.WriteLine($"[CAUPO IMAGES] Ukupno: {groups.Count}, memorija: {reusedCount}, disk: {cachedCount}, za preuzimanje: {pending.Count}.");

        if (pending.Count > 0)
        {
            if (IsBusy)
                StatusMessage = "Učitavam slike...";

            int batchSize = ImageBatchSize;
            int consecutiveFailures = 0;

            var retried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!IsCurrentSession(client, hub))
                    return false;

                var batch = pending.Take(batchSize).ToArray();
                int[] ids = batch.Select(g => g.First().IdArtikla).ToArray();

                ImageBatchResponse result;

                try
                {
                    using var response = await client.PostAsJsonAsync("api/v1/slike/batch", new { idArtikala = ids }, cancellationToken);

                    response.EnsureSuccessStatusCode();

                    result = await response.Content.ReadFromJsonAsync<ImageBatchResponse>(cancellationToken: cancellationToken)
                        ?? throw new InvalidDataException("Server nije vratio slike.");

                    if (!result.Success || result.Images == null)
                        throw new InvalidDataException("Neispravan odgovor servera za slike.");

                    consecutiveFailures = 0;
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
                {
                    throw;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    if (!IsCurrentSession(client, hub))
                        return false;

                    consecutiveFailures++;

                    Debug.WriteLine($"[CAUPO IMAGES] Zahtjev nije uspio: {ex.Message}");

                    if (consecutiveFailures >= 3)
                    {
                        failedCount += pending.Count;

                        Debug.WriteLine("[CAUPO IMAGES] Preuzimanje prekinuto nakon tri uzastopna neuspješna zahtjeva.");
                        break;
                    }

                    batchSize = 1;
                    continue;
                }

                if (!IsCurrentSession(client, hub))
                    return false;

                pending.RemoveRange(0, batch.Length);

                var images = result.Images.GroupBy(x => x.IdArtikla).ToDictionary(g => g.Key, g => g.First());

                foreach (var group in batch)
                {
                    if (!IsCurrentSession(client, hub))
                        return false;

                    int id = group.First().IdArtikla;

                    if (!images.TryGetValue(id, out var item) ||
                        item.Base64 is not { Length: > 0 } bytes ||
                        !string.Equals(item.SlikaVerzija, group.Key, StringComparison.OrdinalIgnoreCase))
                    {
                        if (retried.Add(group.Key))
                            pending.Add(group);
                        else
                            failedCount++;

                        continue;
                    }

                    string? path = cacheFolder == null ? null : Path.Combine(cacheFolder, group.Key + ".img");

                    bool saved = path != null && await SaveCacheFileAsync(path, bytes);

                    if (!IsCurrentSession(client, hub))
                        return false;

                    ImageSource image = saved
                        ? ImageSource.FromFile(path!)
                        : ImageSource.FromStream(() => new MemoryStream(bytes, writable: false));

                    foreach (var artikl in group)
                        artikl.Image = image;

                    downloadedCount++;
                }
            }
        }

        if (failedCount == 0 && cacheFolder != null)
        {
            var activeVersions = groups.Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

            await Task.Run(() => RemoveUnusedImages(cacheFolder, activeVersions), cancellationToken);
        }

        Debug.WriteLine($"[CAUPO IMAGES] Memorija: {reusedCount}, disk: {cachedCount}, preuzeto: {downloadedCount}, neuspješno: {failedCount}");

        return failedCount == 0;
    }

    // =====================================================
    // LOKALNI CACHE
    // =====================================================

    private static bool IsVersion(string? version)
    {
        return version is { Length: 64 } && version.All(char.IsAsciiHexDigit);
    }

    private static string? GetCacheFolder(string fingerprint)
    {
        if (!ConnectionSettings.IsValidFingerprint(fingerprint))
            return null;

        try
        {
            string folder = Path.Combine(FileSystem.AppDataDirectory, "ArticleImages", fingerprint.ToUpperInvariant());

            Directory.CreateDirectory(folder);

            return folder;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO CACHE] Kreiranje direktorija nije uspjelo: {ex.Message}");
            return null;
        }
    }

    private static HashSet<string> ReadCachedVersions(string folder)
    {
        var versions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.img"))
            {
                string version = Path.GetFileNameWithoutExtension(file.Name);

                if (IsVersion(version) && file.Length > 0)
                    versions.Add(version);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO CACHE] Čitanje direktorija nije uspjelo: {ex.Message}");
        }

        return versions;
    }

    private static async Task<bool> SaveCacheFileAsync(string path, byte[] bytes)
    {
        string tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            await File.WriteAllBytesAsync(tempPath, bytes);

            File.Move(tempPath, path, overwrite: true);

            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO CACHE] Spremanje fajla nije uspjelo: {ex.Message}");
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[CAUPO CACHE] Brisanje privremenog fajla nije uspjelo: {ex.Message}");
            }
        }
    }

    private static void RemoveUnusedImages(string folder, HashSet<string> activeVersions)
    {
        try
        {
            int removed = 0;

            foreach (string path in Directory.EnumerateFiles(folder, "*.img"))
            {
                string version = Path.GetFileNameWithoutExtension(path);

                if (activeVersions.Contains(version))
                    continue;

                File.Delete(path);
                removed++;
            }

            foreach (string path in Directory.EnumerateFiles(folder, "*.tmp"))
            {
                if (File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddDays(-1))
                    File.Delete(path);
            }

            if (removed > 0)
                Debug.WriteLine($"[CAUPO CACHE] Uklonjeno nepotrebnih slika: {removed}.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CAUPO CACHE] Čišćenje direktorija nije uspjelo: {ex.Message}");
        }
    }

    // =====================================================
    // FILTRIRANJE ARTIKALA
    // =====================================================

    private void RefreshArticles()
    {
        var terms = _searchText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        var items = terms.Length == 0
            ? _sviArtikli.Values.Where(a => a.VrstaArtikla == SelectedType)
                .OrderBy(a => a.Pozicija).ThenBy(a => a.IdArtikla).ToList()
            : _sviArtikli.Values.Where(a => terms.All(t => MatchesArticle(a, t)))
                .OrderBy(a => a.VrstaArtikla).ThenBy(a => a.Pozicija).ThenBy(a => a.IdArtikla).ToList();

        if (!_prikazaniArtikli.SequenceEqual(items))
            PrikazaniArtikli = items;
    }

    private static bool MatchesArticle(Artikl article, string term)
    {
        var compare = CultureInfo.InvariantCulture.CompareInfo;
        const CompareOptions options = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;

        bool Contains(string? value) => !string.IsNullOrEmpty(value) && compare.IndexOf(value, term, options) >= 0;

        return Contains(article.PrikazNaziva) || Contains(article.Naziv) || Contains(article.ArtiklNormativ) ||
               Contains(article.Sifra) || Contains(article.InternaSifra);
    }

    // =====================================================
    // RESET PODATAKA
    // =====================================================

    public void Reset()
    {
        _dataClient = null;
        _initialLoad = null;

        _catalog = null;
        _sviArtikli = new();

        _coveredChanges = Volatile.Read(ref _receivedChanges);

        SearchText = string.Empty;
        SelectedType = 0;
        PrikazaniArtikli = Array.Empty<Artikl>();

        IsBusy = false;
        StatusMessage = string.Empty;
        HasError = false;

        OnPropertyChanged(nameof(Radnik));
    }

    // =====================================================
    // MODELI SINHRONIZACIJE
    // =====================================================

    private sealed record CatalogArticle(string Version, JsonElement Article);

    private sealed record CatalogSyncRequest(string? Version, Dictionary<int, string>? Versions);

    private sealed record CatalogSyncResponse(string Version, bool NeedsVersions,
        Dictionary<int, CatalogArticle> Updated, int[] Deleted);

    private sealed record CatalogChanges(Dictionary<int, CatalogArticle> Updated, int[] Deleted);

    private sealed class ImageBatchResponse
    {
        public ImageBatchResponse() { }

        public bool Success { get; set; }
        public List<ImageBatchItem>? Images { get; set; }
    }

    private sealed class ImageBatchItem
    {
        public ImageBatchItem() { }

        public int IdArtikla { get; set; }
        public string? SlikaVerzija { get; set; }
        public byte[]? Base64 { get; set; }
    }
}