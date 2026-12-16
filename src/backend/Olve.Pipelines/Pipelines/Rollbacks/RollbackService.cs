using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Shared;

namespace Olve.Pipelines.Pipelines.Rollbacks;

/// <summary>A step the caller expects the rollback to rerun, as its plan showed it.</summary>
public sealed record ExpectedStep(string Step, int Current, int Target);

/// <summary>What executing a rollback did.</summary>
public abstract record RollbackOutcome(RollbackPlan Plan)
{
    /// <summary>A rollback run started; the cut is blocked.</summary>
    public sealed record Started(RollbackPlan Plan, Run Run) : RollbackOutcome(Plan);

    /// <summary>A rollback of this cut (or an earlier one) was already running; the request joined it.</summary>
    public sealed record Joined(RollbackPlan Plan, Run Run) : RollbackOutcome(Plan);

    /// <summary>Every stage already runs its target: nothing to redeploy; the cut is blocked.</summary>
    public sealed record NothingToDo(RollbackPlan Plan) : RollbackOutcome(Plan);

    /// <summary>The plan refused; nothing was redeployed, and the cut is blocked.</summary>
    public sealed record Refused(RollbackPlan Plan) : RollbackOutcome(Plan);
}

/// <summary>A pipeline's rollback state: its block, and its newest rollback run.</summary>
public sealed record RollbackState(PipelineRollbackBlock? Block, Run? Latest);

