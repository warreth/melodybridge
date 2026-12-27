namespace MelodyBridge.Application.Services.Tasks;

/// <summary>Lifecycle state of a manual background operation.</summary>
public enum ManualOperationState
{
    Running,
    Succeeded,
    Failed,
    Cancelled,
}

/// <summary>Live progress reported by a running manual operation.</summary>
public sealed record ManualOperationProgress(
    int Done,
    int Total,
    string? Current = null,
    string? Phase = null,
    int Failed = 0);

/// <summary>Snapshot of one running or recently finished manual operation.</summary>
public sealed record ManualOperationSnapshot(
    string Key,
    string Title,
    ManualOperationState State,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? FinishedAtUtc,
    ManualOperationProgress? Progress,
    string? Summary,
    string? Error,
    object? Result)
{
    public bool IsRunning => State == ManualOperationState.Running;

    public TResult? ResultAs<TResult>() => Result is TResult typed ? typed : default;
}

/// <summary>Outcome returned by a manual operation delegate.</summary>
public sealed record ManualOperationOutcome(string? Summary = null, object? Result = null);

/// <summary>
/// Singleton runner for manual user-triggered actions (syncs, imports, previews,
/// pushes, retries, maintenance). Operations run in their own DI scope on a
/// runner-owned CancellationTokenSource so navigating away or closing a browser
/// tab never cancels them, and returning to a page restores live progress and
/// recent completion state.
/// </summary>
public interface IManualOperationRunner
{
    /// <summary>Raised whenever an operation starts, reports progress, finishes, or is dismissed.</summary>
    event Action? Changed;

    /// <summary>Starts an operation if no run with the same key is currently active.</summary>
    bool TryStart(
        string key,
        string title,
        Func<IServiceProvider, IProgress<ManualOperationProgress>, CancellationToken, Task<ManualOperationOutcome>> work);

    /// <summary>Starts a typed operation if no run with the same key is currently active.</summary>
    bool TryStart<TResult>(
        string key,
        string title,
        Func<IServiceProvider, IProgress<ManualOperationProgress>, CancellationToken, Task<TResult>> work,
        Func<TResult, string?>? summarize = null);

    /// <summary>Requests cooperative cancellation for an active operation.</summary>
    bool Stop(string key);

    /// <summary>True if an operation with this key is currently running.</summary>
    bool IsRunning(string key);

    /// <summary>True if any running operation key starts with the prefix.</summary>
    bool IsAnyRunning(string keyPrefix);

    /// <summary>Returns the current or most recent retained snapshot for the key.</summary>
    ManualOperationSnapshot? Get(string key);

    /// <summary>Returns snapshots whose key starts with the prefix, newest first.</summary>
    IReadOnlyList<ManualOperationSnapshot> GetByPrefix(string keyPrefix);

    /// <summary>Returns all currently running operations, oldest first.</summary>
    IReadOnlyList<ManualOperationSnapshot> GetRunning();

    /// <summary>Waits for the active run for this key to finish, if one is running.</summary>
    Task WaitForAsync(string key, CancellationToken ct = default);

    /// <summary>Clears a completed snapshot so the UI stops displaying its banner.</summary>
    void Dismiss(string key);
}
