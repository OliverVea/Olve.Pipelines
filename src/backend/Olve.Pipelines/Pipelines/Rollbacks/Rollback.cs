using System.Text.Json.Serialization;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Stages;
using Olve.Pipelines.Pipelines.Versions;

namespace Olve.Pipelines.Pipelines.Rollbacks;

/// <summary>
/// Where a rollback cuts a pipeline: a stage of one version, named by its id and (when it has them) its systemName and
/// displayName, plus the steps the stage has (the steps a rollback blocks). A run on another version finds the cut by the systemName, else by those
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
/// What makes a run a rollback run (<see cref="Run.Rollback"/>): build <see cref="TargetRunNumber"/> deployed again from
/// the <see cref="Cut"/> stage on. Its steps before the cut reuse the target's outputs; from the cut on it runs like any
/// run, except that the units in <see cref="Actions"/> run their step's rollback action.
/// </summary>
/// <param name="Actions">The units (steps, matrix cells) from the cut on that run their rollback action: the target ran
/// them successfully and the step has one.</param>
/// <param name="Paused">The builds the rollback paused when it started.</param>
/// <param name="LegacySteps">The steps of a rollback run from before rollbacks were runs of their target; read on load
/// only, to find the target.</param>
public sealed record RollbackInfo(
    StageRef Cut,
    Id<Run> TargetRunId,
    int TargetRunNumber,
    IReadOnlyList<string>? Actions = null,
    IReadOnlyList<int>? Paused = null,
    [property: JsonPropertyName("Steps")] IReadOnlyList<LegacyRollbackStep>? LegacySteps = null)
{
    public bool UsesAction(string unitName) => Actions?.Contains(unitName, StringComparer.Ordinal) == true;
}

/// <summary>A step of a rollback run from before rollbacks were runs of their target: only its target is read.</summary>
public sealed record LegacyRollbackStep(Id<Run> TargetRunId, int TargetRunNumber);
