using Olve.Pipelines.Pipelines;
using Olve.Pipelines.Pipelines.Configs;
using Olve.Pipelines.Pipelines.Manifests;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Pipelines.Triggers;
using Olve.Pipelines.Pipelines.Versions;

namespace Olve.Pipelines.Shared.Persistence;

/// <summary>
/// <c>pipeline-versions.json</c>: version metadata; manifests are objects of their own, by hash. An older file (no
/// <see cref="ManifestsByHash"/>) has them only at <c>versions/&lt;p&gt;/&lt;n&gt;/manifest.json</c>, copied by hash on load.
/// </summary>
public record PipelineVersionIndexSnapshot(PipelineVersionMetadata[] Versions, bool? ManifestsByHash = null);

/// <summary>A <see cref="PipelineVersion"/> in the index.</summary>
public record PipelineVersionMetadata(
    Id<PipelineVersion> Id,
    Id<Pipeline> PipelineId,
    int Number,
    string ManifestHash,
    string? CommitSha,
    string BinaryKey,
    IReadOnlyDictionary<string, int> StepVersions,
    IReadOnlyDictionary<string, int> ModelVersions,
    DateTimeOffset CreatedAt,
    string? CodeHash = null)
{
    public static PipelineVersionMetadata From(PipelineVersion v)
        => new(v.Id, v.PipelineId, v.Number, v.ManifestHash, v.CommitSha, v.BinaryKey, v.StepVersions, v.ModelVersions, v.CreatedAt, v.CodeHash);

    public PipelineVersion ToVersion(string? codeHash)
        => new(Id, PipelineId, Number, ManifestHash, CommitSha, BinaryKey, StepVersions, ModelVersions, CreatedAt, codeHash);
}

/// <summary>
/// <c>pipeline-state.json</c>: per-pipeline operational state (active version/switch, number sequences,
/// blocked steps, the run start queued during a drain, entity-version history, poll-trigger last values, secret expiries, disables and their history).
/// Optional members may be missing from older files (null on load); <see cref="Gates"/> is the former name
/// of <see cref="BlockedSteps"/>, read but no longer written. <see cref="RollbackBlocks"/> are the pipeline-level blocks a
/// rollback set before it blocked its cut stage's steps instead: read once, converted to blocked steps, no longer written.
/// </summary>
public record PipelineStateSnapshot(
    PipelineActivationEntry[] Activations,
    PipelineSequencesEntry[] Sequences,
    LegacyBlockedStepsEntry[]? Gates = null,
    PendingRunStartEntry[]? PendingStarts = null,
    EntityVersionHistoryEntry[]? EntityVersions = null,
    PollTriggerStatesEntry[]? PollTriggers = null,
    PipelineBlockedStepsEntry[]? BlockedSteps = null,
    PendingVersionEntry[]? PendingVersions = null,
    PipelineSecretExpiriesEntry[]? SecretExpiries = null,
    PipelineAvailabilityEntry[]? Availability = null,
    LegacyRollbackBlockEntry[]? RollbackBlocks = null);

/// <summary>A pipeline-level rollback block from an older <c>pipeline-state.json</c>; only its cut is read (see <see cref="PipelineStateSnapshot.RollbackBlocks"/>).</summary>
public record LegacyRollbackBlockEntry(Id<Pipeline> PipelineId, LegacyRollbackBlock Block);

/// <summary>The cut a former rollback block held runs at.</summary>
public record LegacyRollbackBlock(Pipelines.Rollbacks.StageRef Cut);

public record PipelineAvailabilityEntry(Id<Pipeline> PipelineId, PipelineAvailability Availability);

public record PipelineSecretExpiriesEntry(Id<Pipeline> PipelineId, PipelineSecretExpiries Expiries);

public record PendingVersionEntry(Id<Pipeline> PipelineId, PendingVersion Pending);

/// <summary><c>pipeline-config.json</c>: config snapshot metadata; each document is its own write-once object.</summary>
public record ConfigSnapshotIndexSnapshot(ConfigSnapshotMetadata[] Snapshots);

/// <summary>A <see cref="ConfigSnapshot"/> without its YAML.</summary>
public record ConfigSnapshotMetadata(
    Id<ConfigSnapshot> Id,
    Id<Pipeline> PipelineId,
    int Number,
    string Author,
    DateTimeOffset CreatedAt,
    int? RestoredFrom)
{
    public static ConfigSnapshotMetadata From(ConfigSnapshot s) => new(s.Id, s.PipelineId, s.Number, s.Author, s.CreatedAt, s.RestoredFrom);

    public ConfigSnapshot WithYaml(string yaml) => new(Id, PipelineId, Number, yaml, Author, CreatedAt, RestoredFrom);
}

public record PollTriggerStatesEntry(Id<Pipeline> PipelineId, PollTriggerStates States);

/// <summary>A pipeline's full model/step version history (<see cref="ManifestVersions.History"/>), fed to the next reconcile.</summary>
public record EntityVersionHistoryEntry(Id<Pipeline> PipelineId, EntityVersionMap History);

public record PipelineBlockedStepsEntry(Id<Pipeline> PipelineId, PipelineBlockedSteps Blocked);

public record LegacyBlockedStepsEntry(Id<Pipeline> PipelineId, PipelineBlockedSteps Gates);

public record PendingRunStartEntry(Id<Pipeline> PipelineId, PendingRunStart Pending);

public record PipelineActivationEntry(Id<Pipeline> PipelineId, PipelineActivation Activation);

public record PipelineSequencesEntry(Id<Pipeline> PipelineId, PipelineSequences Sequences);

/// <summary><c>runs.json</c>: which run objects exist (one entry per run; no run content).</summary>
public record RunIndexSnapshot(RunIndexEntry[] Runs);

public record RunIndexEntry(Id<Run> Id, Id<Pipeline> PipelineId, int Number);

/// <summary>
/// <c>runs/&lt;p&gt;/&lt;n&gt;/run.json</c>: one run and all its attempts, written together. Files from before <c>env</c> was
/// removed also hold <c>deployments</c>; it is ignored on load and dropped on the next write.
/// </summary>
public record RunDocument(Run Run, Attempt[] Attempts);
