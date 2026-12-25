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

/** Where a rollback cuts the pipeline: the stage and the version it was named in, and the steps that stage has (the steps executing the rollback blocks). */
model RollbackCut {
  ...StageView;
  versionNumber: int32;
  steps: string[];
}

/**
 * How a step is rolled back. `rerun`: it runs again with the input the target build ran it with (the default).
 * `override`: the step defines its own rollback action (e.g. moving an npm dist-tag back), which runs instead, with that
 * same input plus the target's and the current build's recorded outputs.
 */
enum RollbackAction {
  rerun,
  `override`: "override",
}

/**
 * A step from the cut on: the build it ran last and the one its rollback goes back to (null: it stays). A rollback reruns
 * the step with the input the target build ran it with, or runs the step's own rollback action (`action`).
 */
model PlannedRollbackStep {
  step: string;

  /** How the step is rolled back. */
  action: RollbackAction;

  /** The build the step last ran successfully (a rollback run counts as the build it went back to); 0 when none. */
  current: int32;

  /**
   * A newer attempt of the step that started running and did not succeed (failed, cancelled, lost or still running):
   * that attempt's build. It may have applied part of that build, so the step reruns even when `current` is the target.
   * Null when there is no such attempt.
   */
  attempted: int32 | null;

  /** The build the step goes back to; null when the step stays as it is. */
  target: int32 | null;

  /** The commit the target build ran the step with (its input's `source.sha`, else the commit its run was pushed for); null without a target or when neither is known. */
  commit: string | null;

  /** Why the step can't be rerun with the target's input, such as a missing recorded input; the plan then refuses. Null when it can. */
  problem: string | null;
}

/** A stage from the cut on. */
model PlannedRollbackStage {
  stage: StageView;

  /** The newest build that ran in the stage; null when nothing ran there yet. */
  current: int32 | null;

  /** The build it goes back to; null when it stays as it is (`reason` says why). */
  target: int32 | null;

  /** Why the stage stays as it is or can't go back; null when it goes back to `target`. */
  reason: string | null;
  steps: PlannedRollbackStep[];
}

/** A build the cut stage could go back to instead: healthy there, on the same pipeline version, older than what it runs now. */
model RollbackCandidate {
  run: int32;
  versionStamp: string;

  /** The commit the build ran (its input's `source.sha`, else the commit its run was pushed for); null when neither is known. */
  commit: string | null;

  /** When the build finished the cut stage. */
  deployedAt: utcDateTime;
}

/**
 * What a rollback would do, worked out by the server (only it picks the default targets). Nothing changes until it is
 * executed. Non-empty `refusals`: it would redeploy nothing.
 */
model RollbackPlan {
  cut: RollbackCut;

  /** The build asked for; null = each stage's default target. */
  build: int32 | null;

  /** Every stage from the cut on, in pipeline order. */
  stages: PlannedRollbackStage[];

  /** The steps to rerun, in the order they run: the last stage first, and within a stage the reverse of when they ran. */
  order: PlannedRollbackStep[];

  /** The builds it reverts. */
  reverts: int32[];

  /** Other builds the cut stage could go back to, newest first (at most 20). */
  candidates: RollbackCandidate[];

  refusals: string[];

  /**
   * What the rollback does that may surprise, without refusing: a secret a step declares that is not set (a declared
   * secret is optional, so the step reruns without it, as runs do while it is unset).
   */
  warnings: string[];
}

/** A step the caller expects the rollback to redeploy, as the plan it showed has it. */
model RollbackExpectedStep {
  step: string;
  current: int32;
  target: int32;
}

/** Execute a rollback: the cut, the build (as in the plan) and the steps the plan showed. */
model RollbackRequest {
  /** The stage's systemName or id; a systemName wins when a value matches both. */
  untilStage: string;

  build?: int32 | null;

  /** The plan's `order`: if what ran changed since, the request is refused with 409 and nothing changes (nothing is blocked either). */
  steps: RollbackExpectedStep[];
}

/** A rollback run started: `run` is its number. */
model RollbackResultStarted {
  outcome: "started";
  plan: RollbackPlan;
  run: int32;
}

