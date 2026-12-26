using System.Runtime.InteropServices;
using System.Security.Cryptography;
using AppleMusicLyrics.Models;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace AppleMusicLyrics.Services;

/// <summary>
/// v1.2 hardened WinRT SMTC listener with COM fault recovery, auto-reconnect when Apple Music
/// restarts or audio output devices switch, and disposal-safe synchronization.
/// </summary>
public sealed class SmtcMediaService : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _currentSession;
    private System.Threading.Timer? _pollTimer;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly AppleMusicClock _clock = new();
    private volatile bool _disposed;
    private int _consecutiveComFailures;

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
        if (_disposed) return;
        await AcquireManagerAsync();
        await RefreshSessionBindingAsync();

        // 300ms lightweight heartbeat keeps track switches, cover refreshes & COM reconnects reliable
        _pollTimer = new System.Threading.Timer(_ =>
        {
            if (_disposed) return;
            _ = SafePollAsync();
        }, null, 250, 300);
    }

    private async Task AcquireManagerAsync()
    {
        if (_disposed) return;
        try
        {
            DetachManager();
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            if (_manager is not null)
            {
                _manager.SessionsChanged += OnSessionsChanged;
                _manager.CurrentSessionChanged += OnCurrentSessionChanged;
                _consecutiveComFailures = 0;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log($"SMTC RequestAsync error: {ex.Message}");
            _manager = null;
        }
    }

    private void DetachManager()
    {
        if (_manager is null) return;
        try
        {
            _manager.SessionsChanged -= OnSessionsChanged;
            _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
        }
        catch { }
        _manager = null;
    }

    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
    {
        if (!_disposed) _ = Task.Run(RefreshSessionBindingAsync);
    }

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
    {
        if (!_disposed) _ = Task.Run(RefreshSessionBindingAsync);
    }

    private async Task SafePollAsync()
    {
        if (_disposed) return;
        bool acquired = false;
        try
        {
            acquired = await _syncLock.WaitAsync(0);
            if (!acquired || _disposed) return;

            if (_manager is null || _consecutiveComFailures >= 3)
            {
                await AcquireManagerAsync();
                if (_manager is null) return;
            }

            await RefreshSessionBindingCoreAsync();
            await EmitCurrentSnapshotCoreAsync(forceEmit: false, forceCheckCover: false);
            _consecutiveComFailures = 0;
        }
        catch (COMException ex)
        {
            _consecutiveComFailures++;
            AppLogger.Log($"SMTC COMException ({_consecutiveComFailures}): 0x{ex.HResult:X8}");
            DetachSession(_currentSession);
            _currentSession = null;
            if (_consecutiveComFailures >= 3) DetachManager();
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            AppLogger.Log($"SMTC SafePoll error: {ex.Message}");
        }
        finally
        {
            if (acquired && !_disposed)
            {
                try { _syncLock.Release(); } catch { }
            }
        }
    }

    private async Task RefreshSessionBindingAsync()
    {
        if (_disposed) return;
        bool acquired = false;
        try
        {
            await _syncLock.WaitAsync();
            acquired = true;
            if (_disposed) return;
            if (_manager is null) await AcquireManagerAsync();
            await RefreshSessionBindingCoreAsync();
            await EmitCurrentSnapshotCoreAsync(forceEmit: true, forceCheckCover: true);
        }
        catch (COMException)
        {
            _consecutiveComFailures++;
            DetachSession(_currentSession);
            _currentSession = null;
        }
        catch (ObjectDisposedException) { }
        catch { }
        finally
        {
            if (acquired && !_disposed)
            {
                try { _syncLock.Release(); } catch { }
            }
        }
    }

    private Task RefreshSessionBindingCoreAsync()
    {
        if (_manager is null) return Task.CompletedTask;

        GlobalSystemMediaTransportControlsSession? chosen = null;
        IReadOnlyList<GlobalSystemMediaTransportControlsSession>? sessions = null;
        try
        {
            sessions = _manager.GetSessions();
        }
        catch (COMException)
        {
            throw;
        }

        if (sessions is not null)
        {
            foreach (var s in sessions)
            {
                if (IsAppleMusicAppId(s.SourceAppUserModelId ?? string.Empty))
                {
                    chosen = s;
                    break;
                }
            }
        }

        // v1.3 Strict Filter (Section 2.2, Fig 10):
        // NEVER fall back to GetCurrentSession() or unrelated apps (e.g. browser / Electron app://./renderer/index.html).
        if (!ReferenceEquals(_currentSession, chosen))
        {
            DetachSession(_currentSession);
            _currentSession = chosen;
            AttachSession(_currentSession);
            _clock.Reset();
            if (_currentSession is null)
            {
                _lastSongKey = string.Empty;
                _cachedCoverDataUrl = null;
                _cachedCoverHash = null;
                _previousSongCoverHash = null;
                _coverResolvedForCurrentSong = false;
            }
        }

        return Task.CompletedTask;
    }

    private void AttachSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (session is null) return;
        try
        {
            session.MediaPropertiesChanged += OnMediaPropertiesChanged;
            session.PlaybackInfoChanged += OnPlaybackInfoChanged;
            session.TimelinePropertiesChanged += OnTimelinePropertiesChanged;
        }
        catch { }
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
    {
        if (!_disposed) _ = Task.Run(() => HandleSessionEventAsync(forceEmit: true, forceCheckCover: true));
    }

    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    {
        if (!_disposed) _ = Task.Run(() => HandleSessionEventAsync(forceEmit: true, forceCheckCover: false));
    }

    private void OnTimelinePropertiesChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
    {
        if (!_disposed) _ = Task.Run(() => HandleSessionEventAsync(forceEmit: false, forceCheckCover: false));
    }

    private async Task HandleSessionEventAsync(bool forceEmit, bool forceCheckCover)
    {
        if (_disposed) return;
        bool acquired = false;
        try
        {
            await _syncLock.WaitAsync();
            acquired = true;
            if (_disposed) return;
            await EmitCurrentSnapshotCoreAsync(forceEmit, forceCheckCover);
        }
        catch (COMException)
        {
            _consecutiveComFailures++;
            DetachSession(_currentSession);
            _currentSession = null;
        }
        catch (ObjectDisposedException) { }
        catch { }
        finally
        {
            if (acquired && !_disposed)
            {
                try { _syncLock.Release(); } catch { }
            }
        }
    }

    public async Task<PlaybackSnapshot> ForceRefreshAsync()
    {
        if (_disposed) return _lastSnapshot;
        bool acquired = false;
        try
        {
            await _syncLock.WaitAsync();
            acquired = true;
            if (_disposed) return _lastSnapshot;
            if (_manager is null) await AcquireManagerAsync();
            await RefreshSessionBindingCoreAsync();
            await EmitCurrentSnapshotCoreAsync(forceEmit: true, forceCheckCover: true);
            return _lastSnapshot;
        }
        catch
        {
            return _lastSnapshot;
        }
        finally
        {
            if (acquired && !_disposed)
            {
                try { _syncLock.Release(); } catch { }
            }
        }
    }

    /// <summary>
    /// v1.4 Requirement #2: Targeted SMTC transport controls — ONLY ever invokes the strictly filtered
    /// Apple Music session (NEVER sends global media keys or controls browsers/other players).
    /// </summary>
    public Task<bool> TrySkipPreviousAsync()
        => ExecuteTargetedAppleControlAsync(async s => await s.TrySkipPreviousAsync(), "SkipPrevious");

    public Task<bool> TryTogglePlayPauseAsync()
        => ExecuteTargetedAppleControlAsync(async s => await s.TryTogglePlayPauseAsync(), "TogglePlayPause");

    public Task<bool> TrySkipNextAsync()
        => ExecuteTargetedAppleControlAsync(async s => await s.TrySkipNextAsync(), "SkipNext");

    private async Task<bool> ExecuteTargetedAppleControlAsync(
        Func<GlobalSystemMediaTransportControlsSession, Task<bool>> invokeControl,
        string actionName)
    {
        if (_disposed) return false;

        GlobalSystemMediaTransportControlsSession? target = null;
        bool acquired = false;
        try
        {
            await _syncLock.WaitAsync();
            acquired = true;
            if (_disposed) return false;
            if (_manager is null) await AcquireManagerAsync();
            if (_currentSession is null) await RefreshSessionBindingCoreAsync();

            if (_currentSession is not null && IsAppleMusicAppId(_currentSession.SourceAppUserModelId ?? string.Empty))
            {
                target = _currentSession;
            }
        }
        catch (COMException ex)
        {
            _consecutiveComFailures++;
            AppLogger.Log($"SMTC {actionName} session lookup COMException: 0x{ex.HResult:X8}");
            DetachSession(_currentSession);
            _currentSession = null;
        }
        catch { }
        finally
        {
            if (acquired && !_disposed)
            {
                try { _syncLock.Release(); } catch { }
            }
        }

        if (target is null)
            return false;

        try
        {
            bool ok = await invokeControl(target);
            if (!_disposed)
            {
                // Immediately refresh playback status / track info after control action
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(120);
                        if (!_disposed) await ForceRefreshAsync();
                        await Task.Delay(280);
                        if (!_disposed) await ForceRefreshAsync();
                    }
                    catch { }
                });
            }
            return ok;
        }
        catch (COMException ex)
        {
            AppLogger.Log($"SMTC {actionName} COMException: 0x{ex.HResult:X8}");
            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Log($"SMTC {actionName} error: {ex.Message}");
            return false;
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
                IsAppleMusic = false,
                PlaybackStatus = "Closed",
                AnchorUnixMs = nowUnixMs
            };
            bool changed = _lastSnapshot.HasSession || forceEmit;
            _lastSnapshot = empty;
            if (changed) SnapshotUpdated?.Invoke(empty);
            return;
        }

        string appId = _currentSession.SourceAppUserModelId ?? string.Empty;
        if (!IsAppleMusicAppId(appId))
        {
            DetachSession(_currentSession);
            _currentSession = null;
            var empty = new PlaybackSnapshot
            {
                HasSession = false,
                IsAppleMusic = false,
                PlaybackStatus = "Closed",
                AnchorUnixMs = nowUnixMs
            };
            bool changed = _lastSnapshot.HasSession || forceEmit;
            _lastSnapshot = empty;
            if (changed) SnapshotUpdated?.Invoke(empty);
            return;
        }
        bool isAppleMusic = true;
        var playbackInfo = _currentSession.GetPlaybackInfo();
        var timeline = _currentSession.GetTimelineProperties();

        GlobalSystemMediaTransportControlsSessionMediaProperties? mediaProps = null;
        try
        {
            mediaProps = await _currentSession.TryGetMediaPropertiesAsync();
        }
        catch (COMException)
        {
            throw;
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

        double durationMs = timeline is not null ? Math.Max(0, (timeline.EndTime - timeline.StartTime).TotalMilliseconds) : 0;
        double rawPosMs = timeline is not null ? Math.Max(0, (timeline.Position - timeline.StartTime).TotalMilliseconds) : 0;
        var lastUpdatedUtc = timeline is not null && timeline.LastUpdatedTime != DateTimeOffset.MinValue
            ? timeline.LastUpdatedTime.ToUniversalTime()
            : DateTimeOffset.MinValue;

        string songKey = NormalizeSongKey(title, artist);
        bool isNewTrack = !string.IsNullOrEmpty(songKey) && !string.Equals(songKey, _lastSongKey, StringComparison.OrdinalIgnoreCase);

        if (isNewTrack)
        {
            _previousSongCoverHash = _cachedCoverHash;
            _cachedCoverDataUrl = null;
            _cachedCoverHash = null;
            _coverResolvedForCurrentSong = false;
            _trackChangedAtUtc = nowUtc;
            _clock.Reset(rawPosMs / 1000.0);
        }

        var (livePosMs, isDiscontinuity) = _clock.Update(rawPosMs, durationMs, lastUpdatedUtc, isPlaying, isAppleMusic);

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
        => string.IsNullOrWhiteSpace(title)
            ? string.Empty
            : $"{title.Trim().ToLowerInvariant()}|{artist.Trim().ToLowerInvariant()}";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _pollTimer?.Dispose(); } catch { }
        DetachSession(_currentSession);
        _currentSession = null;
        DetachManager();
        try { _syncLock.Dispose(); } catch { }
    }
}
