namespace AppleMusicLyrics.Services;

/// <summary>
/// Interval-intersection playback clock tailored for Windows Apple Music SMTC.
///
/// Windows Apple Music publishes floor(true_position) (whole integer seconds) on a ~1.022s cadence,
/// lagging speaker audio by ~500ms (floor bias) + ~1000ms (SMTC audio-pipeline lag) = ~1500ms total.
/// By intersecting the exact bounds [reportedSec - publishSec, reportedSec + 1.0 - publishSec)
/// across consecutive reports and applying the measured Apple Music audio-lead baseline, this clock:
///   1. Eliminates the ~1500ms systematic lag so globalOffsetMs=0 is naturally in sync.
///   2. Eliminates 0..1s sawtooth backward jumps that previously caused AMLL interlude dots (...) to flicker.
/// </summary>
public sealed class AppleMusicClock
{
    private const int MaxBounds = 64;
    private const double BoundSlackSec = 0.012;
    private const double DiscontinuitySec = 1.6;
    private const double MaxPublishAgeSec = 2.5;

    // Measured Windows Apple Music SMTC-to-speaker pipeline lead (on top of +0.5s floor recovery -> ~1.5s total)
    private const double AppleMusicPipelineLeadSec = 1.0;

    private readonly List<(double Low, double High)> _bounds = new();
    private double _lastRawPosSec = -1;
    private DateTimeOffset _lastPublishUtc = DateTimeOffset.MinValue;
    private double _estimatedOffsetSec; // truePosSec - monotonicSec
    private bool _hasEstimate;
    private double _pausedPosSec;

    private readonly long _epochTicks = Environment.TickCount64;

    private double NowMonoSec() => (Environment.TickCount64 - _epochTicks) / 1000.0;

    public void Reset(double initialPosSec = 0)
    {
        _bounds.Clear();
        _lastRawPosSec = -1;
        _lastPublishUtc = DateTimeOffset.MinValue;
        _hasEstimate = false;
        _pausedPosSec = Math.Max(0, initialPosSec);
    }

    public (double PositionMs, bool IsDiscontinuity) Update(
        double rawPosMs,
        double durationMs,
        DateTimeOffset lastUpdatedUtc,
        bool isPlaying,
        bool isAppleMusic)
    {
        double nowMono = NowMonoSec();
        double rawSec = Math.Max(0, rawPosMs / 1000.0);
        double durSec = Math.Max(0, durationMs / 1000.0);
        var nowUtc = DateTimeOffset.UtcNow;

        if (!isPlaying)
        {
            // When paused, preserve smooth position unless raw position jumped (user scrubbed while paused)
            bool seekWhilePaused = _hasEstimate && Math.Abs(rawSec - _pausedPosSec) > 1.5;
            if (!_hasEstimate || seekWhilePaused)
            {
                _pausedPosSec = rawSec;
                _bounds.Clear();
                _hasEstimate = true;
            }
            return (Math.Clamp(_pausedPosSec * 1000.0, 0, durSec > 0 ? durationMs : double.MaxValue), seekWhilePaused);
        }

        // Non-Apple Music players (e.g. Spotify/Edge) typically report exact ms timestamps
        if (!isAppleMusic)
        {
            double elapsed = lastUpdatedUtc != DateTimeOffset.MinValue
                ? Math.Clamp((nowUtc - lastUpdatedUtc).TotalSeconds, 0, 3600)
                : 0;
            double est = rawSec + elapsed;
            bool disc = _hasEstimate && Math.Abs(est - (nowMono + _estimatedOffsetSec)) > DiscontinuitySec;
            _estimatedOffsetSec = est - nowMono;
            _hasEstimate = true;
            _pausedPosSec = est;
            return (Math.Clamp(est * 1000.0, 0, durSec > 0 ? durationMs : double.MaxValue), disc);
        }

        // Check if this is a freshly updated SMTC publish
        bool isFreshPublish = lastUpdatedUtc != DateTimeOffset.MinValue
            && (lastUpdatedUtc != _lastPublishUtc || Math.Abs(rawSec - _lastRawPosSec) > 0.01);

        double publishAgeSec = lastUpdatedUtc != DateTimeOffset.MinValue
            ? (nowUtc - lastUpdatedUtc).TotalSeconds
            : double.MaxValue;

        bool isDiscontinuity = false;

        if (isFreshPublish && publishAgeSec >= -0.25 && publishAgeSec <= MaxPublishAgeSec)
        {
            _lastPublishUtc = lastUpdatedUtc;
            _lastRawPosSec = rawSec;

            double publishMono = nowMono - Math.Max(0, publishAgeSec);
            // Because Apple Music publishes floor(true_position), true(publishMono) ∈ [rawSec, rawSec + 1.0)
            // Plus the systematic Apple Music pipeline lead (~1.0s)
            double newLow = rawSec + AppleMusicPipelineLeadSec - publishMono;
            double newHigh = rawSec + 1.0 + AppleMusicPipelineLeadSec - publishMono;

            if (_hasEstimate)
            {
                double currentEstAtPub = publishMono + _estimatedOffsetSec;
                double expectedCenter = rawSec + 0.5 + AppleMusicPipelineLeadSec;
                if (Math.Abs(expectedCenter - currentEstAtPub) > DiscontinuitySec)
                {
                    // Genuine user seek or sudden jump
                    _bounds.Clear();
                    isDiscontinuity = true;
                }
            }

            // Intersect with existing consistent bounds; evict oldest conflicting bounds if needed
            _bounds.Add((newLow, newHigh));
            while (_bounds.Count > MaxBounds)
                _bounds.RemoveAt(0);

            while (_bounds.Count > 1)
            {
                double maxLow = _bounds.Max(b => b.Low);
                double minHigh = _bounds.Min(b => b.High);
                if (maxLow <= minHigh + BoundSlackSec)
                    break;
                // Evict oldest bound that contradicts newer reports
                _bounds.RemoveAt(0);
            }

            double finalLow = _bounds.Max(b => b.Low);
            double finalHigh = _bounds.Min(b => b.High);
            double targetOffset = (finalLow + finalHigh) * 0.5;

            if (!_hasEstimate || isDiscontinuity)
            {
                _estimatedOffsetSec = targetOffset;
                _hasEstimate = true;
            }
            else
            {
                // Gently blend small refinements so we never cause a sudden backward step
                double diff = targetOffset - _estimatedOffsetSec;
                _estimatedOffsetSec += Math.Clamp(diff * 0.35, -0.08, 0.15);
            }
        }
        else if (!_hasEstimate)
        {
            // Initial estimate before a fresh tick arrives
            double elapsed = publishAgeSec >= 0 && publishAgeSec < 3600 ? publishAgeSec : 0;
            double initPos = rawSec + 0.5 + AppleMusicPipelineLeadSec + elapsed;
            _estimatedOffsetSec = initPos - nowMono;
            _hasEstimate = true;
        }

        double liveSec = Math.Max(0, nowMono + _estimatedOffsetSec);
        if (durSec > 0 && liveSec > durSec)
            liveSec = durSec;

        _pausedPosSec = liveSec;
        return (liveSec * 1000.0, isDiscontinuity);
    }
}