/** A rollback of this cut or an earlier one was running; the request joined it: `run` is its number. */
model RollbackResultJoined {
  outcome: "joined";
  plan: RollbackPlan;
  run: int32;
}

/** Every stage already runs its target: only the blocks were set (on the cut stage's steps). */
model RollbackResultNothingToDo {
  outcome: "nothingToDo";
  plan: RollbackPlan;
}

/** The plan refused: nothing was redeployed, and the cut stage's steps are blocked. */
model RollbackResultRefused {
  outcome: "refused";
  plan: RollbackPlan;
}

/** What a rollback request did, discriminated on `outcome`. */
@discriminated(#{ envelope: "none", discriminatorPropertyName: "outcome" })
union RollbackResult {
  started: RollbackResultStarted,
  joined: RollbackResultJoined,
  nothingToDo: RollbackResultNothingToDo,
  refused: RollbackResultRefused,
}

/** One step a rollback run reruns. `status` is its latest attempt's (`pending` before it has one). */
model RollbackRunStep {
  step: string;
  current: int32;
  target: int32;

  /** How the step is rolled back. */
  action: RollbackAction;

  status: string;
}

/** A rollback run: the cut, the steps it reruns in order and the builds it reverts. */
model RollbackRun {
  number: int32;
  status: RunStatus;
  cut: RollbackCut;
  steps: RollbackRunStep[];
  reverts: int32[];

  /** Who started the rollback; null when it wasn't recorded. */
  startedBy: string | null;

  createdAt: utcDateTime;

  /** Null while the run is Running. */
  finishedAt: utcDateTime | null;
}

/** A pipeline's rollback state: its newest rollback run (`blocked-steps` lists the steps a rollback blocked). */
model RollbackStatus {
  /** Null when the pipeline has no rollback run. */
  latest: RollbackRun | null;
}

/**
 * Rolling a pipeline back until a stage. Executing a rollback blocks the cut stage's steps with the ordinary step block (the
 * `Steps` operations list and lift them): normal runs are held there, the rollback run is not.
 */
@tag("Rollbacks")
@route("/api")
interface Rollbacks {
  /**
   * What `pl rollback --until-stage <stage>` would do: each stage from the cut on goes to the newest build healthy there
   * (that run applied the stage and every step there succeeded) that is older than what it ran last and not
   * newer than an earlier stage's target; each of its steps reruns with the input that build ran it with. `build` uses
   * one build instead. Read-only: it changes and blocks nothing.
   */
  @summary("Plan a rollback")
  @get @route("pipelines/{pipelineId}/rollback/plan") plan(
    @path @format("uuid") pipelineId: string,
    @query untilStage: string,
    @query build?: int32,
  ): RollbackPlan | NotFound | BadRequest | Conflict;

  /**
   * Blocks the cut stage's steps (ordinary step blocks: runs are held there, the rollback run is not; lift each with
   * `POST …/steps/{step}/unblock`), then rolls back: a rollback run cancels every attempt at or after the cut and reruns
   * each step there with its target build's recorded input, the last stage first. A refused plan reruns nothing and still
   * blocks the cut stage's steps.
   * 409 when what ran changed since the caller's plan.
   */
  @summary("Roll back")
  @post @route("pipelines/{pipelineId}/rollback") execute(
    @path @format("uuid") pipelineId: string,
    @body body: RollbackRequest,
  ): RollbackResult | NotFound | BadRequest | Conflict | ServiceUnavailable;

  /** Continues the newest rollback run that failed or was cancelled, from its failed step; blocks its cut stage's steps again. */
  @summary("Continue a failed rollback")
  @post @route("pipelines/{pipelineId}/rollback/continue") continueRollback(
    @path @format("uuid") pipelineId: string,
  ): RollbackRun | NotFound | Conflict | ServiceUnavailable;

  @summary("Get a pipeline's rollback state")
  @get @route("pipelines/{pipelineId}/rollback") status(@path @format("uuid") pipelineId: string): RollbackStatus | NotFound;
}
