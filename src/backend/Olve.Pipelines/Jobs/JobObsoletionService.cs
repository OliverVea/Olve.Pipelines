using Olve.Pipelines.Pipelines.Runs;
using static Olve.Pipelines.Pipelines.Runs.AttemptStatus;

namespace Olve.Pipelines.Jobs;

/// <summary>
/// Latest-wins among not-yet-started (Waiting or Scheduled) attempts sharing a (pipeline, step name) key. The loser
/// becomes Obsolete; the scheduler then supersedes the loser's run by the winner's run. Decided when an attempt is
/// added, and again when one starts waiting: an attempt that ran its preflight meanwhile was InProgress, not a
/// contender, when a newer one was added. A rollback run's attempt always wins; a normal run's attempt that loses to one
/// is cancelled instead (its run ends Cancelled, not Superseded).
/// </summary>
public class JobObsoletionService(AttemptService attempts, RunService runs, ILogger<JobObsoletionService> logger)
{
    public void HandleAttemptAdded(Id<Attempt> attemptId) => Contend(attemptId);

    /// <summary>An attempt began to wait (its preflight succeeded): it contends like a newly added one.</summary>
    public void HandleAttemptWaiting(Id<Attempt> attemptId) => Contend(attemptId);

    private void Contend(Id<Attempt> attemptId)
    {
        if (!attempts.TryGet(attemptId, out var newAttempt))
            return;

        // Every still-schedulable attempt sharing this (pipeline, step) key, newAttempt included.
        var contenders = attempts.ListByPipeline(newAttempt.PipelineId)
            .Where(a => a.Status is Scheduled or Waiting && a.Key == newAttempt.Key)
            .ToList();

        if (contenders.Count < 2)
            return;

        // Latest-wins as a STRICT total order: the newest run first (an older run's pending attempt never
        // displaces a newer run's — e.g. a rerun inside an old run loses to the newer run's pending
        // attempt, and the newer run is never superseded by it), then newest CreatedAt, with Id as a
        // deterministic tie-break for genuinely simultaneous creations. The winner is the maximum of a fixed
        // ordering — never "the other attempt" — so two attempts created concurrently can never name
        // each other as superseding (the mutual-supersession cycle that silently wedged the pipeline).
        // The maximum is never obsoleted, so after any burst of concurrent scheduling exactly one
        // runnable attempt survives for the key.
        // A rollback run's attempt is never superseded: it wins over every other run's (then latest-wins).
        var winner = contenders
            .OrderByDescending(IsRollback)
            .ThenByDescending(a => a.RunNumber)
            .ThenByDescending(a => a.CreatedAt)
            .ThenByDescending(a => a.Id)
            .First();

        foreach (var loser in contenders)
        {
            if (loser.Id == winner.Id)
                continue;

            // A normal run's attempt that loses to a rollback run's is preempted, as the rollback preempts every deploy
            // after its cut: cancelled, so its run ends Cancelled. Superseded would say a newer build carries its work.
            if (IsRollback(winner) && !IsRollback(loser))
            {
                if (attempts.Cancel(loser.Id, $"cancelled: rollback run #{winner.RunNumber}").TryPickProblems(out var cancelProblems))
                    logger.LogProblems(LogLevel.Warning, cancelProblems,
                        "Failed to cancel attempt '{LoserAttemptId}' of step '{StepName}' for rollback attempt '{WinnerAttemptId}'",
                        loser.Id, loser.StepName, winner.Id);
                continue;
            }

            // Re-check Scheduled inside the update: a contender may have advanced to InProgress
            // since the snapshot (never clobber a running attempt), and re-obsoleting to the same
            // winner is idempotent under concurrent handlers.
            var result = attempts.Update(loser.Id, a =>
                a.Status is Scheduled or Waiting ? a with { Status = new Obsolete(winner.Id) } : a);

            if (result.TryPickProblems(out var problems))
            {
                logger.LogProblems(LogLevel.Warning, problems,
                    "Failed to obsolete attempt '{LoserAttemptId}' of step '{StepName}' when superseded by '{WinnerAttemptId}'",
                    loser.Id, loser.StepName, winner.Id);
            }
        }
    }

    private bool IsRollback(Attempt attempt) => runs.TryGet(attempt.RunId, out var run) && run.Rollback is not null;
}
