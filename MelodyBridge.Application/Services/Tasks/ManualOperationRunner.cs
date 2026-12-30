using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Application.Services.Tasks;

/// <summary>
/// Thread-safe singleton implementation of <see cref="IManualOperationRunner"/>.
/// Retains finished snapshots for a bounded window so returning users see the
/// outcome even if the operation finished while they were on another page.
/// </summary>
public sealed class ManualOperationRunner : IManualOperationRunner
{
    public static readonly TimeSpan RetentionWindow = TimeSpan.FromMinutes(15);
    public const int MaxRetainedEntries = 200;

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<ManualOperationRunner> _logger;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public event Action? Changed;

    public ManualOperationRunner(
        IServiceScopeFactory scopes,
        ILogger<ManualOperationRunner>? logger = null)
    {
        _scopes = scopes;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<ManualOperationRunner>.Instance;
    }

    private sealed class Entry
    {
        public required string Key { get; init; }
        public required string Title { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public required DateTimeOffset StartedAtUtc { get; init; }
        public ManualOperationState State { get; set; } = ManualOperationState.Running;
        public DateTimeOffset? FinishedAtUtc { get; set; }
        public ManualOperationProgress? Progress { get; set; }
        public string? Summary { get; set; }
        public string? Error { get; set; }
        public object? Result { get; set; }
        public long LastNotifyTicks;
        public TaskCompletionSource Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualOperationSnapshot ToSnapshot() => new(
            Key,
            Title,
            State,
            StartedAtUtc,
            FinishedAtUtc,
            Progress,
            Summary,
            Error,
            Result);
    }

    private sealed class ThrottledProgress(Entry entry, Action notify) : IProgress<ManualOperationProgress>
    {
        public void Report(ManualOperationProgress value)
        {
            entry.Progress = value;
            var now = DateTime.UtcNow.Ticks;
            var last = Interlocked.Read(ref entry.LastNotifyTicks);
            var isTerminal = value.Total > 0 && value.Done + value.Failed >= value.Total;
            if (isTerminal || last == 0 || now - last > TimeSpan.FromMilliseconds(200).Ticks)
            {
                Interlocked.Exchange(ref entry.LastNotifyTicks, now);
                notify();
            }
        }
    }

    public bool TryStart<TResult>(
        string key,
        string title,
        Func<IServiceProvider, IProgress<ManualOperationProgress>, CancellationToken, Task<TResult>> work,
        Func<TResult, string?>? summarize = null)
        => TryStart(key, title, async (sp, progress, ct) =>
        {
            var result = await work(sp, progress, ct).ConfigureAwait(false);
            return new ManualOperationOutcome(summarize?.Invoke(result), result);
        });

    public bool TryStart(
        string key,
        string title,
        Func<IServiceProvider, IProgress<ManualOperationProgress>, CancellationToken, Task<ManualOperationOutcome>> work)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("Operation key cannot be empty.", nameof(key));

        Prune();

        var entry = new Entry
        {
            Key = key,
            Title = string.IsNullOrWhiteSpace(title) ? key : title,
            Cts = new CancellationTokenSource(),
            StartedAtUtc = DateTimeOffset.UtcNow,
        };