/// <summary>
/// Executes rollbacks, continues a failed one, and lifts a block. Every change runs under the scheduling lock.
/// <list type="bullet">
/// <item><b>Execute</b> blocks the cut first, then plans again: a refusal leaves the block in place; steps that differ
/// from what the caller saw (<see cref="ExpectedStep"/>) are a conflict (plan again); otherwise a rollback run starts.</item>
/// <item><b>One rollback per pipeline cut at a time.</b> The same cut, or a later one, joins the running rollback; an
/// earlier cut cancels it and takes over.</item>
/// <item><b>Unblock</b> lifts the block (only by hand, never by a newer build). The newest run held at the cut goes on;
/// older held runs were already superseded by it.</item>
/// </list>
/// Transient.
/// </summary>
public class RollbackService(
    RollbackPlanner planner,
    RunService runs,
    RunStartService starts,
    RunCancellationService cancellation,
    AttachmentStore<Pipeline, PipelineRollbackBlock> blocks,
    EntityStore<Pipeline> pipelines,
    RunSchedulingLock schedulingLock,
    StageScheduler scheduler,
    TimeProvider time,
    ILogger<RollbackService> logger)
{
    public Result<RollbackPlan> Plan(Id<Pipeline> pipelineId, string untilStage, int? build, IReadOnlySet<string>? setSecrets)
    {
        if (!pipelines.Contains(pipelineId))
            return new NotFoundProblem("Pipeline '{0}' not found.", pipelineId);
        return planner.Plan(pipelineId, untilStage, build, setSecrets);
    }

    /// <param name="expected">The steps the caller's plan showed; a rollback starts only when the server's plan still has exactly these.</param>
    public Result<RollbackOutcome> Execute(
        Id<Pipeline> pipelineId, string untilStage, int? build, IReadOnlyList<ExpectedStep> expected, string? by, IReadOnlySet<string>? setSecrets) =>
        schedulingLock.Run<Result<RollbackOutcome>>(() =>
        {
            if (Plan(pipelineId, untilStage, build, setSecrets).TryPickProblems(out var problems, out var plan))
                return problems;

            if (RunningRollback(pipelineId) is { } running)
            {
                if (!plan.CutsBefore(running.Rollback!.Cut))
                {
                    // A refused plan doesn't join: what it asked for (a --build, say) is not what the running one does.
                    if (plan.Refusals.Count > 0)
                        return new RollbackOutcome.Refused(plan);
                    logger.LogInformation("Rollback of pipeline '{PipelineId}' until {Stage} joins running rollback run #{RunNumber}",
                        pipelineId, plan.Cut.Name, running.Number);
                    return new RollbackOutcome.Joined(plan, running);
                }
                logger.LogInformation("Rollback of pipeline '{PipelineId}' until {Stage} takes over rollback run #{RunNumber} (until {Earlier})",
                    pipelineId, plan.Cut.Name, running.Number, running.Rollback!.Cut.Name);
                if (cancellation.Cancel(running.Id).TryPickProblems(out var cancelProblems))
                    return cancelProblems;
            }

            // A block lifts only by hand: a later cut leaves an earlier block where it is.
            var block = blocks.TryGet(pipelineId, out var existing) && !MovesBlockEarlier(plan, existing.Cut)
                ? existing with { Refusal = null }
                : new PipelineRollbackBlock(plan.Cut, by, time.GetUtcNow());
            // A refusal is recorded on the block of its own cut; an earlier block that stays isn't about it.
            var ownCut = block.Cut.StageId == plan.Cut.StageId;
            if (plan.Refusals.Count > 0)
            {
                blocks.Set(pipelineId, ownCut ? block with { Refusal = string.Join("; ", plan.Refusals) } : block);
                logger.LogWarning("Rollback of pipeline '{PipelineId}' until {Stage} refused: {Refusals}; the cut is blocked",
                    pipelineId, plan.Cut.Name, string.Join("; ", plan.Refusals));
                return new RollbackOutcome.Refused(plan);
            }

            var planned = plan.Steps.Select(s => new ExpectedStep(s.Step, s.Current, s.Target!.Value)).ToHashSet();
            if (!planned.SetEquals(expected))
                return new ConflictProblem(
                    "What is deployed changed since the plan (it now redeploys {0}); plan again.",
                    planned.Count == 0 ? "nothing" : string.Join(", ", plan.Steps.Select(s => $"{s.Step} #{s.Current} → #{s.Target}")));

            if (plan.Steps.Count == 0)
            {
                blocks.Set(pipelineId, block);
                logger.LogInformation("Rollback of pipeline '{PipelineId}' until {Stage}: every stage already runs its target; the cut is blocked",
                    pipelineId, plan.Cut.Name);
                return new RollbackOutcome.NothingToDo(plan);
            }

            var info = new RollbackInfo(
                plan.Cut,
                [.. plan.Steps.Select(s =>
                {
                    var stage = plan.Stages.First(st => st.Steps.Contains(s)).Stage;
                    return new RollbackStep(stage.Id, stage.SystemName, s.Step, s.Env, s.Current, s.TargetRun!.Id, s.Target!.Value,
                        s.TargetDeployment?.Id, s.Input!, s.Override, s.Context);
                })],
                plan.Reverts);
            if (starts.StartRollback(pipelineId, info, by).TryPickProblems(out var startProblems, out var run))
            {
                blocks.Set(pipelineId, ownCut ? block with { Refusal = string.Join("; ", startProblems.Select(p => p.FormattedMessage)) } : block);
                return startProblems;
            }
            blocks.Set(pipelineId, block with { RollbackRunId = run.Id });
            return new RollbackOutcome.Started(plan, run);
        });

    /// <summary><c>pl rollback --continue</c>: re-opens the newest rollback run that failed or was cancelled, from its failed step.</summary>
    public Result<Run> Continue(Id<Pipeline> pipelineId, string? by) => schedulingLock.Run<Result<Run>>(() =>
    {
        if (!pipelines.Contains(pipelineId))
            return new NotFoundProblem("Pipeline '{0}' not found.", pipelineId);
        if (Latest(pipelineId) is not { } latest)
            return new ConflictProblem("The pipeline has no rollback run to continue.");
        if (latest.Status is RunStatus.Running)
            return new ConflictProblem("Rollback run #{0} is still running.", latest.Number);
        if (latest.Status is not (RunStatus.Failed or RunStatus.Cancelled))
            return new ConflictProblem("Rollback run #{0} is {1}; only a failed or cancelled rollback continues.", latest.Number, latest.Status);

        var cut = latest.Rollback!.Cut;
        // A standing block is never later than the newest rollback's cut (a later cut leaves it where it is), so it stays.
        if (!blocks.TryGet(pipelineId, out var block))
            blocks.Set(pipelineId, new PipelineRollbackBlock(cut, by, time.GetUtcNow(), latest.Id));
        else if (block.RollbackRunId != latest.Id)
            blocks.Set(pipelineId, block with { RollbackRunId = latest.Id, Refusal = null });
        if (runs.Reopen(latest.Id).TryPickProblems(out var problems, out var reopened))
            return problems;
        scheduler.Advance(reopened.Id);
        return runs.TryGet(reopened.Id, out var current) ? current : reopened;
    });

    /// <summary><c>pl unblock</c>: lifts the pipeline's block; the newest run held at the cut goes on.</summary>
    public Result<RollbackState> Unblock(Id<Pipeline> pipelineId, string? by) => schedulingLock.Run<Result<RollbackState>>(() =>
    {
        if (!pipelines.Contains(pipelineId))
            return new NotFoundProblem("Pipeline '{0}' not found.", pipelineId);
        if (!blocks.TryGet(pipelineId, out var block))
            return new ConflictProblem("The pipeline is not blocked.");
        if (RunningRollback(pipelineId) is { } running)
            return new ConflictProblem("Rollback run #{0} is still running; wait for it (pl wait rollback) or cancel it first.", running.Number);
        blocks.Remove(pipelineId);
        logger.LogInformation("Pipeline '{PipelineId}' unblocked at {Stage} by {By}", pipelineId, block.Cut.Name, by ?? "(unknown)");
        return new RollbackState(null, Latest(pipelineId));
    });

    public Result<RollbackState> State(Id<Pipeline> pipelineId)
    {
        if (!pipelines.Contains(pipelineId))
            return new NotFoundProblem("Pipeline '{0}' not found.", pipelineId);
        return new RollbackState(blocks.TryGet(pipelineId, out var block) ? block : null, Latest(pipelineId));
    }

    public IReadOnlyList<(Id<Pipeline> PipelineId, PipelineRollbackBlock Block)> Blocks() =>
        [.. blocks.GetAll().Select(kv => (kv.Key, kv.Value))];

    /// <summary>The plan's cut is earlier than <paramref name="blocked"/>; a blocked cut the plan can't place counts as earlier.</summary>
    private static bool MovesBlockEarlier(RollbackPlan plan, StageRef blocked) =>
        plan.Cut.StageId != blocked.StageId && plan.Reference is { } reference
        && RollbackCut.IndexIn(reference, blocked) is var index and >= 0 && plan.CutIndex < index;

    private Run? RunningRollback(Id<Pipeline> pipelineId) =>
        runs.ListByPipeline(pipelineId).Where(r => r.Rollback is not null && r.Status is RunStatus.Running).MaxBy(r => r.Number);

    private Run? Latest(Id<Pipeline> pipelineId) =>
        runs.ListByPipeline(pipelineId).Where(r => r.Rollback is not null).MaxBy(r => r.Number);
}
