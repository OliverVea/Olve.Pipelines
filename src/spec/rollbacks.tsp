import "@typespec/http";
import "./errors.tsp";
import "./runs.tsp";
import "@olivervea/typespec-csharp";

using Http;
using Olve.CSharp;

namespace Pipelines;

/** A stage of a pipeline version: its id, fixed when the version was reconciled, and its optional names. */
model StageView {
  @format("uuid") id: string;

  /** The stage's name in commands, an alias of its id; null when the pipeline doesn't name the stage. */
  systemName: string | null;

  /** The stage's name in the UI; falls back to `systemName`; null when the pipeline gives none. */
  displayName: string | null;
}

/** Where a rollback cuts the pipeline: the stage and the version it was named in, and the steps that stage has (the steps a rollback blocks). */
model RollbackCut {
  ...StageView;
  versionNumber: int32;
  steps: string[];
}

/**
 * What a rollback does with a step. `reuse`: a step before the cut; the rollback takes the target build's output.
 * `excluded`: the target's input leaves the step out. `rerun`: the step runs again (the target ran it before).
 * `rollbackAction`: the step's own rollback action runs (e.g. moving an npm dist-tag back), as the target already ran
 * the step. `firstRun`: the target never ran the step (it never got this far), so it runs for the first time.
 */
enum RollbackStepAction {
  reuse,
  excluded,
  rerun,
  rollbackAction,
  firstRun,
}

/** A step (a matrix cell) of a rollback and what the rollback does with it. */
model RollbackPreviewStep {
  /** The step's name, or a matrix cell's. */
  step: string;

  /** The stage's systemName, else its id. */
  stage: string;

  action: RollbackStepAction;

  /**
   * The step publishes: it has a rollback action (how a pipeline marks a step that a second run would publish again)
   * and the target never ran it, so it runs for the first time and publishes the target's release.
   */
  publishes: boolean;
}

/** What a rollback until `cut` to build `target` would do. Read-only. */
model RollbackPreview {
  cut: RollbackCut;
  target: int32;

  /** Every step in pipeline order. */
  steps: RollbackPreviewStep[];

  /** The Running builds the rollback would pause: each has started a stage at or after the cut. */
  pauses: int32[];
}

/** A build a rollback can deploy to a stage: it finished every stage before it. */
model RollbackCandidate {
  /** The build's run id. */
  @format("uuid") id: string;

  run: int32;
  versionStamp: string;
  status: RunStatus;

  /** The commit its push trigger fired for; null when it wasn't a push. */
  commit: string | null;

  createdAt: utcDateTime;

  /** When the run ended. */
  finishedAt: utcDateTime | null;
}

/** Roll back until a stage to a build. */
model RollbackRequest {
  /** The stage's systemName or id; a systemName wins when a value matches both. */
  untilStage: string;

  /** The build to deploy from the stage on. */
  build: int32;
}

/** A rollback run: build `target` deployed again from the cut stage on. `status` is the run's. */
model RollbackRun {
  number: int32;
  status: RunStatus;
  cut: RollbackCut;
  target: int32;

  /** The builds the rollback paused when it started. */
  paused: int32[];

  /** The blocked step holding the rollback run (a block someone set on a later step); null when it isn't held. */
  heldAt: string | null;

  /** Who started the rollback; null when it wasn't recorded. */
  startedBy: string | null;

  createdAt: utcDateTime;

  /** Null while the run is Running. */
  finishedAt: utcDateTime | null;
}

/** A pipeline's rollback state: its newest rollback run. */
model RollbackStatus {
  /** Null when the pipeline has no rollback run. */
  latest: RollbackRun | null;
}

/**
 * Rolling a pipeline back until a stage to an older build. A rollback blocks the cut stage's steps (ordinary step blocks:
 * the `Steps` operations list and lift them), pauses the builds that started a stage at or after it, and starts a
 * rollback run: a new run of the target build that reuses the target's outputs before the cut and runs every step from
 * the cut on.
 */
@tag("Rollbacks")
@route("/api")
interface Rollbacks {
  /**
   * The builds a rollback until `untilStage` can deploy, newest first (by number, then id): builds of the active
   * pipeline version that are not running, not rollback runs, and whose every step before the stage succeeded, was
   * skipped or was left out by their input, which includes the stage. `limit` items (50 when left out, at most 500)
   * from `offset` (default 0).
   */
  @summary("List the builds a rollback can deploy")
  @paged(#{ defaultLimit: 50, maxLimit: 500 })
  @get @route("pipelines/{pipelineId}/rollback/builds") builds(
    @path @format("uuid") pipelineId: string,
    @query untilStage: string,
  ): Slice<RollbackCandidate> | NotFound | BadRequest | Conflict;

  /** What `POST …/rollback` with the same stage and build would do, or why it would be refused. Changes nothing. */
  @summary("Preview a rollback")
  @get @route("pipelines/{pipelineId}/rollback/preview") preview(
    @path @format("uuid") pipelineId: string,
    @query untilStage: string,
    @query build: int32,
  ): RollbackPreview | NotFound | BadRequest | Conflict;

  /**
   * Rolls back until `untilStage` to `build`: blocks the stage's steps (kept whatever the outcome; lift each with
   * `POST …/steps/{step}/unblock`), pauses every Running build that started a stage at or after
   * it (`POST …/runs/{number}/unpause` lets each go on) and starts the rollback run. The rollback run ignores the blocks rollbacks
   * set and deploys over newer builds; it stops at the first failed step. A refusal changes nothing. 409 while another
   * rollback runs.
   */
  @summary("Roll back")
  @post @route("pipelines/{pipelineId}/rollback") execute(
    @path @format("uuid") pipelineId: string,
    @body body: RollbackRequest,
  ): RollbackRun | NotFound | BadRequest | Conflict | ServiceUnavailable;

  @summary("Get a pipeline's rollback state")
  @get @route("pipelines/{pipelineId}/rollback") status(@path @format("uuid") pipelineId: string): RollbackStatus | NotFound;
}
