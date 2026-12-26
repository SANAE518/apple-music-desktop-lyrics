using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AppleMusicLyrics.Models;

namespace AppleMusicLyrics.Services;

/// <summary>
/// v1.2 Direct Apple Music Official Lyrics API client:
///   - Automatically extracts Apple Music Web Developer Token (ES256 JWT) from music.apple.com JS bundle.
///   - Stores user's optional media-user-token locally in %APPDATA%\AppleMusicLyrics\secrets.json (never exported/logged).
///   - Fetches official syllable-lyrics / lyrics TTML directly upon track change without clicking
///     Apple Music's desktop lyrics panel.
/// </summary>
public sealed partial class AppleMusicApiService
{
    private readonly HttpClient _http;
    private readonly string _secretsPath;
    private readonly string _devTokenCachePath;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    private string? _mediaUserToken;
    private string? _developerToken;
    private DateTimeOffset _devTokenFetchedUtc = DateTimeOffset.MinValue;
    private string _storefront = string.Empty;
    private bool _storefrontResolved;

    // Gentle rate limiting: 30-min backoff on 403/429 so account is protected
    private DateTimeOffset _backoffUntilUtc = DateTimeOffset.MinValue;

    public bool HasUserToken => !string.IsNullOrWhiteSpace(_mediaUserToken);
    public string Storefront => _storefront;

    public AppleMusicApiService(HttpClient http)
    {
        _http = http;
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AppleMusicLyrics");
        Directory.CreateDirectory(dir);
        _secretsPath = Path.Combine(dir, "secrets.json");
        _devTokenCachePath = Path.Combine(dir, "dev-token.json");
        LoadSecrets();
        LoadCachedDevToken();
    }

    public void SetMediaUserToken(string? token, string? storefrontHint = null, string? capturedDeveloperToken = null)
    {
        _mediaUserToken = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
        _backoffUntilUtc = DateTimeOffset.MinValue;
        if (!string.IsNullOrWhiteSpace(storefrontHint))
        {
            _storefront = storefrontHint.Trim().ToLowerInvariant();
            _storefrontResolved = false;
        }
        else
        {
            _storefrontResolved = false;
        }
        if (!string.IsNullOrWhiteSpace(capturedDeveloperToken))
        {
            TryCacheCapturedDeveloperToken(capturedDeveloperToken);
        }
        SaveSecrets();
    }

