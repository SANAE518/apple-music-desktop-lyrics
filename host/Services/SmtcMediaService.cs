using System.Runtime.InteropServices.WindowsRuntime;
using AppleMusicLyrics.Models;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace AppleMusicLyrics.Services;

public sealed class SmtcMediaService : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _currentSession;
    private System.Threading.Timer? _pollTimer;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private bool _disposed;

    private string _lastSongKey = string.Empty;
    private string? _cachedCoverSongKey;
    private string? _cachedCoverDataUrl;
    private PlaybackSnapshot _lastSnapshot = new();

    public event Action<PlaybackSnapshot>? SnapshotUpdated;
    public event Action<PlaybackSnapshot>? TrackChanged;

    public PlaybackSnapshot LastSnapshot => _lastSnapshot;

    public async Task StartAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.SessionsChanged += OnSessionsChanged;
            _manager.CurrentSessionChanged += OnCurrentSessionChanged;
            await RefreshSessionBindingAsync();
        }
        catch
        {
            // Retry via timer if SMTC not ready at startup
        }

        // 300ms lightweight heartbeat ensures instant track-change detection & tight SMTC clock calibration
        _pollTimer = new System.Threading.Timer(async _ =>
        {
            if (_disposed) return;
            await SafePollAsync();
        }, null, 250, 300);
    }

    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
    {
        _ = Task.Run(RefreshSessionBindingAsync);
    }

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
    {
        _ = Task.Run(RefreshSessionBindingAsync);
    }

    private async Task SafePollAsync()
    {
        if (!await _syncLock.WaitAsync(0)) return;
        try
        {
            if (_manager is null)
            {
                try
                {
                    _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                    _manager.SessionsChanged += OnSessionsChanged;
                    _manager.CurrentSessionChanged += OnCurrentSessionChanged;
                }
                catch
                {
                    return;
                }
            }

            await RefreshSessionBindingCoreAsync();
            await EmitCurrentSnapshotCoreAsync(forceEmit: false);
        }
        catch
        {
            // Keep polling silently on transient COM/WinRT errors
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private async Task RefreshSessionBindingAsync()
    {
        await _syncLock.WaitAsync();
        try
        {
            await RefreshSessionBindingCoreAsync();
            await EmitCurrentSnapshotCoreAsync(forceEmit: true);
        }
        catch
        {
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private Task RefreshSessionBindingCoreAsync()
    {
        if (_manager is null) return Task.CompletedTask;

        GlobalSystemMediaTransportControlsSession? chosen = null;
        var sessions = _manager.GetSessions();

        // Priority 1: Official Apple Music Windows app session
        foreach (var s in sessions)
        {
            var appId = s.SourceAppUserModelId ?? string.Empty;
            if (IsAppleMusicAppId(appId))
            {
                chosen = s;
                break;
            }
        }

        // Priority 2: Current system session (so user can still preview even if Apple Music isn't open)
        chosen ??= _manager.GetCurrentSession();
        if (chosen is null && sessions.Count > 0)
        {
            chosen = sessions[0];
        }

        if (!ReferenceEquals(_currentSession, chosen))
        {
            DetachSession(_currentSession);
            _currentSession = chosen;
            AttachSession(_currentSession);
        }

        return Task.CompletedTask;
    }

    private void AttachSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (session is null) return;
        session.MediaPropertiesChanged += OnMediaPropertiesChanged;
        session.PlaybackInfoChanged += OnPlaybackInfoChanged;
        session.TimelinePropertiesChanged += OnTimelinePropertiesChanged;
    }

    private void DetachSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (session is null) return;
        try
        {
            session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
            session.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
        }
        catch { }
    }

    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
        => _ = Task.Run(() => HandleSessionEventAsync(forceEmit: true));

    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
        => _ = Task.Run(() => HandleSessionEventAsync(forceEmit: true));

    private void OnTimelinePropertiesChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
        => _ = Task.Run(() => HandleSessionEventAsync(forceEmit: true));

    private async Task HandleSessionEventAsync(bool forceEmit)
    {
        await _syncLock.WaitAsync();
        try
        {
            await EmitCurrentSnapshotCoreAsync(forceEmit);
        }
        catch { }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task<PlaybackSnapshot> ForceRefreshAsync()
    {
        await _syncLock.WaitAsync();
        try
        {
            await RefreshSessionBindingCoreAsync();
            await EmitCurrentSnapshotCoreAsync(forceEmit: true);
            return _lastSnapshot;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private async Task EmitCurrentSnapshotCoreAsync(bool forceEmit)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var nowUnixMs = nowUtc.ToUnixTimeMilliseconds();

        if (_currentSession is null)
        {
            var empty = new PlaybackSnapshot
            {
                HasSession = false,
                PlaybackStatus = "Closed",
                AnchorUnixMs = nowUnixMs
            };
            bool changed = _lastSnapshot.HasSession || forceEmit;
            _lastSnapshot = empty;
            if (changed) SnapshotUpdated?.Invoke(empty);
            return;
        }

        string appId = _currentSession.SourceAppUserModelId ?? string.Empty;
        var playbackInfo = _currentSession.GetPlaybackInfo();
        var timeline = _currentSession.GetTimelineProperties();

        GlobalSystemMediaTransportControlsSessionMediaProperties? mediaProps = null;
        try
        {
            mediaProps = await _currentSession.TryGetMediaPropertiesAsync();
        }
        catch { }

        string title = (mediaProps?.Title ?? string.Empty).Trim();
        string artist = (mediaProps?.Artist ?? string.Empty).Trim();
        string album = (mediaProps?.AlbumTitle ?? string.Empty).Trim();
        string albumArtist = (mediaProps?.AlbumArtist ?? string.Empty).Trim();

        // Apple Music on Windows sometimes formats Artist as "Artist — Album"
        if (artist.Contains(" — "))
        {
            var parts = artist.Split(" — ", 2, StringSplitOptions.TrimEntries);
            artist = parts[0];
            if (string.IsNullOrWhiteSpace(album) && parts.Length > 1)
            {
                album = parts[1];
            }
        }
        else if (artist.Contains(" - ") && string.IsNullOrWhiteSpace(album) && IsAppleMusicAppId(appId))
        {
            // Keep artist intact unless clearly an album suffix
        }

        var status = playbackInfo?.PlaybackStatus ?? GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed;
        bool isPlaying = status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

        double durationMs = Math.Max(0, (timeline.EndTime - timeline.StartTime).TotalMilliseconds);
        double rawPosMs = Math.Max(0, (timeline.Position - timeline.StartTime).TotalMilliseconds);

        // Accurate SMTC UTC anchor compensation (v1.1):
        // P(t) = Position + (Now_UTC - LastUpdatedTime_UTC) while playing.
        double livePosMs = rawPosMs;
        if (isPlaying && timeline.LastUpdatedTime != DateTimeOffset.MinValue)
        {
            var lastUpdatedUtc = timeline.LastUpdatedTime.ToUniversalTime();
            double elapsedMs = (nowUtc - lastUpdatedUtc).TotalMilliseconds;
            if (elapsedMs >= -500 && elapsedMs < 3600_000)
            {
                livePosMs = Math.Max(0, rawPosMs + Math.Max(0, elapsedMs));
                if (durationMs > 0 && livePosMs > durationMs)
                    livePosMs = durationMs;
            }
        }

        string songKey = NormalizeSongKey(title, artist);

        // Fetch thumbnail only once per track change
        string? coverUrl = _cachedCoverSongKey == songKey ? _cachedCoverDataUrl : null;
        if (_cachedCoverSongKey != songKey && mediaProps?.Thumbnail is not null)
        {
            coverUrl = await ReadThumbnailAsDataUrlAsync(mediaProps.Thumbnail);
            _cachedCoverSongKey = songKey;
            _cachedCoverDataUrl = coverUrl;
        }

        var snapshot = new PlaybackSnapshot
        {
            HasSession = true,
            IsAppleMusic = IsAppleMusicAppId(appId),
            SourceAppId = appId,
            IsPlaying = isPlaying,
            PlaybackStatus = status.ToString(),
            Title = title,
            Artist = artist,
            Album = album,
            AlbumArtist = albumArtist,
            SongKey = songKey,
            PositionMs = Math.Round(livePosMs, 2),
            DurationMs = Math.Round(durationMs, 2),
            AnchorUnixMs = nowUnixMs,
            CoverDataUrl = coverUrl
        };

        bool isNewTrack = !string.IsNullOrEmpty(songKey) && !string.Equals(songKey, _lastSongKey, StringComparison.OrdinalIgnoreCase);

        // Determine whether anchor jumped or playback state changed
        double predictedPrevPos = _lastSnapshot.PositionMs;
        if (_lastSnapshot.IsPlaying)
        {
            predictedPrevPos += Math.Max(0, nowUnixMs - _lastSnapshot.AnchorUnixMs);
        }
        double driftMs = Math.Abs(snapshot.PositionMs - predictedPrevPos);

        bool shouldEmit = forceEmit
            || isNewTrack
            || snapshot.IsPlaying != _lastSnapshot.IsPlaying
            || Math.Abs(snapshot.DurationMs - _lastSnapshot.DurationMs) > 250
            || driftMs > 55;

        _lastSnapshot = snapshot;

        if (isNewTrack)
        {
            _lastSongKey = songKey;
            TrackChanged?.Invoke(snapshot);
        }

        if (shouldEmit)
        {
            SnapshotUpdated?.Invoke(snapshot);
        }
    }

    private static async Task<string?> ReadThumbnailAsDataUrlAsync(IRandomAccessStreamReference thumbRef)
    {
        try
        {
            using var winrtStream = await thumbRef.OpenReadAsync();
            if (winrtStream.Size == 0 || winrtStream.Size > 4 * 1024 * 1024) return null;
            winrtStream.Seek(0);
            using var netStream = winrtStream.AsStreamForRead();
            using var ms = new MemoryStream();
            await netStream.CopyToAsync(ms);
            var bytes = ms.ToArray();
            if (bytes.Length < 16) return null;

            string mime = winrtStream.ContentType;
            if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
                mime = "image/png";
            else if (bytes[0] == 0xFF && bytes[1] == 0xD8)
                mime = "image/jpeg";
            else if (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46)
                mime = "image/gif";
            else if (bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46)
                mime = "image/webp";
            else if (string.IsNullOrWhiteSpace(mime) || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                mime = "image/jpeg";

            return $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
        }
        catch
        {
            return null;
        }
    }

    public static bool IsAppleMusicAppId(string appId)
        => appId.Contains("AppleMusic", StringComparison.OrdinalIgnoreCase)
           || appId.Contains("AppleInc.AppleMusicWin", StringComparison.OrdinalIgnoreCase);

    public static string NormalizeSongKey(string title, string artist)
        => $"{title.Trim().ToLowerInvariant()}|{artist.Trim().ToLowerInvariant()}";

    public void Dispose()
    {
        _disposed = true;
        _pollTimer?.Dispose();
        DetachSession(_currentSession);
        if (_manager is not null)
        {
            try
            {
                _manager.SessionsChanged -= OnSessionsChanged;
                _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
            }
            catch { }
        }
        _syncLock.Dispose();
    }
}
