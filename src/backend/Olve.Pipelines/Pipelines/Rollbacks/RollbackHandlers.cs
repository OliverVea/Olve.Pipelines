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
            : new Contract.RollbacksPlanResponse.Ok(views.ToApi(plan));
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
                Plan = views.ToApi(done.Plan),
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
            : new Contract.RollbacksStatusResponse.Ok(views.ToApi(state)));
    }
}

/// <summary>
/// A rollback no longer sets a pipeline-level block: it blocks the cut stage's steps (<c>pl step unblock</c> lifts
/// them). Kept until the contract drops the operation; it always answers that the pipeline is not blocked.
/// </summary>
[OperationHandler]
public sealed class UnblockPipelineHandler : Contract.IRollbacksUnblockHandler
{
    public Task<Contract.RollbacksUnblockResponse> HandleAsync(Contract.RollbacksUnblockRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.RollbacksUnblockResponse>(new Contract.RollbacksUnblockResponse.Conflict(ApiProblems.Of(
            new ConflictProblem("The pipeline is not blocked: a rollback blocks its cut stage's steps; lift them with `pl step unblock <pipeline>/<step>`."))));
}

/// <summary>A rollback no longer sets a pipeline-level block; kept until the contract drops the operation, it lists none.</summary>
[OperationHandler]
public sealed class ListRollbackBlocksHandler : Contract.IRollbacksBlocksHandler
{
    public Task<Contract.RollbacksBlocksResponse> HandleAsync(Contract.RollbacksBlocksRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Contract.RollbacksBlocksResponse>(new Contract.RollbacksBlocksResponse.Ok(
            Enumerable.Empty<Contract.RollbackBlock>().Paginate(request.Pagination)));
}

/// <summary>Maps rollback plans and runs to the contract. Transient.</summary>
public sealed class RollbackViews(AttemptService attempts)
{
    public Contract.RollbackPlan ToApi(RollbackPlan plan) => new()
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
        Blocked = null,
    };

    public Contract.RollbackStatus ToApi(RollbackState state) => new()
    {
        Block = null,
        Latest = state.Latest is { } run ? ToApi(run) : null,
    };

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
        Current = s.Current,
        Target = s.Target,
        Attempted = s.Attempted,
        Commit = s.Commit,
        Problem = s.Problem,
        Action = s.Override ? Contract.RollbackAction.Override : Contract.RollbackAction.Rerun,
    };
}
