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
    private static readonly JsonSerializerOptions CacheJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly AppleMusicCacheService _cache;
    private readonly AppleMusicApiService _appleApi;
    private readonly OnlineLyricsService _online;
    private readonly ConfigStore _configStore;
    private readonly ConcurrentDictionary<string, LyricDocumentDto> _memoryCache = new(StringComparer.OrdinalIgnoreCase);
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

    public void InvalidateCache(string? songKey = null)
    {
        if (string.IsNullOrWhiteSpace(songKey))
        {
            _memoryCache.Clear();
        }
        else
        {
            _memoryCache.TryRemove(songKey, out _);
            try
            {
                var p = GetDiskCacheFilePath(songKey);
                if (File.Exists(p)) File.Delete(p);
            }
            catch { }
        }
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
        _memoryCache.Clear();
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

        if (!forceRefresh && _memoryCache.TryGetValue(playback.SongKey, out var cached))
        {
            return cached;
        }

        // Check saved manual override for this track first
        if (!forceRefresh && _configStore.Current.ManualOverrides.TryGetValue(playback.SongKey, out var manualRef))
        {
            var overrideDoc = await LoadCandidateAsync(manualRef.Source, manualRef.Id, null, playback.SongKey, ct);
            if (overrideDoc is { Lines.Count: > 0 } && !manualRef.TranslationOnly)
            {
                FinalizeDoc(overrideDoc);
                overrideDoc.StatusMessage = BuildStatusBadge(overrideDoc);
                _memoryCache[playback.SongKey] = overrideDoc;
                SaveToDiskLyricsCache(playback.SongKey, overrideDoc);
                return overrideDoc;
            }
        }

        // Check persistent app disk lyrics cache (instant 0ms pre-cached recall on replay!)
        if (!forceRefresh)
        {
            var diskHit = TryLoadFromDiskLyricsCache(playback.SongKey);
            if (diskHit is { Lines.Count: > 0 })
            {
                FinalizeDoc(diskHit);
                diskHit.StatusMessage = BuildStatusBadge(diskHit);
                _memoryCache[playback.SongKey] = diskHit;
                return diskHit;
            }
        }

        // ==================== STEP 1: Zero-Latency Verified Local Apple Cache ====================
        var (instantAppleDoc, instantCatalogId) = _cache.TryFindVerifiedLocalMatchInstant(playback);
        LyricDocumentDto? primaryDoc = instantAppleDoc;

        if (primaryDoc is { Lines.Count: > 0 })
        {
            FinalizeDoc(primaryDoc);
            primaryDoc.StatusMessage = primaryDoc.HasTranslation
                ? BuildStatusBadge(primaryDoc)
                : "Apple 缓存（检索译文中…）";
            onProgressiveUpdate?.Invoke(primaryDoc);
        }

        if (!_configStore.Current.EnableOnlineComplement)
        {
            if (primaryDoc is not null)
            {
                primaryDoc.StatusMessage = BuildStatusBadge(primaryDoc);
                _memoryCache[playback.SongKey] = primaryDoc;
                SaveToDiskLyricsCache(playback.SongKey, primaryDoc);
                return primaryDoc;
            }
            return new LyricDocumentDto
            {
                SongKey = playback.SongKey,
                PrimarySource = "none",
                StatusMessage = "未命中本地缓存（在线检索已关闭）"
            };
        }

        // ==================== STEP 2: Launch ALL Sources Concurrently at t=0ms ====================
        string query = $"{playback.Title} {playback.Artist}".Trim();

        // Direct Official Apple Music API runs concurrently whenever user token is configured!
        var appleApiTask = primaryDoc is null && _appleApi.HasUserToken
            ? _appleApi.FetchOfficialLyricsAsync(playback, instantCatalogId, ct)
            : Task.FromResult<LyricDocumentDto?>(null);

        var appleVerifyTask = primaryDoc is null
            ? _cache.TryFindVerifiedMatchAsync(playback, ct)
            : Task.FromResult<(LyricDocumentDto? Doc, string? ResolvedCatalogId)>((primaryDoc, instantCatalogId));

        var ncmSearchTask = _online.SearchNetEaseAsync(query, playback.DurationMs, ct);
        var qqSearchTask = _online.SearchQQMusicAsync(query, playback.DurationMs, ct);
        var lrcLibTask = primaryDoc is null
            ? _online.SearchLrcLibAsync(playback.Title, playback.Artist, playback.DurationMs, ct)
            : Task.FromResult(new List<LyricSearchCandidate>());

        // Wait for fast NetEase + QQ search (~1s) while official Apple API & iTunes verify continue in parallel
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
        if (primaryDoc is null && appleApiTask.IsCompletedSuccessfully && appleApiTask.Result is { Lines.Count: > 0 } fastApiDoc)
        {
            primaryDoc = fastApiDoc;
        }

        LyricSearchCandidate? bestLrcLib = null;
        if (primaryDoc is null && ncmDoc is null && qqDoc is null)
        {
            var lrcList = await lrcLibTask;
            bestLrcLib = OnlineLyricsService.PickBestCandidate(lrcList, playback.Title, playback.Artist, playback.DurationMs);
        }

        if (primaryDoc is null || primaryDoc.Lines.Count == 0)
        {
            primaryDoc = ChooseBestFallbackPrimary(ncmDoc, qqDoc, bestLrcLib, playback.SongKey);
        }

        if (primaryDoc is { Lines.Count: > 0 })
        {
            if (ncmDoc is not null && primaryDoc.PrimarySource != "netease")
                MergeDocAuxOntoPrimary(primaryDoc, ncmDoc, "netease");
            if (qqDoc is not null && primaryDoc.PrimarySource != "qq")
                MergeDocAuxOntoPrimary(primaryDoc, qqDoc, "qq");

            FinalizeDoc(primaryDoc);
            primaryDoc.StatusMessage = BuildStatusBadge(primaryDoc);
            onProgressiveUpdate?.Invoke(primaryDoc);
        }

        // ==================== STEP 3: Silent Upgrade from Apple Official API / Apple Cache / AMLL TTML DB ====================
        LyricDocumentDto? officialApiDoc = null;
        if (_appleApi.HasUserToken && primaryDoc?.PrimarySource != "apple-api")
        {
            try
            {
                var finishedApi = await Task.WhenAny(appleApiTask, Task.Delay(2500, ct));
                if (finishedApi == appleApiTask && appleApiTask.IsCompletedSuccessfully)
                    officialApiDoc = appleApiTask.Result;
            }
            catch { }
        }

        if (officialApiDoc is { Lines.Count: > 0 })
        {
            primaryDoc = UpgradePrimaryPreservingAux(officialApiDoc, primaryDoc);
            FinalizeDoc(primaryDoc);
            primaryDoc.StatusMessage = BuildStatusBadge(primaryDoc);
            onProgressiveUpdate?.Invoke(primaryDoc);
        }

        LyricDocumentDto? verifiedAppleDoc = null;
        string? resolvedCatalogId = primaryDoc?.CatalogId ?? instantCatalogId;
        if (primaryDoc?.PrimarySource is not ("apple-api" or "apple-cache"))
        {
            try
            {
                var finished = await Task.WhenAny(appleVerifyTask, Task.Delay(2000, ct));
                if (finished == appleVerifyTask && appleVerifyTask.IsCompletedSuccessfully)
                {
                    (verifiedAppleDoc, resolvedCatalogId) = appleVerifyTask.Result;
                }
            }
            catch { }
        }

        if (verifiedAppleDoc is { Lines.Count: > 0 } && primaryDoc?.PrimarySource is not ("apple-api" or "apple-cache"))
        {
            primaryDoc = UpgradePrimaryPreservingAux(verifiedAppleDoc, primaryDoc);
            FinalizeDoc(primaryDoc);
            primaryDoc.StatusMessage = BuildStatusBadge(primaryDoc);
            onProgressiveUpdate?.Invoke(primaryDoc);
        }

        // Check AMLL TTML DB (by Apple catalog ID or NCM ID, bounded wait)
        var amAmllTask = !string.IsNullOrWhiteSpace(resolvedCatalogId)
            ? _online.FetchAmllTtmlAsync("am-lyrics", resolvedCatalogId, playback.SongKey, ct)
            : Task.FromResult<LyricDocumentDto?>(null);

        LyricDocumentDto? amllDoc = null;
        try
        {
            var both = Task.WhenAll(amAmllTask, ncmAmllTask);
            var done = await Task.WhenAny(both, Task.Delay(1600, ct));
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
            if (primaryDoc is null || primaryDoc.Lines.Count == 0)
            {
                primaryDoc = amllDoc;
            }
            else if (!primaryDoc.HasWordTiming && amllDoc.HasWordTiming)
            {
                primaryDoc = UpgradePrimaryPreservingAux(amllDoc, primaryDoc);
            }
            else if (!primaryDoc.HasTranslation && amllDoc.HasTranslation)
            {
                MergeDocAuxOntoPrimary(primaryDoc, amllDoc, "amll-db");
            }
        }

        if (primaryDoc is null || primaryDoc.Lines.Count == 0)
        {
            return new LyricDocumentDto
            {
                SongKey = playback.SongKey,
                PrimarySource = "none",
                StatusMessage = "暂未匹配到歌词，点击右下角搜索可手动匹配"
            };
        }

        FinalizeDoc(primaryDoc);
        primaryDoc.StatusMessage = BuildStatusBadge(primaryDoc);
        _memoryCache[playback.SongKey] = primaryDoc;
        SaveToDiskLyricsCache(playback.SongKey, primaryDoc);
        return primaryDoc;
    }

    public async Task<LyricDocumentDto?> TrySilentCacheUpgradeAsync(
        PlaybackSnapshot playback,
        LyricDocumentDto? currentDoc,
        CancellationToken ct)
    {
        if (!playback.HasSession || string.IsNullOrWhiteSpace(playback.Title)) return null;
        if (currentDoc is { PrimarySource: "apple-cache" or "apple-api", HasWordTiming: true }) return null;

        var (appleDoc, _) = await _cache.TryFindVerifiedMatchAsync(playback, ct);
        if (appleDoc is null || appleDoc.Lines.Count == 0) return null;

        var upgraded = UpgradePrimaryPreservingAux(appleDoc, currentDoc);
        FinalizeDoc(upgraded);
        upgraded.StatusMessage = BuildStatusBadge(upgraded);
        _memoryCache[playback.SongKey] = upgraded;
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

        if (!string.IsNullOrWhiteSpace(currentPlayback.SongKey))
        {
            _memoryCache[currentPlayback.SongKey] = result;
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
        if (ncmDoc is { Lines.Count: > 0 } && (ncmDoc.HasWordTiming || ncmDoc.HasTranslation || qqDoc is null))
            return ncmDoc;
        if (qqDoc is { Lines.Count: > 0 })
            return qqDoc;
        if (ncmDoc is { Lines.Count: > 0 })
            return ncmDoc;
        if (lrcLibCandidate?.ExtraPayload is not null)
            return _online.ParseLrcLibPayload(lrcLibCandidate.ExtraPayload, songKey);
        return null;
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
                return doc;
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
        }
        catch { }
    }

    private static string BuildStatusBadge(LyricDocumentDto doc)
    {
        string primaryName = doc.PrimarySource switch
        {
            "apple-api" => "Apple 官方",
            "apple-cache" => "Apple 缓存",
            "amll-db" => "AMLL TTML",
            "netease" => "网易云",
            "qq" => "QQ音乐",
            "lrclib" => "LRCLIB",
            _ => "无歌词"
        };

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
