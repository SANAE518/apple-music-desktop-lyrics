using System.Collections.Concurrent;
using System.Text.Json;
using AppleMusicLyrics.Models;

namespace AppleMusicLyrics.Services;

/// <summary>
/// Local Apple Music INetCache extractor with strict track verification, FileSystemWatcher
/// silent hot-upgrades, and strict keyword filtering during manual search (v1.2).
/// </summary>
public sealed class AppleMusicCacheService : IDisposable
{
    private const int MaxMetadataEntries = 500;
    private const int TrimTargetEntries = 400;

    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, CatalogTrackInfo> _catalogInfoCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _songKeyToCatalogId = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _diskCachePath;
    private readonly List<FileSystemWatcher> _watchers = new();
    private System.Threading.Timer? _watchDebounce;
    private Action? _onCacheChanged;
    private volatile bool _disposed;

    public sealed record CachedLyricsEntry(
        string CatalogId,
        string FilePath,
        DateTime LastWriteUtc,
        string TtmlXml,
        bool IsSyllable
    );

    public sealed record CatalogTrackInfo(
        string CatalogId,
        string Title,
        string Artist,
        string Album,
        double DurationMs
    );

    public AppleMusicCacheService(HttpClient http)
    {
        _http = http;
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AppleMusicLyrics");
        Directory.CreateDirectory(dir);
        _diskCachePath = Path.Combine(dir, "catalog-cache.json");
        LoadDiskCache();
    }

    public long GetAppCacheBytes()
    {
        try
        {
            return File.Exists(_diskCachePath) ? new FileInfo(_diskCachePath).Length : 0;
        }
        catch { return 0; }
    }

    public void ClearAppCache()
    {
        _catalogInfoCache.Clear();
        _songKeyToCatalogId.Clear();
        try
        {
            if (File.Exists(_diskCachePath)) File.Delete(_diskCachePath);
        }
        catch { }
    }

