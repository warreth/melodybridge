using System.Diagnostics;

using System.Globalization;

namespace MelodyBridge.Core;

/// <summary>
/// A remaining-time estimate over the most recent completions, not the whole
/// run. A slow first track should not poison the estimate for the rest of the
/// job. The model is shared by every progress surface in the UI.
/// </summary>
public sealed class RollingEta
{
    /// <summary>How many completion intervals the estimate averages.</summary>
    public const int SampleWindow = 12;

    /// <summary>No estimate is shown before this many samples exist.</summary>
    public const int MinimumSamples = 3;

    /// <summary>An estimate never promises less than this, so a nearly done
    /// job does not show a number that hits zero while work continues.</summary>
    public const double MinimumSeconds = 5;

    /// <summary>An estimate never promises more than six hours.</summary>
    public const double MaximumSeconds = 6 * 60 * 60;

    private static readonly long ClockOrigin = Stopwatch.GetTimestamp();
    private readonly Queue<double> _samples = new();
    private readonly Func<TimeSpan> _clock;
    private TimeSpan _startedAt;
    private TimeSpan _lastCompletionAt;
    private TimeSpan _pausedFor;
    private TimeSpan? _pausedAt;

    /// <summary>The default clock is the monotonic stopwatch, never wall time.</summary>
    public RollingEta(Func<TimeSpan>? clock = null)
        => _clock = clock ?? (() => Stopwatch.GetElapsedTime(ClockOrigin));

    public int Total { get; private set; }
    public int Done { get; private set; }
    public int Failed { get; private set; }
    public int Processed => Done + Failed;
    public bool IsComplete => Total > 0 && Processed >= Total;
    public bool IsPaused => _pausedAt is not null;

    /// <summary>Time spent on the job, paused periods excluded.</summary>
    public TimeSpan Elapsed
    {
        get
        {
            var now = _clock();
            var paused = _pausedAt is { } at ? now - at : TimeSpan.Zero;
            return now - _startedAt - _pausedFor - paused;
        }
    }

    /// <summary>Starts or restarts a job with its known total. Zero means the
    /// total is not known yet and the caller shows an indeterminate bar.</summary>
    public void Start(int total)
    {
        var now = _clock();
        Total = Math.Max(0, total);
        Done = 0;
        Failed = 0;
        _samples.Clear();
        _startedAt = now;
        _lastCompletionAt = now;
        _pausedFor = TimeSpan.Zero;
        _pausedAt = null;
    }

    /// <summary>Freezes the clock and stops sampling while the job is paused.</summary>
    public void Pause()
    {
        if (_pausedAt is not null) return;
        _pausedAt = _clock();
    }

    /// <summary>Continues the clock. Paused time is not one huge item sample.</summary>
    public void Resume()
    {
        if (_pausedAt is not { } paused) return;
        var now = _clock();
        _pausedFor += now - paused;
        _pausedAt = null;
        _lastCompletionAt = now;
    }

    /// <summary>Records one finished item and the interval it took.</summary>
    public void Complete(bool failed = false)
    {
        var now = _clock();
        if (_pausedAt is not null)
        {
            // A completion that races a pause still counts, but its interval
            // would include frozen time, so it is not a sample.
            _lastCompletionAt = now;
        }
        else
        {
            var seconds = (now - _lastCompletionAt).TotalSeconds;
            _lastCompletionAt = now;
            if (seconds > 0 && seconds <= 600)
            {
                if (_samples.Count == SampleWindow) _samples.Dequeue();
                _samples.Enqueue(seconds);
            }
        }

        if (failed) Failed++;
        else Done++;
    }

    /// <summary>The current estimate, or null while the model is still
    /// estimating. Failed attempts count as processed because they spent time.</summary>
    public TimeSpan? Remaining => RemainingAfter(Elapsed);

    /// <summary>Remaining time from a supplied elapsed value, for tests and
    /// surfaces that already track their own clock.</summary>
    public TimeSpan? RemainingAfter(TimeSpan elapsed)
    {
        if (Total <= 0) return null;
        var processed = Processed;
        if (processed >= Total) return TimeSpan.Zero;

        double secondsPerItem;
        if (_samples.Count >= MinimumSamples)
        {
            secondsPerItem = _samples.Average();
        }
        else if (processed > 0 && elapsed >= TimeSpan.FromSeconds(10))
        {
            // The first two tracks can be slow on the network; after ten
            // seconds an overall pace is better than no estimate at all.
            secondsPerItem = elapsed.TotalSeconds / processed;
        }
        else
        {
            return null;
        }

        var remaining = Total - processed;
        return TimeSpan.FromSeconds(Math.Clamp(
            secondsPerItem * remaining, MinimumSeconds, MaximumSeconds));
    }

    public double AverageSeconds
        => _samples.Count == 0 ? 0 : _samples.Average();

    /// <summary>Time since the last completion; a long gap marks the job stalled.</summary>
    public TimeSpan SinceLastCompletion
        => _pausedAt is { } paused
            ? paused - _lastCompletionAt
            : _clock() - _lastCompletionAt;

    /// <summary>True when a running job has not finished an item for long
    /// enough that its estimate can no longer be trusted.</summary>
    public bool IsStalled
        => !IsPaused
           && !IsComplete
           && Total > 0
           && SinceLastCompletion > TimeSpan.FromSeconds(
               Math.Max(30, 3 * AverageSeconds));
}

/// <summary>The words every progress surface uses for the same state.</summary>
public static class ProgressEtaText
{
    /// <summary>The ETA slot. A finished job reports elapsed time instead of a
    /// countdown that would hit zero while the run is still closing.</summary>
    public static string FormatEta(TimeSpan? eta, bool isComplete, TimeSpan elapsed)
    {
        if (isComplete) return $"Done in {FormatElapsed(elapsed)}";
        if (eta is null) return "Estimating";

        var seconds = eta.Value.TotalSeconds;
        if (seconds <= 0) return "Finishing";
        if (seconds < 45) return "under a minute left";
        if (seconds < 600)
        {
            var halfMinutes = Math.Round(seconds / 30.0) * 30;
            return string.Format(
                CultureInfo.InvariantCulture,
                "about {0:0.#} min left",
                halfMinutes / 60.0);
        }

        var minutes = (int)Math.Round(seconds / 60.0);
        if (minutes < 60) return $"about {minutes} min left";
        var hours = minutes / 60;
        var rest = minutes % 60;
        return rest == 0
            ? $"about {hours} h left"
            : $"about {hours} h {rest} min left";
    }

    /// <summary>The label for one model, including its paused, stalled and
    /// complete states. Between completions the remaining count does not
    /// change, so the same label stays on screen.</summary>
    public static string LabelFor(RollingEta eta, bool stopping = false)
    {
        if (stopping) return "Stopping";
        if (eta.IsPaused) return "Paused";
        if (eta.IsComplete) return $"Done in {FormatElapsed(eta.Elapsed)}";
        if (eta.IsStalled) return "Still working";
        return FormatEta(eta.Remaining, false, eta.Elapsed);
    }

    public static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.FromMinutes(1))
            return $"{Math.Max(0, (int)elapsed.TotalSeconds)} s";
        if (elapsed < TimeSpan.FromHours(1))
        {
            var minutes = (int)elapsed.TotalMinutes;
            var seconds = elapsed.Seconds;
            return seconds == 0 ? $"{minutes} min" : $"{minutes} min {seconds} s";
        }

        var hours = (int)elapsed.TotalHours;
        var rest = elapsed.Minutes;
        return rest == 0 ? $"{hours} h" : $"{hours} h {rest} min";
    }
}
