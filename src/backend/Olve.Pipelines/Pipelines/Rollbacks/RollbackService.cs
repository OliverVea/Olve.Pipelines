using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Shared;

namespace Olve.Pipelines.Pipelines.Rollbacks;

/// <summary>A pipeline's rollback state: its newest rollback run.</summary>
public sealed record RollbackState(Run? Latest);

/// <summary>
/// Rolls a pipeline back until a stage to a build (<see cref="RollbackPlanner"/> checks it). Under the scheduling lock, a
/// rollback that passes every check
/// <list type="number">
/// <item>blocks every step of the cut stage with the ordinary step block, marked as set by a rollback so a later rollback
/// run passes it (<see cref="StepBlockService.BlockForRollback"/>); it stays whatever the outcome;</item>
/// <item>starts the rollback run (<see cref="RunStartService.StartRollback"/>);</item>
/// <item>pauses every other Running build that started a stage at or after the cut, at the highest stage it started
/// (<see cref="RunPauseService.PauseForRollback"/>).</item>
/// </list>
/// A refusal changes nothing. One rollback per pipeline at a time. Transient.
/// </summary>
public class RollbackService(
    RollbackPlanner planner,
    RunService runs,
    RunStartService starts,
    RunPauseService pauses,
    StepBlockService stepBlocks,
    EntityStore<Pipeline> pipelines,
    RunSchedulingLock schedulingLock,
    ILogger<RollbackService> logger)
{
    public Result<RollbackPlan> Preview(Id<Pipeline> pipelineId, string untilStage, int build)
    {
        if (!pipelines.Contains(pipelineId))
            return new NotFoundProblem("Pipeline '{0}' not found.", pipelineId);
        return planner.Plan(pipelineId, untilStage, build);
    }

    public Result<IReadOnlyList<Run>> Candidates(Id<Pipeline> pipelineId, string untilStage)
    {
        if (!pipelines.Contains(pipelineId))
            return new NotFoundProblem("Pipeline '{0}' not found.", pipelineId);
        return planner.Candidates(pipelineId, untilStage);
    }

    public Result<Run> Execute(Id<Pipeline> pipelineId, string untilStage, int build, string? by) =>
        schedulingLock.Run<Result<Run>>(() =>
        {
            if (!pipelines.Contains(pipelineId))
                return new NotFoundProblem("Pipeline '{0}' not found.", pipelineId);
            if (planner.Running(pipelineId) is { } running)
                return new ConflictProblem("Rollback run #{0} is running; wait for it (`pl wait rollback`).", running.Number);
            if (planner.Plan(pipelineId, untilStage, build).TryPickProblems(out var problems, out var plan))
                return problems;

            foreach (var step in plan.Cut.Steps)
                if (stepBlocks.BlockForRollback(pipelineId, step).TryPickProblems(out var blockProblems))
                    return Result.Failure<Run>(blockProblems);

            var info = new RollbackInfo(plan.Cut, plan.Target.Id, plan.Target.Number, plan.Actions, [.. plan.Pauses.Select(p => p.Run.Number)]);
            if (starts.StartRollback(pipelineId, plan.Version, plan.Target, info, by).TryPickProblems(out var startProblems, out var run))
                return startProblems;
            logger.LogInformation("Rollback run #{RunNumber} of pipeline '{PipelineId}' by {By}: build #{Target} from stage {Stage} on; blocked {Steps}",
                run.Number, pipelineId, by ?? "(unknown)", plan.Target.Number, plan.Cut.Name, string.Join(", ", plan.Cut.Steps));

            foreach (var (paused, stage) in plan.Pauses)
                if (pauses.PauseForRollback(paused.Id, stage, $"rollback #{run.Number}").TryPickProblems(out var pauseProblems))
                    logger.LogProblems(LogLevel.Warning, pauseProblems, "Rollback run #{RunNumber} could not pause run #{Paused}", run.Number, paused.Number);
            return runs.TryGet(run.Id, out var current) ? current : run;
        });

    public Result<RollbackState> State(Id<Pipeline> pipelineId)
    {
        if (!pipelines.Contains(pipelineId))
            return new NotFoundProblem("Pipeline '{0}' not found.", pipelineId);
        return new RollbackState(runs.ListByPipeline(pipelineId).Where(r => r.Rollback is not null).MaxBy(r => r.Number));
    }
}
