using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Shared;

namespace Olve.Pipelines.Pipelines.Rollbacks;

/// <summary>A step the caller expects the rollback to rerun, as its plan showed it.</summary>
public sealed record ExpectedStep(string Step, int Current, int Target);

/// <summary>What executing a rollback did.</summary>
public abstract record RollbackOutcome(RollbackPlan Plan)
{
    /// <summary>A rollback run started; the cut stage's steps are blocked.</summary>
    public sealed record Started(RollbackPlan Plan, Run Run) : RollbackOutcome(Plan);

    /// <summary>A rollback of this cut (or an earlier one) was already running; the request joined it.</summary>
    public sealed record Joined(RollbackPlan Plan, Run Run) : RollbackOutcome(Plan);

    /// <summary>Every stage already runs its target: nothing to redeploy; the cut stage's steps are blocked.</summary>
    public sealed record NothingToDo(RollbackPlan Plan) : RollbackOutcome(Plan);

    /// <summary>The plan refused; nothing was redeployed, and the cut stage's steps are blocked.</summary>
    public sealed record Refused(RollbackPlan Plan) : RollbackOutcome(Plan);
}

/// <summary>A pipeline's rollback state: its newest rollback run.</summary>
public sealed record RollbackState(Run? Latest);

/// <summary>
/// Executes rollbacks and continues a failed one. Every change runs under the scheduling lock.
/// <list type="bullet">
/// <item><b>Execute</b> plans again: a refusal blocks the cut stage's steps and reruns nothing; steps that differ from
/// what the caller saw (<see cref="ExpectedStep"/>) are a conflict (plan again; nothing changes); otherwise it blocks
/// the cut stage's steps and a rollback run starts.</item>
/// <item><b>The block</b> is the ordinary step block (<see cref="StepBlockService"/>) on every step of the cut stage, as
/// the plan resolved it (<see cref="StageRef.Steps"/>; a matrix step by its own name). Normal runs are held there like at
/// any blocked step; the rollback run itself ignores step blocks. It lifts only by hand, step by step
/// (<c>pl step unblock</c>); a later rollback adds its own cut stage's steps and lifts nothing.</item>
/// <item><b>One rollback per pipeline cut at a time.</b> The same cut, or a later one, joins the running rollback when
/// its plan takes each of its steps to the running one's target; a plan that differs is a conflict (nothing changes; wait
/// and plan again). An earlier cut cancels it and takes over.</item>
/// </list>
/// Transient.
/// </summary>
public class RollbackService(
    RollbackPlanner planner,
    RunService runs,
    RunStartService starts,
    RunCancellationService cancellation,
    StepBlockService stepBlocks,
    EntityStore<Pipeline> pipelines,
    RunSchedulingLock schedulingLock,
    StageScheduler scheduler,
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
                    // Like any refusal it blocks its cut stage's steps; a join blocks nothing more.
                    if (plan.Refusals.Count > 0)
                    {
                        if (BlockCut(pipelineId, plan.Cut, by).TryPickProblems(out var refusedProblems))
                            return refusedProblems;
                        return new RollbackOutcome.Refused(plan);
                    }
                    // A join is only for what the running one already does: every step of this plan, to the same target.
                    if (plan.Steps.Any(s => !running.Rollback!.TryGetStep(s.Step, out var step) || step.TargetRunNumber != s.Target))
                        return new ConflictProblem(
                            "Rollback run #{0} (until {1}) is running and goes to {2}; your plan differs ({3}). Wait for it (`pl wait rollback`) and plan again.",
                            running.Number, running.Rollback!.Cut.Name,
                            string.Join(", ", running.Rollback!.Steps.Select(s => $"{s.StepName} #{s.TargetRunNumber}")),
                            string.Join(", ", plan.Steps.Select(s => $"{s.Step} #{s.Target}")));
                    logger.LogInformation("Rollback of pipeline '{PipelineId}' until {Stage} joins running rollback run #{RunNumber}",
                        pipelineId, plan.Cut.Name, running.Number);
                    return new RollbackOutcome.Joined(plan, running);
                }
                logger.LogInformation("Rollback of pipeline '{PipelineId}' until {Stage} takes over rollback run #{RunNumber} (until {Earlier})",
                    pipelineId, plan.Cut.Name, running.Number, running.Rollback!.Cut.Name);
                if (cancellation.Cancel(running.Id).TryPickProblems(out var cancelProblems))
                    return cancelProblems;
            }

            if (plan.Refusals.Count > 0)
            {
                if (BlockCut(pipelineId, plan.Cut, by).TryPickProblems(out var blockProblems))
                    return blockProblems;
                logger.LogWarning("Rollback of pipeline '{PipelineId}' until {Stage} refused: {Refusals}; the cut stage's steps are blocked",
                    pipelineId, plan.Cut.Name, string.Join("; ", plan.Refusals));
                return new RollbackOutcome.Refused(plan);
            }

            var planned = plan.Steps.Select(s => new ExpectedStep(s.Step, s.Current, s.Target!.Value)).ToHashSet();
            if (!planned.SetEquals(expected))
                return new ConflictProblem(
                    "What is deployed changed since the plan (it now redeploys {0}); plan again.",
                    planned.Count == 0 ? "nothing" : string.Join(", ", plan.Steps.Select(s => $"{s.Step} #{s.Current} → #{s.Target}")));

            // Blocked first: a normal run reaching the cut stage meanwhile is held there.
            if (BlockCut(pipelineId, plan.Cut, by).TryPickProblems(out var cutProblems))
                return cutProblems;

            if (plan.Steps.Count == 0)
            {
                logger.LogInformation("Rollback of pipeline '{PipelineId}' until {Stage}: every stage already runs its target; the cut stage's steps are blocked",
                    pipelineId, plan.Cut.Name);
                return new RollbackOutcome.NothingToDo(plan);
            }

            var info = new RollbackInfo(
                plan.Cut,
                [.. plan.Steps.Select(s =>
                {
                    var stage = plan.Stages.First(st => st.Steps.Contains(s)).Stage;
                    return new RollbackStep(stage.Id, stage.SystemName, s.Step, s.Current, s.TargetRun!.Id, s.Target!.Value,
                        s.Input!, s.Override, s.Context);
                })],
                plan.Reverts);
            if (starts.StartRollback(pipelineId, info, by).TryPickProblems(out var startProblems, out var run))
                return startProblems;
            return new RollbackOutcome.Started(plan, run);
        });

    /// <summary>
    /// <c>pl rollback --continue</c>: re-opens the newest rollback run that failed or was cancelled, from its failed step.
    /// The cut stage's steps are blocked again, in case someone lifted them meanwhile.
    /// </summary>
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

        if (BlockCut(pipelineId, latest.Rollback!.Cut, by).TryPickProblems(out var blockProblems))
            return blockProblems;
        if (runs.Reopen(latest.Id).TryPickProblems(out var problems, out var reopened))
            return problems;
        scheduler.Advance(reopened.Id);
        return runs.TryGet(reopened.Id, out var current) ? current : reopened;
    });

    public Result<RollbackState> State(Id<Pipeline> pipelineId)
    {
        if (!pipelines.Contains(pipelineId))
            return new NotFoundProblem("Pipeline '{0}' not found.", pipelineId);
        return new RollbackState(Latest(pipelineId));
    }

    /// <summary>Blocks every step of the cut stage (<see cref="StageRef.Steps"/>), the ordinary step block.</summary>
    private Result BlockCut(Id<Pipeline> pipelineId, StageRef cut, string? by)
    {
        foreach (var step in cut.Steps)
            if (stepBlocks.Block(pipelineId, step).TryPickProblems(out var problems))
                return Result.Failure(problems);
        logger.LogInformation("Rollback of pipeline '{PipelineId}' until {Stage} by {By} blocked the stage's steps: {Steps}",
            pipelineId, cut.Name, by ?? "(unknown)", string.Join(", ", cut.Steps));
        return Result.Success();
    }

    private Run? RunningRollback(Id<Pipeline> pipelineId) =>
        runs.ListByPipeline(pipelineId).Where(r => r.Rollback is not null && r.Status is RunStatus.Running).MaxBy(r => r.Number);

    private Run? Latest(Id<Pipeline> pipelineId) =>
        runs.ListByPipeline(pipelineId).Where(r => r.Rollback is not null).MaxBy(r => r.Number);
}
