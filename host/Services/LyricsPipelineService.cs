using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AppleMusicLyrics.Models;

namespace AppleMusicLyrics.Services;

/// <summary>
/// v1.2 Multi-Source Concurrent Lyrics Pipeline:
///   1. Instant check of verified local Apple Music cache + app disk lyrics cache (0ms).
///   2. Immediately launches Direct Apple Music Official API (when configured) + AMLL-DB +
///      NetEase / QQ Music / LRCLIB concurrently at t=0ms on track switch — zero need to click
///      Apple Music's lyrics panel!
///   3. Pushes fastest valid lyrics + Chinese translation to UI within 1–2s, silently hot-upgrades
///      to word-level official TTML when available.
///   4. Strictly filters manual search results (no unrelated historical Apple cache pollution).
///   5. Supports disk cache size reporting and safe Clear Cache without touching core settings.
/// </summary>
public sealed class LyricsPipelineService
{
    private const int CurrentCacheVersion = 2;
    private const long UpgradeRetryWindowMs = 24L * 60 * 60 * 1000;
    private const int MaxMemoryCacheEntries = 40;
    private const long MaxDiskCacheBytes = 50L * 1024 * 1024;
    private const long DiskCacheTrimTargetBytes = 45L * 1024 * 1024;

    private static readonly JsonSerializerOptions CacheJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly AppleMusicCacheService _cache;
    private readonly AppleMusicApiService _appleApi;
    private readonly OnlineLyricsService _online;
    private readonly ConfigStore _configStore;
    private readonly object _memCacheLock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, LyricDocumentDto Doc)>> _memCacheMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Key, LyricDocumentDto Doc)> _memCacheLru = new();
    private readonly string _diskLyricsDir;

    public LyricsPipelineService(
        AppleMusicCacheService cache,
        AppleMusicApiService appleApi,
        OnlineLyricsService online,
        ConfigStore configStore)
    {
        _cache = cache;
        _appleApi = appleApi;
        _online = online;
        _configStore = configStore;
        _diskLyricsDir = Path.Combine(configStore.AppDataDirectory, "lyrics-cache");
        try { Directory.CreateDirectory(_diskLyricsDir); } catch { }
    }

    private bool TryGetMemoryCache(string songKey, out LyricDocumentDto doc)
    {
        lock (_memCacheLock)
        {
            if (_memCacheMap.TryGetValue(songKey, out var node))
            {
                _memCacheLru.Remove(node);
                _memCacheLru.AddFirst(node);
                doc = node.Value.Doc;
                return true;
            }
        }
        doc = null!;
        return false;
    }

    private void SetMemoryCache(string songKey, LyricDocumentDto doc)
    {
        if (string.IsNullOrWhiteSpace(songKey)) return;
        lock (_memCacheLock)
        {
            if (_memCacheMap.TryGetValue(songKey, out var existing))
            {
                _memCacheLru.Remove(existing);
                existing.Value = (songKey, doc);
                _memCacheLru.AddFirst(existing);
                return;
            }

            var node = new LinkedListNode<(string Key, LyricDocumentDto Doc)>((songKey, doc));
            _memCacheLru.AddFirst(node);
            _memCacheMap[songKey] = node;

            while (_memCacheMap.Count > MaxMemoryCacheEntries && _memCacheLru.Last is not null)
            {
                var tail = _memCacheLru.Last;
                _memCacheLru.RemoveLast();
                _memCacheMap.Remove(tail.Value.Key);
            }
        }
    }

    private void RemoveMemoryCache(string songKey)
    {
        lock (_memCacheLock)
        {
            if (_memCacheMap.TryGetValue(songKey, out var node))
            {
                _memCacheLru.Remove(node);
                _memCacheMap.Remove(songKey);
            }
        }
    }

    private void ClearMemoryCache()
    {
        lock (_memCacheLock)
        {
            _memCacheMap.Clear();
            _memCacheLru.Clear();
        }
    }

    public void InvalidateCache(string? songKey = null)
    {
        if (string.IsNullOrWhiteSpace(songKey))
        {
            ClearMemoryCache();
        }
        else
        {
            RemoveMemoryCache(songKey);
            try
            {
                var p = GetDiskCacheFilePath(songKey);
                if (File.Exists(p)) File.Delete(p);
            }
            catch { }
        }
    }

    public bool ClearManualOverride(string? songKey)
    {
        if (string.IsNullOrWhiteSpace(songKey)) return false;
        if (_configStore.Current.ManualOverrides.Remove(songKey))
        {
            _configStore.Save(createRollingBackup: false);
            return true;
        }
        return false;
    }

    public long GetTotalCacheBytes()
    {
        long total = _cache.GetAppCacheBytes();
        try
        {
            if (Directory.Exists(_diskLyricsDir))
            {
                foreach (var f in Directory.EnumerateFiles(_diskLyricsDir, "*.json"))
                {
                    try { total += new FileInfo(f).Length; } catch { }
                }
            }
        }
        catch { }
        return total;
    }

    public void ClearAllCaches(bool resetTrackRecords)
    {
        ClearMemoryCache();
        _cache.ClearAppCache();
        try
        {
            if (Directory.Exists(_diskLyricsDir))
            {
                foreach (var f in Directory.EnumerateFiles(_diskLyricsDir, "*.json"))
                {
                    try { File.Delete(f); } catch { }
                }
            }
        }
        catch { }

        if (resetTrackRecords)
        {
            _configStore.Current.ManualOverrides.Clear();
            _configStore.Current.SongOffsetsMs.Clear();
            _configStore.Save();
        }
    }

    public async Task<LyricDocumentDto> ResolveLyricsAsync(
        PlaybackSnapshot playback,
        bool forceRefresh,
        Action<LyricDocumentDto>? onProgressiveUpdate,
        CancellationToken ct)
    {
        if (!playback.HasSession || string.IsNullOrWhiteSpace(playback.Title))
        {
            return new LyricDocumentDto
            {
                SongKey = playback.SongKey,
                PrimarySource = "none",
                StatusMessage = "等待 Apple Music 播放..."
            };
        }

        if (!forceRefresh && TryGetMemoryCache(playback.SongKey, out var cached))
        {
            cached.IsFinal = true;
            return cached;
        }

        long nowUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var diskHit = !forceRefresh ? TryLoadFromDiskLyricsCache(playback.SongKey) : null;
        LyricDocumentDto? preservedFallbackDoc = null;
        string? knownCatalogIdOverride = null;
        bool hasUpgradableAppleCacheOverride = false;

        // Check saved manual override for this track first
        if (!forceRefresh && _configStore.Current.ManualOverrides.TryGetValue(playback.SongKey, out var manualRef))
        {
            if (string.Equals(manualRef.Source, "apple-cache", StringComparison.OrdinalIgnoreCase) && !manualRef.TranslationOnly)
            {
                // Legacy/pinned apple-cache override points to the same Apple catalog track.
                // Never let a line-by-line/no-romaji apple-cache override block a superior word-by-word AMLL / Apple API doc!
                knownCatalogIdOverride = manualRef.Id;
                var overrideDoc = await LoadCandidateAsync(manualRef.Source, manualRef.Id, null, playback.SongKey, ct);
                if (overrideDoc is { Lines.Count: > 0 }) FinalizeDoc(overrideDoc);

                if (diskHit is { Lines.Count: > 0 } && ScoreDocQuality(diskHit) > ScoreDocQuality(overrideDoc) && diskHit.HasWordTiming)
                {
                    ClearManualOverride(playback.SongKey);
                    FinalizeDoc(diskHit);
                    diskHit.CacheVersion = CurrentCacheVersion;
                    diskHit.IsFinal = true;
                    diskHit.StatusMessage = BuildStatusBadge(diskHit);
                    SetMemoryCache(playback.SongKey, diskHit);
                    SaveToDiskLyricsCache(playback.SongKey, diskHit);
                    return diskHit;
                }

                if (overrideDoc is { Lines.Count: > 0 } && overrideDoc.HasWordTiming && (overrideDoc.HasRomaji || !overrideDoc.NeedsRomajiFallback))
                {
                    overrideDoc.CacheVersion = CurrentCacheVersion;
                    overrideDoc.IsFinal = true;
                    overrideDoc.StatusMessage = BuildStatusBadge(overrideDoc);
                    SetMemoryCache(playback.SongKey, overrideDoc);
                    SaveToDiskLyricsCache(playback.SongKey, overrideDoc);
                    return overrideDoc;
                }

                hasUpgradableAppleCacheOverride = true;
                if (overrideDoc is { Lines.Count: > 0 })
                {
                    preservedFallbackDoc = overrideDoc;
                }
            }
            else
            {
                var overrideDoc = await LoadCandidateAsync(manualRef.Source, manualRef.Id, null, playback.SongKey, ct);
                if (overrideDoc is { Lines.Count: > 0 } && !manualRef.TranslationOnly)
                {
                    FinalizeDoc(overrideDoc);
                    overrideDoc.CacheVersion = CurrentCacheVersion;
                    overrideDoc.IsFinal = true;
                    overrideDoc.StatusMessage = BuildStatusBadge(overrideDoc);
                    SetMemoryCache(playback.SongKey, overrideDoc);
                    SaveToDiskLyricsCache(playback.SongKey, overrideDoc);
                    return overrideDoc;
                }
            }
        }

        // Check persistent app disk lyrics cache (instant 0ms recall when schema & word-timing quality are up to date)
        if (!forceRefresh && diskHit is { Lines.Count: > 0 })
        {
            FinalizeDoc(diskHit);
            bool isFreshSchema = diskHit.CacheVersion >= CurrentCacheVersion;
            bool isAlreadyHighQualityWordSync = diskHit.HasWordTiming
                && diskHit.PrimarySource is ("apple-api" or "amll-db" or "apple-cache")
                && (isFreshSchema || diskHit.HasRomaji || diskHit.Lines.Any(l => l.IsBG));
            bool recentlyCheckedUpgrade = diskHit.LastUpgradeAttemptUnixMs.HasValue
                && (nowUnixMs - diskHit.LastUpgradeAttemptUnixMs.Value) < UpgradeRetryWindowMs;
            bool shouldUpgradeNonWordSync = _configStore.Current.EnableOnlineComplement
                && !diskHit.HasWordTiming
                && (!isFreshSchema || !recentlyCheckedUpgrade);

            if (isAlreadyHighQualityWordSync || (isFreshSchema && !shouldUpgradeNonWordSync))
            {
                if (!isFreshSchema)
                {
                    diskHit.CacheVersion = CurrentCacheVersion;
                    SaveToDiskLyricsCache(playback.SongKey, diskHit);
                }
                diskHit.IsFinal = true;
                diskHit.StatusMessage = BuildStatusBadge(diskHit);
                SetMemoryCache(playback.SongKey, diskHit);
                return diskHit;
            }

            // Keep diskHit as immediate fallback while silently upgrading to word-by-word / v2 schema
            if (ScoreDocQuality(diskHit) > ScoreDocQuality(preservedFallbackDoc))
            {
                preservedFallbackDoc = diskHit;
            }
            diskHit.IsFinal = false;
            diskHit.StatusMessage = BuildStatusBadge(diskHit);
            onProgressiveUpdate?.Invoke(diskHit);
        }

        // ==================== STEP 1: Zero-Latency Verified Local Apple Cache ====================
        var (instantAppleDoc, instantCatalogId) = _cache.TryFindVerifiedLocalMatchInstant(playback);
        if (string.IsNullOrWhiteSpace(instantCatalogId) && !string.IsNullOrWhiteSpace(knownCatalogIdOverride))
            instantCatalogId = knownCatalogIdOverride;

        LyricDocumentDto? primaryDoc = instantAppleDoc;

        if (primaryDoc is { Lines.Count: > 0 })
        {
            FinalizeDoc(primaryDoc);
            primaryDoc.IsFinal = false;
            primaryDoc.StatusMessage = primaryDoc.HasTranslation
                ? BuildStatusBadge(primaryDoc)
                : "Apple 缓存（检索逐字与译文中…）";
            if (ScoreDocQuality(primaryDoc) >= ScoreDocQuality(preservedFallbackDoc))
                onProgressiveUpdate?.Invoke(primaryDoc);
        }

        if (!_configStore.Current.EnableOnlineComplement)
        {
            var offlineBest = ScoreDocQuality(primaryDoc) >= ScoreDocQuality(preservedFallbackDoc)
                ? primaryDoc
                : preservedFallbackDoc;
            if (offlineBest is { Lines.Count: > 0 })
            {
                offlineBest.CacheVersion = CurrentCacheVersion;
                offlineBest.IsFinal = true;
                offlineBest.StatusMessage = BuildStatusBadge(offlineBest);
                SetMemoryCache(playback.SongKey, offlineBest);
                SaveToDiskLyricsCache(playback.SongKey, offlineBest);
                return offlineBest;
            }
            return new LyricDocumentDto
            {
                SongKey = playback.SongKey,
                PrimarySource = "none",
                IsFinal = true,
                StatusMessage = "未命中本地缓存（在线检索已关闭）"
            };
        }

        // ==================== STEP 2: Launch ALL Sources Concurrently at t=0ms ====================
        string query = $"{playback.Title} {playback.Artist}".Trim();

        // Direct Official Apple Music API runs concurrently whenever user token is configured
        // and we don't already have word-by-word Apple lyrics!
        var appleApiTask = (primaryDoc is null || !primaryDoc.HasWordTiming) && _appleApi.HasUserToken
            ? _appleApi.FetchOfficialLyricsAsync(playback, instantCatalogId, ct)
            : Task.FromResult<LyricDocumentDto?>(null);

        var appleVerifyTask = primaryDoc is null
            ? _cache.TryFindVerifiedMatchAsync(playback, ct)
            : Task.FromResult<(LyricDocumentDto? Doc, string? ResolvedCatalogId)>((primaryDoc, instantCatalogId));

        // Start AMLL TTML lookup at t=0ms whenever catalogId is already known!
        var earlyAmAmllTask = !string.IsNullOrWhiteSpace(instantCatalogId)
            ? _online.FetchAmllTtmlAsync("am-lyrics", instantCatalogId, playback.SongKey, ct)
            : Task.FromResult<LyricDocumentDto?>(null);

        string prefSrc = _configStore.Current.DefaultLyricsSource ?? "amll-db";
        var enabledCustomSources = (_configStore.Current.CustomLyricsSources ?? new List<CustomLyricsSourceConfig>())
            .Where(s => s is { Enabled: true } && !string.IsNullOrWhiteSpace(s.Id) && !string.IsNullOrWhiteSpace(s.UrlTemplate))
            .OrderBy(s => s.Priority)
            .ToList();
        var customTasks = enabledCustomSources
            .Select(s => (Source: s, Task: _online.FetchCustomSourceAsync(s, playback, instantCatalogId, ct)))
            .ToList();

        var ncmSearchTask = _online.SearchNetEaseAsync(query, playback.DurationMs, ct);
        var qqSearchTask = _online.SearchQQMusicAsync(query, playback.DurationMs, ct);
        var lrcLibTask = (primaryDoc is null || string.Equals(prefSrc, "lrclib", StringComparison.OrdinalIgnoreCase))
            ? _online.SearchLrcLibAsync(playback.Title, playback.Artist, playback.DurationMs, ct)
            : Task.FromResult(new List<LyricSearchCandidate>());

        // Wait for fast NetEase + QQ search (~1s) while official Apple API, AMLL & iTunes verify continue in parallel
        await Task.WhenAll(ncmSearchTask, qqSearchTask);

        var bestNcm = OnlineLyricsService.PickBestCandidate(ncmSearchTask.Result, playback.Title, playback.Artist, playback.DurationMs);
        var bestQq = OnlineLyricsService.PickBestCandidate(qqSearchTask.Result, playback.Title, playback.Artist, playback.DurationMs);

        var ncmFetchTask = bestNcm is not null ? _online.FetchNetEaseLyricsAsync(bestNcm.Id, playback.SongKey, ct) : Task.FromResult<LyricDocumentDto?>(null);
        var qqFetchTask = bestQq is not null ? _online.FetchQQMusicLyricsAsync(bestQq.Id, playback.SongKey, ct) : Task.FromResult<LyricDocumentDto?>(null);
        var ncmAmllTask = bestNcm is not null ? _online.FetchAmllTtmlAsync("ncm-lyrics", bestNcm.Id, playback.SongKey, ct) : Task.FromResult<LyricDocumentDto?>(null);

        await Task.WhenAll(ncmFetchTask, qqFetchTask);

        var ncmDoc = ncmFetchTask.Result;
        var qqDoc = qqFetchTask.Result;

        // If direct Apple Music official API already completed, prefer its native syllable TTML!
        if ((primaryDoc is null || !primaryDoc.HasWordTiming) && appleApiTask.IsCompletedSuccessfully && appleApiTask.Result is { Lines.Count: > 0 } fastApiDoc)
        {
            primaryDoc = UpgradePrimaryPreservingAux(fastApiDoc, primaryDoc);
        }

        // If early AMLL TTML (by Apple catalog ID) already completed with word-by-word timing, prefer it immediately!
        if (earlyAmAmllTask.IsCompletedSuccessfully && earlyAmAmllTask.Result is { Lines.Count: > 0 } fastAmllDoc)
        {
            FinalizeDoc(fastAmllDoc);
            if (primaryDoc is null || ScoreDocQuality(fastAmllDoc) > ScoreDocQuality(primaryDoc))
            {
                primaryDoc = UpgradePrimaryPreservingAux(fastAmllDoc, primaryDoc);
            }
        }

        LyricSearchCandidate? bestLrcLib = null;
        if ((primaryDoc is null && ncmDoc is null && qqDoc is null)
            || string.Equals(prefSrc, "lrclib", StringComparison.OrdinalIgnoreCase))
        {
            var lrcList = await lrcLibTask;
            bestLrcLib = OnlineLyricsService.PickBestCandidate(lrcList, playback.Title, playback.Artist, playback.DurationMs);
        }

        if (primaryDoc is null || primaryDoc.Lines.Count == 0
            || prefSrc is ("netease" or "qq" or "lrclib"))
        {
            var fallbackCand = ChooseBestFallbackPrimary(ncmDoc, qqDoc, bestLrcLib, playback.SongKey);
            if (fallbackCand is { Lines.Count: > 0 })
            {
                FinalizeDoc(fallbackCand);
                if (primaryDoc is null || ScoreDocQuality(fallbackCand) > ScoreDocQuality(primaryDoc))
                {
                    primaryDoc = UpgradePrimaryPreservingAux(fallbackCand, primaryDoc);
                }
            }
        }

        if (primaryDoc is { Lines.Count: > 0 })
        {
            if (ncmDoc is not null && primaryDoc.PrimarySource != "netease")
                MergeDocAuxOntoPrimary(primaryDoc, ncmDoc, "netease");
            if (qqDoc is not null && primaryDoc.PrimarySource != "qq")
                MergeDocAuxOntoPrimary(primaryDoc, qqDoc, "qq");

            FinalizeDoc(primaryDoc);
            primaryDoc.IsFinal = false;
            primaryDoc.StatusMessage = BuildStatusBadge(primaryDoc);
            if (ScoreDocQuality(primaryDoc) >= ScoreDocQuality(preservedFallbackDoc))
                onProgressiveUpdate?.Invoke(primaryDoc);
        }

        // ==================== STEP 3: Silent Upgrade from Apple Official API / Apple Cache / AMLL TTML DB ====================
        LyricDocumentDto? officialApiDoc = null;
        if (_appleApi.HasUserToken && (primaryDoc?.PrimarySource != "apple-api" || primaryDoc.HasWordTiming == false))
        {
            try
            {
                var finishedApi = await Task.WhenAny(appleApiTask, Task.Delay(3500, ct));
                if (finishedApi == appleApiTask && appleApiTask.IsCompletedSuccessfully)
                    officialApiDoc = appleApiTask.Result;
            }
            catch { }
        }

        if (officialApiDoc is { Lines.Count: > 0 })
        {
            FinalizeDoc(officialApiDoc);
            if (primaryDoc is null || ScoreDocQuality(officialApiDoc) >= ScoreDocQuality(primaryDoc))
            {
                primaryDoc = UpgradePrimaryPreservingAux(officialApiDoc, primaryDoc);
                FinalizeDoc(primaryDoc);
                primaryDoc.IsFinal = false;
                primaryDoc.StatusMessage = BuildStatusBadge(primaryDoc);
                onProgressiveUpdate?.Invoke(primaryDoc);
            }
        }

        LyricDocumentDto? verifiedAppleDoc = null;
        string? resolvedCatalogId = primaryDoc?.CatalogId ?? instantCatalogId;
        if (primaryDoc?.PrimarySource is not ("apple-api" or "apple-cache") || string.IsNullOrWhiteSpace(resolvedCatalogId))
        {
            try
            {
                var finished = await Task.WhenAny(appleVerifyTask, Task.Delay(2000, ct));
                if (finished == appleVerifyTask && appleVerifyTask.IsCompletedSuccessfully)
                {
                    (verifiedAppleDoc, var foundId) = appleVerifyTask.Result;
                    if (!string.IsNullOrWhiteSpace(foundId)) resolvedCatalogId = foundId;
                }
            }
            catch { }
        }

        if (verifiedAppleDoc is { Lines.Count: > 0 } && primaryDoc?.PrimarySource is not ("apple-api" or "apple-cache" or "amll-db"))
        {
            FinalizeDoc(verifiedAppleDoc);
            if (primaryDoc is null || ScoreDocQuality(verifiedAppleDoc) >= ScoreDocQuality(primaryDoc))
            {
                primaryDoc = UpgradePrimaryPreservingAux(verifiedAppleDoc, primaryDoc);
                FinalizeDoc(primaryDoc);
                primaryDoc.IsFinal = false;
                primaryDoc.StatusMessage = BuildStatusBadge(primaryDoc);
                onProgressiveUpdate?.Invoke(primaryDoc);
            }
        }

        // Check AMLL TTML DB (reuse early t=0ms task when catalog ID matches, or start new one if resolved later)
        var amAmllTask = !string.IsNullOrWhiteSpace(resolvedCatalogId)
            ? (string.Equals(resolvedCatalogId, instantCatalogId, StringComparison.OrdinalIgnoreCase)
                ? earlyAmAmllTask
                : _online.FetchAmllTtmlAsync("am-lyrics", resolvedCatalogId, playback.SongKey, ct))
            : earlyAmAmllTask;

        LyricDocumentDto? amllDoc = null;
        try
        {
            var both = Task.WhenAll(amAmllTask, ncmAmllTask);
            var done = await Task.WhenAny(both, Task.Delay(2500, ct));
            if (done == both)
            {
                amllDoc = amAmllTask.Result ?? ncmAmllTask.Result;
            }
            else if (amAmllTask.IsCompletedSuccessfully && amAmllTask.Result is not null)
            {
                amllDoc = amAmllTask.Result;
            }
            else if (ncmAmllTask.IsCompletedSuccessfully && ncmAmllTask.Result is not null)
            {
                amllDoc = ncmAmllTask.Result;
            }
        }
        catch { }

        if (amllDoc is { Lines.Count: > 0 })
        {
            FinalizeDoc(amllDoc);
            if (primaryDoc is not null) FinalizeDoc(primaryDoc);
            if (primaryDoc is null || primaryDoc.Lines.Count == 0)
            {
                primaryDoc = amllDoc;
            }
            else if (ScoreDocQuality(amllDoc) > ScoreDocQuality(primaryDoc))
            {
                primaryDoc = UpgradePrimaryPreservingAux(amllDoc, primaryDoc);
            }
            else if ((!primaryDoc.HasTranslation && amllDoc.HasTranslation) || (!primaryDoc.HasRomaji && amllDoc.HasRomaji))
            {
                MergeDocAuxOntoPrimary(primaryDoc, amllDoc, "amll-db");
            }
        }

        // ==================== STEP 4: User Custom Lyrics Sources (v1.6.1 Req #2) ====================
        if (customTasks.Count > 0)
        {
            // Retry any custom source that needed {catalogId} once resolvedCatalogId is known
            for (int i = 0; i < customTasks.Count; i++)
            {
                var (src, task) = customTasks[i];
                if (string.IsNullOrWhiteSpace(instantCatalogId)
                    && !string.IsNullOrWhiteSpace(resolvedCatalogId)
                    && src.UrlTemplate.Contains("{catalogId}", StringComparison.OrdinalIgnoreCase))
                {
                    customTasks[i] = (src, _online.FetchCustomSourceAsync(src, playback, resolvedCatalogId, ct));
                }
            }

            try
            {
                var allCustom = Task.WhenAll(customTasks.Select(x => x.Task));
                await Task.WhenAny(allCustom, Task.Delay(2500, ct));
            }
            catch { }

            foreach (var (src, task) in customTasks)
            {
                if (!task.IsCompletedSuccessfully) continue;
                var cDoc = task.Result;
                if (cDoc is not { Lines.Count: > 0 }) continue;

                FinalizeDoc(cDoc);
                if (primaryDoc is not null) FinalizeDoc(primaryDoc);

                if (primaryDoc is null || primaryDoc.Lines.Count == 0)
                {
                    primaryDoc = cDoc;
                }
                else if (ScoreDocQuality(cDoc) > ScoreDocQuality(primaryDoc))
                {
                    primaryDoc = UpgradePrimaryPreservingAux(cDoc, primaryDoc);
                }
                else if ((!primaryDoc.HasTranslation && cDoc.HasTranslation) || (!primaryDoc.HasRomaji && cDoc.HasRomaji))
                {
                    MergeDocAuxOntoPrimary(primaryDoc, cDoc, src.Id);
                }
            }
        }

        // Never downgrade below an existing higher-quality cached document (e.g. during transient network hiccup)
        if (preservedFallbackDoc is { Lines.Count: > 0 })
        {
            FinalizeDoc(preservedFallbackDoc);
            if (primaryDoc is not null) FinalizeDoc(primaryDoc);
            if (ScoreDocQuality(preservedFallbackDoc) > ScoreDocQuality(primaryDoc))
            {
                primaryDoc = preservedFallbackDoc;
            }
        }

        if (primaryDoc is null || primaryDoc.Lines.Count == 0)
        {
            return new LyricDocumentDto
            {
                SongKey = playback.SongKey,
                PrimarySource = "none",
                IsFinal = true,
                StatusMessage = "暂未匹配到歌词，点击右下角搜索可手动匹配"
            };
        }

        // Auto-clear obsolete apple-cache manual override once upgraded to superior word-by-word AMLL / Apple API doc
        if (hasUpgradableAppleCacheOverride && primaryDoc.HasWordTiming && primaryDoc.PrimarySource is ("amll-db" or "apple-api"))
        {
            ClearManualOverride(playback.SongKey);
        }

        FinalizeDoc(primaryDoc);
        primaryDoc.CacheVersion = CurrentCacheVersion;
        primaryDoc.IsFinal = true;
        primaryDoc.LastUpgradeAttemptUnixMs = nowUnixMs;
        primaryDoc.StatusMessage = BuildStatusBadge(primaryDoc);
        SetMemoryCache(playback.SongKey, primaryDoc);
        SaveToDiskLyricsCache(playback.SongKey, primaryDoc);
        return primaryDoc;
    }

    public async Task<LyricDocumentDto?> TrySilentCacheUpgradeAsync(
        PlaybackSnapshot playback,
        LyricDocumentDto? currentDoc,
        CancellationToken ct)
    {
        if (!playback.HasSession || string.IsNullOrWhiteSpace(playback.Title)) return null;
        if (currentDoc is { PrimarySource: "apple-cache" or "apple-api" or "amll-db", HasWordTiming: true }) return null;

        var (appleDoc, _) = await _cache.TryFindVerifiedMatchAsync(playback, ct);
        if (appleDoc is null || appleDoc.Lines.Count == 0) return null;

        var upgraded = UpgradePrimaryPreservingAux(appleDoc, currentDoc);
        FinalizeDoc(upgraded);
        if (currentDoc is not null && ScoreDocQuality(upgraded) <= ScoreDocQuality(currentDoc))
            return null;

        upgraded.CacheVersion = CurrentCacheVersion;
        upgraded.IsFinal = true;
        upgraded.LastUpgradeAttemptUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        upgraded.StatusMessage = BuildStatusBadge(upgraded);
        SetMemoryCache(playback.SongKey, upgraded);
        SaveToDiskLyricsCache(playback.SongKey, upgraded);
        return upgraded;
    }

    private static LyricDocumentDto UpgradePrimaryPreservingAux(LyricDocumentDto newPrimary, LyricDocumentDto? existing)
    {
        if (existing is { Lines.Count: > 0 })
        {
            if (!newPrimary.HasTranslation && existing.HasTranslation)
            {
                var transTrack = existing.Lines
                    .Where(l => !string.IsNullOrWhiteSpace(l.TranslatedLyric))
                    .Select(l => new LyricLineDto { StartTime = l.StartTime, Original = l.TranslatedLyric })
                    .ToList();
                if (LrcParser.MergeAuxTrack(newPrimary.Lines, transTrack, isTranslation: true, refOriginalLines: existing.Lines))
                {
                    newPrimary.HasTranslation = true;
                    newPrimary.TranslationSource = existing.TranslationSource ?? existing.PrimarySource;
                }
            }
            if (!newPrimary.HasRomaji && existing.HasRomaji)
            {
                var romaTrack = existing.Lines
                    .Where(l => !string.IsNullOrWhiteSpace(l.RomanLyric))
                    .Select(l => new LyricLineDto { StartTime = l.StartTime, Original = l.RomanLyric })
                    .ToList();
                if (LrcParser.MergeAuxTrack(newPrimary.Lines, romaTrack, isTranslation: false, refOriginalLines: existing.Lines))
                {
                    newPrimary.HasRomaji = true;
                    newPrimary.RomajiSource = existing.RomajiSource ?? existing.PrimarySource;
                }
            }
        }
        return newPrimary;
    }

    /// <summary>
    /// v1.2 Fix (Section 2.2.1): Strictly filter local Apple cache by search keywords and support CancellationToken!
    /// </summary>
    public async Task<List<LyricSearchCandidate>> ManualSearchAsync(string keyword, string artist, double durationMs, CancellationToken ct)
    {
        string query = $"{keyword} {artist}".Trim();
        if (string.IsNullOrWhiteSpace(query)) return new List<LyricSearchCandidate>();

        var cacheTask = _cache.GetCachedCandidatesAsync(keyword, artist, ct);
        var ncmTask = _online.SearchNetEaseAsync(query, durationMs, ct);
        var qqTask = _online.SearchQQMusicAsync(query, durationMs, ct);
        var lrcLibTask = _online.SearchLrcLibAsync(keyword, artist, durationMs, ct);

        await Task.WhenAll(cacheTask, ncmTask, qqTask, lrcLibTask);
        ct.ThrowIfCancellationRequested();

        var all = new List<LyricSearchCandidate>();
        all.AddRange(cacheTask.Result.Take(4));
        all.AddRange(ncmTask.Result.Take(6));
        all.AddRange(qqTask.Result.Take(6));
        all.AddRange(lrcLibTask.Result.Take(4));
        return all;
    }

    public async Task<LyricDocumentDto?> ApplyManualCandidateAsync(
        LyricSearchCandidate candidate,
        bool translationOnly,
        PlaybackSnapshot currentPlayback,
        LyricDocumentDto? currentDoc,
        CancellationToken ct)
    {
        var fetched = await LoadCandidateAsync(candidate.Source, candidate.Id, candidate.ExtraPayload, currentPlayback.SongKey, ct);
        if (fetched is null || fetched.Lines.Count == 0) return null;

        LyricDocumentDto result;
        if (translationOnly && currentDoc is { Lines.Count: > 0 })
        {
            foreach (var l in currentDoc.Lines) l.TranslatedLyric = string.Empty;
            currentDoc.HasTranslation = false;
            currentDoc.TranslationSource = null;

            MergeDocAuxOntoPrimary(currentDoc, fetched, candidate.Source);
            FinalizeDoc(currentDoc);
            currentDoc.StatusMessage = BuildStatusBadge(currentDoc);
            result = currentDoc;
        }
        else
        {
            FinalizeDoc(fetched);
            fetched.StatusMessage = BuildStatusBadge(fetched);
            result = fetched;

            if (!string.IsNullOrWhiteSpace(currentPlayback.SongKey))
            {
                _configStore.Current.ManualOverrides[currentPlayback.SongKey] = new ManualOverrideRef
                {
                    Source = candidate.Source,
                    Id = candidate.Id,
                    Title = candidate.Title,
                    Artist = candidate.Artist,
                    TranslationOnly = false
                };
                _configStore.Save();
            }
        }

        result.CacheVersion = CurrentCacheVersion;
        result.IsFinal = true;
        result.LastUpgradeAttemptUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (!string.IsNullOrWhiteSpace(currentPlayback.SongKey))
        {
            SetMemoryCache(currentPlayback.SongKey, result);
            SaveToDiskLyricsCache(currentPlayback.SongKey, result);
        }

        return result;
    }

    private async Task<LyricDocumentDto?> LoadCandidateAsync(string source, string id, string? extraPayload, string songKey, CancellationToken ct)
    {
        return source switch
        {
            "apple-cache" when !string.IsNullOrWhiteSpace(extraPayload) => _cache.LoadFromCacheFile(extraPayload, id, songKey),
            "apple-cache" => await LoadAppleCacheByIdAsync(id, songKey),
            "amll-db" => await _online.FetchAmllTtmlAsync("am-lyrics", id, songKey, ct),
            "netease" => await _online.FetchNetEaseLyricsAsync(id, songKey, ct),
            "qq" => await _online.FetchQQMusicLyricsAsync(id, songKey, ct),
            "lrclib" when !string.IsNullOrWhiteSpace(extraPayload) => _online.ParseLrcLibPayload(extraPayload, songKey),
            _ => null
        };
    }

    private Task<LyricDocumentDto?> LoadAppleCacheByIdAsync(string catalogId, string songKey)
    {
        var hit = _cache.ScanAllCachedLyrics().FirstOrDefault(e => e.CatalogId.Equals(catalogId, StringComparison.OrdinalIgnoreCase));
        if (hit is null) return Task.FromResult<LyricDocumentDto?>(null);
        var doc = TtmlParser.Parse(hit.TtmlXml, "apple-cache", hit.CatalogId);
        doc.SongKey = songKey;
        return Task.FromResult<LyricDocumentDto?>(doc);
    }

    private LyricDocumentDto? ChooseBestFallbackPrimary(
        LyricDocumentDto? ncmDoc,
        LyricDocumentDto? qqDoc,
        LyricSearchCandidate? lrcLibCandidate,
        string songKey)
    {
        string pref = _configStore.Current.DefaultLyricsSource ?? "amll-db";
        var lrcDoc = lrcLibCandidate?.ExtraPayload is not null
            ? _online.ParseLrcLibPayload(lrcLibCandidate.ExtraPayload, songKey)
            : null;

        if (string.Equals(pref, "qq", StringComparison.OrdinalIgnoreCase) && qqDoc is { Lines.Count: > 0 })
            return qqDoc;
        if (string.Equals(pref, "netease", StringComparison.OrdinalIgnoreCase) && ncmDoc is { Lines.Count: > 0 })
            return ncmDoc;
        if (string.Equals(pref, "lrclib", StringComparison.OrdinalIgnoreCase) && lrcDoc is { Lines.Count: > 0 })
            return lrcDoc;

        if (ncmDoc is { Lines.Count: > 0 } && (ncmDoc.HasWordTiming || ncmDoc.HasTranslation || qqDoc is null))
            return ncmDoc;
        if (qqDoc is { Lines.Count: > 0 })
            return qqDoc;
        if (ncmDoc is { Lines.Count: > 0 })
            return ncmDoc;
        return lrcDoc;
    }

    private static void MergeDocAuxOntoPrimary(LyricDocumentDto primary, LyricDocumentDto secondary, string secSource)
    {
        if (!primary.HasTranslation && secondary.HasTranslation)
        {
            var transTrack = secondary.Lines
                .Where(l => !string.IsNullOrWhiteSpace(l.TranslatedLyric))
                .Select(l => new LyricLineDto { StartTime = l.StartTime, Original = l.TranslatedLyric })
                .ToList();
            if (LrcParser.MergeAuxTrack(primary.Lines, transTrack, isTranslation: true, refOriginalLines: secondary.Lines))
            {
                primary.HasTranslation = true;
                primary.TranslationSource = secSource;
            }
        }

        if (!primary.HasRomaji && secondary.HasRomaji)
        {
            var romaTrack = secondary.Lines
                .Where(l => !string.IsNullOrWhiteSpace(l.RomanLyric))
                .Select(l => new LyricLineDto { StartTime = l.StartTime, Original = l.RomanLyric })
                .ToList();
            if (LrcParser.MergeAuxTrack(primary.Lines, romaTrack, isTranslation: false, refOriginalLines: secondary.Lines))
            {
                primary.HasRomaji = true;
                primary.RomajiSource = secSource;
            }
        }
    }

    private int ScoreDocQuality(LyricDocumentDto? doc)
    {
        if (doc is null || doc.Lines.Count == 0) return 0;
        // v1.6.1 Default priority order: AMLL 逐字 -> Apple 官方 -> 网易云 / QQ / LRCLIB -> 自定义源
        int score = doc.PrimarySource switch
        {
            "amll-db" => 48,
            "apple-api" => 42,
            "apple-cache" => 30,
            "netease" => 20,
            "qq" => 18,
            "lrclib" => 12,
            _ when doc.PrimarySource.StartsWith("custom-", StringComparison.OrdinalIgnoreCase) => 16,
            _ => 5
        };
        if (doc.HasWordTiming) score += 100;
        if (doc.HasRomaji) score += 30;
        if (doc.HasTranslation) score += 20;
        if (doc.Lines.Any(l => l.IsBG)) score += 10;

        string pref = _configStore.Current.DefaultLyricsSource ?? "amll-db";
        if (string.Equals(pref, "amll-db", StringComparison.OrdinalIgnoreCase))
        {
            // Default: AMLL word-by-word strictly first when hit, seamlessly cascading to Apple Official when missed
            if (doc.PrimarySource == "amll-db")
                score += doc.HasWordTiming ? 55 : 25;
        }
        else if (string.Equals(pref, "apple-api", StringComparison.OrdinalIgnoreCase))
        {
            if (doc.PrimarySource == "apple-api")
                score += doc.HasWordTiming ? 55 : 25;
        }
        else if (string.Equals(doc.PrimarySource, pref, StringComparison.OrdinalIgnoreCase))
        {
            score += 160;
        }
        return score;
    }

    private static void FinalizeDoc(LyricDocumentDto doc)
    {
        doc.HasTranslation = doc.Lines.Any(l => !string.IsNullOrWhiteSpace(l.TranslatedLyric));
        doc.HasRomaji = doc.Lines.Any(l => !string.IsNullOrWhiteSpace(l.RomanLyric));
        doc.NeedsRomajiFallback = !doc.HasRomaji && TtmlParser.ContainsJapanese(doc.Lines);
    }

    private string GetDiskCacheFilePath(string songKey)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(songKey.ToLowerInvariant())))[..16];
        return Path.Combine(_diskLyricsDir, $"{hash}.json");
    }

    private LyricDocumentDto? TryLoadFromDiskLyricsCache(string songKey)
    {
        try
        {
            var path = GetDiskCacheFilePath(songKey);
            if (!File.Exists(path)) return null;
            var doc = JsonSerializer.Deserialize<LyricDocumentDto>(File.ReadAllText(path), CacheJsonOpts);
            if (doc is { Lines.Count: > 0 } && string.Equals(doc.SongKey, songKey, StringComparison.OrdinalIgnoreCase))
            {
                try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch { }
                return doc;
            }
        }
        catch { }
        return null;
    }

    private void SaveToDiskLyricsCache(string songKey, LyricDocumentDto doc)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(songKey) || doc.Lines.Count == 0) return;
            Directory.CreateDirectory(_diskLyricsDir);
            var path = GetDiskCacheFilePath(songKey);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(doc, CacheJsonOpts));
            File.Move(tmp, path, overwrite: true);
            EnforceDiskCacheLruLimit();
        }
        catch { }
    }

    private void EnforceDiskCacheLruLimit()
    {
        try
        {
            if (!Directory.Exists(_diskLyricsDir)) return;
            var files = Directory.EnumerateFiles(_diskLyricsDir, "*.json")
                .Select(p =>
                {
                    try
                    {
                        var fi = new FileInfo(p);
                        return (Path: p, Size: fi.Length, ModifiedUtc: fi.LastWriteTimeUtc);
                    }
                    catch
                    {
                        return (Path: p, Size: 0L, ModifiedUtc: DateTime.MaxValue);
                    }
                })
                .ToList();

            long total = files.Sum(f => f.Size);
            if (total <= MaxDiskCacheBytes) return;

            foreach (var f in files.OrderBy(f => f.ModifiedUtc))
            {
                if (total <= DiskCacheTrimTargetBytes) break;
                try
                {
                    File.Delete(f.Path);
                    total -= f.Size;
                }
                catch { }
            }
        }
        catch { }
    }

    private string ResolveSourceDisplayName(string sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) return "无歌词";
        switch (sourceId)
        {
            case "apple-api": return "Apple 官方";
            case "apple-cache": return "Apple 缓存";
            case "amll-db": return "AMLL TTML";
            case "netease": return "网易云";
            case "qq": return "QQ音乐";
            case "lrclib": return "LRCLIB";
        }
        var custom = _configStore.Current.CustomLyricsSources?
            .FirstOrDefault(s => string.Equals(s.Id, sourceId, StringComparison.OrdinalIgnoreCase));
        if (custom is not null && !string.IsNullOrWhiteSpace(custom.Name))
            return custom.Name.Trim();
        return sourceId.StartsWith("custom-", StringComparison.OrdinalIgnoreCase) ? "自定义源" : "无歌词";
    }

    private string BuildStatusBadge(LyricDocumentDto doc)
    {
        string primaryName = ResolveSourceDisplayName(doc.PrimarySource);

        var parts = new List<string> { primaryName };
        if (doc.HasWordTiming) parts.Add("逐字");
        if (!string.IsNullOrWhiteSpace(doc.TranslationSource) && doc.TranslationSource != doc.PrimarySource)
        {
            string tName = doc.TranslationSource switch
            {
                "amll-db" => "AMLL译",
                "netease" => "网易译",
                "qq" => "QQ译",
                _ => "译文"
            };
            parts.Add($"+{tName}");
        }
        return string.Join(" · ", parts);
    }
}
