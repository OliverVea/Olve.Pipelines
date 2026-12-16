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
/// <item><b>Preemption.</b> Every other run past the cut is cancelled, and every attempt in flight at or after the cut is
/// cancelled (its Job deleted). The rollback wins over any deploy there.</item>
/// <item><b>Redeploy.</b> Its steps run one at a time in order (the last stage first), each with its target build's recorded
/// input; the launch takes the target run's version and config snapshot.</item>
/// <item><b>Stop on failure.</b> A failed or cancelled step fails the run; the cut stays blocked. A continue
/// (<see cref="RollbackService.Continue"/>) resumes from that step.</item>
/// </list>
/// Transient.
/// </summary>
public class RollbackScheduler(
    RunService runs,
    AttemptService attempts,
    RunPlanCache plans,
    RunCancellationService cancellation,
    ILogger<RollbackScheduler> logger)
{
    public void Advance(Run run)
    {
        if (run.Rollback is not { } rollback || run.Status.IsTerminal())
            return;

        Preempt(run, rollback.Cut);

        foreach (var step in rollback.Steps)
        {
            var latest = attempts.ListForStep(run.Id, step.StepName).LastOrDefault();
            var stale = latest is not null && latest.Status is not Succeeded && run.ResumedAt is { } resumed && latest.CreatedAt < resumed;
            if (latest is not null && !stale)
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

    /// <summary>Cancels the other runs past the cut and every attempt in flight at or after it.</summary>
    private void Preempt(Run rollbackRun, StageRef cut)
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

            if (other.Status is RunStatus.Running && after.Any(TookStep))
            {
                logger.LogInformation("Rollback run #{RollbackRun} cancels run #{RunNumber} ('{RunId}'): it is past the cut", rollbackRun.Number, other.Number, other.Id);
                if (cancellation.Cancel(other.Id).TryPickProblems(out var problems))
                    logger.LogProblems(LogLevel.Warning, problems, "Could not cancel run #{RunNumber} past the cut", other.Number);
                continue;
            }

            foreach (var attempt in after.Where(a => a.Status.IsActive()))
            {
                logger.LogInformation("Rollback run #{RollbackRun} cancels step '{StepName}' attempt {AttemptNumber} of run #{RunNumber}",
                    rollbackRun.Number, attempt.StepName, attempt.Number, other.Number);
                if (attempts.Cancel(attempt.Id, $"cancelled: rollback run #{rollbackRun.Number}").TryPickProblems(out var problems))
                    logger.LogProblems(LogLevel.Warning, problems, "Could not cancel step '{StepName}' of run #{RunNumber}", attempt.StepName, other.Number);
            }
        }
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
