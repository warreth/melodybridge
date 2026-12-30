using MelodyBridge.Core;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// One priority-aware slot pool shared by every track download in the
/// process: playlist runs, single-row clicks, manual picks, link downloads,
/// and external API requests. Manual downloads (High) and regular playlist
/// syncs (Normal) always wake ahead of background discovery prefetches (Low).
/// </summary>
public sealed class DownloadThrottle
{
    /// <summary>Used when the setting row is missing or unreadable.</summary>
    public const int DefaultLimit = 2;

    private readonly SettingsStore? _settings;
    private readonly SemaphoreSlim _configureLock = new(1, 1);
    private readonly object _lock = new();
    private readonly Queue<Waiter>[] _queues =
    {
        new(), // High
        new(), // Normal
        new(), // Low
    };
    private int _limit;
    private int _inUse;
    private bool _configured;
    private int _waiters;

    public DownloadThrottle(SettingsStore settings)
        : this(settings, DefaultLimit, configured: false)
    {
    }

    /// <summary>Test seam: a fixed limit with no settings read.</summary>
    internal DownloadThrottle(int limit)
        : this(null, Math.Clamp(limit, 1, 8), configured: true)
    {
    }

    private DownloadThrottle(SettingsStore? settings, int limit, bool configured)
    {
        _settings = settings;
        _limit = limit;
        _configured = configured;
    }

    /// <summary>The limit in force for new acquisitions.</summary>
    public int Limit
    {
        get { lock (_lock) return _limit; }
    }

    /// <summary>Test seam: how many callers are waiting for a slot.</summary>
    internal int Waiters => Volatile.Read(ref _waiters);

    /// <summary>Applies a new limit to downloads that start from now on.</summary>
    public void Configure(int limit)
    {
        limit = Math.Clamp(limit, 1, 8);
        List<Waiter>? toWake = null;
        lock (_lock)
        {
            _configured = true;
            _limit = limit;
            toWake = DequeueNextLocked();
        }
        WakeAll(toWake);
    }

    /// <summary>Takes one normal-priority slot; dispose the result to give it back.</summary>
    public Task<IDisposable> AcquireAsync(CancellationToken ct) =>
        AcquireAsync(DownloadPriority.Normal, ct);

    /// <summary>Takes one slot with explicit priority; dispose the result to give it back.</summary>
    public async Task<IDisposable> AcquireAsync(DownloadPriority priority, CancellationToken ct)
    {
        await EnsureConfiguredAsync(ct);
        ct.ThrowIfCancellationRequested();

        Waiter? waiter = null;
        lock (_lock)
        {
            if (_inUse < _limit && !HasHigherOrEqualWaiterLocked(priority))
            {
                _inUse++;
                return new Slot(this);
            }

            waiter = new Waiter(priority);
            _queues[(int)priority].Enqueue(waiter);
            Interlocked.Increment(ref _waiters);
        }

        using var reg = ct.CanBeCanceled
            ? ct.Register(static state => ((Waiter)state!).TryCancel(), waiter)
            : default;

        try
        {
            var acquired = await waiter.Completion.Task.ConfigureAwait(false);
            if (!acquired)
            {
                throw new OperationCanceledException(ct);
            }
            return new Slot(this);
        }
        finally
        {
            if (waiter.MarkFinished())
            {
                Interlocked.Decrement(ref _waiters);
            }
        }
    }

    private void ReleaseSlot()
    {
        List<Waiter>? toWake;
        lock (_lock)
        {
            if (_inUse > 0) _inUse--;
            toWake = DequeueNextLocked();
        }
        WakeAll(toWake);
    }

    private bool HasHigherOrEqualWaiterLocked(DownloadPriority priority)
    {
        var maxIndex = (int)priority;
        for (var i = 0; i <= maxIndex; i++)
        {
            var q = _queues[i];
            while (q.Count > 0 && q.Peek().IsCancelled)
            {
                q.Dequeue();
            }
            if (q.Count > 0) return true;
        }
        return false;
    }

    private List<Waiter>? DequeueNextLocked()
    {
        List<Waiter>? toWake = null;
        while (_inUse < _limit)
        {
            Waiter? next = null;
            for (var i = 0; i < _queues.Length; i++)
            {
                while (_queues[i].Count > 0)
                {
                    var candidate = _queues[i].Dequeue();
                    if (candidate.IsCancelled)
                    {
                        continue;
                    }
                    next = candidate;
                    break;
                }
                if (next is not null) break;
            }

            if (next is null) break;
            if (!next.TryClaim()) continue;

            _inUse++;
            toWake ??= new List<Waiter>();
            toWake.Add(next);
        }
        return toWake;
    }

    private static void WakeAll(List<Waiter>? waiters)
    {
        if (waiters is null) return;
        foreach (var waiter in waiters)
        {
            waiter.Completion.TrySetResult(true);
        }
    }

    private async Task EnsureConfiguredAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            if (_configured) return;
        }

        await _configureLock.WaitAsync(ct);
        try
        {
            lock (_lock)
            {
                if (_configured) return;
            }

            var limit = DefaultLimit;
            if (_settings is not null)
            {
                try
                {
                    var raw = await _settings.GetAsync(
                        "download_max_concurrent", DefaultLimit.ToString(), ct);
                    if (int.TryParse(raw, out var parsed)) limit = parsed;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // A settings read must never block a download; the
                    // default limit is a safe answer.
                }
            }
            Configure(limit);
        }
        finally
        {
            _configureLock.Release();
        }
    }

    private sealed class Waiter
    {
        private int _state; // 0 = waiting, 1 = claimed, 2 = cancelled
        private int _decremented;

        public Waiter(DownloadPriority priority)
        {
            Priority = priority;
            Completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public DownloadPriority Priority { get; }
        public TaskCompletionSource<bool> Completion { get; }
        public bool IsCancelled => Volatile.Read(ref _state) == 2;

        public bool TryClaim() => Interlocked.CompareExchange(ref _state, 1, 0) == 0;

        public void TryCancel()
        {
            if (Interlocked.CompareExchange(ref _state, 2, 0) == 0)
            {
                Completion.TrySetResult(false);
            }
        }

        public bool MarkFinished() => Interlocked.CompareExchange(ref _decremented, 1, 0) == 0;
    }

    private sealed class Slot(DownloadThrottle owner) : IDisposable
    {
        private DownloadThrottle? _owner = owner;

        public void Dispose()
            => Interlocked.Exchange(ref _owner, null)?.ReleaseSlot();
    }
}
