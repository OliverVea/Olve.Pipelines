using Olve.Pipelines.Pipelines.Deployments;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Stages;
using Olve.Pipelines.Pipelines.Versions;

namespace Olve.Pipelines.Pipelines.Rollbacks;

/// <summary>
/// Where a rollback cuts a pipeline: a stage of one version, named by its id and (when it has them) its systemName and
/// displayName, plus the steps the stage has. A run on another version finds the cut by the systemName, else by those
/// step names (<see cref="RollbackCut.IndexIn"/>).
/// </summary>
public sealed record StageRef(
    Id<Stage> StageId,
    Id<PipelineVersion> VersionId,
    int VersionNumber,
    string? SystemName,
    string? DisplayName,
    IReadOnlyList<string> Steps)
{
    /// <summary>How people name it: the systemName, else the id.</summary>
    public string Name => SystemName ?? StageId.Value.Value.ToString("D");

    public string Label => DisplayName ?? Name;

    public static StageRef Of(Stage stage, PipelineVersion version, IEnumerable<string> steps) =>
        new(stage.Id, version.Id, version.Number, stage.SystemName, stage.DisplayName, [.. steps]);
}

/// <summary>
/// A blocked cut (<c>pipeline-state.json</c>): no run is promoted into <see cref="Cut"/> or a later stage until someone
/// runs <c>pl unblock</c>. One per pipeline. Set when a rollback is executed, refused or not; <see cref="Refusal"/> says
/// why the last one redeployed nothing.
/// </summary>
public sealed record PipelineRollbackBlock(
    StageRef Cut,
    string? By,
    DateTimeOffset Since,
    Id<Run>? RollbackRunId = null,
    string? Refusal = null);

/// <summary>
/// What makes a run a rollback run (<see cref="Run.Rollback"/>): the cut, the steps it reruns in order and the builds it
/// reverts. Each step reruns with the input its target build ran it with, on that build's pinned version and config
/// snapshot.
/// </summary>
public sealed record RollbackInfo(
    StageRef Cut,
    IReadOnlyList<RollbackStep> Steps,
    IReadOnlyList<int> Reverts)
{
    public bool TryGetStep(string stepName, out RollbackStep step)
    {
        step = Steps.FirstOrDefault(s => s.StepName == stepName)!;
        return step is not null;
    }
}

/// <summary>One step a rollback run reruns: <see cref="StepName"/> goes from build <see cref="CurrentRunNumber"/> back to
/// <see cref="TargetRunNumber"/>, with the input that build ran it with (<see cref="Input"/>; for a deploy step, the input of
/// its deployment <see cref="TargetDeploymentId"/>).</summary>
/// <param name="Env">The environment a deploy step declares; null for other steps.</param>
/// <param name="Override">The step runs its own rollback action (harness <c>rollback &lt;step&gt;</c>) instead of rerunning.</param>
/// <param name="Context">The action's <c>$rollback</c> (target and current build with their outputs); null for a rerun.</param>
public sealed record RollbackStep(
    Id<Stage> StageId,
    string? StageName,
    string StepName,
    string? Env,
    int CurrentRunNumber,
    Id<Run> TargetRunId,
    int TargetRunNumber,
    Id<Deployment>? TargetDeploymentId,
    string Input,
    bool Override = false,
    string? Context = null);
