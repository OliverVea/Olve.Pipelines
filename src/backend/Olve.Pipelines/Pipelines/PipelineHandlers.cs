using Olve.Pipelines.Pipelines.Configs;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Versions;
using Olve.Pipelines.Shared.Problems;
using Olve.TypeSpec;
using Api = Olve.Pipelines.Api;
using Olve.Utilities.Paginations;

namespace Olve.Pipelines.Pipelines;

[OperationHandler]
public sealed class ListPipelinesHandler(PipelineSummaryService pipelines) : Api.IPipelinesListHandler
{
    public Task<Api.PipelinesListResponse> HandleAsync(Api.PipelinesListRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<Api.PipelinesListResponse>(pipelines.List().OrderBy(p => p.Id.Value).Paginate(request.Pagination).Map(PipelineViews.ToApi));
}

[OperationHandler]
public sealed class GetPipelineHandler(PipelineSummaryService pipelines) : Api.IPipelinesGetHandler
{
    public Task<Api.PipelinesGetResponse> HandleAsync(Api.PipelinesGetRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        return Task.FromResult<Api.PipelinesGetResponse>(pipelines.TryGet(id, out var pipeline)
            ? PipelineViews.ToApi(pipeline)
            : new Api.PipelinesGetResponse.NotFound(PipelineViews.NotFound(id)));
    }
}

/// <summary>Deletes the pipeline with its runs, versions, binding and secrets (the cleanup services cascade).</summary>
[OperationHandler]
public sealed class DeletePipelineHandler(PipelineService pipelines) : Api.IPipelinesDeleteHandler
{
    public Task<Api.PipelinesDeleteResponse> HandleAsync(Api.PipelinesDeleteRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        return Task.FromResult<Api.PipelinesDeleteResponse>(pipelines.Delete(id).Succeeded
            ? new Api.PipelinesDeleteResponse.Ok()
            : new Api.PipelinesDeleteResponse.NotFound(PipelineViews.NotFound(id)));
    }
}

[OperationHandler]
public sealed class GetPipelineHealthHandler(PipelineService pipelines, PipelineHealthService health) : Api.IPipelinesHealthHandler
{
    public Task<Api.PipelinesHealthResponse> HandleAsync(Api.PipelinesHealthRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        return Task.FromResult<Api.PipelinesHealthResponse>(pipelines.TryGet(id, out _)
            ? PipelineViews.ToApi(health.Get(id))
            : new Api.PipelinesHealthResponse.NotFound(PipelineViews.NotFound(id)));
    }
}

/// <summary>The contract's view of the pipeline types.</summary>
public static class PipelineViews
{
    public static Id<Pipeline> PipelineId(Guid id) => new(new Id(id));

    public static ApiProblem NotFound(Id<Pipeline> id) => ApiProblems.Of(new NotFoundProblem("Pipeline '{0}' not found.", id));

    public static Api.Pipeline ToApi(PipelineSummary s) => new()
    {
        Id = s.Id.Value.Value,
        Name = s.Name,
        Description = s.Description,
        Repo = s.Repo,
        Health = ToApi(s.Health),
        Stages = [.. s.Stages.Select(ToApi)],
    };

    public static Api.PipelineHealth ToApi(PipelineHealth h) => new()
    {
        Status = Status(h.Status),
        LastRun = h.LastRun is null ? null : ToApi(h.LastRun),
        LastSettledRun = h.LastSettledRun is null ? null : ToApi(h.LastSettledRun),
        RunningRuns = h.RunningRuns,
        Activation = ToApi(h.Activation),
        Draining = h.Draining,
        BlockedSteps = h.BlockedSteps,
        HeldRuns = [.. h.HeldRuns.Select(ToApi)],
        Pending = h.Pending is null ? null : ToApi(h.Pending),
        ExpiringSecrets = [.. (h.ExpiringSecrets ?? []).Select(e => new Api.ExpiringSecret { Name = e.Name, ExpiresAt = e.ExpiresAt, Expired = e.Expired })],
        Ci = h.Ci is { } ci ? new Api.CiHealth { Open = ci.Open, Failing = ci.Failing, Running = ci.Running, Queued = ci.Queued } : null,
        Disabled = h.Disabled is null ? null : ToApi(h.Disabled),
    };

    public static Api.PipelineDisabled ToApi(PipelineDisable d) => new()
    {
        Reason = d.Reason,
        By = d.By,
        At = d.At,
        EnableAt = d.EnableAt,
        SkippedCount = d.SkippedCount,
        Skipped = [.. d.Skipped.Select(k => new Api.SkippedTrigger { Kind = SkippedKind(k.Kind), Trigger = k.Trigger, At = k.At, Detail = k.Detail })],
    };

