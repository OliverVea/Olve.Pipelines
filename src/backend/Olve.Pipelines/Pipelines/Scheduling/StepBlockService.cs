using Olve.Pipelines.Shared;

namespace Olve.Pipelines.Pipelines.Scheduling;

/// <summary>
/// Block/unblock a step: an operator hold on the pipeline, for working on the pipeline itself or an
/// incident (not an approval mechanism). A blocked step holds its run at that stage: the scheduler
/// creates no attempt for it and marks the run <see cref="Runs.Run.HeldAt"/>. Unblocking fires the
/// attachment's <c>OnSet</c>, which resumes held runs (see <see cref="RunSchedulingEventRegistration"/>).
/// A matrix step is blocked by its own name and holds all its cells; a cell can't be blocked on its own.
/// A rollback blocks its cut stage's steps marked as set by a rollback (<see cref="BlockForRollback"/>): a rollback run
/// passes those and the blocks on its own cut stage, and is held by any other (<see cref="Holds"/>).
/// </summary>
public class StepBlockService(
    AttachmentStore<Pipeline, PipelineBlockedSteps> blocked,
    EntityStore<Pipeline> pipelines,
    RunSchedulingLock schedulingLock)
{
    public bool IsBlocked(Id<Pipeline> pipelineId, string stepName)
        => blocked.TryGet(pipelineId, out var b) && b.IsBlocked(stepName);

    public IReadOnlyList<string> ListBlocked(Id<Pipeline> pipelineId)
        => blocked.TryGet(pipelineId, out var b) ? b.BlockedSteps : [];

    /// <summary>Whether a block holds <paramref name="run"/> at <paramref name="stepName"/>.</summary>
    public bool Holds(Runs.Run run, string stepName)
    {
        if (!blocked.TryGet(run.PipelineId, out var b) || !b.IsBlocked(stepName))
            return false;
        return run.Rollback is not { } rollback
               || !(b.IsSetByRollback(stepName) || rollback.Cut.Steps.Contains(stepName, StringComparer.Ordinal));
    }

    public Result Block(Id<Pipeline> pipelineId, string stepName) => Change(pipelineId, stepName, block: true);

    /// <summary>Blocks a step of a rollback's cut stage; a step someone already blocked keeps their block.</summary>
    public Result BlockForRollback(Id<Pipeline> pipelineId, string stepName) => Change(pipelineId, stepName, block: true, byRollback: true);

    public Result Unblock(Id<Pipeline> pipelineId, string stepName) => Change(pipelineId, stepName, block: false);

    private Result Change(Id<Pipeline> pipelineId, string stepName, bool block, bool byRollback = false)
    {
        if (string.IsNullOrWhiteSpace(stepName))
            return new ResultProblem("Step name is required.");
        if (Manifests.MatrixCells.TryParseName(stepName, out var matrixStep))
            return new ResultProblem("'{0}' is a cell of matrix step '{1}'; block '{1}', which holds every cell.", stepName, matrixStep);
        if (!pipelines.Contains(pipelineId))
            return new NotFoundProblem("Pipeline '{0}' not found.", pipelineId);

        schedulingLock.Run(() =>
        {
            var existing = blocked.TryGet(pipelineId, out var b) ? b : new PipelineBlockedSteps([]);
            var wasBlocked = existing.IsBlocked(stepName);
            var next = block
                ? existing.BlockedSteps.Append(stepName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList()
                : existing.BlockedSteps.Where(s => s != stepName).ToList();
            // An operator's block on a step a rollback blocked makes it theirs; a rollback never takes one over.
            var setByRollback = (existing.SetByRollback ?? []).Where(s => s != stepName).ToList();
            if (block && byRollback && (!wasBlocked || existing.IsSetByRollback(stepName)))
                setByRollback = [.. setByRollback.Append(stepName).Order(StringComparer.Ordinal)];

            if (next.SequenceEqual(existing.BlockedSteps) && setByRollback.SequenceEqual(existing.SetByRollback ?? []))
                return;
            if (next.Count == 0)
                blocked.Remove(pipelineId);
            else
                blocked.Set(pipelineId, new PipelineBlockedSteps(next, setByRollback.Count == 0 ? null : setByRollback));
        });

        return Result.Success();
    }
}
