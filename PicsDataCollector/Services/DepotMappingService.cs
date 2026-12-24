using PicsDataCollector.Models;
using SteamKit2;
using System.Collections.Concurrent;

namespace PicsDataCollector.Services;

public class DepotMappingService
{
    private readonly SteamConnectionService _connectionService;
    private readonly ConcurrentDictionary<uint, HashSet<uint>> _depotToAppMappings = new();
    private readonly ConcurrentDictionary<uint, uint> _depotOwners = new();
    private readonly ConcurrentDictionary<uint, ConcurrentDictionary<uint, PicsDepotRelationship>> _depotRelationships = new();
    private readonly ConcurrentDictionary<uint, string> _appNames = new();
    private readonly ConcurrentDictionary<uint, string> _appTypes = new();
    private readonly ConcurrentDictionary<uint, string> _appHeaderImages = new();
    private readonly ConcurrentDictionary<uint, byte> _scannedApps = new();  // Track scanned apps to avoid rescanning

    private const int AppBatchSize = 500;

    // Steam strips depots from answers after about 40,000 apps in one anonymous
    // session while still answering, so a session is renewed well before that.
    private const int AppsPerSession = 25_000;
    private const int MaxFetchAttempts = 3;
    private const uint CanaryAppId = 730; // Counter-Strike 2 always lists depots
    private int _appsThisSession;

    private static readonly HttpClient HeaderImageHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    private static readonly string[] CdnDomains =
    [
        "shared.akamai.steamstatic.com",
        "shared.fastly.steamstatic.com"
    ];

    private const string CdnBasePath = "/store_item_assets/steam/apps";

    public IReadOnlyDictionary<uint, HashSet<uint>> DepotMappings => _depotToAppMappings;
    public IReadOnlyDictionary<uint, uint> DepotOwners => _depotOwners;
    public IReadOnlyDictionary<uint, Dictionary<uint, PicsDepotRelationship>> DepotRelationships =>
        _depotRelationships.ToDictionary(
            kvp => kvp.Key,
            kvp => kvp.Value.ToDictionary(inner => inner.Key, inner => inner.Value));
    public IReadOnlyDictionary<uint, string> AppNames => _appNames;
    public IReadOnlyDictionary<uint, string> AppTypes => _appTypes;
    public IReadOnlyDictionary<uint, string> AppHeaderImages => _appHeaderImages;

    public DepotMappingService(SteamConnectionService connectionService)
    {
        _connectionService = connectionService;
    }

    public void LoadExistingMappings(
        Dictionary<uint, HashSet<uint>> mappings,
        Dictionary<uint, string> names,
        Dictionary<uint, uint>? depotOwners = null,
        Dictionary<uint, string>? types = null,
        Dictionary<uint, string>? headerImages = null,
        Dictionary<uint, List<PicsDepotRelationship>>? relationships = null)
    {
        foreach (var (depotId, appIds) in mappings)
        {
            foreach (var appId in appIds)
            {
                AddAppToDepot(depotId, appId);
            }
        }

        foreach (var (appId, name) in names)
        {
            _appNames.TryAdd(appId, name);
        }

        if (depotOwners != null)
        {
            foreach (var (depotId, ownerId) in depotOwners)
            {
                _depotOwners.TryAdd(depotId, ownerId);
            }
        }

        if (types != null)
        {
            foreach (var (appId, type) in types)
            {
                _appTypes.TryAdd(appId, type);
            }
        }

        if (headerImages != null)
        {
            foreach (var (appId, url) in headerImages)
            {
                _appHeaderImages.TryAdd(appId, url);
            }
        }

        if (relationships != null)
        {
            foreach (var (depotId, depotRelationships) in relationships)
            {
                var bySource = _depotRelationships.GetOrAdd(depotId, _ => new ConcurrentDictionary<uint, PicsDepotRelationship>());
                foreach (var relationship in depotRelationships)
                {
                    // Recompute derived IDs when loading so files written by older identity rules heal immediately.
                    bySource[relationship.SourceAppId] = DepotIdentity.CreateRelationship(
                        relationship.SourceAppId,
                        depotId,
                        relationship.DepotFromAppId,
                        relationship.DlcAppId,
                        relationship.HasPublicManifest);
                }
            }
        }

        RebuildDerivedOwners();
    }

