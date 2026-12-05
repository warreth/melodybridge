namespace MelodyBridge.Server.Components.Shared;

/// <summary>The state the shared progress reporter draws.</summary>
public enum ProgressReporterState
{
    Running,
    Indeterminate,
    Paused,
    Stalled,
    Complete,
    Failed,
}

/// <summary>One named phase in a job, such as Search, Download, Verify.</summary>
public enum ProgressStageState
{
    Pending,
    Active,
    Done,
    Failed,
}

public sealed record ProgressStage(
    string Label,
    ProgressStageState State = ProgressStageState.Pending);
