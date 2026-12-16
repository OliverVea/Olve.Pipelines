using Olve.Pipelines.Kubernetes.Api;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Stages;
using Olve.Pipelines.Shared;
using Olve.Pipelines.Shared.Persistence;
using Olve.TypeSpec;
using Olve.Utilities.Paginations;
using Contract = Olve.Pipelines.Api;

namespace Olve.Pipelines.Pipelines.Rollbacks;

[OperationHandler]
public sealed class PlanRollbackHandler(RollbackService rollbacks, PipelineSecretService secrets, RollbackViews views) : Contract.IRollbacksPlanHandler
{
    public async Task<Contract.RollbacksPlanResponse> HandleAsync(Contract.RollbacksPlanRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        var set = await secrets.ListSetAsync(id, cancellationToken);
        return rollbacks.Plan(id, request.UntilStage, request.Build, set).TryPickProblems(out var problems, out var plan)
            ? RunViews.Fail<Contract.RollbacksPlanResponse>(problems, p => new Contract.RollbacksPlanResponse.NotFound(p), p => new Contract.RollbacksPlanResponse.Conflict(p), p => new Contract.RollbacksPlanResponse.BadRequest(p))
            : new Contract.RollbacksPlanResponse.Ok(views.ToApi(id, plan));
    }
}

[OperationHandler]
public sealed class ExecuteRollbackHandler(
    RollbackService rollbacks, PipelineSecretService secrets, RollbackViews views, IStateDurability durability, IHttpContextAccessor http) : Contract.IRollbacksExecuteHandler
{
    public async Task<Contract.RollbacksExecuteResponse> HandleAsync(Contract.RollbacksExecuteRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        var set = await secrets.ListSetAsync(id, cancellationToken);
        var by = SecretViews.Actor(http.HttpContext?.User);
        var expected = (request.Body.Steps ?? []).Select(s => new ExpectedStep(s.Step, s.Current, s.Target)).ToList();
        var outcome = rollbacks.Execute(id, request.Body.UntilStage, request.Body.Build, expected, by, set);
        return (await durability.SavedAsync(outcome, cancellationToken)).TryPickProblems(out var problems, out var done)
            ? RunViews.Fail<Contract.RollbacksExecuteResponse>(problems, p => new Contract.RollbacksExecuteResponse.NotFound(p), p => new Contract.RollbacksExecuteResponse.Conflict(p), p => new Contract.RollbacksExecuteResponse.BadRequest(p), p => new Contract.RollbacksExecuteResponse.ServiceUnavailable(p))
            : new Contract.RollbacksExecuteResponse.Ok(new Contract.RollbackResult
            {
                Outcome = done switch
                {
                    RollbackOutcome.Started => Contract.RollbackOutcome.Started,
                    RollbackOutcome.Joined => Contract.RollbackOutcome.Joined,
                    RollbackOutcome.NothingToDo => Contract.RollbackOutcome.NothingToDo,
                    _ => Contract.RollbackOutcome.Refused,
                },
                Plan = views.ToApi(id, done.Plan),
                Run = done switch
                {
                    RollbackOutcome.Started s => s.Run.Number,
                    RollbackOutcome.Joined j => j.Run.Number,
                    _ => null,
                },
            });
    }
}

[OperationHandler]
public sealed class ContinueRollbackHandler(RollbackService rollbacks, RollbackViews views, IStateDurability durability, IHttpContextAccessor http) : Contract.IRollbacksContinueRollbackHandler
{
    public async Task<Contract.RollbacksContinueRollbackResponse> HandleAsync(Contract.RollbacksContinueRollbackRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        var run = rollbacks.Continue(id, SecretViews.Actor(http.HttpContext?.User));
        return (await durability.SavedAsync(run, cancellationToken)).TryPickProblems(out var problems, out var continued)
            ? RunViews.Fail<Contract.RollbacksContinueRollbackResponse>(problems, p => new Contract.RollbacksContinueRollbackResponse.NotFound(p), p => new Contract.RollbacksContinueRollbackResponse.Conflict(p), p => new Contract.RollbacksContinueRollbackResponse.Conflict(p), p => new Contract.RollbacksContinueRollbackResponse.ServiceUnavailable(p))
            : new Contract.RollbacksContinueRollbackResponse.Ok(views.ToApi(continued));
    }
}

[OperationHandler]
public sealed class GetRollbackStatusHandler(RollbackService rollbacks, RollbackViews views) : Contract.IRollbacksStatusHandler
{
    public Task<Contract.RollbacksStatusResponse> HandleAsync(Contract.RollbacksStatusRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        return Task.FromResult<Contract.RollbacksStatusResponse>(rollbacks.State(id).TryPickProblems(out var problems, out var state)
            ? new Contract.RollbacksStatusResponse.NotFound(ApiProblems.Of([.. problems]))
            : new Contract.RollbacksStatusResponse.Ok(views.ToApi(id, state)));
    }
}

[OperationHandler]
public sealed class UnblockPipelineHandler(RollbackService rollbacks, RollbackViews views, IStateDurability durability, IHttpContextAccessor http) : Contract.IRollbacksUnblockHandler
{
    public async Task<Contract.RollbacksUnblockResponse> HandleAsync(Contract.RollbacksUnblockRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        var state = rollbacks.Unblock(id, SecretViews.Actor(http.HttpContext?.User));
        return (await durability.SavedAsync(state, cancellationToken)).TryPickProblems(out var problems, out var unblocked)
            ? RunViews.Fail<Contract.RollbacksUnblockResponse>(problems, p => new Contract.RollbacksUnblockResponse.NotFound(p), p => new Contract.RollbacksUnblockResponse.Conflict(p), p => new Contract.RollbacksUnblockResponse.Conflict(p), p => new Contract.RollbacksUnblockResponse.ServiceUnavailable(p))
            : new Contract.RollbacksUnblockResponse.Ok(views.ToApi(id, unblocked));
    }
}

