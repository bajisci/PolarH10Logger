namespace PolarH10.Protocol;

/// <summary>
/// Computes a live rolling short-term HRV (RMSSD in ms) from incoming R-R intervals
/// with basic physiological and gap artifact filtering.
/// </summary>
public sealed class HrvCalculator
{
    public const double MinValidRrMs = 300.0;
    public const double MaxValidRrMs = 2000.0;
    public const double MaxConsecutiveDiffMs = 250.0;
    public const double MaxBeatGapSeconds = 3.0;
    public const int MinPairsForEstimate = 5;

    private readonly TimeSpan _window;
    private readonly Queue<(DateTime Utc, double IntervalMs)> _beats = new();

    public HrvCalculator(TimeSpan? window = null)
    {
        _window = window ?? TimeSpan.FromSeconds(60);
    }

    public void Reset()
    {
        _beats.Clear();
    }

    public void AddBeat(DateTime utcTimestamp, double intervalMs)
    {
        if (intervalMs is < MinValidRrMs or > MaxValidRrMs)
            return;

        _beats.Enqueue((utcTimestamp, intervalMs));
        Prune(utcTimestamp);
    }

    /// <summary>
    /// Returns the rolling RMSSD in milliseconds over the active window,
    /// or null if fewer than <see cref="MinPairsForEstimate"/> valid consecutive beat pairs exist.
    /// </summary>
    public double? ComputeRmssdMs(DateTime utcNow)
    {
        Prune(utcNow);

        if (_beats.Count <= MinPairsForEstimate)
            return null;

        double sumSqDiff = 0.0;
        var validPairs = 0;
        (DateTime Utc, double IntervalMs)? prev = null;

        foreach (var beat in _beats)
        {
            if (prev.HasValue)
            {
                var gapSec = (beat.Utc - prev.Value.Utc).TotalSeconds;
                var diff = beat.IntervalMs - prev.Value.IntervalMs;

                if (gapSec >= 0.0 && gapSec <= MaxBeatGapSeconds && Math.Abs(diff) <= MaxConsecutiveDiffMs)
                {
                    sumSqDiff += diff * diff;
                    validPairs++;
                }
            }

            prev = beat;
        }

        return validPairs >= MinPairsForEstimate
            ? Math.Sqrt(sumSqDiff / validPairs)
            : null;
    }

    private void Prune(DateTime utcNow)
    {
        var cutoff = utcNow - _window;
        while (_beats.Count > 0 && _beats.Peek().Utc < cutoff)
            _beats.Dequeue();
    }
}