    public bool TryCacheCapturedDeveloperToken(string? candidateJwt)
    {
        if (string.IsNullOrWhiteSpace(candidateJwt)) return false;
        string jwt = candidateJwt.Trim();
        if (jwt.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            jwt = jwt["Bearer ".Length..].Trim();

        if (!IsValidAppleDeveloperJwt(jwt, out _)) return false;

        _developerToken = jwt;
        _devTokenFetchedUtc = DateTimeOffset.UtcNow;
        SaveCachedDevToken();
        AppLogger.Log("AppleMusicApiService: cached developer JWT captured from built-in WebView2.");
        return true;
    }

    public void ClearMediaUserToken()
    {
        _mediaUserToken = null;
        _storefront = string.Empty;
        _storefrontResolved = false;
        _backoffUntilUtc = DateTimeOffset.MinValue;
        try { if (File.Exists(_secretsPath)) File.Delete(_secretsPath); } catch { }
    }

    /// <summary>
    /// v1.3: Verifies current media-user-token against /v1/me/storefront and persists the detected storefront.
    /// </summary>
    public async Task<(bool Valid, string Storefront, string Message)> VerifyTokenAndDetectStorefrontAsync(CancellationToken ct)
    {
        if (!HasUserToken)
            return (false, string.Empty, "尚未登录 Apple Music 账号");

        _backoffUntilUtc = DateTimeOffset.MinValue;
        try
        {
            string? devToken = await EnsureDeveloperTokenAsync(forceRefresh: false, ct);
            if (string.IsNullOrWhiteSpace(devToken))
                return (false, _storefront, "无法提取 Apple Music 开发者令牌，请检查网络连接");

            using var apiTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            apiTimeoutCts.CancelAfter(TimeSpan.FromSeconds(12));
            var token = apiTimeoutCts.Token;

            using var req = CreateAmpRequest("https://amp-api.music.apple.com/v1/me/storefront", devToken);
            using var resp = await _http.SendAsync(req, token);

            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                devToken = await EnsureDeveloperTokenAsync(forceRefresh: true, ct);
                if (!string.IsNullOrWhiteSpace(devToken))
                {
                    using var retryTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    retryTimeoutCts.CancelAfter(TimeSpan.FromSeconds(12));
                    using var retryReq = CreateAmpRequest("https://amp-api.music.apple.com/v1/me/storefront", devToken);
                    using var retryResp = await _http.SendAsync(retryReq, retryTimeoutCts.Token);
                    if (retryResp.IsSuccessStatusCode)
                    {
                        string sf2 = await ReadStorefrontIdAsync(retryResp, retryTimeoutCts.Token);
                        if (!string.IsNullOrWhiteSpace(sf2))
                        {
                            _storefront = sf2;
                            _storefrontResolved = true;
                            SaveSecrets();
                        }
                        return (true, _storefront, $"授权有效（商店区：{(_storefront.Length > 0 ? _storefront.ToUpperInvariant() : "默认")}）");
                    }
                }
                return (false, _storefront, "media-user-token 已过期或无效，请重新登录");
            }

            if (resp.IsSuccessStatusCode)
            {
                string sf = await ReadStorefrontIdAsync(resp, token);
                if (!string.IsNullOrWhiteSpace(sf))
                {
                    _storefront = sf;
                    _storefrontResolved = true;
                    SaveSecrets();
                }
                return (true, _storefront, $"授权有效（商店区：{(_storefront.Length > 0 ? _storefront.ToUpperInvariant() : "默认")}）");
            }

            return (false, _storefront, $"验证失败（HTTP {(int)resp.StatusCode}），请重新登录");
        }
        catch (Exception ex)
        {
            AppLogger.Log($"AppleMusicApiService.VerifyTokenAndDetectStorefrontAsync error: {ex.Message}");
            return (false, _storefront, $"网络验证异常：{ex.Message}");
        }
    }