    public void StartWatchingCache(Action onCacheUpdated)
    {
        if (_disposed) return;
        _onCacheChanged = onCacheUpdated;
        StopWatchingCache();

        foreach (var root in FindInetCacheRoots())
        {
            try
            {
                var fsw = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    Filter = "*.json",
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime
                };
                fsw.Created += OnWatcherEvent;
                fsw.Changed += OnWatcherEvent;
                fsw.Renamed += OnWatcherEvent;
                fsw.EnableRaisingEvents = true;
                _watchers.Add(fsw);
            }
            catch { }
        }
    }

    private void OnWatcherEvent(object sender, FileSystemEventArgs e)
    {
        if (_disposed) return;
        var name = Path.GetFileName(e.FullPath);
        if (!name.Contains("lyric", StringComparison.OrdinalIgnoreCase)
            && !name.Contains("ttml", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            _watchDebounce?.Dispose();
            _watchDebounce = new System.Threading.Timer(_ =>
            {
                if (_disposed) return;
                try { _onCacheChanged?.Invoke(); } catch { }
            }, null, 650, Timeout.Infinite);
        }
        catch { }
    }

    private void StopWatchingCache()
    {
        foreach (var w in _watchers)
        {
            try { w.EnableRaisingEvents = false; w.Dispose(); } catch { }
        }
        _watchers.Clear();
    }

    public List<string> FindInetCacheRoots()
    {
        var roots = new List<string>();
        try
        {
            var packagesDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Packages"
            );
            if (!Directory.Exists(packagesDir)) return roots;

            foreach (var pkg in Directory.EnumerateDirectories(packagesDir, "AppleInc.AppleMusicWin*"))
            {
                var inet = Path.Combine(pkg, "AC", "INetCache");
                if (Directory.Exists(inet))
                    roots.Add(inet);
            }
        }
        catch { }
        return roots;
    }

    public List<CachedLyricsEntry> ScanAllCachedLyrics()
    {
        var entries = new Dictionary<string, CachedLyricsEntry>(StringComparer.OrdinalIgnoreCase);
        var roots = FindInetCacheRoots();

        foreach (var root in roots)
        {
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                bool looksLikeLyrics = name.Contains("syllable-lyrics", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("ttml", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("lyrics", StringComparison.OrdinalIgnoreCase);
                if (!looksLikeLyrics) continue;

                try
                {
                    var info = new FileInfo(file);
                    if (info.Length < 100 || info.Length > 2 * 1024 * 1024) continue;

                    using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var doc = JsonDocument.Parse(fs);
                    if (!doc.RootElement.TryGetProperty("data", out var dataArr)
                        || dataArr.ValueKind != JsonValueKind.Array
                        || dataArr.GetArrayLength() == 0)
                        continue;

                    var first = dataArr[0];
                    string? id = first.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                        ? idEl.GetString()
                        : null;
                    if (!first.TryGetProperty("attributes", out var attrs) || attrs.ValueKind != JsonValueKind.Object)
                        continue;

                    string? ttml = null;
                    if (attrs.TryGetProperty("ttmlLocalizations", out var ttmlLoc) && ttmlLoc.ValueKind == JsonValueKind.String)
                        ttml = ttmlLoc.GetString();
                    else if (attrs.TryGetProperty("ttml", out var ttmlPlain) && ttmlPlain.ValueKind == JsonValueKind.String)
                        ttml = ttmlPlain.GetString();

                    if (string.IsNullOrWhiteSpace(ttml)) continue;

                    if (string.IsNullOrWhiteSpace(id)
                        && attrs.TryGetProperty("playParams", out var pp)
                        && pp.ValueKind == JsonValueKind.Object
                        && pp.TryGetProperty("catalogId", out var cid)
                        && cid.ValueKind == JsonValueKind.String)
                    {
                        id = cid.GetString();
                    }
                    id ??= Path.GetFileNameWithoutExtension(file);

                    bool isSyllable = name.Contains("syllable", StringComparison.OrdinalIgnoreCase)
                        || ttml.Contains("itunes:timing=\"Word\"", StringComparison.OrdinalIgnoreCase);

                    var entry = new CachedLyricsEntry(id, file, info.LastWriteTimeUtc, ttml, isSyllable);

                    if (!entries.TryGetValue(id, out var existing)
                        || (entry.IsSyllable && !existing.IsSyllable)
                        || (entry.IsSyllable == existing.IsSyllable && entry.TtmlXml.Length > existing.TtmlXml.Length)
                        || (entry.TtmlXml.Length == existing.TtmlXml.Length && entry.LastWriteUtc > existing.LastWriteUtc))
                    {
                        entries[id] = entry;
                    }
                }
                catch { }
            }
        }

        return entries.Values.OrderByDescending(e => e.LastWriteUtc).ToList();
    }

    private void HarvestLocalCatalogMetadata()
    {
        foreach (var root in FindInetCacheRoots())
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories); }
            catch { continue; }

            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                if (name.Contains("lyric", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("profile", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Length < 500 || fi.Length > 3 * 1024 * 1024) continue;
                    using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var doc = JsonDocument.Parse(fs);

                    if (doc.RootElement.TryGetProperty("resources", out var res)
                        && res.ValueKind == JsonValueKind.Object
                        && res.TryGetProperty("songs", out var songs)
                        && songs.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in songs.EnumerateObject())
                        {
                            if (prop.Value.ValueKind != JsonValueKind.Object
                                || !prop.Value.TryGetProperty("attributes", out var attr)
                                || attr.ValueKind != JsonValueKind.Object)
                                continue;
                            string title = attr.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
                            string artist = attr.TryGetProperty("artistName", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() ?? "" : "";
                            string album = attr.TryGetProperty("albumName", out var al) && al.ValueKind == JsonValueKind.String ? al.GetString() ?? "" : "";
                            double dur = attr.TryGetProperty("durationInMillis", out var d) && d.TryGetDouble(out var dv) ? dv : 0;
                            if (!string.IsNullOrWhiteSpace(title))
                                _catalogInfoCache[prop.Name] = new CatalogTrackInfo(prop.Name, title, artist, album, dur);
                        }
                    }
                }
                catch { }
            }
        }
        TrimMemoryMetadataCaches();
    }

    private void TrimMemoryMetadataCaches()
    {
        if (_catalogInfoCache.Count > MaxMetadataEntries)
        {
            int removeCount = _catalogInfoCache.Count - TrimTargetEntries;
            foreach (var key in _catalogInfoCache.Keys.Take(removeCount).ToList())
            {
                _catalogInfoCache.TryRemove(key, out _);
            }
        }
        if (_songKeyToCatalogId.Count > MaxMetadataEntries)
        {
            int removeCount = _songKeyToCatalogId.Count - TrimTargetEntries;
            foreach (var key in _songKeyToCatalogId.Keys.Take(removeCount).ToList())
            {
                _songKeyToCatalogId.TryRemove(key, out _);
            }
        }
    }

    public (LyricDocumentDto? Doc, string? CatalogId) TryFindVerifiedLocalMatchInstant(PlaybackSnapshot playback)
    {
        var entries = ScanAllCachedLyrics();
        if (entries.Count == 0) return (null, null);

        if (_songKeyToCatalogId.TryGetValue(playback.SongKey, out var knownId))
        {
            var hit = entries.FirstOrDefault(e => e.CatalogId.Equals(knownId, StringComparison.OrdinalIgnoreCase));
            if (hit is not null)
            {
                var doc = TtmlParser.Parse(hit.TtmlXml, "apple-cache", hit.CatalogId);
                doc.SongKey = playback.SongKey;
                return (doc, hit.CatalogId);
            }
        }

        HarvestLocalCatalogMetadata();
        foreach (var entry in entries)
        {
            if (_catalogInfoCache.TryGetValue(entry.CatalogId, out var info) && IsTrackMatch(playback, info))
            {
                _songKeyToCatalogId[playback.SongKey] = entry.CatalogId;
                SaveDiskCache();
                var doc = TtmlParser.Parse(entry.TtmlXml, "apple-cache", entry.CatalogId);
                doc.SongKey = playback.SongKey;
                return (doc, entry.CatalogId);
            }
        }

        return (null, null);
    }

    public async Task<(LyricDocumentDto? Doc, string? ResolvedCatalogId)> TryFindVerifiedMatchAsync(
        PlaybackSnapshot playback,
        CancellationToken ct)
    {
        var instant = TryFindVerifiedLocalMatchInstant(playback);
        if (instant.Doc is not null) return instant;

        var entries = ScanAllCachedLyrics();

        var unverifiedIds = entries
            .Select(e => e.CatalogId)
            .Where(id => long.TryParse(id, out _) && !_catalogInfoCache.ContainsKey(id))
            .Distinct()
            .Take(10)
            .ToList();

        var lookupTask = unverifiedIds.Count > 0 ? LookupCatalogIdsAsync(unverifiedIds, ct) : Task.CompletedTask;
        var searchTask = ResolveCatalogIdViaItunesSearchAsync(playback, ct);
        await Task.WhenAll(lookupTask, searchTask);

        foreach (var entry in entries)
        {
            if (_catalogInfoCache.TryGetValue(entry.CatalogId, out var info) && IsTrackMatch(playback, info))
            {
                _songKeyToCatalogId[playback.SongKey] = entry.CatalogId;
                SaveDiskCache();
                var doc = TtmlParser.Parse(entry.TtmlXml, "apple-cache", entry.CatalogId);
                doc.SongKey = playback.SongKey;
                return (doc, entry.CatalogId);
            }
        }

        var searchedId = searchTask.Result;
        if (!string.IsNullOrWhiteSpace(searchedId))
        {
            var hit = entries.FirstOrDefault(e => e.CatalogId.Equals(searchedId, StringComparison.OrdinalIgnoreCase));
            if (hit is not null)
            {
                _songKeyToCatalogId[playback.SongKey] = hit.CatalogId;
                SaveDiskCache();
                var doc = TtmlParser.Parse(hit.TtmlXml, "apple-cache", hit.CatalogId);
                doc.SongKey = playback.SongKey;
                return (doc, hit.CatalogId);
            }
        }

        return (null, searchedId);
    }

    /// <summary>
    /// v1.2 Fix (Section 2.2.1 Fig 5):
    /// Strictly filter local Apple cache entries to ONLY tracks genuinely matching the search keyword/artist.
    /// Never dump unrelated historical cache entries into search results!
    /// </summary>
    public async Task<List<LyricSearchCandidate>> GetCachedCandidatesAsync(string keyword, string artist, CancellationToken ct)
    {
        var result = new List<LyricSearchCandidate>();
        string cleanKw = CleanTitle(keyword);
        string cleanAr = CleanTitle(artist);
        if (string.IsNullOrWhiteSpace(cleanKw) && string.IsNullOrWhiteSpace(cleanAr))
            return result;

        var entries = ScanAllCachedLyrics();
        if (entries.Count == 0) return result;
        HarvestLocalCatalogMetadata();

        var missingIds = entries
            .Select(e => e.CatalogId)
            .Where(id => long.TryParse(id, out _) && !_catalogInfoCache.ContainsKey(id))
            .Distinct()
            .Take(8)
            .ToList();
        if (missingIds.Count > 0)
        {
            await LookupCatalogIdsAsync(missingIds, ct);
        }

        foreach (var e in entries)
        {
            if (!_catalogInfoCache.TryGetValue(e.CatalogId, out var meta))
                continue; // Do not show unverified/unknown catalog IDs for unrelated keyword searches

            if (!MatchesManualQuery(meta.Title, meta.Artist, cleanKw, cleanAr))
                continue;

            var parsed = TtmlParser.Parse(e.TtmlXml, "apple-cache", e.CatalogId);
            result.Add(new LyricSearchCandidate
            {
                Source = "apple-cache",
                Id = e.CatalogId,
                Title = meta.Title,
                Artist = meta.Artist,
                Album = meta.Album,
                DurationMs = meta.DurationMs > 0 ? meta.DurationMs : (parsed.Lines.Count > 0 ? parsed.Lines[^1].EndTime : 0),
                HasWordTiming = parsed.HasWordTiming,
                HasTranslation = parsed.HasTranslation,
                HasRomaji = parsed.HasRomaji,
                Preview = parsed.Lines.FirstOrDefault()?.Original,
                ExtraPayload = e.FilePath
            });
        }
        return result;
    }

    private static bool MatchesManualQuery(string candTitle, string candArtist, string cleanKw, string cleanAr)
    {
        string ct = CleanTitle(candTitle);
        string ca = CleanTitle(candArtist);
        if (string.IsNullOrEmpty(ct)) return false;

        bool titleMatch = string.IsNullOrEmpty(cleanKw)
            || ct.Contains(cleanKw, StringComparison.OrdinalIgnoreCase)
            || cleanKw.Contains(ct, StringComparison.OrdinalIgnoreCase);

        if (!titleMatch)
        {
            // Also check core title before parenthetical suffixes like "(feat. ...)"
            string kwBase = CleanTitle(StripParens(cleanKw));
            if (kwBase.Length >= 2 && (ct.Contains(kwBase, StringComparison.OrdinalIgnoreCase) || kwBase.Contains(ct, StringComparison.OrdinalIgnoreCase)))
                titleMatch = true;
        }

        if (!titleMatch) return false;

        if (!string.IsNullOrEmpty(cleanAr) && !string.IsNullOrEmpty(ca))
        {
            bool artistMatch = ca.Contains(cleanAr, StringComparison.OrdinalIgnoreCase)
                || cleanAr.Contains(ca, StringComparison.OrdinalIgnoreCase);
            if (!artistMatch) return false;
        }

        return true;
    }

    private static string StripParens(string s)
    {
        int idx = s.IndexOfAny(['(', '（', '[', '【']);
        return idx > 0 ? s[..idx] : s;
    }

    public LyricDocumentDto? LoadFromCacheFile(string filePath, string catalogId, string songKey)
    {
        try
        {
            if (!File.Exists(filePath)) return null;
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var doc = JsonDocument.Parse(fs);
            if (!doc.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array
                || data.GetArrayLength() == 0
                || !data[0].TryGetProperty("attributes", out var attrs)
                || attrs.ValueKind != JsonValueKind.Object)
                return null;

            string? ttml = attrs.TryGetProperty("ttmlLocalizations", out var tl) && tl.ValueKind == JsonValueKind.String ? tl.GetString()
                : attrs.TryGetProperty("ttml", out var tp) && tp.ValueKind == JsonValueKind.String ? tp.GetString() : null;
            if (string.IsNullOrWhiteSpace(ttml)) return null;
            var parsed = TtmlParser.Parse(ttml, "apple-cache", catalogId);
            parsed.SongKey = songKey;
            return parsed;
        }
        catch
        {
            return null;
        }
    }

    private async Task LookupCatalogIdsAsync(List<string> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return;
        var idParam = string.Join(",", ids);

        var tasks = new[] { "cn", "jp", "us" }.Select(async country =>
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(3.5));
                var url = $"https://itunes.apple.com/lookup?id={idParam}&country={country}&entity=song";
                using var resp = await _http.GetAsync(url, timeoutCts.Token);
                if (!resp.IsSuccessStatusCode) return;
                var bytes = await resp.Content.ReadAsByteArrayAsync(timeoutCts.Token);
                using var doc = JsonDocument.Parse(bytes);
                if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                    return;

                foreach (var item in results.EnumerateArray())
                {
                    if (!item.TryGetProperty("trackId", out var tidEl)) continue;
                    string cid = tidEl.GetRawText().Trim('"');
                    string title = item.TryGetProperty("trackName", out var tn) && tn.ValueKind == JsonValueKind.String ? tn.GetString() ?? "" : "";
                    string artist = item.TryGetProperty("artistName", out var an) && an.ValueKind == JsonValueKind.String ? an.GetString() ?? "" : "";
                    string album = item.TryGetProperty("collectionName", out var cn) && cn.ValueKind == JsonValueKind.String ? cn.GetString() ?? "" : "";
                    double dur = item.TryGetProperty("trackTimeMillis", out var tm) && tm.TryGetDouble(out var dv) ? dv : 0;
                    if (!string.IsNullOrWhiteSpace(title))
                        _catalogInfoCache.TryAdd(cid, new CatalogTrackInfo(cid, title, artist, album, dur));
                }
            }
            catch { }
        });

        await Task.WhenAll(tasks);
        TrimMemoryMetadataCaches();
        SaveDiskCache();
    }

    public async Task<string?> ResolveCatalogIdViaItunesSearchAsync(PlaybackSnapshot playback, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(playback.Title)) return null;
        if (_songKeyToCatalogId.TryGetValue(playback.SongKey, out var cached)) return cached;

        var term = Uri.EscapeDataString($"{playback.Title} {playback.Artist}".Trim());
        string? foundId = null;

        var tasks = new[] { "cn", "jp", "us" }.Select(async country =>
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(3.5));
                var url = $"https://itunes.apple.com/search?term={term}&entity=song&limit=6&country={country}";
                using var resp = await _http.GetAsync(url, timeoutCts.Token);
                if (!resp.IsSuccessStatusCode) return;
                var bytes = await resp.Content.ReadAsByteArrayAsync(timeoutCts.Token);
                using var doc = JsonDocument.Parse(bytes);
                if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                    return;

                foreach (var item in results.EnumerateArray())
                {
                    if (!item.TryGetProperty("trackId", out var tidEl)) continue;
                    string cid = tidEl.GetRawText().Trim('"');
                    var info = new CatalogTrackInfo(
                        cid,
                        item.TryGetProperty("trackName", out var tn) && tn.ValueKind == JsonValueKind.String ? tn.GetString() ?? "" : "",
                        item.TryGetProperty("artistName", out var an) && an.ValueKind == JsonValueKind.String ? an.GetString() ?? "" : "",
                        item.TryGetProperty("collectionName", out var cn) && cn.ValueKind == JsonValueKind.String ? cn.GetString() ?? "" : "",
                        item.TryGetProperty("trackTimeMillis", out var tm) && tm.TryGetDouble(out var dv) ? dv : 0
                    );
                    _catalogInfoCache.TryAdd(cid, info);
                    if (IsTrackMatch(playback, info))
                    {
                        _songKeyToCatalogId[playback.SongKey] = cid;
                        Interlocked.CompareExchange(ref foundId, cid, null);
                        return;
                    }
                }
            }
            catch { }
        });

        await Task.WhenAll(tasks);
        TrimMemoryMetadataCaches();
        if (foundId is not null) SaveDiskCache();
        return foundId;
    }

    private void LoadDiskCache()
    {
        try
        {
            if (!File.Exists(_diskCachePath)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(_diskCachePath));
            if (doc.RootElement.TryGetProperty("songMap", out var sm) && sm.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in sm.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is string v)
                        _songKeyToCatalogId[p.Name] = v;
            }
            if (doc.RootElement.TryGetProperty("tracks", out var tr) && tr.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in tr.EnumerateObject())
                {
                    var info = JsonSerializer.Deserialize<CatalogTrackInfo>(p.Value.GetRawText());
                    if (info is not null) _catalogInfoCache[p.Name] = info;
                }
            }
            TrimMemoryMetadataCaches();
        }
        catch { }
    }

    private void SaveDiskCache()
    {
        try
        {
            var payload = new
            {
                songMap = _songKeyToCatalogId.Take(300).ToDictionary(k => k.Key, v => v.Value),
                tracks = _catalogInfoCache.Take(500).ToDictionary(k => k.Key, v => v.Value)
            };
            var tmp = _diskCachePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(payload));
            File.Move(tmp, _diskCachePath, overwrite: true);
        }
        catch { }
    }

    public static bool IsTrackMatch(PlaybackSnapshot playback, CatalogTrackInfo info)
    {
        if (playback.DurationMs > 0 && info.DurationMs > 0)
        {
            if (Math.Abs(playback.DurationMs - info.DurationMs) > 4000)
                return false;
        }

        string pTitle = CleanTitle(playback.Title);
        string iTitle = CleanTitle(info.Title);
        if (string.IsNullOrEmpty(pTitle) || string.IsNullOrEmpty(iTitle)) return false;

        bool titleOk = pTitle == iTitle || pTitle.Contains(iTitle) || iTitle.Contains(pTitle);
        if (!titleOk) return false;

        if (string.IsNullOrWhiteSpace(playback.Artist) || string.IsNullOrWhiteSpace(info.Artist))
            return true;

        string pArtist = CleanTitle(playback.Artist);
        string iArtist = CleanTitle(info.Artist);
        return pArtist == iArtist || pArtist.Contains(iArtist) || iArtist.Contains(pArtist);
    }

    public static string CleanTitle(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        var chars = s.ToLowerInvariant().Where(c => char.IsLetterOrDigit(c));
        return new string(chars.ToArray());
    }

    public void Dispose()
    {
        _disposed = true;
        try { _watchDebounce?.Dispose(); } catch { }
        StopWatchingCache();
    }
}