[OperationHandler]
public sealed class ListRollbackBlocksHandler(RollbackService rollbacks, RollbackViews views) : Contract.IRollbacksBlocksHandler
{
    public Task<Contract.RollbacksBlocksResponse> HandleAsync(Contract.RollbacksBlocksRequest request, CancellationToken cancellationToken)
    {
        var filter = request.PipelineId is { } id ? PipelineViews.PipelineId(id) : (Id<Pipeline>?)null;
        return Task.FromResult<Contract.RollbacksBlocksResponse>(new Contract.RollbacksBlocksResponse.Ok(
            rollbacks.Blocks()
                .Where(b => filter is null || b.PipelineId == filter)
                .Select(b => views.ToApi(b.PipelineId, b.Block))
                .OfType<Contract.RollbackBlock>()
                .OrderBy(b => b.Pipeline, StringComparer.Ordinal).ThenBy(b => b.PipelineId)
                .Paginate(request.Pagination)));
    }
}

/// <summary>Maps rollback plans, runs and blocks to the contract. Transient.</summary>
public sealed class RollbackViews(PipelineService pipelines, RunService runs, AttemptService attempts, AttachmentStore<Pipeline, PipelineRollbackBlock> blocks)
{
    public Contract.RollbackPlan ToApi(Id<Pipeline> pipelineId, RollbackPlan plan) => new()
    {
        Cut = ToApi(plan.Cut),
        Build = plan.Build,
        Stages = [.. plan.Stages.Select(s => new Contract.PlannedRollbackStage
        {
            Stage = ToApi(s.Stage),
            Current = s.Current,
            Target = s.Target,
            Reason = s.Reason,
            Steps = [.. s.Steps.Select(ToApi)],
        })],
        Order = [.. plan.Steps.Select(ToApi)],
        Reverts = [.. plan.Reverts],
        Candidates = [.. plan.Candidates.Select(c => new Contract.RollbackCandidate { Run = c.Run, VersionStamp = c.VersionStamp, Commit = c.Commit, DeployedAt = c.DeployedAt })],
        Refusals = [.. plan.Refusals],
        Warnings = [.. plan.Warnings],
        Blocked = blocks.TryGet(pipelineId, out var block) ? ToApi(pipelineId, block) : null,
    };

    public Contract.RollbackStatus ToApi(Id<Pipeline> pipelineId, RollbackState state) => new()
    {
        Block = state.Block is { } b ? ToApi(pipelineId, b) : null,
        Latest = state.Latest is { } run ? ToApi(run) : null,
    };

    public Contract.RollbackBlock? ToApi(Id<Pipeline> pipelineId, PipelineRollbackBlock block) =>
        pipelines.TryGet(pipelineId, out var pipeline)
            ? new Contract.RollbackBlock
            {
                Id = pipelineId.Value.Value,
                PipelineId = pipelineId.Value.Value,
                Pipeline = pipeline.Name,
                Cut = ToApi(block.Cut),
                By = block.By,
                Since = block.Since,
                Refusal = block.Refusal,
                Run = block.RollbackRunId is { } runId && runs.TryGet(runId, out var run) ? run.Number : null,
            }
            : null;

    public Contract.RollbackRun ToApi(Run run)
    {
        var info = run.Rollback!;
        return new Contract.RollbackRun
        {
            Number = run.Number,
            Status = Enum.Parse<Contract.RunStatus>(run.Status.ToString()),
            Cut = ToApi(info.Cut),
            Steps = [.. info.Steps.Select(s => new Contract.RollbackRunStep
            {
                Step = s.StepName,
                Env = s.Env,
                Current = s.CurrentRunNumber,
                Target = s.TargetRunNumber,
                Action = s.Override ? Contract.RollbackAction.Override : Contract.RollbackAction.Rerun,
                Status = attempts.ListForStep(run.Id, s.StepName).LastOrDefault() is { } a ? a.Status.Discriminator() : "pending",
            })],
            Reverts = [.. info.Reverts],
            StartedBy = run.Trigger.StartedBy,
            CreatedAt = run.CreatedAt,
            FinishedAt = run.FinishedAt,
        };
    }

    /// <summary>A run view's <c>rollback</c>: null for a run that isn't a rollback.</summary>
    public static Contract.RunRollback? ToApi(RollbackInfo? rollback) =>
        rollback is null ? null : new() { Cut = ToApi(rollback.Cut), Reverts = [.. rollback.Reverts] };

    private static Contract.RollbackCut ToApi(StageRef cut) => new()
    {
        Id = cut.StageId.Value.Value,
        SystemName = cut.SystemName,
        DisplayName = cut.DisplayName,
        VersionNumber = cut.VersionNumber,
        Steps = [.. cut.Steps],
    };

    private static Contract.StageView ToApi(Stage stage) => new() { Id = stage.Id.Value.Value, SystemName = stage.SystemName, DisplayName = stage.DisplayName };

    private static Contract.PlannedRollbackStep ToApi(PlannedStep s) => new()
    {
        Step = s.Step,
        Env = s.Env,
        Current = s.Current,
        Target = s.Target,
        Attempted = s.Attempted,
        Commit = s.Commit,
        Problem = s.Problem,
        Action = s.Override ? Contract.RollbackAction.Override : Contract.RollbackAction.Rerun,
    };
}