    public async Task<LyricDocumentDto?> FetchOfficialLyricsAsync(
        PlaybackSnapshot playback,
        string? knownCatalogId,
        CancellationToken ct)
    {
        if (!HasUserToken || string.IsNullOrWhiteSpace(playback.Title))
            return null;

        if (DateTimeOffset.UtcNow < _backoffUntilUtc) return null;

        try
        {
            // Separate budget for developer token extraction (5.7MB HTML+JS on cold start) vs lyrics API calls
            string? devToken = await EnsureDeveloperTokenAsync(forceRefresh: false, ct);
            if (string.IsNullOrWhiteSpace(devToken))
            {
                AppLogger.Log("AppleMusicApiService: failed to acquire developer token.");
                return null;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(9));
            var token = timeoutCts.Token;

            string accountSf = await EnsureStorefrontAsync(devToken, token);

            // v1.3 Dynamic Storefront + Cross-Region Fallback: account storefront -> jp -> us -> cn -> hk
            var storefrontOrder = BuildStorefrontOrder(accountSf);

            if (!string.IsNullOrWhiteSpace(knownCatalogId))
            {
                var direct = await FetchLyricsWithDowngradeAsync(devToken, accountSf, knownCatalogId, playback.SongKey, token);
                if (direct is { Lines.Count: > 0 }) return direct;
            }

            foreach (var sf in storefrontOrder)
            {
                token.ThrowIfCancellationRequested();
                string? songId = await SearchCatalogSongIdMultiRoundAsync(devToken, sf, playback, token);
                if (string.IsNullOrWhiteSpace(songId)) continue;

                var doc = await FetchLyricsWithDowngradeAsync(devToken, sf, songId, playback.SongKey, token);
                if (doc is { Lines.Count: > 0 })
                {
                    AppLogger.Log($"AppleMusicApiService: hit official lyrics via sf={sf}, songId={songId}, wordTiming={doc.HasWordTiming}");
                    return doc;
                }
            }

            return null;
        }
        catch (Exception ex)
        {
            AppLogger.Log($"AppleMusicApiService.FetchOfficialLyricsAsync warning: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// v1.3: Tries /syllable-lyrics first; if 404 or empty TTML, immediately downgrades to /lyrics!
    /// </summary>
    private async Task<LyricDocumentDto?> FetchLyricsWithDowngradeAsync(
        string devToken,
        string storefront,
        string songId,
        string songKey,
        CancellationToken ct)
    {
        var syllable = await FetchSongLyricsEndpointAsync(devToken, storefront, songId, "syllable-lyrics", songKey, ct);
        if (syllable is { Lines.Count: > 0 }) return syllable;

        return await FetchSongLyricsEndpointAsync(devToken, storefront, songId, "lyrics", songKey, ct);
    }

    private static List<string> BuildStorefrontOrder(string accountStorefront)
    {
        var list = new List<string>();
        void Add(string s)
        {
            if (!string.IsNullOrWhiteSpace(s) && !list.Contains(s, StringComparer.OrdinalIgnoreCase))
                list.Add(s.ToLowerInvariant());
        }
        Add(accountStorefront);
        Add("jp");
        Add("us");
        Add("cn");
        Add("hk");
        return list;
    }

    private async Task<LyricDocumentDto?> FetchSongLyricsEndpointAsync(
        string devToken,
        string storefront,
        string songId,
        string endpoint,
        string songKey,
        CancellationToken ct)
    {
        string url = endpoint == "syllable-lyrics"
            ? $"https://amp-api.music.apple.com/v1/catalog/{storefront}/songs/{Uri.EscapeDataString(songId)}/syllable-lyrics?l=zh-Hans-CN&extend=ttmlLocalizations"
            : $"https://amp-api.music.apple.com/v1/catalog/{storefront}/songs/{Uri.EscapeDataString(songId)}/lyrics?l=zh-Hans-CN";

        using var req = CreateAmpRequest(url, devToken);
        using var resp = await _http.SendAsync(req, ct);

        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            string? refreshed = await EnsureDeveloperTokenAsync(forceRefresh: true, ct);
            if (string.IsNullOrWhiteSpace(refreshed))
            {
                _backoffUntilUtc = DateTimeOffset.UtcNow.AddMinutes(30);
                return null;
            }
            using var retryReq = CreateAmpRequest(url, refreshed);
            using var retryResp = await _http.SendAsync(retryReq, ct);
            if (retryResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                _backoffUntilUtc = DateTimeOffset.UtcNow.AddMinutes(30);
                AppLogger.Log($"AppleMusicApiService: backing off 30m after HTTP {(int)retryResp.StatusCode} to protect account.");
                return null;
            }
            if (!retryResp.IsSuccessStatusCode) return null;
            return await ParseAmpLyricsResponseAsync(retryResp, songId, songKey, ct);
        }

        if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            _backoffUntilUtc = DateTimeOffset.UtcNow.AddMinutes(30);
            AppLogger.Log($"AppleMusicApiService: backing off 30m after HTTP {(int)resp.StatusCode} to protect account.");
            return null;
        }

        if (!resp.IsSuccessStatusCode) return null;
        return await ParseAmpLyricsResponseAsync(resp, songId, songKey, ct);
    }

    private static async Task<LyricDocumentDto?> ParseAmpLyricsResponseAsync(
        HttpResponseMessage resp,
        string songId,
        string songKey,
        CancellationToken ct)
    {
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        using var jsonDoc = JsonDocument.Parse(bytes);
        if (!jsonDoc.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array
            || data.GetArrayLength() == 0)
            return null;

        var first = data[0];
        if (!first.TryGetProperty("attributes", out var attrs) || attrs.ValueKind != JsonValueKind.Object)
            return null;

        string? ttml = null;
        if (attrs.TryGetProperty("ttmlLocalizations", out var tl) && tl.ValueKind == JsonValueKind.String)
            ttml = tl.GetString();
        else if (attrs.TryGetProperty("ttml", out var tp) && tp.ValueKind == JsonValueKind.String)
            ttml = tp.GetString();

        if (string.IsNullOrWhiteSpace(ttml)) return null;

        var parsed = TtmlParser.Parse(ttml, "apple-api", songId);
        parsed.SongKey = songKey;
        return parsed.Lines.Count > 0 ? parsed : null;
    }

    /// <summary>
    /// v1.3 Multi-Round Cleaned Catalog Search + Composite Scoring (Title + Artist + ±3s Duration):
    ///   Round 1: raw "Title Artist"
    ///   Round 2 (if no high-score hit): stripped title (removes feat./brackets/- Single/- EP) + primary artist
    /// </summary>
    private async Task<string?> SearchCatalogSongIdMultiRoundAsync(
        string devToken,
        string storefront,
        PlaybackSnapshot playback,
        CancellationToken ct)
    {
        string rawQuery = $"{playback.Title} {playback.Artist}".Trim();
        var (id1, score1) = await SearchCatalogSingleRoundAsync(devToken, storefront, rawQuery, playback, ct);
        if (!string.IsNullOrWhiteSpace(id1) && score1 >= 70)
            return id1;

        string cleanTitle = CleanSongTitleForSearch(playback.Title);
        string primaryArtist = ExtractPrimaryArtist(playback.Artist);
        string cleanQuery = $"{cleanTitle} {primaryArtist}".Trim();

        if (!string.IsNullOrWhiteSpace(cleanQuery)
            && !string.Equals(cleanQuery, rawQuery, StringComparison.OrdinalIgnoreCase))
        {
            var (id2, score2) = await SearchCatalogSingleRoundAsync(devToken, storefront, cleanQuery, playback, ct);
            if (!string.IsNullOrWhiteSpace(id2) && score2 > score1 && score2 >= 55)
                return id2;
        }

        // Round 3: cleaned title only when artist string in SMTC has heavy multi-collaborator formatting
        if (!string.IsNullOrWhiteSpace(cleanTitle)
            && !string.Equals(cleanTitle, cleanQuery, StringComparison.OrdinalIgnoreCase)
            && score1 < 55)
        {
            var (id3, score3) = await SearchCatalogSingleRoundAsync(devToken, storefront, cleanTitle, playback, ct);
            if (!string.IsNullOrWhiteSpace(id3) && score3 >= 60)
                return id3;
        }

        return score1 >= 55 ? id1 : null;
    }

    private async Task<(string? SongId, double BestScore)> SearchCatalogSingleRoundAsync(
        string devToken,
        string storefront,
        string query,
        PlaybackSnapshot playback,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query)) return (null, 0);

