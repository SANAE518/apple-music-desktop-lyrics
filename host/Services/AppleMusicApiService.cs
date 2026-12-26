using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AppleMusicLyrics.Models;

namespace AppleMusicLyrics.Services;

/// <summary>
/// v1.2 Direct Apple Music Official Lyrics API client (inspired by AM-Desktop-Lyrics):
///   - Automatically extracts Apple Music Web Developer Token (JWT) from music.apple.com frontend JS bundle.
///   - Stores user's optional media-user-token locally in %APPDATA%\AppleMusicLyrics\secrets.json (never exported/logged).
///   - Fetches official syllable-lyrics / lyrics TTML directly upon track change WITHOUT needing to click
///     Apple Music's lyrics button in the desktop client!
///   - Falls back cleanly and immediately when unconfigured or timed out.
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

    /// <summary>
    /// Attempts to fetch official Apple Music TTML directly via amp-api.music.apple.com.
    /// Returns null immediately if media-user-token is not configured or request times out (<= 4.5s).
    /// </summary>
    public async Task<LyricDocumentDto?> FetchOfficialLyricsAsync(
        PlaybackSnapshot playback,
        string? knownCatalogId,
        CancellationToken ct)
    {
        if (!HasUserToken || string.IsNullOrWhiteSpace(playback.Title))
            return null;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4.5));
            var token = timeoutCts.Token;

            string? devToken = await EnsureDeveloperTokenAsync(forceRefresh: false, token);
            if (string.IsNullOrWhiteSpace(devToken)) return null;

            string storefront = await EnsureStorefrontAsync(devToken, token);

            string? songId = knownCatalogId;
            if (string.IsNullOrWhiteSpace(songId))
            {
                songId = await SearchCatalogSongIdAsync(devToken, storefront, playback, token);
            }
            if (string.IsNullOrWhiteSpace(songId)) return null;

            // Try word-synced syllable-lyrics first, then standard line-synced lyrics
            var doc = await FetchSongLyricsEndpointAsync(devToken, storefront, songId, "syllable-lyrics", playback.SongKey, token)
                   ?? await FetchSongLyricsEndpointAsync(devToken, storefront, songId, "lyrics", playback.SongKey, token);

            return doc;
        }
        catch
        {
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
            // Developer token expired -> refresh once
            string? refreshed = await EnsureDeveloperTokenAsync(forceRefresh: true, ct);
            if (string.IsNullOrWhiteSpace(refreshed)) return null;
            using var retryReq = CreateAmpRequest(url, refreshed);
            using var retryResp = await _http.SendAsync(retryReq, ct);
            if (!retryResp.IsSuccessStatusCode) return null;
            return await ParseAmpLyricsResponseAsync(retryResp, songId, songKey, ct);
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

            // Fetch music.apple.com HTML to find main index JS bundle
            using var pageReq = new HttpRequestMessage(HttpMethod.Get, "https://music.apple.com/us/browse");
            using var pageResp = await _http.SendAsync(pageReq, ct);
            if (!pageResp.IsSuccessStatusCode) return _developerToken;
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
                    var jwtMatch = JwtRegex().Match(js);
                    if (jwtMatch.Success)
                    {
                        _developerToken = jwtMatch.Value;
                        _devTokenFetchedUtc = DateTimeOffset.UtcNow;
                        SaveCachedDevToken();
                        return _developerToken;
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

    [GeneratedRegex(@"eyJhbGciOiJFUzI1NiIsInR5cCI6IkpXVCIsImtpZCI6[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+")]
    private static partial Regex JwtRegex();
}
