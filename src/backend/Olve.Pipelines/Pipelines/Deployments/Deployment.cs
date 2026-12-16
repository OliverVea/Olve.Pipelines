using System.Text.Json;
using System.Text.Json.Serialization;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Stages;
using Olve.Pipelines.Pipelines.Versions;
using Olve.Utilities.Lookup;

namespace Olve.Pipelines.Pipelines.Deployments;

/// <summary>
/// One attempt of a step whose manifest declares <c>env</c> that started deploying (<see cref="Outcome"/>), and, once it
/// succeeded, a build the environment got. It keeps what
/// deploying that build again needs without rebuilding (the pinned version and config snapshot, the attempt's
/// assembled input with its image digests and source tree), and lives as long as its run: it is saved in the run's
/// <c>run.json</c> and deleted with it. Its id is the attempt's, so recording it twice is a no-op.
/// </summary>
/// <param name="Commit">The commit deployed: the input's <c>source.sha</c>, else the branch head the push trigger fired for.</param>
/// <param name="ConfigSnapshot">The run's pinned config snapshot; null when the version declares no config.</param>
/// <param name="Input">The attempt's <c>input.json</c> (null when it was not kept).</param>
/// <param name="Output">The attempt's output JSON (null for a step without an output model).</param>
/// <param name="StageId">The stage the step ran in (<see cref="Stage.IdOf"/>); null on records from before stages had ids,
/// whose stage <see cref="DeploymentService.StageOf"/> works out from the run's plan.</param>
/// <param name="StageName">The stage's systemName, when it has one.</param>
/// <param name="StageDisplayName">The stage's displayName, when it has one.</param>
/// <param name="Outcome">How the attempt ended, or that it is still deploying; null (records from before attempts were
/// recorded) is <see cref="DeploymentOutcome.Succeeded"/>.</param>
/// <param name="StartedAt">When the attempt started deploying; null on records from before attempts were recorded.</param>
/// <param name="DeployedAt">When the attempt finished; while it is deploying, when it started.</param>
/// <param name="BuildRunId">On a rollback run's deployment: the run whose build it deployed again (null = its own run's build).</param>
/// <param name="BuildRunNumber">That run's number.</param>
public record Deployment(
    Id<Deployment> Id,
    Id<Pipeline> PipelineId,
    string Env,
    string StepName,
    Id<Run> RunId,
    int RunNumber,
    string VersionStamp,
    Id<Attempt> AttemptId,
    int AttemptNumber,
    Id<PipelineVersion> VersionId,
    int VersionNumber,
    int? ConfigSnapshot,
    string? Commit,
    string? Input,
    string? Output,
    IReadOnlyList<AttemptLink>? Links,
    DateTimeOffset DeployedAt,
    Id<Stage>? StageId = null,
    string? StageName = null,
    string? StageDisplayName = null,
    DeploymentOutcome? Outcome = null,
    DateTimeOffset? StartedAt = null,
    Id<Run>? BuildRunId = null,
    int? BuildRunNumber = null) : IHasId<Id<Deployment>>
{
    /// <summary><see cref="Outcome"/>, a missing one read as succeeded.</summary>
    [JsonIgnore]
    public DeploymentOutcome EffectiveOutcome => Outcome ?? DeploymentOutcome.Succeeded;

    /// <summary>The environment got this build.</summary>
    [JsonIgnore]
    public bool Succeeded => EffectiveOutcome is DeploymentOutcome.Succeeded;

    /// <summary>The build deployed: the run that built it (for a rollback, the target run, not the rollback run).</summary>
    [JsonIgnore]
    public int Build => BuildRunNumber ?? RunNumber;

    [JsonIgnore]
    public Id<Run> BuildRun => BuildRunId ?? RunId;

    /// <summary>A rollback run redeployed an older build.</summary>
    [JsonIgnore]
    public bool IsRollback => BuildRunId is not null;

    public static Id<Deployment> IdOf(Id<Attempt> attempt) => new(attempt.Value);

    /// <summary>The input's <c>source.sha</c> (the library deploys' <c>Source</c>), else <paramref name="pushSha"/>.</summary>
    public static string? CommitOf(string? input, string? pushSha)
    {
        if (input is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(input);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("source", out var source)
                    && source.ValueKind == JsonValueKind.Object
                    && source.TryGetProperty("sha", out var sha)
                    && sha.ValueKind == JsonValueKind.String
                    && sha.GetString() is { Length: > 0 } value)
                    return value;
            }
            catch (JsonException)
            {
            }
        }

        return pushSha;
    }
}

/// <summary>How a deploy attempt ended, or that it is still deploying.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeploymentOutcome>))]
public enum DeploymentOutcome
{
    /// <summary>The attempt is running: the environment may be part-way to its build.</summary>
    InProgress,
    /// <summary>The attempt succeeded: the environment runs its build.</summary>
    Succeeded,
    /// <summary>The step failed or timed out after it started.</summary>
    Failed,
    /// <summary>Someone (or the service) cancelled it after it started.</summary>
    Cancelled,
    /// <summary>Its Job vanished (a server restart found it gone) or its pod was evicted: its outcome is unknown.</summary>
    Lost,
}

/// <summary>What an environment's newest deploy attempt says about it.</summary>
public enum EnvironmentState
{
    /// <summary>The newest attempt succeeded.</summary>
    Ok,
    /// <summary>An attempt is running.</summary>
    Deploying,
    /// <summary>The newest attempt did not succeed: the environment may run the last good build, the attempted one, or a mix.</summary>
    Unknown,
}