        string term = Uri.EscapeDataString(query);
        string url = $"https://amp-api.music.apple.com/v1/catalog/{storefront}/search?types=songs&limit=8&term={term}";
        using var req = CreateAmpRequest(url, devToken);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return (null, 0);

        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        using var doc = JsonDocument.Parse(bytes);
        if (!doc.RootElement.TryGetProperty("results", out var res)
            || !res.TryGetProperty("songs", out var songsObj)
            || !songsObj.TryGetProperty("data", out var dataArr)
            || dataArr.ValueKind != JsonValueKind.Array)
            return (null, 0);

        string? bestId = null;
        double bestScore = 0;

        string targetTitleClean = NormalizeCompare(CleanSongTitleForSearch(playback.Title));
        string targetTitleRaw = NormalizeCompare(playback.Title);
        string targetArtistClean = NormalizeCompare(ExtractPrimaryArtist(playback.Artist));
        string targetArtistRaw = NormalizeCompare(playback.Artist);

        foreach (var item in dataArr.EnumerateArray())
        {
            string id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(id) || !item.TryGetProperty("attributes", out var attr)) continue;

            string name = attr.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            string artistName = attr.TryGetProperty("artistName", out var a) ? a.GetString() ?? "" : "";
            string albumName = attr.TryGetProperty("albumName", out var al) ? al.GetString() ?? "" : "";
            double durMs = attr.TryGetProperty("durationInMillis", out var d) && d.TryGetDouble(out var dv) ? dv : 0;

