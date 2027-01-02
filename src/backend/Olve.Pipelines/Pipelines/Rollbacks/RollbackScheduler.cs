using System.Security.Cryptography;
using System.Text;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Scheduling;
using static Olve.Pipelines.Pipelines.Runs.AttemptStatus;

namespace Olve.Pipelines.Pipelines.Rollbacks;

/// <summary>
/// Drives a rollback run (<see cref="Run.Rollback"/>), called by <see cref="StageScheduler"/> under the scheduling lock.
/// Idempotent like the stage scheduler:
/// <list type="number">
/// <item><b>Preemption (soft).</b> Every other run past the cut ends Cancelled and starts no further step; its attempts
/// at or after the cut that have not started are cancelled, and running ones finish. A normal attempt added there while
/// the rollback runs is cancelled at once (<see cref="HandleAttemptAdded"/>).</item>
/// <item><b>Wait.</b> Nothing is scheduled while another run's attempt at or after the cut is in progress.</item>
/// <item><b>Redeploy.</b> Its steps run one at a time in order (the last stage first), each with its target build's recorded
/// input; the launch takes the target run's version and config snapshot.</item>
/// <item><b>Stop on failure.</b> A failed or cancelled step fails the run; the cut stays blocked. A rollback run is never
/// resumed: a new rollback plans again from run history.</item>
/// </list>
/// Transient.
/// </summary>
public class RollbackScheduler(
    RunService runs,
    AttemptService attempts,
    RunPlanCache plans,
    ILogger<RollbackScheduler> logger)
{
    public void Advance(Run run)
    {
        if (run.Rollback is not { } rollback || run.Status.IsTerminal())
            return;

        Preempt(run, rollback.Cut);
        if (Busy(run, rollback.Cut))
            return;

        foreach (var step in rollback.Steps)
        {
            var latest = attempts.ListForStep(run.Id, step.StepName).LastOrDefault();
            if (latest is not null)
            {
                if (latest.Status.IsActive())
                    return;
                if (latest.Status is Succeeded)
                    continue;
                logger.LogWarning("Rollback run #{RunNumber} ('{RunId}') of pipeline '{PipelineId}' failed at step '{StepName}' (going back to #{Target}); the cut stays blocked",
                    run.Number, run.Id, run.PipelineId, step.StepName, step.TargetRunNumber);
                Log(runs.Complete(run.Id, RunStatus.Failed), run, "fail");
                return;
            }

            if (attempts.Schedule(run.Id, step.StepName, HashOf(step.Input), step.Input).TryPickProblems(out var problems, out var attempt))
            {
                logger.LogProblems(LogLevel.Warning, problems, "Could not schedule step '{StepName}' of rollback run #{RunNumber}; failing it", step.StepName, run.Number);
                Log(attempts.RecordFailed(run.Id, step.StepName, string.Join("; ", problems.Select(p => p.FormattedMessage)), HashOf(step.Input)), run, "record a failed attempt in");
            }
            else
            {
                logger.LogInformation("Rollback run #{RunNumber} ('{RunId}') scheduled step '{StepName}' attempt {AttemptNumber}: #{Current} back to #{Target}",
                    run.Number, run.Id, step.StepName, attempt.Number, step.CurrentRunNumber, step.TargetRunNumber);
            }
            return;
        }

        if (runs.Complete(run.Id, RunStatus.Succeeded).TryPickProblems(out var completeProblems))
            logger.LogProblems(LogLevel.Warning, completeProblems, "Could not complete rollback run #{RunNumber} ('{RunId}')", run.Number, run.Id);
        else
            logger.LogInformation("Rollback run #{RunNumber} ('{RunId}') of pipeline '{PipelineId}' succeeded: reverted {Reverts}",
                run.Number, run.Id, run.PipelineId, string.Join(", ", rollback.Reverts.Select(r => $"#{r}")));
    }

    /// <summary>
    /// Soft preemption. Another run past the cut (it started a step at or after it) ends Cancelled and starts no further
    /// step; every attempt of another run at or after the cut that has not started (Scheduled, Waiting) is cancelled at
    /// once. Attempts that are running are left to finish: the rollback waits for them (<see cref="Busy"/>).
    /// </summary>
    private void Preempt(Run rollbackRun, StageRef cut)
    {
        foreach (var (other, after) in AtOrAfterCut(rollbackRun, cut))
        {
            foreach (var attempt in after.Where(a => a.Status is Scheduled or Waiting))
                CancelAttempt(rollbackRun, other, attempt);

            if (other.Status is RunStatus.Running && after.Any(TookStep))
            {
                logger.LogInformation("Rollback run #{RollbackRun} cancels run #{RunNumber} ('{RunId}'): it is past the cut; its running steps finish",
                    rollbackRun.Number, other.Number, other.Id);
                if (runs.Cancel(other.Id).TryPickProblems(out var problems))
                    logger.LogProblems(LogLevel.Warning, problems, "Could not cancel run #{RunNumber} past the cut", other.Number);
            }
        }
    }

    /// <summary>An attempt of another run runs at or after the cut: the rollback schedules nothing until it ends.</summary>
    private bool Busy(Run rollbackRun, StageRef cut) =>
        AtOrAfterCut(rollbackRun, cut).Any(x => x.After.Any(a => a.Status is InProgress));

    /// <summary>
    /// A normal run's attempt was just added while a rollback of its pipeline runs: an attempt at or after the cut loses
    /// at once (a run released at the cut, a step rerun, a run continued past it). It is cancelled, so its run ends
    /// Cancelled when it next advances. Called under the scheduling lock.
    /// </summary>
    public void HandleAttemptAdded(Id<Attempt> attemptId)
    {
        if (!attempts.TryGet(attemptId, out var attempt) || attempt.Status is not (Scheduled or Waiting))
            return;
        if (!runs.TryGet(attempt.RunId, out var run) || run.Rollback is not null)
            return;
        if (Running(run.PipelineId) is not { Rollback: { } rollback } rollbackRun)
            return;
        if (plans.ForRun(run).TryPickProblems(out _, out var plan))
            return;
        var cutIndex = RollbackCut.IndexIn(plan, rollback.Cut);
        if (cutIndex >= 0 && plan.TryGetUnit(attempt.StepName, out var stage, out _) && stage.Index >= cutIndex)
            CancelAttempt(rollbackRun, run, attempt);
    }

    /// <summary>The pipeline's running rollback run, if any.</summary>
    public Run? Running(Id<Pipeline> pipelineId) =>
        runs.ListByPipeline(pipelineId).Where(r => r.Rollback is not null && r.Status is RunStatus.Running).MaxBy(r => r.Number);

    private IEnumerable<(Run Run, List<Attempt> After)> AtOrAfterCut(Run rollbackRun, StageRef cut)
    {
        foreach (var other in runs.ListByPipeline(rollbackRun.PipelineId))
        {
            if (other.Id == rollbackRun.Id || other.Rollback is not null)
                continue;
            if (plans.ForRun(other).TryPickProblems(out _, out var plan))
                continue;
            var cutIndex = RollbackCut.IndexIn(plan, cut);
            if (cutIndex < 0)
                continue;
            var after = attempts.ListByRun(other.Id)
                .Where(a => plan.TryGetUnit(a.StepName, out var stage, out _) && stage.Index >= cutIndex)
                .ToList();
            if (after.Count > 0)
                yield return (other, after);
        }
    }

    private void CancelAttempt(Run rollbackRun, Run other, Attempt attempt)
    {
        logger.LogInformation("Rollback run #{RollbackRun} cancels step '{StepName}' attempt {AttemptNumber} of run #{RunNumber}",
            rollbackRun.Number, attempt.StepName, attempt.Number, other.Number);
        if (attempts.Cancel(attempt.Id, $"cancelled: rollback run #{rollbackRun.Number}").TryPickProblems(out var problems))
            logger.LogProblems(LogLevel.Warning, problems, "Could not cancel step '{StepName}' of run #{RunNumber}", attempt.StepName, other.Number);
    }

    private static bool TookStep(Attempt attempt) => attempt.Status switch
    {
        Obsolete => false,
        Skipped => !attempt.IsSchedulerSkip(),
        _ => true,
    };

    public static string HashOf(string input) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    private void Log<T>(Result<T> result, Run run, string action)
    {
        if (result.TryPickProblems(out var problems))
            logger.LogProblems(LogLevel.Warning, problems, "Could not {Action} rollback run #{RunNumber} ('{RunId}')", action, run.Number, run.Id);
    }
}
