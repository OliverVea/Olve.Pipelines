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

  /** The stage's name in commands, an alias of its id. */
  systemName: string | null;

  /** The stage's name in the UI; falls back to `systemName`. */
  displayName: string | null;
}

/** Where a rollback cuts the pipeline: the stage and the version it was named in, and the steps that stage has. */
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

  /** The environment a deploy step declares; null for other steps. */
  env: string | null;

  /** The build the step ran last (for a deploy step: its environment's last successful deploy); 0 when none succeeded. */
  current: int32;

  /**
   * A deploy step whose newest attempt did not succeed (failed, cancelled, lost or still running): that attempt's build.
   * The environment may run it, or part of it, so the step reruns even when `current` is the target.
   */
  attempted: int32 | null;

  target: int32 | null;

  /** The commit the target build deployed (deploy steps). */
  commit: string | null;

  /** Why the step can't be rerun with the target's input, such as a missing recorded input; the plan then refuses. */
  problem: string | null;
}

/** A stage from the cut on. */
model PlannedRollbackStage {
  stage: StageView;

  /** The newest build that ran in the stage; null when nothing ran there yet. */
  current: int32 | null;

  /** The build it goes back to; null when it stays as it is (`reason` says why). */
  target: int32 | null;

  reason: string | null;
  steps: PlannedRollbackStep[];
}

/** A build the cut stage could go back to instead: healthy there, on the same pipeline version, older than what it runs now. */
model RollbackCandidate {
  run: int32;
  versionStamp: string;
  commit: string | null;
  deployedAt: utcDateTime;
}

/** A blocked cut: nothing is promoted into this stage or a later one until `pl unblock`. One per pipeline. */
model RollbackBlock {
  /** The block's id: its pipeline's, since a pipeline has at most one block. */
  @format("uuid") id: string;

  @format("uuid") pipelineId: string;
  pipeline: string;
  cut: RollbackCut;
  by: string | null;
  since: utcDateTime;

  /** Why the last rollback of this cut redeployed nothing; null when it didn't refuse. */
  refusal: string | null;

  /** The rollback run that set the block; null when none started. */
  run: int32 | null;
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

  /** The pipeline's block now, if any. */
  blocked: RollbackBlock | null;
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

  /** The plan's `order`: if what ran changed since, the request is refused with 409 and nothing changes but the block. */
  steps: RollbackExpectedStep[];
}

enum RollbackOutcome {
  /** A rollback run started. */
  started,

  /** A rollback of this cut or an earlier one was running; the request joined it. */
  joined,

  /** Every stage already runs its target: only the block was set. */
  nothingToDo,

  /** The plan refused: nothing was redeployed, and the cut is blocked. */
  refused,
}

model RollbackResult {
  outcome: RollbackOutcome;
  plan: RollbackPlan;

  /** The rollback run started or joined. */
  run: int32 | null;
}

/** One step a rollback run reruns. `status` is its latest attempt's (`pending` before it has one). */
model RollbackRunStep {
  step: string;
  env: string | null;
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
  startedBy: string | null;
  createdAt: utcDateTime;
  finishedAt: utcDateTime | null;
}

/** A pipeline's rollback state: its block and its newest rollback run. */
model RollbackStatus {
  block: RollbackBlock | null;
  latest: RollbackRun | null;
}

@tag("Rollbacks")
@route("/api")
interface Rollbacks {
  /**
   * What `pl rollback --until-stage <stage>` would do: each stage from the cut on goes to the newest build healthy there
   * (every step of the stage succeeded in that run and its deploys applied) that is older than what it ran last and not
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
   * Blocks promotion into the cut, then rolls back: a rollback run cancels every attempt at or after the cut and reruns
   * each step there with its target build's recorded input, the last stage first. A refused plan leaves the cut blocked.
   * 409 when what ran changed since the caller's plan.
   */
  @summary("Roll back")
  @post @route("pipelines/{pipelineId}/rollback") execute(
    @path @format("uuid") pipelineId: string,
    @body body: RollbackRequest,
  ): RollbackResult | NotFound | BadRequest | Conflict | ServiceUnavailable;

  /** Continues the newest rollback run that failed or was cancelled, from its failed step. */
  @summary("Continue a failed rollback")
  @post @route("pipelines/{pipelineId}/rollback/continue") continueRollback(
    @path @format("uuid") pipelineId: string,
  ): RollbackRun | NotFound | Conflict | ServiceUnavailable;

  @summary("Get a pipeline's rollback state")
  @get @route("pipelines/{pipelineId}/rollback") status(@path @format("uuid") pipelineId: string): RollbackStatus | NotFound;

  /** Lifts the pipeline's block: the newest run held at the cut goes on. Refused while a rollback runs. */
  @summary("Unblock a pipeline")
  @post @route("pipelines/{pipelineId}/unblock") unblock(
    @path @format("uuid") pipelineId: string,
  ): RollbackStatus | NotFound | Conflict | ServiceUnavailable;

  /** Every blocked cut, by pipeline name; `pipelineId` keeps one pipeline's. `limit` items (100 when left out, at most 500) from `offset`. */
  @summary("List blocked cuts")
  @paged(#{ defaultLimit: 100, maxLimit: 500 })
  @get @route("rollback-blocks") blocks(@query @format("uuid") pipelineId?: string): Slice<RollbackBlock> | BadRequest;
}
