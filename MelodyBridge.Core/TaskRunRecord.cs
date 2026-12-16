namespace MelodyBridge.Core;

/// <summary>
/// One finished background task run, as the history store keeps it.
/// Outcome is one of <see cref="TaskRunOutcomes"/>; Trigger is "manual"
/// or "schedule".
/// </summary>
public sealed record TaskRunRecord(
    string TaskKey,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset FinishedAtUtc,
    string Outcome,
    string? Summary,
    string Trigger)
{
    public TimeSpan Duration => FinishedAtUtc - StartedAtUtc;
}

/// <summary>Stable outcome and trigger words for persisted task runs.</summary>
public static class TaskRunOutcomes
{
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public const string Manual = "manual";
    public const string Schedule = "schedule";
}

/// <summary>
/// The seam Infrastructure schedulers use to record a scheduled pass
/// without referencing Application: the Application history store
/// implements it, and a scheduler resolves it when present.
/// </summary>
public interface ITaskRunRecorder
{
    Task RecordRunAsync(TaskRunRecord record, CancellationToken ct = default);
}