            var info = new AppleMusicCacheService.CatalogTrackInfo(id, name, artistName, albumName, durMs);
            double score = 0;

            if (AppleMusicCacheService.IsTrackMatch(playback, info))
                score += 65;

            string candTitleClean = NormalizeCompare(CleanSongTitleForSearch(name));
            string candTitleRaw = NormalizeCompare(name);
            string candArtistRaw = NormalizeCompare(artistName);

            if (!string.IsNullOrEmpty(targetTitleClean) && candTitleClean == targetTitleClean)
                score += 45;
            else if (!string.IsNullOrEmpty(targetTitleRaw) && (candTitleRaw.Contains(targetTitleRaw) || targetTitleRaw.Contains(candTitleRaw)))
                score += 30;
            else if (!string.IsNullOrEmpty(targetTitleClean) && (candTitleClean.Contains(targetTitleClean) || targetTitleClean.Contains(candTitleClean)))
                score += 26;

            if (!string.IsNullOrEmpty(targetArtistClean)
                && (candArtistRaw.Contains(targetArtistClean) || targetArtistRaw.Contains(candArtistRaw)))
                score += 25;

            if (playback.DurationMs > 5000 && durMs > 5000)
            {
                double diffMs = Math.Abs(playback.DurationMs - durMs);
                if (diffMs <= 3000) score += 25;
                else if (diffMs <= 6000) score += 10;
                else if (diffMs > 15000) score -= 35;
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestId = id;
            }
        }

        return (bestId, bestScore);
    }

    public static string CleanSongTitleForSearch(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        string s = title.Trim();
        s = FeatClauseRegex().Replace(s, " ");
        s = BracketedSuffixRegex().Replace(s, " ");
        s = DashReleaseSuffixRegex().Replace(s, " ");
        s = MultiSpaceRegex().Replace(s, " ").Trim();
        return string.IsNullOrWhiteSpace(s) ? title.Trim() : s;
    }

    private static string ExtractPrimaryArtist(string artist)
    {
        if (string.IsNullOrWhiteSpace(artist)) return string.Empty;
        var parts = ArtistSplitRegex().Split(artist.Trim());
        return parts.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p))?.Trim() ?? artist.Trim();
    }

    private static string NormalizeCompare(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        var sb = new StringBuilder(s.Length);
        foreach (char c in s.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c)) sb.Append(c);
        }
        return sb.ToString();
    }

    private async Task<string> EnsureStorefrontAsync(string devToken, CancellationToken ct)
    {
        if (_storefrontResolved && !string.IsNullOrWhiteSpace(_storefront)) return _storefront;
        try
        {
            using var req = CreateAmpRequest("https://amp-api.music.apple.com/v1/me/storefront", devToken);
            using var resp = await _http.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
            {
                string sf = await ReadStorefrontIdAsync(resp, ct);
                if (!string.IsNullOrWhiteSpace(sf))
                {
                    _storefront = sf;
                    _storefrontResolved = true;
                    SaveSecrets();
                }
            }
        }
        catch { }
        return string.IsNullOrWhiteSpace(_storefront) ? "cn" : _storefront;
    }

    private static async Task<string> ReadStorefrontIdAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        using var doc = JsonDocument.Parse(bytes);
        if (doc.RootElement.TryGetProperty("data", out var arr)
            && arr.ValueKind == JsonValueKind.Array
            && arr.GetArrayLength() > 0
            && arr[0].TryGetProperty("id", out var idEl)
            && idEl.GetString() is string sf
            && !string.IsNullOrWhiteSpace(sf))
        {
            return sf.Trim().ToLowerInvariant();
        }
        return string.Empty;
    }

    private bool IsCachedDeveloperTokenUsable()
    {
        if (string.IsNullOrWhiteSpace(_developerToken)) return false;
        if (!IsValidAppleDeveloperJwt(_developerToken, out var expUtc)) return false;
        if (expUtc.HasValue && expUtc.Value <= DateTimeOffset.UtcNow.AddHours(12)) return false;
        return (DateTimeOffset.UtcNow - _devTokenFetchedUtc).TotalDays < 7;
    }

    private async Task<string?> EnsureDeveloperTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        if (!forceRefresh && IsCachedDeveloperTokenUsable())
        {
            return _developerToken;
        }

        await _tokenLock.WaitAsync(ct);
        try
        {
            if (!forceRefresh && IsCachedDeveloperTokenUsable())
            {
                return _developerToken;
            }

            // music.apple.com HTML (~2.3MB) + index bundle (~3.4MB) can easily take 10-20s on slower links
            using var fetchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            fetchCts.CancelAfter(TimeSpan.FromSeconds(25));
            var fetchToken = fetchCts.Token;

            string[] entryPages = ["https://music.apple.com/us/browse", "https://music.apple.com/", "https://music.apple.com/cn/new"];
            foreach (var entryUrl in entryPages)
            {
                try
                {
                    using var pageReq = new HttpRequestMessage(HttpMethod.Get, entryUrl);
                    using var pageResp = await _http.SendAsync(pageReq, HttpCompletionOption.ResponseHeadersRead, fetchToken);
                    if (!pageResp.IsSuccessStatusCode)
                    {
                        AppLogger.Log($"AppleMusicApiService: entry {entryUrl} returned HTTP {(int)pageResp.StatusCode}");
                        continue;
                    }
                    string html = Encoding.UTF8.GetString(await pageResp.Content.ReadAsByteArrayAsync(fetchToken));

                    // Check inline JWT first (just in case Apple inlines meta/script token)
                    string? inlineJwt = PickAppleDeveloperJwt(html);
                    if (!string.IsNullOrWhiteSpace(inlineJwt))
                    {
                        _developerToken = inlineJwt;
                        _devTokenFetchedUtc = DateTimeOffset.UtcNow;
                        SaveCachedDevToken();
                        AppLogger.Log("AppleMusicApiService: extracted Apple Developer JWT inline from HTML.");
                        return _developerToken;
                    }

                    // Prefer assets/index*.js, then fallback to any /assets/*.js script tag
                    var jsCandidates = new List<string>();
                    foreach (Match m in AssetJsRegex().Matches(html))
                    {
                        string src = m.Groups[1].Value;
                        if (!jsCandidates.Contains(src, StringComparer.OrdinalIgnoreCase))
                            jsCandidates.Add(src);
                    }
                    foreach (Match m in AnyAssetJsRegex().Matches(html))
                    {
                        string src = m.Groups[1].Value;
                        if (!jsCandidates.Contains(src, StringComparer.OrdinalIgnoreCase))
                            jsCandidates.Add(src);
                    }

                    foreach (string src in jsCandidates.Take(6))
                    {
                        string jsUrl = src.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                            ? src
                            : "https://music.apple.com" + (src.StartsWith('/') ? src : "/" + src);
                        try
                        {
                            using var jsResp = await _http.GetAsync(jsUrl, HttpCompletionOption.ResponseHeadersRead, fetchToken);
                            if (!jsResp.IsSuccessStatusCode) continue;
                            string js = Encoding.UTF8.GetString(await jsResp.Content.ReadAsByteArrayAsync(fetchToken));
                            string? bestJwt = PickAppleDeveloperJwt(js);
                            if (!string.IsNullOrWhiteSpace(bestJwt))
                            {
                                _developerToken = bestJwt;
                                _devTokenFetchedUtc = DateTimeOffset.UtcNow;
                                SaveCachedDevToken();
                                AppLogger.Log($"AppleMusicApiService: extracted fresh Apple Developer JWT from {src}.");
                                return _developerToken;
                            }
                        }
                        catch (Exception jsEx)
                        {
                            AppLogger.Log($"AppleMusicApiService: fetch JS {src} failed: {jsEx.Message}");
                        }
                    }
                }
                catch (Exception pageEx)
                {
                    AppLogger.Log($"AppleMusicApiService: fetch entry {entryUrl} failed: {pageEx.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log($"AppleMusicApiService.EnsureDeveloperTokenAsync error: {ex.Message}");
        }
        finally
        {
            _tokenLock.Release();
        }
        return IsValidAppleDeveloperJwt(_developerToken, out _) ? _developerToken : null;
    }

    /// <summary>
    /// Validates whether a JWT string is a real, non-expired ES256 Apple Music Web Developer token.
    /// </summary>
    public static bool IsValidAppleDeveloperJwt(string? token, out DateTimeOffset? expUtc)
    {
        expUtc = null;
        if (string.IsNullOrWhiteSpace(token)) return false;
        var parts = token.Trim().Split('.');
        if (parts.Length != 3) return false;

        string? headerJson = DecodeBase64UrlToUtf8(parts[0]);
        string? payloadJson = DecodeBase64UrlToUtf8(parts[1]);
        if (headerJson is null || payloadJson is null) return false;

        if (!headerJson.Contains("ES256", StringComparison.OrdinalIgnoreCase)) return false;
        if (!payloadJson.Contains("apple.com", StringComparison.OrdinalIgnoreCase)
            && !payloadJson.Contains("AMPWebPlay", StringComparison.OrdinalIgnoreCase))
            return false;

        // Exclude third-party/analytics tokens that have origin="*.apple.com" only (return 401 on amp-api)
        if (payloadJson.Contains("\"origin\":\"*.apple.com\"", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            if (doc.RootElement.TryGetProperty("exp", out var expEl) && expEl.TryGetInt64(out long expSec))
            {
                expUtc = DateTimeOffset.FromUnixTimeSeconds(expSec);
                if (expUtc.Value <= DateTimeOffset.UtcNow.AddMinutes(5))
                    return false;
            }
        }
        catch { return false; }

        return true;
    }

    /// <summary>
    /// Matches ES256 Apple Developer JWTs regardless of JSON header key order ({"typ":"JWT","alg":"ES256",...}
    /// or {"alg":"ES256","typ":"JWT",...}), preferring the WebPlayKid token.
    /// </summary>
    private static string? PickAppleDeveloperJwt(string js)
    {
        string? fallback = null;
        foreach (Match m in GenericJwtRegex().Matches(js))
        {
            string token = m.Value;
            if (!IsValidAppleDeveloperJwt(token, out _)) continue;

            var parts = token.Split('.');
            string? headerJson = DecodeBase64UrlToUtf8(parts[0]);
            string? payloadJson = DecodeBase64UrlToUtf8(parts[1]);
            if (headerJson is null || payloadJson is null) continue;

            if (headerJson.Contains("WebPlayKid", StringComparison.OrdinalIgnoreCase)
                || payloadJson.Contains("AMPWebPlay", StringComparison.OrdinalIgnoreCase))
            {
                return token;
            }
            fallback ??= token;
        }
        return fallback;
    }

    private static string? DecodeBase64UrlToUtf8(string b64Url)
    {
        try
        {
            string s = b64Url.Replace('-', '+').Replace('_', '/');
            int pad = (4 - (s.Length % 4)) % 4;
            if (pad > 0) s += new string('=', pad);
            return Encoding.UTF8.GetString(Convert.FromBase64String(s));
        }
        catch { return null; }
    }

    private HttpRequestMessage CreateAmpRequest(string url, string devToken)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {devToken}");
        if (!string.IsNullOrWhiteSpace(_mediaUserToken))
            req.Headers.TryAddWithoutValidation("Media-User-Token", _mediaUserToken);
        req.Headers.TryAddWithoutValidation("Origin", "https://music.apple.com");
        req.Headers.Referrer = new Uri("https://music.apple.com/");
        return req;
    }

    private void LoadSecrets()
    {
        try
        {
            if (!File.Exists(_secretsPath)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(_secretsPath));
            if (doc.RootElement.TryGetProperty("mediaUserToken", out var t) && t.ValueKind == JsonValueKind.String)
                _mediaUserToken = t.GetString();
            if (doc.RootElement.TryGetProperty("storefront", out var sf) && sf.ValueKind == JsonValueKind.String)
            {
                var s = sf.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    _storefront = s.Trim().ToLowerInvariant();
                    _storefrontResolved = true;
                }
            }
        }
        catch { }
    }

    private void SaveSecrets()
    {
        try
        {
            var json = JsonSerializer.Serialize(new
            {
                mediaUserToken = _mediaUserToken ?? "",
                storefront = _storefront ?? ""
            });
            var tmp = _secretsPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _secretsPath, overwrite: true);
        }
        catch { }
    }

    private void LoadCachedDevToken()
    {
        try
        {
            if (!File.Exists(_devTokenCachePath)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(_devTokenCachePath));
            string? cached = doc.RootElement.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString()
                : null;
            if (IsValidAppleDeveloperJwt(cached, out _))
            {
                _developerToken = cached;
                if (doc.RootElement.TryGetProperty("fetchedUtc", out var f) && f.TryGetDateTimeOffset(out var dt))
                    _devTokenFetchedUtc = dt;
            }
        }
        catch { }
    }

    private void SaveCachedDevToken()
    {
        try
        {
            var json = JsonSerializer.Serialize(new { token = _developerToken, fetchedUtc = _devTokenFetchedUtc });
            var tmp = _devTokenCachePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _devTokenCachePath, overwrite: true);
        }
        catch { }
    }

    [GeneratedRegex(@"(?:src|href)=[""']([^""']*assets/index[^""']*\.js)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex AssetJsRegex();

    [GeneratedRegex(@"(?:src|href)=[""']([^""']*assets/[^""']+\.js)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex AnyAssetJsRegex();

    [GeneratedRegex(@"eyJ[A-Za-z0-9_\-]{10,}\.eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{20,}")]
    private static partial Regex GenericJwtRegex();

    [GeneratedRegex(@"[\(\[\（【]\s*(?:feat\.?|ft\.?|featuring)[^\)\]\）】]*[\)\]\）】]|\b(?:feat\.?|ft\.?|featuring)\s+[^-\(\[\（【]+", RegexOptions.IgnoreCase)]
    private static partial Regex FeatClauseRegex();

    [GeneratedRegex(@"[\(\[\（【][^\)\]\）】]{1,40}[\)\]\）】]")]
    private static partial Regex BracketedSuffixRegex();

    [GeneratedRegex(@"\s*[-–—]\s*(?:single|ep|remastered.*|deluxe.*|live.*|acoustic.*|instrumental.*|tv size.*|game ver\.?.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex DashReleaseSuffixRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpaceRegex();

    [GeneratedRegex(@"\s*(?:&|,|/|、|feat\.?|ft\.?)\s*", RegexOptions.IgnoreCase)]
    private static partial Regex ArtistSplitRegex();
}