        while (true)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                if (existing.State == ManualOperationState.Running)
                {
                    entry.Cts.Dispose();
                    return false;
                }
                if (_entries.TryUpdate(key, entry, existing))
                    break;
            }
            else if (_entries.TryAdd(key, entry))
            {
                break;
            }
        }

        _ = Task.Run(() => RunEntryAsync(entry, work));
        NotifyChanged();
        return true;
    }

    public bool Stop(string key)
    {
        if (_entries.TryGetValue(key, out var entry) && entry.State == ManualOperationState.Running)
        {
            try { entry.Cts.Cancel(); } catch (ObjectDisposedException) { }
            return true;
        }
        return false;
    }

    public bool IsRunning(string key)
        => _entries.TryGetValue(key, out var entry) && entry.State == ManualOperationState.Running;

    public bool IsAnyRunning(string keyPrefix)
        => _entries.Values.Any(e => e.State == ManualOperationState.Running
            && e.Key.StartsWith(keyPrefix, StringComparison.Ordinal));

    public ManualOperationSnapshot? Get(string key)
    {
        Prune();
        return _entries.TryGetValue(key, out var entry) ? entry.ToSnapshot() : null;
    }

    public IReadOnlyList<ManualOperationSnapshot> GetByPrefix(string keyPrefix)
    {
        Prune();
        return _entries.Values
            .Where(e => e.Key.StartsWith(keyPrefix, StringComparison.Ordinal))
            .OrderByDescending(e => e.StartedAtUtc)
            .Select(e => e.ToSnapshot())
            .ToList();
    }

    public IReadOnlyList<ManualOperationSnapshot> GetRunning()
        => _entries.Values
            .Where(e => e.State == ManualOperationState.Running)
            .OrderBy(e => e.StartedAtUtc)
            .Select(e => e.ToSnapshot())
            .ToList();

    public async Task WaitForAsync(string key, CancellationToken ct = default)
    {
        if (!_entries.TryGetValue(key, out var entry)) return;
        await entry.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    public void Dismiss(string key)
    {
        if (_entries.TryGetValue(key, out var entry) && entry.State != ManualOperationState.Running)
        {
            _entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
            NotifyChanged();
        }
    }

    private async Task RunEntryAsync(
        Entry entry,
        Func<IServiceProvider, IProgress<ManualOperationProgress>, CancellationToken, Task<ManualOperationOutcome>> work)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var progress = new ThrottledProgress(entry, NotifyChanged);
            var outcome = await work(scope.ServiceProvider, progress, entry.Cts.Token).ConfigureAwait(false);
            entry.Result = outcome.Result;
            entry.Summary = outcome.Summary;
            entry.State = entry.Cts.IsCancellationRequested
                ? ManualOperationState.Cancelled
                : ManualOperationState.Succeeded;
            if (entry.State == ManualOperationState.Cancelled && string.IsNullOrWhiteSpace(entry.Summary))
                entry.Summary = "Stopped.";
        }
        catch (OperationCanceledException) when (entry.Cts.IsCancellationRequested)
        {
            entry.State = ManualOperationState.Cancelled;
            entry.Summary = "Stopped.";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Manual operation {Key} ({Title}) failed", entry.Key, entry.Title);
            entry.State = ManualOperationState.Failed;
            entry.Error = ex.Message;
            entry.Summary = ex.Message;
        }
        finally
        {
            entry.FinishedAtUtc = DateTimeOffset.UtcNow;
            entry.Cts.Dispose();
            entry.Completion.TrySetResult();
            Prune();
            NotifyChanged();
        }
    }

    private void Prune()
    {
        var cutoff = DateTimeOffset.UtcNow - RetentionWindow;
        var finished = _entries.Values
            .Where(e => e.State != ManualOperationState.Running)
            .ToList();

        foreach (var entry in finished)
        {
            if (entry.FinishedAtUtc is { } done && done < cutoff)
                _entries.TryRemove(new KeyValuePair<string, Entry>(entry.Key, entry));
        }

        if (_entries.Count > MaxRetainedEntries)
        {
            var excess = _entries.Values
                .Where(e => e.State != ManualOperationState.Running)
                .OrderBy(e => e.FinishedAtUtc ?? DateTimeOffset.MinValue)
                .Take(_entries.Count - MaxRetainedEntries);
            foreach (var entry in excess)
                _entries.TryRemove(new KeyValuePair<string, Entry>(entry.Key, entry));
        }
    }

    private void NotifyChanged()
    {
        var handlers = Changed;
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action)handler)();
            }
            catch
            {
                // A disposed Blazor listener must never break the background runner.
            }
        }
    }
}
