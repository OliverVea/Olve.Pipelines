import "@typespec/http";
import "@olivervea/typespec-csharp";
import "./errors.tsp";
import "./runs.tsp";

using Http;
using Olve.CSharp;

namespace Pipelines;

/** A pipeline with its bound repo, its health over runs and its current version's stages. */
model Pipeline {
  @format("uuid") id: string;
  name: string;

  /** Null when none was given. */
  description: string | null;

  /** The bound repository (`owner/name`); null for a pipeline without a binding. */
  repo: string | null;

  health: PipelineHealth;

  /** The current version's barrier stages (the switch target while draining); empty without a version. */
  stages: PipelineStageSummary[];
}

/** One barrier stage with the `when` conditions enclosing it. */
model PipelineStageSummary {
  when: RunStageCondition[];
  steps: PipelineStepSummary[];
}

/** A `when` condition: the input field and the literal values it may take. */
model RunStageCondition {
  field: string;
  values: unknown[];
}

/** A step and its latest attempt across runs. */
model PipelineStepSummary {
  name: string;

  /** The latest attempt's status; null when the step never ran, and then `runNumber` and `at` are null too. */
  status: AttemptState | null;

  /** The run of the latest attempt; null when the step never ran. */
  runNumber: int32 | null;

  /** When the latest attempt last changed status; null when the step never ran. */
  at: utcDateTime | null;

  /** The latest attempt's links; null when it reported none or the step never ran. */
  links?: AttemptLink[] | null;
}

enum PipelineStatus {
  Healthy: "Healthy",
  RunningHealthy: "Running (Healthy)",
  RunningUnhealthy: "Running (Unhealthy)",
  Unhealthy: "Unhealthy",
  Idle: "Idle",
  Disabled: "Disabled",
}

/**
 * Health of a pipeline over its runs: `Disabled` while the pipeline is disabled, else running when any run is
 * Running, else from the latest settled run (cancelled and superseded runs say nothing about health).
 */
model PipelineHealth {
  status: PipelineStatus;

  /** The newest run, whatever its status; null when the pipeline has no runs. */
  lastRun: RunSummary | null;

  /** The newest Succeeded or Failed run; null when there is none. */
  lastSettledRun: RunSummary | null;

  runningRuns: int32;

  /** The active version or the switch in progress (null = no version yet). */
  activation: PipelineActivation | null;

  draining: boolean;
  blockedSteps: string[];

  /** Running runs held at a blocked step. */
  heldRuns: RunSummary[];

  /** A version waiting for its config or secrets (or the active one, held), with the reasons; null when none waits. */
  pending?: PendingVersionInfo | null;

  /** Secrets expired or expiring within 14 days, soonest first. */
  expiringSecrets: ExpiringSecret[];

  /** Open pull requests and their CI; null when the pipeline declares no CI. */
  ci?: CiHealth | null;

  /** Set while the pipeline is disabled: no new runs start; null while it is enabled. */
  disabled?: PipelineDisabled | null;
}

/** Why and until when a pipeline is disabled, and what it skipped meanwhile. */
model PipelineDisabled {
  reason: string;

  /** Who disabled it. */
  by: string;

  at: utcDateTime;

  /** When it enables itself; null = until someone enables it. */
  enableAt: utcDateTime | null;

  /** How many trigger events were skipped since it was disabled. */
  skippedCount: int32;

  /** The latest skipped trigger events, newest first (at most 20). */
  skipped: SkippedTrigger[];
}

enum SkippedTriggerKind {
  Push: "push",
  Poll: "poll",
  Webhook: "webhook",

  /** A run start queued during a switch, dropped when the switch completed. */
  Queued: "queued",
}

/** A trigger event a disabled pipeline skipped. It is not replayed on enable. */
model SkippedTrigger {
  kind: SkippedTriggerKind;

  /** The trigger's name; null for a queued start. */
  trigger: string | null;

  at: utcDateTime;

  /** The pushed commit, or the polled value; null for a webhook event, a queued start, and an event without the field. */
  detail: string | null;
}

model DisablePipeline {
  /** Why it is disabled; shown wherever its state shows. */
  reason: string;

  /** When it enables itself (in the future); omitted = until someone enables it. */
  enableAt?: utcDateTime;
}

model EnablePipeline {
  /** Also start a run for the bound branch's head now, as a push would (de-dup applies). */
  push?: boolean;
}

/** A disable of a pipeline (also one that replaced the reason or enable-at of an earlier one). */
model PipelineAvailabilityDisabled {
  /** The event's id: when it happened and what changed (`<ticks>-disable`), so a client reading several pages dedupes by it. */
  id: string;

  change: "disabled";

  /** Who did it. */
  by: string;

  at: utcDateTime;

  /** The reason given. */
  reason: string;

  /** The enable-at time given; null when none was (disabled until someone enables it). */
  enableAt: utcDateTime | null;
}