    public async Task BuildDepotIndexAsync(List<uint> appIds)
    {
        var allAppIds = new HashSet<uint>(appIds); // For fast DLC dedup
        var batches = appIds.Chunk(AppBatchSize).ToList();
        var failed = new List<int>();

        // Batches run one at a time so a session renewal never cuts off another batch.
        Console.WriteLine($"Processing {batches.Count} batches of apps...");

        for (int i = 0; i < batches.Count; i++)
        {
            try
            {
                await ProcessBatchAsync(batches[i], allAppIds, i + 1);
            }
            catch (Exception ex)
            {
                failed.Add(i + 1);
                Console.WriteLine($"Error: batch {i + 1} failed: {ex.Message}");
            }
            if ((i + 1) % 10 == 0)
            {
                Console.WriteLine($"Progress: {i + 1}/{batches.Count} batches ({(i + 1) * 100.0 / batches.Count:F1}%) - {_depotToAppMappings.Count} depot mappings found");
            }
            await Task.Delay(50); // Small rate limit
        }

        RebuildDerivedOwners();
        Console.WriteLine($"Completed! Found {_depotToAppMappings.Count} depot mappings");

        // A map missing whole batches must not be saved or published.
        if (failed.Count > 0)
        {
            throw new InvalidOperationException($"{failed.Count} of {batches.Count} batches failed: {string.Join(", ", failed.Take(20))}");
        }
    }

