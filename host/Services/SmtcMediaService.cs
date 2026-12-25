using System.Security.Cryptography;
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
    private readonly AppleMusicClock _clock = new();
    private bool _disposed;

    private string _lastSongKey = string.Empty;
    private string? _cachedCoverDataUrl;
    private string? _cachedCoverHash;
    private string? _previousSongCoverHash;
    private bool _coverResolvedForCurrentSong;
    private DateTimeOffset _trackChangedAtUtc = DateTimeOffset.MinValue;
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
        catch { }

        // 300ms lightweight heartbeat keeps track switches, cover refreshes & smooth clock locked
        _pollTimer = new System.Threading.Timer(async _ =>
        {
            if (_disposed) return;
            await SafePollAsync();
        }, null, 250, 300);
    }

    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
        => _ = Task.Run(RefreshSessionBindingAsync);

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
        => _ = Task.Run(RefreshSessionBindingAsync);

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
                catch { return; }
            }

            await RefreshSessionBindingCoreAsync();
            await EmitCurrentSnapshotCoreAsync(forceEmit: false, forceCheckCover: false);
        }
        catch { }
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
            await EmitCurrentSnapshotCoreAsync(forceEmit: true, forceCheckCover: true);
        }
        catch { }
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

        foreach (var s in sessions)
        {
            if (IsAppleMusicAppId(s.SourceAppUserModelId ?? string.Empty))
            {
                chosen = s;
                break;
            }
        }

        chosen ??= _manager.GetCurrentSession();
        if (chosen is null && sessions.Count > 0)
            chosen = sessions[0];

        if (!ReferenceEquals(_currentSession, chosen))
        {
            DetachSession(_currentSession);
            _currentSession = chosen;
            AttachSession(_currentSession);
            _clock.Reset();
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
        => _ = Task.Run(() => HandleSessionEventAsync(forceEmit: true, forceCheckCover: true));

    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
        => _ = Task.Run(() => HandleSessionEventAsync(forceEmit: true, forceCheckCover: false));

    private void OnTimelinePropertiesChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
        => _ = Task.Run(() => HandleSessionEventAsync(forceEmit: false, forceCheckCover: false));

    private async Task HandleSessionEventAsync(bool forceEmit, bool forceCheckCover)
    {
        await _syncLock.WaitAsync();
        try
        {
            await EmitCurrentSnapshotCoreAsync(forceEmit, forceCheckCover);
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
            await EmitCurrentSnapshotCoreAsync(forceEmit: true, forceCheckCover: true);
            return _lastSnapshot;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private async Task EmitCurrentSnapshotCoreAsync(bool forceEmit, bool forceCheckCover)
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
        bool isAppleMusic = IsAppleMusicAppId(appId);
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

        if (artist.Contains(" — "))
        {
            var parts = artist.Split(" — ", 2, StringSplitOptions.TrimEntries);
            artist = parts[0];
            if (string.IsNullOrWhiteSpace(album) && parts.Length > 1)
                album = parts[1];
        }

        var status = playbackInfo?.PlaybackStatus ?? GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed;
        bool isPlaying = status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

        double durationMs = Math.Max(0, (timeline.EndTime - timeline.StartTime).TotalMilliseconds);
        double rawPosMs = Math.Max(0, (timeline.Position - timeline.StartTime).TotalMilliseconds);
        var lastUpdatedUtc = timeline.LastUpdatedTime != DateTimeOffset.MinValue
            ? timeline.LastUpdatedTime.ToUniversalTime()
            : DateTimeOffset.MinValue;

        string songKey = NormalizeSongKey(title, artist);
        bool isNewTrack = !string.IsNullOrEmpty(songKey) && !string.Equals(songKey, _lastSongKey, StringComparison.OrdinalIgnoreCase);

        if (isNewTrack)
        {
            // Save previous track's cover hash so we NEVER lock in Windows Apple Music's delayed stale thumbnail!
            _previousSongCoverHash = _cachedCoverHash;
            _cachedCoverDataUrl = null;
            _cachedCoverHash = null;
            _coverResolvedForCurrentSong = false;
            _trackChangedAtUtc = nowUtc;
            _clock.Reset(rawPosMs / 1000.0);
        }

        var (livePosMs, isDiscontinuity) = _clock.Update(rawPosMs, durationMs, lastUpdatedUtc, isPlaying, isAppleMusic);

        // Cover art resolution with stale-thumbnail rejection & late-arrival retry:
        // Windows Apple Music often updates Title before Thumbnail by 0.5-2.0s.
        bool coverChanged = false;
        double secsSinceSwitch = _trackChangedAtUtc != DateTimeOffset.MinValue
            ? (nowUtc - _trackChangedAtUtc).TotalSeconds
            : 999;

        bool shouldCheckCover = mediaProps?.Thumbnail is not null
            && (isNewTrack
                || forceCheckCover
                || (!_coverResolvedForCurrentSong && secsSinceSwitch <= 12.0));

        if (shouldCheckCover)
        {
            var thumb = await ReadThumbnailWithHashAsync(mediaProps!.Thumbnail!);
            if (thumb is not null)
            {
                bool matchesPreviousTrack = !string.IsNullOrEmpty(_previousSongCoverHash)
                    && string.Equals(thumb.Value.Hash, _previousSongCoverHash, StringComparison.Ordinal);

                // If hash differs from previous track -> definitely the new track's real artwork!
                // If hash STILL equals previous track after 2.5s -> likely two consecutive tracks from the same album.
                if (!matchesPreviousTrack || secsSinceSwitch >= 2.5)
                {
                    if (!string.Equals(thumb.Value.Hash, _cachedCoverHash, StringComparison.Ordinal))
                    {
                        _cachedCoverDataUrl = thumb.Value.DataUrl;
                        _cachedCoverHash = thumb.Value.Hash;
                        coverChanged = true;
                    }
                    if (!matchesPreviousTrack || secsSinceSwitch >= 5.0)
                    {
                        _coverResolvedForCurrentSong = true;
                    }
                }
            }
        }

        var snapshot = new PlaybackSnapshot
        {
            HasSession = true,
            IsAppleMusic = isAppleMusic,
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
            IsSeek = isDiscontinuity,
            CoverDataUrl = _cachedCoverDataUrl
        };

        // Only emit timeline resync on meaningful changes (eliminates noisy backward floor-timer updates!)
        double predictedPrevPos = _lastSnapshot.PositionMs;
        if (_lastSnapshot.IsPlaying)
            predictedPrevPos += Math.Max(0, nowUnixMs - _lastSnapshot.AnchorUnixMs);
        double driftMs = Math.Abs(snapshot.PositionMs - predictedPrevPos);

        bool shouldEmit = forceEmit
            || isNewTrack
            || coverChanged
            || isDiscontinuity
            || snapshot.IsPlaying != _lastSnapshot.IsPlaying
            || Math.Abs(snapshot.DurationMs - _lastSnapshot.DurationMs) > 250
            || driftMs > 220;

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

    private static async Task<(string DataUrl, string Hash)?> ReadThumbnailWithHashAsync(IRandomAccessStreamReference thumbRef)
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

            string hash = Convert.ToHexString(SHA256.HashData(bytes));
            return ($"data:{mime};base64,{Convert.ToBase64String(bytes)}", hash);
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
