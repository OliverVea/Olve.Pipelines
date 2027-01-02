using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Shared;
using Olve.Pipelines.Sources;

namespace Olve.Pipelines.Pipelines.Scheduling;

/// <summary>
/// Event entry points of the scheduler; each takes the scheduling lock. Transient. A failure is logged
/// here with the run it was advancing and not rethrown: the event would hand it to the store event
/// sink without those ids, and <see cref="RunSweep"/> advances the run again within a minute.
/// </summary>
public class RunSchedulingHandler(
    StageScheduler scheduler,
    SwitchService switches,
    RunSchedulingLock schedulingLock,
    ILogger<RunSchedulingHandler> logger)
{
    public void HandleRunAdded(Run run)
    {
        try
        {
            scheduler.Advance(run.Id);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not schedule new run #{RunNumber} ('{RunId}') of pipeline '{PipelineId}'; the run sweep retries it within a minute",
                run.Number, run.Id, run.PipelineId);
        }
    }

    /// <summary>An attempt reached a terminal status: advance its run, then check a pending drain (in
    /// that order, under the lock, so a drain never completes between a stage settling and the next
    /// stage being scheduled).</summary>
    public void HandleAttemptFinished(Attempt attempt)
    {
        try
        {
            schedulingLock.Run(() =>
            {
                scheduler.Advance(attempt.RunId);
                // A rollback may be waiting for this attempt to end.
                scheduler.AdvanceRollback(attempt.PipelineId);
                switches.TryCompleteDrain(attempt.PipelineId);
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not advance run #{RunNumber} ('{RunId}') of pipeline '{PipelineId}' after attempt {AttemptNumber} of step '{StepName}' ('{AttemptId}') finished as {AttemptStatus}; the run sweep retries it within a minute",
                attempt.RunNumber, attempt.RunId, attempt.PipelineId, attempt.Number, attempt.StepName, attempt.Id, attempt.Status.Discriminator());
        }
    }

    /// <summary>An attempt was added: older paused runs it overtakes are superseded now, not when they are unpaused.</summary>
    public void HandleAttemptAdded(Attempt attempt)
    {
        try
        {
            scheduler.AdvancePausedBefore(attempt.PipelineId, attempt.RunNumber);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not advance the paused runs of pipeline '{PipelineId}' before run #{RunNumber} after step '{StepName}' was added; the run sweep retries them within a minute",
                attempt.PipelineId, attempt.RunNumber, attempt.StepName);
        }
    }

    /// <summary>A step was blocked/unblocked: unblocking resumes runs held at it.</summary>
    public void HandleBlockedStepsChanged(Id<Pipeline> pipelineId)
    {
        try
        {
            scheduler.AdvanceRunning(pipelineId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not advance the running runs of pipeline '{PipelineId}' after its blocked steps changed; the run sweep retries them within a minute",
                pipelineId);
        }
    }
}

/// <summary>Scheduler subscriptions (one line each): run creation, attempt completion and creation, blocked-step changes.</summary>
public class RunSchedulingEventRegistration(
    RunEvents runEvents,
    AttemptEvents attemptEvents,
    AttachmentStore<Pipeline, PipelineBlockedSteps> blocked,
    IServiceProvider sp) : IRunOnStartup
{
    public Result Run()
    {
        runEvents.OnAdded.Subscribe(e => { if (e.Entity.Status is RunStatus.Running) Handler().HandleRunAdded(e.Entity); });
        attemptEvents.OnUpdated.Subscribe(e => { if (e.Before.Status.IsActive() && e.After.Status.IsTerminal()) Handler().HandleAttemptFinished(e.After); });
        attemptEvents.OnAdded.Subscribe(e => Handler().HandleAttemptAdded(e.Entity));
        blocked.OnSet.Subscribe(id => Handler().HandleBlockedStepsChanged(id));
        blocked.OnRemoved.Subscribe(id => Handler().HandleBlockedStepsChanged(id));

        return Result.Success();
    }

    private RunSchedulingHandler Handler() => sp.GetRequiredService<RunSchedulingHandler>();
}

/// <summary>
/// Startup sweep (after persistence load and event wiring): drops runs whose pipeline no longer exists
/// and attempts whose run is gone, completes drains that finished while down, starts queued requests on
/// active pipelines, and advances every Running run (idempotent — resumes scheduling after a restart).
/// </summary>
public class RunSchedulingStartup(
    EntityStore<Pipeline> pipelines,
    EntityStore<Run> runStore,
    RunService runs,
    AttemptService attempts,
    RunSweep sweep,
    RunSchedulingLock schedulingLock,
    ILogger<RunSchedulingStartup> logger) : IRunOnStartup
{
    public Result Run()
    {
        schedulingLock.Run(() =>
        {
            foreach (var run in runStore.List().Where(r => !pipelines.Contains(r.PipelineId)))
            {
                logger.LogInformation("Dropping run #{RunNumber} ('{RunId}'): its pipeline '{PipelineId}' no longer exists",
                    run.Number, run.Id, run.PipelineId);
                if (runs.Delete(run.Id).TryPickProblems(out var problems))
                    logger.LogProblems(LogLevel.Warning, problems, "Could not drop run #{RunNumber} ('{RunId}')", run.Number, run.Id);
            }

            foreach (var attempt in attempts.List().Where(a => !runStore.Contains(a.RunId)))
            {
                logger.LogInformation("Dropping attempt {AttemptNumber} of step '{StepName}' ('{AttemptId}'): its run no longer exists",
                    attempt.Number, attempt.StepName, attempt.Id);
                if (attempts.Delete(attempt.Id).TryPickProblems(out var problems))
                    logger.LogProblems(LogLevel.Warning, problems, "Could not drop attempt {AttemptNumber} of step '{StepName}' ('{AttemptId}')",
                        attempt.Number, attempt.StepName, attempt.Id);
            }

            sweep.Sweep();
        });

        return Result.Success();
    }
}

/// <summary>
/// Advances every Running run and completes finished drains. Idempotent: run at startup, and every
/// minute as a safety net, so a run whose event handler threw (and so was never advanced) moves on.
/// </summary>
public class RunSweep(
    EntityStore<Pipeline> pipelines,
    EntityStore<Run> runStore,
    StageScheduler scheduler,
    SwitchService switches,
    RunSchedulingLock schedulingLock) : IPollSourceProvider
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    public void Sweep() => schedulingLock.Run(() =>
    {
        foreach (var run in runStore.List().Where(r => r.Status is RunStatus.Running).OrderBy(r => r.Number))
            scheduler.Advance(run.Id);

        foreach (var pipeline in pipelines.List())
        {
            if (switches.TryCompleteDrain(pipeline.Id))
                switches.OnSwitchCompleted(pipeline.Id);
        }
    });

    public IEnumerable<PollSource> Sources() => [new("run-sweep", Interval, _ =>
    {
        Sweep();
        return Task.CompletedTask;
    })];
}
