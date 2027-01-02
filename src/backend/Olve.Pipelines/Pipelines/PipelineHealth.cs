using Olve.Pipelines.Pipelines.Configs;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Pipelines.Versions;
using Olve.Pipelines.Shared;

namespace Olve.Pipelines.Pipelines;

/// <summary>
/// Health of a pipeline over its runs. <see cref="Status"/> is a <see cref="PipelineStatus"/>
/// value: disabled while the pipeline is disabled, else running when any run is Running, else from the latest settled run (Succeeded/Failed —
/// cancelled and superseded runs say nothing about health, and a run that skipped steps still succeeded).
/// </summary>
/// <param name="LastRun">The newest run, whatever its status.</param>
/// <param name="LastSettledRun">The newest Succeeded or Failed run.</param>
/// <param name="Activation">Active version or the switch in progress (null = no version yet).</param>
/// <param name="HeldRuns">Running runs held at a blocked step.</param>
/// <param name="PausedRuns">Running runs that are paused, newest first.</param>
/// <param name="Pending">A version waiting for its config or secrets (or the active one, held), with the reasons.</param>
/// <param name="ExpiringSecrets">Secrets expired or expiring within <see cref="PipelineSecretExpiryService.Warning"/>, soonest first.</param>
/// <param name="Ci">Open pull requests; null when the pipeline declares no CI.</param>
/// <param name="Disabled">Set while the pipeline is disabled.</param>
public record PipelineHealth(
    string Status,
    RunSummary? LastRun,
    RunSummary? LastSettledRun,
    int RunningRuns,
    PipelineActivation? Activation,
    string[] BlockedSteps,
    RunSummary[] HeldRuns,
    PendingVersionInfo? Pending = null,
    ExpiringSecret[]? ExpiringSecrets = null,
    Ci.CiHealth? Ci = null,
    PipelineDisable? Disabled = null,
    RunSummary[]? PausedRuns = null);

/// <summary>Computes <see cref="PipelineHealth"/>. Stateless query; transient.</summary>
public class PipelineHealthService(
    RunService runs,
    RunViewService views,
    PipelineActivationService activations,
    StepBlockService blocks,
    AttachmentStore<Pipeline, PendingVersion> pendingVersions,
    PipelineSecretExpiryService secretExpiries,
    PipelineAvailabilityService availability,
    Ci.CiHealthService? ci = null)
{
    public PipelineHealth Get(Id<Pipeline> pipelineId)
    {
        var all = runs.ListByPipeline(pipelineId); // newest first
        var running = all.Where(r => r.Status is RunStatus.Running).ToList();
        var lastSettled = all.FirstOrDefault(r => r.Status is RunStatus.Succeeded or RunStatus.Failed);
        var activation = activations.TryGet(pipelineId, out var a) ? a : null;
        var disabled = availability.Current(pipelineId);

        return new PipelineHealth(
            disabled is null ? Compute(running.Count > 0, lastSettled?.Status) : PipelineStatus.Disabled,
            all.Count > 0 ? views.Summarize(all[0]) : null,
            lastSettled is null ? null : views.Summarize(lastSettled),
            running.Count,
            activation,
            blocks.ListBlocked(pipelineId).ToArray(),
            running.Where(r => r.HeldAt is not null).Select(views.Summarize).ToArray(),
            PendingInfo(pendingVersions, activation, pipelineId),
            secretExpiries.Expiring(pipelineId),
            ci?.Get(pipelineId),
            disabled,
            running.Where(r => r.Pause is not null).Select(views.Summarize).ToArray());
    }

    /// <summary>The pending version of a pipeline as the health and binding views show it.</summary>
    public static PendingVersionInfo? PendingInfo(AttachmentStore<Pipeline, PendingVersion> pendingVersions, PipelineActivation? activation, Id<Pipeline> pipelineId)
    {
        if (!pendingVersions.TryGet(pipelineId, out var pending))
            return null;
        var held = activation switch
        {
            PipelineActivation.Active a => a.VersionId == pending.VersionId,
            PipelineActivation.Draining d => d.ToVersionId == pending.VersionId,
            _ => false,
        };
        return PendingVersionInfo.From(pending, held);
    }

    public static string Compute(bool anyRunning, RunStatus? lastSettled) => (anyRunning, lastSettled) switch
    {
        (true, RunStatus.Failed) => PipelineStatus.RunningUnhealthy,
        (true, _) => PipelineStatus.RunningHealthy,
        (false, RunStatus.Failed) => PipelineStatus.Unhealthy,
        (false, RunStatus.Succeeded) => PipelineStatus.Healthy,
        _ => PipelineStatus.Idle,
    };
}
