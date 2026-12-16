using MelodyBridge.Application.Services.Tasks;
using MelodyBridge.Infrastructure.Services;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Server.Services;

/// <summary>
/// The Needs attention repair as a Tasks page job. It builds the same
/// plan the Attention page Fix all button builds (every group step plus
/// a re-sync of each resyncable playlist) and hands it to the same
/// runner, so a manual run here and a Fix all click there are one code
/// path. The Attention page passes its mode as the run argument:
/// "safe" (Simple mode: only safe fixes) or "playlists-only" (the
/// re-sync button); no argument runs the full plan. Stop cancels the
/// runner cooperatively.
/// </summary>
public sealed class AttentionRepairTask(
    IAttentionRepairRunner runner,
    AttentionService attention,
    ILogger<AttentionRepairTask> logger) : IBackgroundTask
{
    public string Id => "attention-repair";
    public string Title => "Attention repair";
    public string Description =>
        "Runs the Needs attention fixes in the background: retries, quality reviews, hardlinks, archive copies and playlist re-syncs.";
    public bool CanStart => true;
    public string ScheduleLabel => "Manual only";

    public bool IsRunningExternally => runner.IsRunning;

    public TaskProgress? LiveProgress
    {
        get
        {
            var current = runner.Current;
            return current is null
                ? null
                : new TaskProgress(current.Processed, current.Total, current.Current, current.Summary);
        }
    }

    public Task<TaskRunResult> RunAsync(CancellationToken ct, IProgress<TaskProgress> progress)
        => RunAsync(ct, progress, null);

    public async Task<TaskRunResult> RunAsync(
        CancellationToken ct, IProgress<TaskProgress> progress, string? argument)
    {
        var snapshot = await attention.GetAsync(ct);
        var steps = argument == "playlists-only"
            ? new List<AttentionRepairStep>()
            : snapshot.Groups
                .Where(group => group.Tracks.Count > 0
                    && (argument != "safe" || AttentionFixPolicy.IsSafeAutoFix(group.Kind)))
                .Select(group => new AttentionRepairStep(
                    AttentionFixPolicy.ForKind(group.Kind),
                    group.Tracks.Select(track => track.TrackId).ToList()))
                .ToList();
        var playlists = snapshot.Playlists
            .Where(playlist => !string.IsNullOrWhiteSpace(playlist.SourceUrl)
                && !playlist.SourceUrl.StartsWith("spotify:import:", StringComparison.OrdinalIgnoreCase))
            .Select(playlist => new AttentionRepairPlaylist(playlist.Name, playlist.SourceUrl!))
            .ToList();
        var plan = new AttentionRepairPlan(steps, playlists);
        if (plan.Total <= 0)
            return new TaskRunResult("Nothing needs attention.");

        using var stopRegistration = ct.Register(() => runner.Stop());
        if (!runner.Start(plan))
        {
            throw new InvalidOperationException(
                runner.IsRunning
                    ? "A repair is already running."
                    : "The repair could not be started.");
        }

        while (runner.Current is { State: AttentionRepairState.Running })
        {
            if (LiveProgress is { } live) progress.Report(live);
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }

        var finished = runner.Current;
        logger.LogInformation(
            "Attention repair task finished in state {State}: {Summary}",
            finished?.State, finished?.Summary);
        return finished?.State switch
        {
            AttentionRepairState.Finished => new TaskRunResult(
                finished.Summary ?? "Repair finished."),
            AttentionRepairState.Stopped => throw new OperationCanceledException(
                finished.Summary ?? "Stopped."),
            AttentionRepairState.Failed => throw new InvalidOperationException(
                finished.Summary ?? "The repair failed."),
            _ => new TaskRunResult(finished?.Summary ?? "Repair finished."),
        };
    }
}