    public static Api.PipelineAvailabilityEvent ToApi(AvailabilityEvent e) => e.Disabled
        ? new Api.PipelineAvailabilityDisabled { Id = AvailabilityId(e), By = e.By, At = e.At, Reason = e.Reason ?? "", EnableAt = e.EnableAt }
        : new Api.PipelineAvailabilityEnabled { Id = AvailabilityId(e), By = e.By, At = e.At, SkippedCount = e.SkippedCount ?? 0 };

    /// <summary>An availability event's id: when it happened and what changed; events are kept, never edited.</summary>
    public static string AvailabilityId(AvailabilityEvent e) =>
        $"{e.At.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture)}-{(e.Disabled ? "disable" : "enable")}";

    private static Api.SkippedTriggerKind SkippedKind(string kind) => kind switch
    {
        SkippedTriggerKinds.Push => Api.SkippedTriggerKind.Push,
        SkippedTriggerKinds.Poll => Api.SkippedTriggerKind.Poll,
        SkippedTriggerKinds.Webhook => Api.SkippedTriggerKind.Webhook,
        _ => Api.SkippedTriggerKind.Queued,
    };

    public static Api.RunSummary ToApi(RunSummary r) => new()
    {
        Id = r.Id.Value.Value,
        Number = r.Number,
        Status = ToApi(r.Status),
        TriggerKind = ToApi(r.TriggerKind),
        VersionNumber = r.VersionNumber,
        VersionStamp = r.VersionStamp,
        CreatedAt = r.CreatedAt,
        FinishedAt = r.FinishedAt,
        HeldAt = r.HeldAt,
        SupersededByNumber = r.SupersededByNumber,
        RerunOfNumber = r.RerunOfNumber,
        ConfigSnapshot = r.ConfigSnapshot,
        PushSha = r.PushSha,
        Rollback = Rollbacks.RollbackViews.ToApi(r.Rollback),
        PausedAt = r.PausedAt,
    };

    public static Api.RunStatus ToApi(RunStatus s) => s switch
    {
        RunStatus.Running => Api.RunStatus.Running,
        RunStatus.Succeeded => Api.RunStatus.Succeeded,
        RunStatus.Failed => Api.RunStatus.Failed,
        RunStatus.Cancelled => Api.RunStatus.Cancelled,
        _ => Api.RunStatus.Superseded,
    };

    public static Api.RunTriggerKind ToApi(RunTriggerKind k) => k switch
    {
        RunTriggerKind.Push => Api.RunTriggerKind.Push,
        RunTriggerKind.Poll => Api.RunTriggerKind.Poll,
        RunTriggerKind.Manual => Api.RunTriggerKind.Manual,
        _ => Api.RunTriggerKind.Webhook,
    };

    public static Api.PipelineActivation? ToApi(PipelineActivation? activation) => activation switch
    {
        PipelineActivation.Active a => new Api.PipelineActivationActive
        {
            VersionId = a.VersionId.Value.Value,
            VersionNumber = a.VersionNumber,
            Since = a.Since,
        },
        PipelineActivation.Draining d => new Api.PipelineActivationDraining
        {
            FromVersionId = d.FromVersionId.Value.Value,
            FromVersionNumber = d.FromVersionNumber,
            ToVersionId = d.ToVersionId.Value.Value,
            ToVersionNumber = d.ToVersionNumber,
            CancelRunning = d.CancelRunning,
            Since = d.Since,
        },
        _ => null,
    };

    public static Api.PendingVersionInfo ToApi(PendingVersionInfo p) => new()
    {
        Version = p.Version,
        Since = p.Since,
        Held = p.Held,
        Reasons = p.Reasons,
        ChangedDefaults = [.. p.ChangedDefaults.Select(c => new Api.ChangedDefault { Path = c.Path, From = c.From, To = c.To })],
    };

    private static Api.PipelineStageSummary ToApi(PipelineStageSummary s) => new()
    {
        When = [.. s.When.Select(c => new Api.RunStageCondition { Field = c.Field, Values = c.Values })],
        Steps = [.. s.Steps.Select(st => new Api.PipelineStepSummary { Name = st.Name, Status = st.Status, RunNumber = st.RunNumber, At = st.At, Links = RunViews.ToApi(st.Links) })],
    };

    private static Api.PipelineStatus Status(string status) => status switch
    {
        PipelineStatus.Healthy => Api.PipelineStatus.Healthy,
        PipelineStatus.RunningHealthy => Api.PipelineStatus.RunningHealthy,
        PipelineStatus.RunningUnhealthy => Api.PipelineStatus.RunningUnhealthy,
        PipelineStatus.Unhealthy => Api.PipelineStatus.Unhealthy,
        PipelineStatus.Disabled => Api.PipelineStatus.Disabled,
        _ => Api.PipelineStatus.Idle,
    };
}
