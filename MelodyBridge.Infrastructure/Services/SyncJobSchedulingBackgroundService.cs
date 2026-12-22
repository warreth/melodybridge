using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// Background service that runs sync jobs whose schedule is due. A
/// one-minute poll like AutoSyncBackgroundService; the per-job schedule
/// (preset or cron) decides what runs, jobs run one after another, and a
/// failing job never stops the others. Jobs only run while the app is
/// running: there is no separate daemon.
/// </summary>
public class SyncJobSchedulingBackgroundService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<SyncJobSchedulingBackgroundService> _logger;
    private readonly LoopHeartbeatStore? _heartbeats;

    /// <summary>Check cadence; each job's own schedule decides what is due.</summary>
    internal virtual TimeSpan PollInterval => TimeSpan.FromMinutes(1);

    public SyncJobSchedulingBackgroundService(
        IServiceProvider serviceProvider,
        ILogger<SyncJobSchedulingBackgroundService> logger,
        LoopHeartbeatStore? heartbeats = null)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _heartbeats = heartbeats;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Sync job scheduling service started");
        _heartbeats?.Beat(LoopHeartbeatStore.Keys.SyncJobScheduler);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PollInterval, stoppingToken);

                using var scope = _serviceProvider.CreateScope();
                var dbFactory = scope.ServiceProvider
                    .GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>();
                var runner = scope.ServiceProvider.GetRequiredService<ISyncJobRunner>();
                var ruleProfiles = await scope.ServiceProvider
                    .GetRequiredService<SyncRuleProfileStore>()
                    .GetAllAsync(stoppingToken);

                _heartbeats?.Beat(LoopHeartbeatStore.Keys.SyncJobScheduler);

                await using var db = await dbFactory.CreateDbContextAsync(stoppingToken);
                var jobs = await db.SyncJobs.AsNoTracking().ToListAsync(stoppingToken);

                foreach (var job in jobs)
                {
                    var schedule = SyncJobMapping.ScheduleOf(job);
                    if (schedule.Mode == Core.ScanScheduleMode.Manual)
                        continue;

                    // A never-run job is anchored at its creation time:
                    // it waits for its next natural fire instead of
                    // running within a minute of being saved. A job
                    // created while the app was off catches up on the
                    // first poll after startup. Rows from before the
                    // CreatedAt column have no anchor and stay due at
                    // once, exactly as they behaved before.
                    var anchor = job.LastRunAt ?? job.CreatedAt;
                    var lastRun = anchor is { } at
                        ? new DateTimeOffset(at, TimeSpan.Zero)
                        : DateTimeOffset.MinValue;
                    if (!schedule.IsDue(lastRun, DateTimeOffset.UtcNow))
                        continue;

                    try
                    {
                        _logger.LogDebug("Scheduled sync job '{Job}' starting", job.Name);
                        var result = await runner.RunJobAsync(
                            SyncJobMapping.MapToDomain(job, ruleProfiles), stoppingToken);
                        if (result.Status == SyncStatus.Failed)
                            _logger.LogWarning("Scheduled sync job '{Job}' failed: {Message}", job.Name, result.Message);
                        else
                            _logger.LogDebug("Scheduled sync job '{Job}' finished: {Message}", job.Name, result.Message);
                    }
                    catch (Exception ex)
                    {
                        // One broken job must not stop the others.
                        _logger.LogError(ex, "Scheduled sync job '{Job}' failed", job.Name);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Sync job schedule cycle failed");
            }
        }

        _logger.LogInformation("Sync job scheduling service stopped");
    }
}
