using System.Text;
using System.Text.Json;
using AppleMusicLyrics.Models;

namespace AppleMusicLyrics.Services;

/// <summary>
/// Tier 2 (AMLL TTML DB) & Tier 3 (NetEase Cloud Music / QQ Music / LRCLIB) online lyrics fetcher.
/// v1.2 hardened with strict per-request timeouts (5–6s) and safe JSON parsing throughout.
/// </summary>
public sealed class OnlineLyricsService
{
    private readonly HttpClient _http;

    public OnlineLyricsService(HttpClient http)
    {
        _http = http;
    }

    // ==================== TIER 2: AMLL TTML DB ====================

    public async Task<LyricDocumentDto?> FetchAmllTtmlAsync(string platformFolder, string musicId, string songKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(musicId)) return null;

        string[] urls =
        [
            $"https://cdn.jsdelivr.net/gh/amll-dev/amll-ttml-db@main/{platformFolder}/{musicId}.ttml",
            $"https://raw.githubusercontent.com/amll-dev/amll-ttml-db/refs/heads/main/{platformFolder}/{musicId}.ttml"
        ];

        foreach (var url in urls)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(3.5));
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                using var resp = await _http.SendAsync(req, timeoutCts.Token);
                if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                    return null;
                if (!resp.IsSuccessStatusCode) continue;
                var xml = await ReadUtf8Async(resp, timeoutCts.Token);
                if (string.IsNullOrWhiteSpace(xml) || !xml.Contains("<tt", StringComparison.OrdinalIgnoreCase))
                    continue;

                var doc = TtmlParser.Parse(xml, "amll-db", platformFolder == "am-lyrics" ? musicId : null);
                if (doc.Lines.Count > 0)
                {
                    doc.SongKey = songKey;
                    return doc;
                }
            }
            catch { }
        }

        return null;
    }

    // ==================== TIER 3A: NETEASE CLOUD MUSIC ====================

    public async Task<List<LyricSearchCandidate>> SearchNetEaseAsync(string query, double targetDurationMs, CancellationToken ct)
    {
        var results = new List<LyricSearchCandidate>();
        if (string.IsNullOrWhiteSpace(query)) return results;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5.5));

            var url = $"https://music.163.com/api/search/get/web?s={Uri.EscapeDataString(query)}&type=1&offset=0&total=true&limit=8";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Referrer = new Uri("https://music.163.com/");
            req.Headers.TryAddWithoutValidation("Cookie", "os=pc; appver=2.9.7");

            using var resp = await _http.SendAsync(req, timeoutCts.Token);
            if (!resp.IsSuccessStatusCode) return results;

            var json = await ReadUtf8Async(resp, timeoutCts.Token);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("result", out var res)
                || res.ValueKind != JsonValueKind.Object
                || !res.TryGetProperty("songs", out var songs)
                || songs.ValueKind != JsonValueKind.Array)
                return results;

            foreach (var song in songs.EnumerateArray())
            {
                if (song.ValueKind != JsonValueKind.Object) continue;
                string id = song.TryGetProperty("id", out var idEl) ? idEl.GetRawText().Trim('"') : "";
                string title = song.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() ?? "" : "";
                double dur = song.TryGetProperty("duration", out var dEl) && dEl.TryGetDouble(out var dv) ? dv : 0;

                string artist = "";
                if (song.TryGetProperty("artists", out var aArr) && aArr.ValueKind == JsonValueKind.Array)
                {
                    artist = string.Join(", ", aArr.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.Object)
                        .Select(x => x.TryGetProperty("name", out var an) && an.ValueKind == JsonValueKind.String ? an.GetString() : null)
                        .Where(x => !string.IsNullOrWhiteSpace(x)));
                }

                string album = "";
                if (song.TryGetProperty("album", out var alb)
                    && alb.ValueKind == JsonValueKind.Object
                    && alb.TryGetProperty("name", out var aln)
                    && aln.ValueKind == JsonValueKind.String)
                    album = aln.GetString() ?? "";

                if (!string.IsNullOrWhiteSpace(id))
                {
                    results.Add(new LyricSearchCandidate
                    {
                        Source = "netease",
                        Id = id,
                        Title = title,
                        Artist = artist,
                        Album = album,
                        DurationMs = dur
                    });
                }
            }
        }
        catch { }

        return SortCandidatesByDuration(results, targetDurationMs);
    }

    public async Task<LyricDocumentDto?> FetchNetEaseLyricsAsync(string songId, string songKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(songId)) return null;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5.5));

            var url = $"https://music.163.com/api/song/lyric?id={Uri.EscapeDataString(songId)}&lv=1&kv=1&tv=1&rv=1&yv=1";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Referrer = new Uri("https://music.163.com/");
            req.Headers.TryAddWithoutValidation("Cookie", "os=pc; appver=2.9.7");

            using var resp = await _http.SendAsync(req, timeoutCts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await ReadUtf8Async(resp, timeoutCts.Token);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string? yrc = GetNestedString(root, "yrc", "lyric");
            string? lrc = GetNestedString(root, "lrc", "lyric");
            string? tlyric = GetNestedString(root, "tlyric", "lyric");
            string? romalrc = GetNestedString(root, "romalrc", "lyric");

            bool useYrc = !string.IsNullOrWhiteSpace(yrc);
            string? primary = useYrc ? yrc : lrc;
            if (string.IsNullOrWhiteSpace(primary)) return null;

            var parsed = LrcParser.BuildDocumentFromTracks("netease", primary, useYrc, tlyric, romalrc);
            parsed.SongKey = songKey;
            return parsed.Lines.Count > 0 ? parsed : null;
        }
        catch
        {
            return null;
        }
    }

    // ==================== TIER 3B: QQ MUSIC ====================

    public async Task<List<LyricSearchCandidate>> SearchQQMusicAsync(string query, double targetDurationMs, CancellationToken ct)
    {
        var results = new List<LyricSearchCandidate>();
        if (string.IsNullOrWhiteSpace(query)) return results;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5.5));

            var url = $"https://c.y.qq.com/soso/fcgi-bin/client_search_cp?w={Uri.EscapeDataString(query)}&format=json&p=1&n=8&new_json=1";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Referrer = new Uri("https://y.qq.com/");

            using var resp = await _http.SendAsync(req, timeoutCts.Token);
            if (!resp.IsSuccessStatusCode) return results;

            var json = await ReadUtf8Async(resp, timeoutCts.Token);
            using var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("song", out var songObj)
                || songObj.ValueKind != JsonValueKind.Object
                || !songObj.TryGetProperty("list", out var list)
                || list.ValueKind != JsonValueKind.Array)
                return results;

            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string mid = item.TryGetProperty("mid", out var mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString() ?? ""
                    : item.TryGetProperty("songmid", out var smEl) && smEl.ValueKind == JsonValueKind.String ? smEl.GetString() ?? "" : "";
                string title = item.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() ?? ""
                    : item.TryGetProperty("songname", out var snEl) && snEl.ValueKind == JsonValueKind.String ? snEl.GetString() ?? "" : "";
                double intervalSec = item.TryGetProperty("interval", out var iEl) && iEl.TryGetDouble(out var iv) ? iv : 0;

                string artist = "";
                if (item.TryGetProperty("singer", out var sArr) && sArr.ValueKind == JsonValueKind.Array)
                {
                    artist = string.Join(", ", sArr.EnumerateArray()
                        .Where(x => x.ValueKind == JsonValueKind.Object)
                        .Select(x => x.TryGetProperty("name", out var sn) && sn.ValueKind == JsonValueKind.String ? sn.GetString() : null)
                        .Where(x => !string.IsNullOrWhiteSpace(x)));
                }

                string album = "";
                if (item.TryGetProperty("album", out var alb)
                    && alb.ValueKind == JsonValueKind.Object
                    && alb.TryGetProperty("name", out var aln)
                    && aln.ValueKind == JsonValueKind.String)
                    album = aln.GetString() ?? "";
                else if (item.TryGetProperty("albumname", out var albStr) && albStr.ValueKind == JsonValueKind.String)
                    album = albStr.GetString() ?? "";

                if (!string.IsNullOrWhiteSpace(mid))
                {
                    results.Add(new LyricSearchCandidate
                    {
                        Source = "qq",
                        Id = mid,
                        Title = title,
                        Artist = artist,
                        Album = album,
                        DurationMs = intervalSec * 1000.0
                    });
                }
            }
        }
        catch { }

        return SortCandidatesByDuration(results, targetDurationMs);
    }

    public async Task<LyricDocumentDto?> FetchQQMusicLyricsAsync(string songMid, string songKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(songMid)) return null;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5.5));

            var url = $"https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid={Uri.EscapeDataString(songMid)}&g_tk=5381&format=json&inCharset=utf8&outCharset=utf-8&nobase64=0";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Referrer = new Uri("https://y.qq.com/");

            using var resp = await _http.SendAsync(req, timeoutCts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await ReadUtf8Async(resp, timeoutCts.Token);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string? lyric = DecodeBase64Safe(root.TryGetProperty("lyric", out var lEl) && lEl.ValueKind == JsonValueKind.String ? lEl.GetString() : null);
            string? trans = DecodeBase64Safe(root.TryGetProperty("trans", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : null);

            if (string.IsNullOrWhiteSpace(lyric)) return null;

            var parsed = LrcParser.BuildDocumentFromTracks("qq", lyric, isYrc: false, trans, null);
            parsed.SongKey = songKey;
            return parsed.Lines.Count > 0 ? parsed : null;
        }
        catch
        {
            return null;
        }
    }

    // ==================== TIER 3C: LRCLIB ====================

    public async Task<List<LyricSearchCandidate>> SearchLrcLibAsync(string title, string artist, double targetDurationMs, CancellationToken ct)
    {
        var results = new List<LyricSearchCandidate>();
        if (string.IsNullOrWhiteSpace(title)) return results;

        try
        {
            var url = $"https://lrclib.net/api/search?track_name={Uri.EscapeDataString(title)}";
            if (!string.IsNullOrWhiteSpace(artist))
                url += $"&artist_name={Uri.EscapeDataString(artist)}";

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4.0));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await _http.SendAsync(req, timeoutCts.Token);
            if (!resp.IsSuccessStatusCode) return results;

            var json = await ReadUtf8Async(resp, timeoutCts.Token);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return results;

            foreach (var item in doc.RootElement.EnumerateArray().Take(8))
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? synced = item.TryGetProperty("syncedLyrics", out var sl) && sl.ValueKind == JsonValueKind.String ? sl.GetString() : null;
                if (string.IsNullOrWhiteSpace(synced)) continue;

                string id = item.TryGetProperty("id", out var idEl) ? idEl.GetRawText().Trim('"') : "";
                string t = item.TryGetProperty("trackName", out var tn) && tn.ValueKind == JsonValueKind.String ? tn.GetString() ?? "" : "";
                string a = item.TryGetProperty("artistName", out var an) && an.ValueKind == JsonValueKind.String ? an.GetString() ?? "" : "";
                string al = item.TryGetProperty("albumName", out var aln) && aln.ValueKind == JsonValueKind.String ? aln.GetString() ?? "" : "";
                double durSec = item.TryGetProperty("duration", out var dEl) && dEl.TryGetDouble(out var dv) ? dv : 0;

                results.Add(new LyricSearchCandidate
                {
                    Source = "lrclib",
                    Id = id,
                    Title = t,
                    Artist = a,
                    Album = al,
                    DurationMs = durSec * 1000.0,
                    ExtraPayload = synced
                });
            }
        }
        catch { }

        return SortCandidatesByDuration(results, targetDurationMs);
    }

    private static async Task<string> ReadUtf8Async(HttpResponseMessage resp, CancellationToken ct)
    {
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        return Encoding.UTF8.GetString(bytes);
    }

    public LyricDocumentDto? ParseLrcLibPayload(string syncedLrc, string songKey)
    {
        var doc = LrcParser.BuildDocumentFromTracks("lrclib", syncedLrc, isYrc: false, null, null);
        doc.SongKey = songKey;
        return doc.Lines.Count > 0 ? doc : null;
    }

    // ==================== TIER 4: USER CUSTOM LYRICS SOURCES (v1.6.1 Req #2) ====================

    public async Task<LyricDocumentDto?> FetchCustomSourceAsync(
        CustomLyricsSourceConfig source,
        PlaybackSnapshot playback,
        string? catalogId,
        CancellationToken ct)
    {
        if (source is null || !source.Enabled || string.IsNullOrWhiteSpace(source.Id) || string.IsNullOrWhiteSpace(source.UrlTemplate))
            return null;

        string urlTemplate = source.UrlTemplate.Trim();
        if (!urlTemplate.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            && !urlTemplate.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return null;

        // If template explicitly requires {catalogId} and we do not have one yet, skip cleanly
        if (urlTemplate.Contains("{catalogId}", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(catalogId))
            return null;

        string durationSec = ((int)Math.Round(Math.Max(0, playback.DurationMs) / 1000.0)).ToString();
        string durationMs = ((long)Math.Round(Math.Max(0, playback.DurationMs))).ToString();

        string resolvedUrl = ReplaceCaseInsensitive(urlTemplate, "{title}", Uri.EscapeDataString(playback.Title ?? string.Empty));
        resolvedUrl = ReplaceCaseInsensitive(resolvedUrl, "{artist}", Uri.EscapeDataString(playback.Artist ?? string.Empty));
        resolvedUrl = ReplaceCaseInsensitive(resolvedUrl, "{album}", Uri.EscapeDataString(playback.Album ?? string.Empty));
        resolvedUrl = ReplaceCaseInsensitive(resolvedUrl, "{duration}", durationSec);
        resolvedUrl = ReplaceCaseInsensitive(resolvedUrl, "{durationMs}", durationMs);
        resolvedUrl = ReplaceCaseInsensitive(resolvedUrl, "{catalogId}", Uri.EscapeDataString(catalogId ?? string.Empty));

        if (!Uri.TryCreate(resolvedUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return null;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5.5));

            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            if (source.Headers is { Count: > 0 })
            {
                foreach (var kv in source.Headers)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value is not null)
                    {
                        req.Headers.TryAddWithoutValidation(kv.Key.Trim(), kv.Value.Trim());
                    }
                }
            }

            using var resp = await _http.SendAsync(req, timeoutCts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            string body = await ReadUtf8Async(resp, timeoutCts.Token);
            if (string.IsNullOrWhiteSpace(body)) return null;

            string format = (source.Format ?? "auto").Trim().ToLowerInvariant();
            string trimmed = body.TrimStart();

            if (format == "ttml" || (format == "auto" && trimmed.Contains("<tt", StringComparison.OrdinalIgnoreCase)))
            {
                var ttmlDoc = TtmlParser.Parse(body, source.Id, catalogId);
                ttmlDoc.SongKey = playback.SongKey;
                return ttmlDoc.Lines.Count > 0 ? ttmlDoc : null;
            }

            if (format == "json" || (format == "auto" && (trimmed.StartsWith('{') || trimmed.StartsWith('['))))
            {
                try
                {
                    using var jdoc = JsonDocument.Parse(body);
                    var root = jdoc.RootElement;

                    string? lyricText = !string.IsNullOrWhiteSpace(source.JsonLyricPath)
                        ? ExtractJsonPathString(root, source.JsonLyricPath)
                        : FirstNonEmptyJsonPath(root, "ttml", "yrc.lyric", "lrc.lyric", "syncedLyrics", "lyric", "lyrics", "data.ttml", "data.lyric", "data.lyrics", "0.syncedLyrics", "0.lyric");

                    if (string.IsNullOrWhiteSpace(lyricText)) return null;

                    string? transText = !string.IsNullOrWhiteSpace(source.JsonTranslationPath)
                        ? ExtractJsonPathString(root, source.JsonTranslationPath)
                        : FirstNonEmptyJsonPath(root, "tlyric.lyric", "trans", "translation", "translatedLyrics", "data.translation", "data.trans");

                    string? romaText = !string.IsNullOrWhiteSpace(source.JsonRomajiPath)
                        ? ExtractJsonPathString(root, source.JsonRomajiPath)
                        : FirstNonEmptyJsonPath(root, "romalrc.lyric", "romaji", "romanLyrics", "data.romaji");

                    if (lyricText.Contains("<tt", StringComparison.OrdinalIgnoreCase))
                    {
                        var parsedTtml = TtmlParser.Parse(lyricText, source.Id, catalogId);
                        parsedTtml.SongKey = playback.SongKey;
                        if (!parsedTtml.HasTranslation && !string.IsNullOrWhiteSpace(transText))
                        {
                            var transDoc = LrcParser.BuildDocumentFromTracks(source.Id, transText, isYrc: false, null, null);
                            if (transDoc.Lines.Count > 0 && LrcParser.MergeAuxTrack(parsedTtml.Lines, transDoc.Lines, isTranslation: true))
                            {
                                parsedTtml.HasTranslation = true;
                                parsedTtml.TranslationSource = source.Id;
                            }
                        }
                        if (!parsedTtml.HasRomaji && !string.IsNullOrWhiteSpace(romaText))
                        {
                            var romaDoc = LrcParser.BuildDocumentFromTracks(source.Id, romaText, isYrc: false, null, null);
                            if (romaDoc.Lines.Count > 0 && LrcParser.MergeAuxTrack(parsedTtml.Lines, romaDoc.Lines, isTranslation: false))
                            {
                                parsedTtml.HasRomaji = true;
                                parsedTtml.RomajiSource = source.Id;
                            }
                        }
                        return parsedTtml.Lines.Count > 0 ? parsedTtml : null;
                    }

                    var parsedJsonLrc = LrcParser.BuildDocumentFromTracks(source.Id, lyricText, isYrc: LooksLikeYrc(lyricText), transText, romaText);
                    parsedJsonLrc.SongKey = playback.SongKey;
                    return parsedJsonLrc.Lines.Count > 0 ? parsedJsonLrc : null;
                }
                catch
                {
                    if (format == "json") return null;
                }
            }

            var lrcDoc = LrcParser.BuildDocumentFromTracks(source.Id, body, isYrc: LooksLikeYrc(body), null, null);
            lrcDoc.SongKey = playback.SongKey;
            return lrcDoc.Lines.Count > 0 ? lrcDoc : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool LooksLikeYrc(string text)
        => !string.IsNullOrWhiteSpace(text)
           && text.Contains('[')
           && text.Contains('(')
           && System.Text.RegularExpressions.Regex.IsMatch(text, @"\[\d+,\d+\]");

    private static string ReplaceCaseInsensitive(string input, string token, string value)
        => input.Replace(token, value, StringComparison.OrdinalIgnoreCase);

    private static string? FirstNonEmptyJsonPath(JsonElement root, params string[] paths)
    {
        foreach (var path in paths)
        {
            var val = ExtractJsonPathString(root, path);
            if (!string.IsNullOrWhiteSpace(val)) return val;
        }
        return null;
    }

    private static string? ExtractJsonPathString(JsonElement root, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        JsonElement current = root;
        var segments = path.Trim().Replace("[", ".").Replace("]", "").Split('.', StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawSeg in segments)
        {
            var seg = rawSeg.Trim();
            if (current.ValueKind == JsonValueKind.Array && int.TryParse(seg, out int idx))
            {
                if (idx < 0 || idx >= current.GetArrayLength()) return null;
                current = current[idx];
            }
            else if (current.ValueKind == JsonValueKind.Object)
            {
                if (current.TryGetProperty(seg, out var next))
                {
                    current = next;
                }
                else
                {
                    bool matched = false;
                    foreach (var prop in current.EnumerateObject())
                    {
                        if (string.Equals(prop.Name, seg, StringComparison.OrdinalIgnoreCase))
                        {
                            current = prop.Value;
                            matched = true;
                            break;
                        }
                    }
                    if (!matched) return null;
                }
            }
            else
            {
                return null;
            }
        }
        return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
    }

    // ==================== HELPERS ====================

    private static string? GetNestedString(JsonElement root, string prop1, string prop2)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty(prop1, out var p1)
            && p1.ValueKind == JsonValueKind.Object
            && p1.TryGetProperty(prop2, out var p2)
            && p2.ValueKind == JsonValueKind.String)
        {
            return p2.GetString();
        }
        return null;
    }

    private static string? DecodeBase64Safe(string? b64)
    {
        if (string.IsNullOrWhiteSpace(b64)) return null;
        try
        {
            var bytes = Convert.FromBase64String(b64);
            var text = Encoding.UTF8.GetString(bytes);
            return text.Replace("&apos;", "'").Replace("&quot;", "\"").Replace("&amp;", "&");
        }
        catch
        {
            return null;
        }
    }

    public static List<LyricSearchCandidate> SortCandidatesByDuration(List<LyricSearchCandidate> list, double targetDurationMs)
    {
        if (targetDurationMs <= 0) return list;
        return list.OrderBy(c => c.DurationMs > 0 ? Math.Abs(c.DurationMs - targetDurationMs) : 999999).ToList();
    }

    public static LyricSearchCandidate? PickBestCandidate(
        List<LyricSearchCandidate> candidates,
        string title,
        string artist,
        double targetDurationMs,
        double strictToleranceMs = 3000)
    {
        if (candidates.Count == 0) return null;

        string cleanT = AppleMusicCacheService.CleanTitle(title);
        string cleanA = AppleMusicCacheService.CleanTitle(artist);
        bool targetIsInst = title.Contains("instrumental", StringComparison.OrdinalIgnoreCase)
            || title.Contains("off vocal", StringComparison.OrdinalIgnoreCase)
            || title.Contains("伴奏", StringComparison.OrdinalIgnoreCase);

        LyricSearchCandidate? best = null;
        double bestScore = double.NegativeInfinity;

        foreach (var c in candidates)
        {
            bool candIsInst = c.Title.Contains("instrumental", StringComparison.OrdinalIgnoreCase)
                || c.Title.Contains("off vocal", StringComparison.OrdinalIgnoreCase)
                || c.Title.Contains("伴奏", StringComparison.OrdinalIgnoreCase);
            if (candIsInst && !targetIsInst) continue;

            double score = 0;

            string ct = AppleMusicCacheService.CleanTitle(c.Title);
            string ca = AppleMusicCacheService.CleanTitle(c.Artist);

            bool exactTitle = ct == cleanT;
            if (exactTitle) score += 60;
            else if (ct.Contains(cleanT) || cleanT.Contains(ct)) score += 28;
            else score -= 40;

            if (targetDurationMs > 0 && c.DurationMs > 0)
            {
                double diff = Math.Abs(c.DurationMs - targetDurationMs);
                if (diff > 12000) continue;
                if (diff <= strictToleranceMs)
                    score += 45 + (strictToleranceMs - diff) / 100.0;
                else if (exactTitle)
                    score += Math.Max(5, 25 - (diff - strictToleranceMs) / 400.0);
                else
                    continue;
            }

            if (!string.IsNullOrEmpty(cleanA))
            {
                if (ca == cleanA) score += 45;
                else if (ca.Contains(cleanA) || cleanA.Contains(ca)) score += 22;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = c;
            }
        }

        if (bestScore >= 40 && best is not null)
            return best;

        if (targetDurationMs > 0)
        {
            return PickBestCandidate(candidates, title, artist, targetDurationMs: 0, strictToleranceMs);
        }

        return null;
    }
}