/** An enable of a pipeline. */
model PipelineAvailabilityEnabled {
  /** The event's id: when it happened and what changed (`<ticks>-enable`), so a client reading several pages dedupes by it. */
  id: string;

  change: "enabled";

  /** Who did it; `enable-at` when it enabled itself at its enable-at time. */
  by: string;

  at: utcDateTime;

  /** How many trigger events were skipped while it was disabled. */
  skippedCount: int32;
}

/** One disable or enable of a pipeline, discriminated on `change`. */
@discriminated(#{ envelope: "none", discriminatorPropertyName: "change" })
union PipelineAvailabilityEvent {
  disabled: PipelineAvailabilityDisabled,
  enabled: PipelineAvailabilityEnabled,
}

/** Counts of open pull requests into `main` by their latest CI run, and the merge queue's length. */
model CiHealth {
  open: int32;
  failing: int32;
  running: int32;
  queued: int32;
}

/** A secret whose value expires soon or has expired. */
model ExpiringSecret {
  name: string;
  expiresAt: utcDateTime;
  expired: boolean;
}

/** New runs start on this version. */
model PipelineActivationActive {
  type: "active";
  @format("uuid") versionId: string;
  versionNumber: int32;
  since: utcDateTime;
}

/** A switch in progress: `from` starts no new runs while its in-flight jobs finish (or are cancelled). */
model PipelineActivationDraining {
  type: "draining";
  @format("uuid") fromVersionId: string;
  fromVersionNumber: int32;
  @format("uuid") toVersionId: string;
  toVersionNumber: int32;
  cancelRunning: boolean;
  since: utcDateTime;
}

@discriminated(#{ envelope: "none", discriminatorPropertyName: "type" })
union PipelineActivation {
  active: PipelineActivationActive,
  draining: PipelineActivationDraining,
}

model PendingVersionInfo {
  version: int32;
  since: utcDateTime;

  /** The pending version is the active one, held until its config or secrets are satisfied. */
  held: boolean;

  reasons: string[];
  changedDefaults: ChangedDefault[];
}

/** A config default the pending version changes. */
model ChangedDefault {
  path: string;
  from: string;
  to: string;
}

@tag("Pipelines")
@route("/api/pipelines")
interface Pipelines {
  /** The pipelines, whole, by id (a name can change with the manifest; clients sort by name to show them): `limit` items (100 when left out, at most 500) from `offset` (default 0). */
  @summary("List pipelines")
  @paged(#{ defaultLimit: 100, maxLimit: 500 })
  @get list(): Slice<Pipeline> | BadRequest;

  @summary("Get a pipeline")
  @get @route("{pipelineId}") get(@path @format("uuid") pipelineId: string): Pipeline | NotFound;

  /** Deletes the pipeline with its runs, versions, binding, secrets and Kubernetes Jobs, stopping any still running. */
  @summary("Delete a pipeline")
  @delete @route("{pipelineId}") delete(@path @format("uuid") pipelineId: string): OkResponse | NotFound;

  /** A pipeline's health over its runs, its activation, blocked steps and held runs. */
  @summary("Get a pipeline's health")
  @get @route("{pipelineId}/health") health(@path @format("uuid") pipelineId: string): PipelineHealth | NotFound;

  /**
   * No new runs start until it is enabled: push, poll and webhook events are skipped (and not replayed on
   * enable); manual starts, run reruns, step reruns and continues are refused. Runs in progress finish; pull
   * request CI and reconcile carry on. Disabling a disabled pipeline replaces its reason and enable-at time.
   */
  @summary("Disable a pipeline")
  @post @route("{pipelineId}/disable") disable(
    @path @format("uuid") pipelineId: string,
    @body body: DisablePipeline,
  ): PipelineDisabled | NotFound | BadRequest | ServiceUnavailable;

  /**
   * New runs start again. With `push`, also starts a run for the bound branch's head as a push would (de-dup
   * applies); without a binding or `onPush` that is a conflict and nothing changes. Enabling an enabled pipeline
   * changes nothing else.
   */
  @summary("Enable a pipeline")
  @post @route("{pipelineId}/enable") enable(
    @path @format("uuid") pipelineId: string,
    @body body: EnablePipeline,
  ): OkResponse | NotFound | Conflict | ServiceUnavailable;

  /** The pipeline's disables and enables, newest first (then by id): `limit` items (100 when left out, at most 500) from `offset` (default 0). */
  @summary("Get a pipeline's disable history")
  @paged(#{ defaultLimit: 100, maxLimit: 500, noId: true })
  @get @route("{pipelineId}/availability") availability(
    @path @format("uuid") pipelineId: string,
  ): Slice<PipelineAvailabilityEvent> | NotFound | BadRequest;
}
