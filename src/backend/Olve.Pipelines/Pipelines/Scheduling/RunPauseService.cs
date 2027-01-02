using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Shared;

namespace Olve.Pipelines.Pipelines.Scheduling;

/// <summary>
/// Pause/unpause a run (API / <c>pl run pause</c>). A paused run keeps deploying the stage it is in: the attempts of
/// that stage run and finish, retries included, and a failure still fails the run. It starts no later stage until it is
/// unpaused (<see cref="StageScheduler"/>). Only a run deploying a stage can be paused: one with an active attempt.
/// Only unpause or being superseded lifts a pause: a run that fails, is cancelled or succeeds keeps it, so a
/// rerun-and-continue or continue resumes it still paused. Separate from step blocks, which hold every run at a step.
/// Transient; under the scheduling lock.
/// </summary>
public class RunPauseService(
    RunService runs,
    AttemptService attempts,
    RunPlanCache plans,
    StageScheduler scheduler,
    RunSchedulingLock schedulingLock,
    TimeProvider timeProvider,
    ILogger<RunPauseService> logger)
{
    public Result<Run> Pause(Id<Run> runId, string? actor = null) => schedulingLock.Run<Result<Run>>(() =>
    {
        if (!runs.TryGet(runId, out var run))
            return new NotFoundProblem("Run '{0}' not found.", runId);
        if (run.Status is not RunStatus.Running)
            return new ConflictProblem("Run #{0} is not deploying: it is {1}.", run.Number, run.Status);
        if (run.Rollback is not null)
            return new ConflictProblem("Run #{0} is a rollback run, which can't be paused.", run.Number);
        if (run.Pause is not null)
            return run;
        if (plans.ForRun(run).TryPickProblems(out var planProblems, out var plan))
            return planProblems;

        var stage = plan.Stages
            .Where(s => s.Units.Any(u => attempts.ListForStep(run.Id, u.Name).LastOrDefault()?.Status.IsActive() == true))
            .Select(s => (int?)s.Index)
            .Max();
        if (stage is null)
            return new ConflictProblem("Run #{0} is not deploying: no step is running{1}.", run.Number,
                run.HeldAt is { } held ? $"; it is held at blocked step '{held}'" : "");

        var paused = runs.SetPause(run.Id, new RunPause(timeProvider.GetUtcNow(), stage.Value, actor));
        if (paused.Succeeded)
            logger.LogInformation("Paused run #{RunNumber} ('{RunId}') of pipeline '{PipelineId}' at stage {StageIndex} (by {Actor})",
                run.Number, run.Id, run.PipelineId, stage.Value, actor);
        return paused;
    });

    /// <summary>
    /// A rollback pauses a Running build that started a stage at or after its cut at <paramref name="stage"/>, the highest
    /// stage it started, whether or not a step is running (it may be held at a blocked step). A paused run keeps its pause.
    /// </summary>
    public Result<Run> PauseForRollback(Id<Run> runId, int stage, Run rollback) => schedulingLock.Run<Result<Run>>(() =>
    {
        if (!runs.TryGet(runId, out var run))
            return new NotFoundProblem("Run '{0}' not found.", runId);
        if (run.Status is not RunStatus.Running || run.Pause is not null)
            return run;
        var paused = runs.SetPause(run.Id, new RunPause(timeProvider.GetUtcNow(), stage, Rollback: rollback.Id));
        if (paused.Succeeded)
            logger.LogInformation("Paused run #{RunNumber} ('{RunId}') of pipeline '{PipelineId}' at stage {StageIndex} (rollback run #{RollbackNumber})",
                run.Number, run.Id, run.PipelineId, stage, rollback.Number);
        return paused;
    });

    public Result<Run> Unpause(Id<Run> runId) => schedulingLock.Run<Result<Run>>(() =>
    {
        if (!runs.TryGet(runId, out var run))
            return new NotFoundProblem("Run '{0}' not found.", runId);
        if (run.Pause is null)
            return run.Status is RunStatus.Running ? run : new ConflictProblem("Run #{0} is not deploying: it is {1}.", run.Number, run.Status);

        if (runs.SetPause(run.Id, null).TryPickProblems(out var problems))
            return problems;
        logger.LogInformation("Unpaused run #{RunNumber} ('{RunId}') of pipeline '{PipelineId}'", run.Number, run.Id, run.PipelineId);
        scheduler.Advance(run.Id);
        return runs.TryGet(run.Id, out var current) ? current : run;
    });
}