    public async Task<int> ResolveOrphanDepotsAsync(List<uint> orphanDepotIds, CancellationToken ct)
    {
        // Filter out depot IDs that are already resolved
        var unresolvedDepots = orphanDepotIds
            .Where(depotId => !_depotOwners.ContainsKey(depotId) && !_depotToAppMappings.ContainsKey(depotId))
            .Distinct()
            .ToList();

        if (unresolvedDepots.Count == 0)
        {
            Console.WriteLine("No unresolved orphan depots to process.");
            return 0;
        }

        Console.WriteLine($"Attempting to resolve {unresolvedDepots.Count} orphan depots...");

        // Generate candidate parent app IDs for each orphan depot
        var candidateAppIds = new HashSet<uint>();
        foreach (var depotId in unresolvedDepots)
        {
            // Common Steam patterns: depot is often appId+1, same as appId, or appId+2
            var candidates = new uint[] { depotId - 1, depotId, depotId - 2 };
            foreach (var candidate in candidates)
            {
                if (candidate > 0 && !_scannedApps.ContainsKey(candidate))
                {
                    candidateAppIds.Add(candidate);
                }
            }
        }

        if (candidateAppIds.Count == 0)
        {
            Console.WriteLine("All candidate apps already scanned, no new apps to query.");
            return 0;
        }

        Console.WriteLine($"Querying PICS for {candidateAppIds.Count} candidate parent apps...");

        var resolvedBefore = unresolvedDepots.Count(d => _depotOwners.ContainsKey(d) || _depotToAppMappings.ContainsKey(d));
        var batches = candidateAppIds.Chunk(AppBatchSize).ToList();
        int processedBatches = 0;

        foreach (var batch in batches)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                foreach (var app in await FetchAppsAsync(batch))
                {
                    ProcessAppDepots(app.ID, app.KeyValues);
                }

                processedBatches++;
                Console.WriteLine($"  Orphan resolution batch {processedBatches}/{batches.Count} complete");
                await Task.Delay(50, ct); // Small rate limit
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  Warning: Failed to process orphan resolution batch {processedBatches + 1}: {ex.Message}");
            }
        }

        var resolvedAfter = unresolvedDepots.Count(d => _depotOwners.ContainsKey(d) || _depotToAppMappings.ContainsKey(d));
        var newlyResolved = resolvedAfter - resolvedBefore;

        RebuildDerivedOwners();
        Console.WriteLine($"Orphan resolution complete: {newlyResolved}/{unresolvedDepots.Count} depots resolved");
        return newlyResolved;
    }

    // Steam hides some apps, such as Deadlock, from anonymous sessions. Those are
    // listed by hand, and the list is ignored once Steam shows any of their depots.
    public void AddKnownApps(IEnumerable<KnownApp> apps)
    {
        foreach (var app in apps)
        {
            if (app.Depots.Any(_depotRelationships.ContainsKey)) continue;

            _appNames[app.AppId] = app.Name;
            _appTypes[app.AppId] = app.Type;
            _appHeaderImages[app.AppId] = $"https://{CdnDomains[0]}{CdnBasePath}/{app.AppId}/{app.HeaderImage}";
            foreach (var depotId in app.Depots)
            {
                _depotOwners[depotId] = app.AppId;
                AddAppToDepot(depotId, app.AppId);
            }
        }
    }

    private async Task ProcessBatchAsync(uint[] batch, HashSet<uint> allAppIds, int batchNumber)
    {
        // Process apps and collect DLC apps to scan
        var dlcAppsToScan = new List<uint>();
        foreach (var app in await FetchAppsAsync(batch))
        {
            var dlcList = ProcessAppDepots(app.ID, app.KeyValues);
            // Only scan DLC apps that aren't already in the main processing list
            dlcAppsToScan.AddRange(dlcList.Where(dlcId => !allAppIds.Contains(dlcId)));
        }

        // Process DLC apps found in this batch
        if (dlcAppsToScan.Count > 0)
        {
            Console.WriteLine($"  Found {dlcAppsToScan.Count} DLC apps to scan in batch {batchNumber}");

            // Process DLC apps in sub-batches
            var dlcBatches = dlcAppsToScan.Distinct().Chunk(100).ToList();
            foreach (var dlcBatch in dlcBatches)
            {
                foreach (var dlcApp in await FetchAppsAsync(dlcBatch))
                {
                    ProcessAppDepots(dlcApp.ID, dlcApp.KeyValues);
                }
                await Task.Delay(25); // Small delay between DLC batches
            }
        }
    }

    // PICS keeps header_image per language, e.g. { english "31bac6b2.../header.jpg" }.
    // Newer games have a hash folder in the path, so the plain header.jpg 404s for them.
    internal static string? HeaderImagePath(KeyValue? common)
    {
        var image = common?["header_image"];
        if (image == null || image == KeyValue.Invalid) return null;

        var english = image["english"]?.AsString();
        if (!string.IsNullOrEmpty(english)) return english;

        return image.AsString();
    }

    internal List<uint> ProcessAppDepots(uint appId, KeyValue kv)
    {
        var dlcAppIdsToScan = new List<uint>();

        try
        {
            var appinfo = kv["appinfo"];
            var common = appinfo != KeyValue.Invalid ? appinfo["common"] : kv["common"];
            var depots = appinfo != KeyValue.Invalid ? appinfo["depots"] : kv["depots"];

            var appName = common?["name"]?.AsString() ?? $"App {appId}";
            var appType = common?["type"]?.AsString()?.ToLower() ?? "unknown";
            _appNames[appId] = appName;
            _appTypes[appId] = appType;

            var headerImage = HeaderImagePath(common);
            if (!string.IsNullOrEmpty(headerImage))
            {
                var imageUrl = $"https://{CdnDomains[0]}{CdnBasePath}/{appId}/{headerImage}";
                _appHeaderImages[appId] = imageUrl;
            }

            QueueDlcApps(common?["listofdlc"], dlcAppIdsToScan);
            var extended = appinfo != KeyValue.Invalid ? appinfo["extended"] : kv["extended"];
            QueueDlcApps(extended?["listofdlc"], dlcAppIdsToScan);

            if (depots == KeyValue.Invalid || depots.Children == null)
            {
                return dlcAppIdsToScan;
            }

            foreach (var child in depots.Children)
            {
                if (!uint.TryParse(child.Name, out var depotId))
                    continue;

                var depotFromApp = AsUInt(child["depotfromapp"]);
                var dlcAppId = AsUInt(child["dlcappid"]);
                if (dlcAppId == null && appType == "dlc")
                {
                    dlcAppId = appId;
                }

                var hasPublicManifest = HasPublicManifest(child);
                if (HasExplicitlyEmptyPublicManifest(child) ||
                    DepotIdentity.IsInvalidDepot(hasPublicManifest, depotId, depotFromApp))
                {
                    continue;
                }

                if (depotId == appId && appType == "dlc")
                {
                    Console.WriteLine($"  Found DLC depot {depotId} for DLC app {appId} ({appName})");
                }

                var relationship = DepotIdentity.CreateRelationship(
                    appId,
                    depotId,
                    depotFromApp,
                    dlcAppId,
                    hasPublicManifest);
                var bySource = _depotRelationships.GetOrAdd(depotId, _ => new ConcurrentDictionary<uint, PicsDepotRelationship>());
                bySource[appId] = relationship;

                AddAppToDepot(depotId, appId);

                if (depotFromApp.HasValue && !_appNames.ContainsKey(depotFromApp.Value) && !_scannedApps.ContainsKey(depotFromApp.Value))
                {
                    dlcAppIdsToScan.Add(depotFromApp.Value);
                    _appNames[depotFromApp.Value] = $"App {depotFromApp.Value}";
                }
            }

            _scannedApps.TryAdd(appId, 0);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Warning: Error processing app {appId}: {ex.Message}");
        }

        return dlcAppIdsToScan;
    }

    public void RebuildDerivedOwners()
    {
        foreach (var (depotId, bySource) in _depotRelationships)
        {
            if (bySource.IsEmpty)
            {
                continue;
            }

            var ownerId = DepotIdentity.SelectOwnerId(bySource.Values.ToList(), _appTypes);
            _depotOwners[depotId] = ownerId;
            AddAppToDepot(depotId, ownerId);
        }
    }

    private void AddAppToDepot(uint depotId, uint appId)
    {
        if (appId == 0) return;
        var set = _depotToAppMappings.GetOrAdd(depotId, _ => new HashSet<uint>());
        // App batches are scanned in parallel and unrelated apps share depots, so the set behind the key needs the lock.
        lock (set)
        {
            set.Add(appId);
        }
    }

    private void QueueDlcApps(KeyValue? listOfDlc, List<uint> dlcAppIdsToScan)
    {
        if (listOfDlc == null || listOfDlc == KeyValue.Invalid)
        {
            return;
        }

        if (listOfDlc.Children != null)
        {
            foreach (var dlcChild in listOfDlc.Children)
            {
                QueueDlcAppId(dlcChild.AsString(), dlcAppIdsToScan);
            }
        }

        var raw = listOfDlc.AsString();
        if (!string.IsNullOrWhiteSpace(raw))
        {
            foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                QueueDlcAppId(part, dlcAppIdsToScan);
            }
        }
    }

    private void QueueDlcAppId(string? value, List<uint> dlcAppIdsToScan)
    {
        if (!uint.TryParse(value, out var dlcAppId))
        {
            return;
        }

        if (!_appNames.ContainsKey(dlcAppId))
        {
            dlcAppIdsToScan.Add(dlcAppId);
        }
    }

    public static bool HasPublicManifest(KeyValue depotKey)
    {
        var manifests = depotKey["manifests"];
        if (manifests == KeyValue.Invalid)
        {
            return false;
        }

        var publicManifest = manifests["public"];
        if (publicManifest == KeyValue.Invalid)
        {
            return false;
        }

        return AsUInt64(publicManifest["gid"]) != null || AsUInt64(publicManifest) != null;
    }

    public static bool HasExplicitlyEmptyPublicManifest(KeyValue depotKey)
    {
        var publicManifest = depotKey["manifests"]["public"];
        return publicManifest != KeyValue.Invalid &&
               AsUInt64(publicManifest["gid"]) != null &&
               AsUInt64(publicManifest["size"]) == 0 &&
               AsUInt64(publicManifest["download"]) == 0;
    }

    private static uint? AsUInt(KeyValue kv)
    {
        if (kv == KeyValue.Invalid || kv.Value == null) return null;
        if (uint.TryParse(kv.AsString() ?? string.Empty, out var v) && v != 0) return v;
        return null;
    }

    private static ulong? AsUInt64(KeyValue kv)
    {
        if (kv == KeyValue.Invalid || kv.Value == null) return null;
        if (ulong.TryParse(kv.AsString() ?? string.Empty, out var v)) return v;
        return null;
    }

    // FetchAppsAsync asks Steam about appIds. When Steam leaves depots out of
    // every app and also out of the canary, the session is cut off, so it logs
    // in again and retries. It throws if the answers stay stripped.
    internal async Task<List<SteamApps.PICSProductInfoCallback.PICSProductInfo>> FetchAppsAsync(IReadOnlyCollection<uint> appIds)
    {
        for (int attempt = 1; ; attempt++)
        {
            if (_appsThisSession + appIds.Count > AppsPerSession)
            {
                await RenewSessionAsync();
            }
            string problem;
            try
            {
                var apps = await GetProductInfoAsync(appIds);
                if (apps.Any(a => HasDepots(a.KeyValues)) || await CanaryHasDepotsAsync())
                {
                    return apps;
                }
                problem = "Steam left out their depots";
            }
            catch (Exception ex)
            {
                problem = ex.Message;
            }
            if (attempt == MaxFetchAttempts)
            {
                throw new InvalidOperationException($"Fetching {appIds.Count} apps failed {attempt} times: {problem}");
            }
            Console.WriteLine($"  Fetching {appIds.Count} apps failed (attempt {attempt}/{MaxFetchAttempts}): {problem}");
            await RenewSessionAsync();
        }
    }

    private async Task<List<SteamApps.PICSProductInfoCallback.PICSProductInfo>> GetProductInfoAsync(IReadOnlyCollection<uint> appIds)
    {
        _appsThisSession += appIds.Count;
        var tokens = await _connectionService.Apps.PICSGetAccessTokens(appIds, []).ToTask().WaitAsync(TimeSpan.FromMinutes(2));
        var requests = appIds.Select(id => tokens.AppTokens.TryGetValue(id, out var token)
            ? new SteamApps.PICSRequest(id, token)
            : new SteamApps.PICSRequest(id)).ToList();
        var results = await _connectionService.Apps.PICSGetProductInfo(requests, []).ToTask().WaitAsync(TimeSpan.FromMinutes(5));
        if (results.Failed || results.Results == null)
        {
            throw new TimeoutException("Steam did not finish answering");
        }
        return results.Results.SelectMany(cb => cb.Apps.Values).ToList();
    }

    private async Task<bool> CanaryHasDepotsAsync()
    {
        var apps = await GetProductInfoAsync([CanaryAppId]);
        return apps.Any(a => HasDepots(a.KeyValues));
    }

    private async Task RenewSessionAsync()
    {
        await _connectionService.RenewSessionAsync();
        _appsThisSession = 0;
    }

    internal static bool HasDepots(KeyValue kv)
    {
        var appinfo = kv["appinfo"];
        var depots = appinfo != KeyValue.Invalid ? appinfo["depots"] : kv["depots"];
        return depots != KeyValue.Invalid && depots.Children.Any(d => uint.TryParse(d.Name, out _));
    }

    /// <summary>
    /// Tests header image URLs against all CDN domains and picks the first that responds.
    /// For apps without PICS header_image data, tries hashless URLs on each domain.
    /// </summary>
    public async Task ValidateHeaderImagesAsync()
    {
        var preferredDomain = await DeterminePreferredCdnDomainAsync();
        Console.WriteLine($"Preferred CDN domain: {preferredDomain}");

        // Update all existing URLs to use the preferred domain
        var keysToUpdate = _appHeaderImages.Keys.ToList();
        foreach (var appId in keysToUpdate)
        {
            if (_appHeaderImages.TryGetValue(appId, out var url))
            {
                _appHeaderImages[appId] = ReplaceCdnDomain(url, preferredDomain);
            }
        }

        // For apps without header images, try to find a working URL
        var appsWithoutImages = _appNames.Keys.Except(_appHeaderImages.Keys).ToList();
        if (appsWithoutImages.Count == 0)
        {
            Console.WriteLine("All apps have PICS header image data — no fallback testing needed.");
            return;
        }

        Console.WriteLine($"Testing header images for {appsWithoutImages.Count} apps without PICS data...");
        var semaphore = new SemaphoreSlim(50);
        int found = 0;

        var tasks = appsWithoutImages.Select(appId => Task.Run(async () =>
        {
            await semaphore.WaitAsync();
            try
            {
                var resolvedUrl = await TestHeaderImageOnAllDomainsAsync(appId);
                if (resolvedUrl != null)
                {
                    _appHeaderImages[appId] = resolvedUrl;
                    Interlocked.Increment(ref found);
                }
            }
            finally
            {
                semaphore.Release();
            }
        })).ToList();

        await Task.WhenAll(tasks);
        Console.WriteLine($"Header image validation: {found} found out of {appsWithoutImages.Count} tested");
    }

    private async Task<string> DeterminePreferredCdnDomainAsync()
    {
        // Test a sample of existing URLs on each domain to pick the best one
        var sampleApps = _appHeaderImages.Take(10).ToList();
        if (sampleApps.Count == 0)
            return CdnDomains[0];

        var domainScores = new ConcurrentDictionary<string, int>();
        foreach (var domain in CdnDomains)
            domainScores[domain] = 0;

        var tasks = sampleApps.SelectMany(kvp =>
            CdnDomains.Select(domain => Task.Run(async () =>
            {
                var testUrl = ReplaceCdnDomain(kvp.Value, domain);
                if (await TestUrlAsync(testUrl))
                    domainScores.AddOrUpdate(domain, 1, (_, count) => count + 1);
            }))
        ).ToList();

        await Task.WhenAll(tasks);

        var best = domainScores.OrderByDescending(kvp => kvp.Value).First();
        Console.WriteLine($"CDN domain test results: {string.Join(", ", domainScores.Select(d => $"{d.Key}={d.Value}/{sampleApps.Count}"))}");
        return best.Key;
    }

    private async Task<string?> TestHeaderImageOnAllDomainsAsync(uint appId)
    {
        foreach (var domain in CdnDomains)
        {
            var url = $"https://{domain}{CdnBasePath}/{appId}/header.jpg";
            if (await TestUrlAsync(url))
                return url;
        }
        return null;
    }

    private static async Task<bool> TestUrlAsync(string url)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            using var response = await HeaderImageHttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private static string ReplaceCdnDomain(string url, string newDomain)
    {
        foreach (var domain in CdnDomains)
        {
            if (url.Contains(domain))
                return url.Replace(domain, newDomain);
        }
        return url;
    }
}
