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
    private string _storefront = "cn";
    private bool _storefrontResolved;

    // Anti-risk rate limiting: max 1 call per 6s, automatic 30-min backoff on 401/403/429
    private DateTimeOffset _lastApiCallUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _backoffUntilUtc = DateTimeOffset.MinValue;

    public bool HasUserToken => !string.IsNullOrWhiteSpace(_mediaUserToken);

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

    public void SetMediaUserToken(string? token)
    {
        _mediaUserToken = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
        _storefrontResolved = false;
        SaveSecrets();
    }

    public void ClearMediaUserToken()
    {
        _mediaUserToken = null;
        _storefrontResolved = false;
        try { if (File.Exists(_secretsPath)) File.Delete(_secretsPath); } catch { }
    }

    public async Task<LyricDocumentDto?> FetchOfficialLyricsAsync(
        PlaybackSnapshot playback,
        string? knownCatalogId,
        CancellationToken ct)
    {
        if (!HasUserToken || string.IsNullOrWhiteSpace(playback.Title))
            return null;

        // Anti-risk protection: respect cooldown & auth/rate-limit backoff so account is never flagged
        var now = DateTimeOffset.UtcNow;
        if (now < _backoffUntilUtc) return null;
        if ((now - _lastApiCallUtc).TotalSeconds < 6.0) return null;
        _lastApiCallUtc = now;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5.5));
            var token = timeoutCts.Token;

            string? devToken = await EnsureDeveloperTokenAsync(forceRefresh: false, token);
            if (string.IsNullOrWhiteSpace(devToken))
            {
                AppLogger.Log("AppleMusicApiService: failed to acquire developer token.");
                return null;
            }

            string storefront = await EnsureStorefrontAsync(devToken, token);

            string? songId = knownCatalogId;
            if (string.IsNullOrWhiteSpace(songId))
            {
                songId = await SearchCatalogSongIdAsync(devToken, storefront, playback, token);
            }
            if (string.IsNullOrWhiteSpace(songId)) return null;

            var doc = await FetchSongLyricsEndpointAsync(devToken, storefront, songId, "syllable-lyrics", playback.SongKey, token)
                   ?? await FetchSongLyricsEndpointAsync(devToken, storefront, songId, "lyrics", playback.SongKey, token);

            return doc;
        }
        catch (Exception ex)
        {
            AppLogger.Log($"AppleMusicApiService.FetchOfficialLyricsAsync warning: {ex.Message}");
            return null;
        }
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

    private async Task<string?> SearchCatalogSongIdAsync(
        string devToken,
        string storefront,
        PlaybackSnapshot playback,
        CancellationToken ct)
    {
        string term = Uri.EscapeDataString($"{playback.Title} {playback.Artist}".Trim());
        string url = $"https://amp-api.music.apple.com/v1/catalog/{storefront}/search?types=songs&limit=6&term={term}";
        using var req = CreateAmpRequest(url, devToken);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;

        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        using var doc = JsonDocument.Parse(bytes);
        if (!doc.RootElement.TryGetProperty("results", out var res)
            || !res.TryGetProperty("songs", out var songsObj)
            || !songsObj.TryGetProperty("data", out var dataArr)
            || dataArr.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var item in dataArr.EnumerateArray())
        {
            string id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(id) || !item.TryGetProperty("attributes", out var attr)) continue;

            var info = new AppleMusicCacheService.CatalogTrackInfo(
                id,
                attr.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                attr.TryGetProperty("artistName", out var a) ? a.GetString() ?? "" : "",
                attr.TryGetProperty("albumName", out var al) ? al.GetString() ?? "" : "",
                attr.TryGetProperty("durationInMillis", out var d) && d.TryGetDouble(out var dv) ? dv : 0
            );
            if (AppleMusicCacheService.IsTrackMatch(playback, info))
                return id;
        }
        return null;
    }

    private async Task<string> EnsureStorefrontAsync(string devToken, CancellationToken ct)
    {
        if (_storefrontResolved) return _storefront;
        try
        {
            using var req = CreateAmpRequest("https://amp-api.music.apple.com/v1/me/storefront", devToken);
            using var resp = await _http.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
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
                    _storefront = sf;
                    _storefrontResolved = true;
                }
            }
        }
        catch { }
        return _storefront;
    }

    private async Task<string?> EnsureDeveloperTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        if (!forceRefresh
            && !string.IsNullOrWhiteSpace(_developerToken)
            && (DateTimeOffset.UtcNow - _devTokenFetchedUtc).TotalHours < 20)
        {
            return _developerToken;
        }

        await _tokenLock.WaitAsync(ct);
        try
        {
            if (!forceRefresh
                && !string.IsNullOrWhiteSpace(_developerToken)
                && (DateTimeOffset.UtcNow - _devTokenFetchedUtc).TotalHours < 20)
            {
                return _developerToken;
            }

            string[] entryPages = ["https://music.apple.com/", "https://music.apple.com/cn/new", "https://music.apple.com/us/browse"];
            foreach (var entryUrl in entryPages)
            {
                try
                {
                    using var pageReq = new HttpRequestMessage(HttpMethod.Get, entryUrl);
                    using var pageResp = await _http.SendAsync(pageReq, ct);
                    if (!pageResp.IsSuccessStatusCode) continue;
                    string html = Encoding.UTF8.GetString(await pageResp.Content.ReadAsByteArrayAsync(ct));

                    var scriptMatches = AssetJsRegex().Matches(html);
                    foreach (Match m in scriptMatches)
                    {
                        string src = m.Groups[1].Value;
                        string jsUrl = src.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                            ? src
                            : "https://music.apple.com" + (src.StartsWith('/') ? src : "/" + src);
                        try
                        {
                            using var jsResp = await _http.GetAsync(jsUrl, ct);
                            if (!jsResp.IsSuccessStatusCode) continue;
                            string js = Encoding.UTF8.GetString(await jsResp.Content.ReadAsByteArrayAsync(ct));
                            string? bestJwt = PickAppleDeveloperJwt(js);
                            if (!string.IsNullOrWhiteSpace(bestJwt))
                            {
                                _developerToken = bestJwt;
                                _devTokenFetchedUtc = DateTimeOffset.UtcNow;
                                SaveCachedDevToken();
                                AppLogger.Log("AppleMusicApiService: extracted fresh Apple Developer JWT successfully.");
                                return _developerToken;
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }
        catch { }
        finally
        {
            _tokenLock.Release();
        }
        return _developerToken;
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
            var parts = token.Split('.');
            if (parts.Length != 3) continue;

            string? headerJson = DecodeBase64UrlToUtf8(parts[0]);
            string? payloadJson = DecodeBase64UrlToUtf8(parts[1]);
            if (headerJson is null || payloadJson is null) continue;

            if (!headerJson.Contains("ES256", StringComparison.OrdinalIgnoreCase)) continue;
            if (!payloadJson.Contains("apple.com", StringComparison.OrdinalIgnoreCase)
                && !payloadJson.Contains("AMPWebPlay", StringComparison.OrdinalIgnoreCase))
                continue;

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
        }
        catch { }
    }

    private void SaveSecrets()
    {
        try
        {
            var json = JsonSerializer.Serialize(new { mediaUserToken = _mediaUserToken ?? "" });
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
            if (doc.RootElement.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String)
                _developerToken = t.GetString();
            if (doc.RootElement.TryGetProperty("fetchedUtc", out var f) && f.TryGetDateTimeOffset(out var dt))
                _devTokenFetchedUtc = dt;
        }
        catch { }
    }

    private void SaveCachedDevToken()
    {
        try
        {
            var json = JsonSerializer.Serialize(new { token = _developerToken, fetchedUtc = _devTokenFetchedUtc });
            File.WriteAllText(_devTokenCachePath, json);
        }
        catch { }
    }

    [GeneratedRegex(@"src=""([^""]*assets/index[^""]*\.js)""", RegexOptions.IgnoreCase)]
    private static partial Regex AssetJsRegex();

    [GeneratedRegex(@"eyJ[A-Za-z0-9_\-]{10,}\.eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{20,}")]
    private static partial Regex GenericJwtRegex();
}
