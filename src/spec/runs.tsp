import "@typespec/http";
import "@olivervea/typespec-csharp";
import "./errors.tsp";
import "./events.tsp";
import "./pipelines.tsp";

using Http;
using Olve.CSharp;
using SSE;

namespace Pipelines;

enum RunStatus {
  Running,
  Succeeded,
  Failed,
  Cancelled,
  Superseded,
}

enum RunTriggerKind {
  Push,
  Poll,
  Manual,
  Webhook,
}

/** A run as listed (no input, no layout). Links to other runs are by number. */
model RunSummary {
  @format("uuid") id: string;
  number: int32;
  status: RunStatus;
  triggerKind: RunTriggerKind;
  versionNumber: int32;
  versionStamp: string;
  createdAt: utcDateTime;

  /** Null while the run is Running. */
  finishedAt: utcDateTime | null;

  /** The blocked step holding a Running run; null when the run isn't held. */
  heldAt: string | null;

  /** The run that superseded this one; null unless the run is Superseded, and when that run is gone. */
  supersededByNumber: int32 | null;

  /** The run this one reruns; null for a run that isn't a rerun, and when that run is gone. */
  rerunOfNumber: int32 | null;

  /** The config snapshot the run is pinned to; null when its version declares no config. */
  configSnapshot?: int32 | null;

  /** For a run a push trigger started: the branch head it fired for; null for any other run. */
  pushSha?: string | null;

  /** For a rollback run: where it cut the pipeline and the builds it reverts; null for any other run. */
  rollback?: RunRollback | null;

  /**
   * When the run was paused; null when it isn't paused. A paused run finishes its current stage but starts no later stage.
   * A run that fails, is cancelled or succeeds keeps its pause (a rerun resumes it still paused) until it is unpaused or superseded.
   */
  pausedAt?: utcDateTime | null;
}

/** What makes a run a rollback run. `pl rollback <pipeline>` shows its deploys. */
model RunRollback {
  cut: RollbackCut;
  reverts: int32[];
}

/** A run: its input, pinned version, links, and the pinned version's stage layout with each step's latest attempt. */
model Run {
  ...RunSummary;
  @format("uuid") versionId: string;

  /** The commit the pinned version was described from; null when it came from no commit or the version is gone. */
  commitSha: string | null;

  input: Record<unknown>;

  /** The run is pinned to the pipeline's active version and not superseded, so it can be continued and its steps rerun. */
  continuable: boolean;

  /** Empty when the pinned version's manifest is unavailable. */
  stages: RunStage[];

  /** The run's effective config (YAML): the pinned snapshot with the version's defaults; null when the version declares none. */
  config?: string | null;

  origin: RunOrigin;
}

/** How a run was started. Times are null where they don't apply (a manual run has none; a poll has no push time). */
model RunOrigin {
  /** The trigger that started the run, as the pipeline names it; null for a manual run or a rerun. */
  trigger: string | null;

  /** Who started a manual run or a rerun: the signed-in user or the machine token; null for a trigger. */
  startedBy: string | null;

  /** How a trigger's event reached the service: `webhook` or `poll`; null for a manual run or a rerun. */
  via: string | null;

  /** GitHub's push time, when a webhook announced the commit; null otherwise. */
  pushedAt: utcDateTime | null;

  /** When the webhook delivery arrived or the poll check started; null for a manual run or a rerun. */
  noticedAt: utcDateTime | null;

  /** When the pipeline's config commit was applied, after reading the branch head and any reconcile; null for a manual run or a rerun. */
  configReadyAt: utcDateTime | null;

  /** When the trigger's map-trigger Job started; null for a manual run or a rerun. */
  mapStartedAt: utcDateTime | null;

  /** When the trigger's map-trigger Job finished; null for a manual run or a rerun. */
  mapFinishedAt: utcDateTime | null;

  /** The event the trigger's mapper received; null for a manual run or a rerun, and when it was larger than 64 KB. */
  event: unknown | null;
}

/** A commit a run brings. */
model RunCommit {
  sha: string;

  /** The first line of the commit message. */
  title: string;

  /** The author's GitHub login, else the git author name. */
  author: string;

  committedAt: utcDateTime;
  url: string;
}

/**
 * What a run changes since the newest older run that succeeded. Superseded, failed and cancelled runs in between
 * don't count, so the commits they carried are part of this run's.
 */
model RunChanges {
  number: int32;

  /** The run compared against; null when no older run succeeded, and then every other field is null too. */
  sinceNumber: int32 | null;

  /** The version the run compared against ran; null with `sinceNumber`. */
  sinceVersionNumber: int32 | null;

  /** The config snapshot the run compared against was pinned to; null with `sinceNumber`, and when that run's version declares no config. */
  sinceConfigSnapshot: int32 | null;

  /**
   * The commits between the two runs' push SHAs, newest first, at most 250; null when either run wasn't
   * started by a push, or when GitHub couldn't list them (`commitsError`).
   */
  commits: RunCommit[] | null;

  /** How many commits lie between the two runs, counting any beyond the 250 listed; null when `commits` is. */
  totalCommits: int32 | null;

  /** GitHub's compare page for the two push SHAs; null when `commits` is. */
  compareUrl: string | null;

  /** Why GitHub couldn't list the commits; null when it could or wasn't asked. */
  commitsError: string | null;
}

/** The changes of a range of runs, newest first. */
model RunChangesList {
  items: RunChanges[];
}

/** One barrier stage of the pinned plan, with the `when` conditions enclosing it (all must match). */
model RunStage {
  index: int32;

  /** The stage's name in commands, when the pipeline names it (`.stage({ systemName }, …)`); null otherwise. */
  systemName?: string | null;

  /** The stage's name for people, when the pipeline gives one; null otherwise. */
  displayName?: string | null;

  when: RunStageCondition[];
  steps: RunStep[];
}

/**
 * A step's status in a run: the latest attempt's state, or without an attempt `held` (the step is
 * blocked and holds the run here), `pending` (not reached yet), `not-run` (the run finished without it)
 * or `excluded` (its `when` didn't match).
 */
enum RunStepStatus {
  ...AttemptState,
  held,
  pending,
  `not-run`: "not-run",
  excluded,
}

/**
 * One step of a run. A matrix step runs once per cell; its own `status` is rolled up from `cells` (a failed cell
 * fails it, a cell still going keeps it going, it succeeds when every cell succeeded or was skipped) and its
 * `reason` names the failed cell (`<label> failed: <reason>`, or `<n> cells failed. …` when several did).
 */
model RunStep {
  name: string;

  /** The step's version in the pinned version; null when the pinned version is gone or doesn't list the step. */
  stepVersion: int32 | null;

  status: RunStepStatus;

  /** The latest attempt's skip, failure or cancel reason, or why an `excluded` step isn't part of the run; null otherwise. */
  reason: string | null;

  attemptCount: int32;

  /** Null while the step has no attempt (`held`, `pending`, `not-run`, `excluded`). */
  latestAttempt: int32 | null;

  /** The latest successful attempt: what the address `#run/step` resolves to; null until one succeeds. */
  succeededAttempt: int32 | null;

  /** When the latest attempt started; null without one, and while it is `waiting` or `scheduled` or for a scheduler skip. */
  startedAt: utcDateTime | null;

  /** When the latest attempt finished; null without one and until it finishes. */
  finishedAt: utcDateTime | null;

  blocked: boolean;

  /** The latest attempt's phases; null when it hasn't started (see `startedAt`). */
  phases?: AttemptPhases | null;

  /** For a waiting step: the source kinds that may still answer it (`person`, `callback`, `poll`); null for any other status. */
  waitingFor?: string[] | null;

  /** What the step links to: a waiting (or preflighting) attempt's links (from its external inputs and its preflight), else its succeeded attempt's, else its latest attempt's; null when that attempt reported none. */
  links?: AttemptLink[] | null;

  /** A matrix step's cells, in cell order; null for a plain step. */
  cells?: RunStepCell[] | null;
}

/** One cell of a matrix step in a run, addressed `<step>[<axis>=<value>,…]` like a step. */
model RunStepCell {
  /** The cell name: `build-cli[os=linux,arch=x64]`. */
  name: string;

  /** The cell's values, in axis order. */
  cell: Record<string>;

  status: RunStepStatus;

  /** The latest attempt's skip, failure or cancel reason (`cancelled: <label> failed` when another cell's failure cancelled it), or why an `excluded` cell isn't part of the run; null otherwise. */
  reason: string | null;

  attemptCount: int32;

  /** Null while the cell has no attempt. */
  latestAttempt: int32 | null;

  /** Null until an attempt succeeds. */
  succeededAttempt: int32 | null;

  /** As on the step: null without an attempt, and while it is `waiting` or `scheduled` or for a scheduler skip. */
  startedAt: utcDateTime | null;

  /** Null without an attempt and until it finishes. */
  finishedAt: utcDateTime | null;

  /** Null when the latest attempt hasn't started. */
  phases?: AttemptPhases | null;

  /** As on the step; null when that attempt reported none. */
  links?: AttemptLink[] | null;
}

/** How long an attempt spent in each phase, in seconds; a phase it never reached is null. */
model AttemptPhases {
  /** Created → its Job picked up, its preflight and its input wait left out. */
  queued: float64;
  /** Its preflight Job; null when the step has none or the attempt predates its timing. */
  preflight?: float64 | null;
  /** Waiting for its external inputs: from when it started waiting to the last answer (or a decline). */
  input?: float64;
  /** Job submitted → pod scheduled and sandbox up; the pod phases are null when the attempt has no `timings` or the pod didn't report the time. */
  podStart: float64 | null;
  /** The init container fetching the binary and input; null as `podStart`. */
  fetch: float64 | null;
  /** Pulling and starting the step's image; null as `podStart`. */
  image: float64 | null;
  /** The step container; null as `podStart`. */
  active: float64 | null;
  /** Logs and result collected; null until the attempt finished. */
  collect: float64 | null;
  /** Until the server saw the pod finish; null for attempts recorded before it was (their `collect` includes it). */
  notice?: float64 | null;
}

/** A new run was created; `run` is it. */
model RunStartStarted {
  outcome: "started";
  run: Run;
}

/** The same input already runs or just ran; `run` is that run. */
model RunStartDeduplicated {
  outcome: "deduplicated";
  run: Run;
}

/** The pipeline is switching versions; the run starts when the switch completes. */
model RunStartQueued {
  outcome: "queued";
}

/** What starting a run did, discriminated on `outcome`. */
@discriminated(#{ envelope: "none", discriminatorPropertyName: "outcome" })
union RunStart {
  started: RunStartStarted,
  deduplicated: RunStartDeduplicated,
  queued: RunStartQueued,
}

/** The pipeline-input fields to change, merged over the run's stored input and validated against the pinned input model. */
model ContinueRun {
  input?: Record<unknown> | null;
}

model AttemptStatusWaiting {
  since: utcDateTime;
}

/** Scheduled to run: the step's handler, or first its preflight when the step has one (then `in-progress` while the preflight runs, and `waiting` once it succeeds). */
model AttemptStatusScheduled {
  /** Failed Kubernetes submissions so far (a bounded retry of the submit, not of the step); 0 when left out. */
  submissionAttempts?: int32;
}

model AttemptStatusInProgress {
  startedAt: utcDateTime;
}

model AttemptStatusSucceeded {
  startedAt: utcDateTime;
  finishedAt: utcDateTime;
}

model AttemptStatusFailed {
  startedAt: utcDateTime;
  finishedAt: utcDateTime;

  /** The failure message; null when none was recorded. */
  reason?: string | null;
}

model AttemptStatusSkipped {
  reason: string;

  /** Null when the scheduler skipped it without running (`when`, an upstream skip); set when its handler skipped. */
  startedAt: utcDateTime | null;

  finishedAt: utcDateTime;
}

model AttemptStatusCancelled {
  /** Null when it was cancelled before it started. */
  startedAt: utcDateTime | null;

  cancelledAt: utcDateTime;

  /** Why the service cancelled it: `cancelled: <label> failed` when a matrix cell's failure cascaded; null for an explicit cancel. */
  reason?: string | null;
}

model AttemptStatusObsolete {
  @format("uuid") supersedingAttemptId: string;
}

/** The `type` of an attempt's status. */
enum AttemptState {
  waiting,
  scheduled,
  `in-progress`: "in-progress",
  succeeded,
  failed,
  skipped,
  cancelled,
  obsolete,
}

/** An attempt's status, discriminated on `type`. */
@discriminated(#{ envelope: "none", discriminatorPropertyName: "type" })
union AttemptStatus {
  waiting: AttemptStatusWaiting,
  scheduled: AttemptStatusScheduled,
  `in-progress`: AttemptStatusInProgress,
  succeeded: AttemptStatusSucceeded,
  failed: AttemptStatusFailed,
  skipped: AttemptStatusSkipped,
  cancelled: AttemptStatusCancelled,
  obsolete: AttemptStatusObsolete,
}

/** A link a step reported with `ctx.link`: what it made or deployed. */
model AttemptLink {
  url: string;

  /** Null when the step gave no label. */
  label?: string | null;
}

/** A succeeded attempt's output: its storage key and the raw output JSON (size-capped). */
model AttemptOutput {
  key: string;
  json: string;
}

/** When the attempt's pod was created, its init and step containers ran, and the server saw it finish; a time the pod didn't report is null. */
model AttemptTimings {
  podCreatedAt: utcDateTime | null;
  initStartedAt: utcDateTime | null;
  initFinishedAt: utcDateTime | null;
  stepStartedAt: utcDateTime | null;
  stepFinishedAt: utcDateTime | null;

  /** When the server saw the pod finish; null for attempts recorded before it was. */
  observedAt?: utcDateTime | null;
}

/** A value given for an external input: the JSON as validated, who gave it, when, and the source kind (`person`, `callback`, `poll`). */
model ExternalAnswer {
  value: string;
  answeredBy: string;
  answeredAt: utcDateTime;
  source?: string;
}

/** One execution of one step: one Kubernetes Job. */
model Attempt {
  @format("uuid") id: string;
  @format("uuid") pipelineId: string;
  @format("uuid") runId: string;
  runNumber: int32;
  stepName: string;
  number: int32;
  status: AttemptStatus;
  createdAt: utcDateTime;

  /** The hash of the assembled input; set with `input`, and also for most attempts that failed before running (which have no `input`). Null for a scheduler skip. */
  inputHash?: string | null;

  /** The output of a `succeeded` attempt; null for every other status, and for a step without an output model. */
  output?: AttemptOutput | null;

  /** The assembled `input.json`, set when the attempt is created (`waiting` or `scheduled`); null for a scheduler skip or an attempt that failed before running. */
  input?: string | null;

  /** The main Job's pod times, read when it finished; null before that, for a cancelled attempt, and for one that never ran a Job. */
  timings?: AttemptTimings | null;

  /** The answers to the step's external inputs, by input name; null until one is answered and for a step without external inputs. */
  answers?: Record<ExternalAnswer> | null;

  /** What the attempt links to (its preflight, its external inputs and its handler); null when none reported any. */
  links?: AttemptLink[] | null;

  /**
   * The image the step runs in: as written, or resolved from an input (`repository:tag@sha256:…`). Set when the
   * launch resolves it, before the Job is created (for a step with a preflight, at the preflight's launch, so a
   * `waiting` attempt can have it); null until then, for an attempt that never launched, and for attempts recorded
   * before 2026-12-19.
   */
  image?: string | null;
}

/** An attempt that is waiting, scheduled or in progress, by address. */
model ActiveAttempt {
  /** The attempt's id. */
  @format("uuid") id: string;

  @format("uuid") pipelineId: string;
  pipelineName: string;
  run: int32;
  step: string;
  attempt: int32;
  status: AttemptState;
  createdAt: utcDateTime;

  /** Null while it is `waiting` or `scheduled`. */
  startedAt: utcDateTime | null;
}

enum AttemptFilter {
  /** Every waiting, scheduled or in-progress attempt. */
  active,

  /** Only the attempts waiting for external input. */
  waiting,
}

model RerunStep {
  /** The run goes on downstream once the attempt succeeds. */
  continue?: boolean;
}

model AnswerInput {
  value: unknown;

  /** The external input; may be omitted when the step has exactly one. */
  name?: string | null;
}

model DeclineInput {
  comment?: string | null;
}

/** The output of one attempt, addressed `<pipeline>#<run>/<step>[@<attempt>]`. */
model StepOutput {
  run: int32;
  step: string;
  attempt: int32;
  status: AttemptState;

  /** Null for a step without an output model. */
  output: unknown | null;

  /** The output's storage key; null for a step without an output model. */
  outputKey: string | null;
}

/** A stored output file of an attempt; `path` is the object path (`dir.tar` for a directory ref `dir/`). */
model StepFile {
  path: string;
  size: int64;

  /** Null when the store didn't report it. */
  lastModified: utcDateTime | null;
}

/** The log of one attempt, addressed `<pipeline>#<run>/<step>[@<attempt>]`. */
model StepLog {
  run: int32;
  step: string;
  attempt: int32;
  status: AttemptState;

  /** The attempt was finished when the log was read, so `text` is all of it; otherwise the live pod log so far. */
  complete: boolean;

  text: string;
}

model StepFiles {
  run: int32;
  step: string;
  attempt: int32;
  files: StepFile[];
}

/** One stored file of an attempt, streamed as it is read. */
model StepFileContent {
  @header contentType: string;
  @header contentDisposition: string;
  @header contentLength?: int64;
  @body body: bytes;
}

/** Per run, each stage's critical step (the one that finished last) and its time; per step, how often it was on the path and its share. */
model CriticalPathReport {
  from: int32;
  to: int32;
  runs: CriticalPathRun[];
  steps: CriticalPathStep[];
  skipped: CriticalPathSkip[];
  totalSeconds: float64;
  averageSeconds: float64;
}

model CriticalPathRun {
  number: int32;
  status: RunStatus;
  versionNumber: int32;
  versionStamp: string;
  seconds: float64;
  /** Time between stages, charged to no step. */
  idleSeconds: float64;
  /** Time the path waited for external inputs (a person, a callback, a poll), charged to no step. */
  inputSeconds: float64;
  path: CriticalPathStage[];
  notes: string[];

  /** The path's time in step containers; null when an attempt on it has no timings. */
  activeSeconds?: float64 | null;

  /** From the trigger event to the first attempts; null for a manual run or a rerun. */
  lead?: CriticalPathLead | null;
}

/** From the trigger event to the run's first attempts, in seconds; null parts are unknown. */
model CriticalPathLead {
  seconds: float64;
  via: string;
  detect: float64 | null;
  check: float64 | null;
  map: float64 | null;
  start: float64 | null;
}

model CriticalPathStage {
  stage: int32;
  step: string;
  attempts: int32;
  seconds: float64;
  waitSeconds: float64;

  /** Its time in the step container; null when one of its attempts has no timings. */
  activeSeconds?: float64 | null;
}

model CriticalPathStep {
  step: string;
  runs: int32;
  seconds: float64;
  share: float64;
  averageSeconds: float64;
  waitSeconds: float64;
  runNumbers: int32[];

  /** Average time outside the step container when on the path, `waitSeconds` left out, over the runs with timings; null when none have. */
  overheadSeconds?: float64 | null;
}

model CriticalPathSkip {
  number: int32;
  reason: string;
}

@tag("Runs")
@route("/api/pipelines/{pipelineId}/runs")
interface Runs {
  /** Runs of the pipeline, newest first (by number); with `pushSha`, only the runs a push trigger started for a branch head starting with it: `limit` items (50 when left out, at most 500) from `offset` (default 0). */
  @summary("List runs")
  @paged(#{ defaultLimit: 50, maxLimit: 500 })
  @get list(
    @path @format("uuid") pipelineId: string,
    @query pushSha?: string,
  ): Slice<RunSummary> | NotFound | BadRequest;

  /**
   * Starts a manual run; the body is the pipeline input, validated against the input model. Invalid input lists
   * every problem and starts nothing. With `rerunOf`, the new run is a rerun of that run (`rerunOfNumber` points back).
   */
  @summary("Start a run")
  @post start(
    @path @format("uuid") pipelineId: string,
    @query rerunOf?: int32,
    @body input: Record<unknown>,
  ): RunStart | NotFound | BadRequest | Conflict | ServiceUnavailable;

  /**
   * What each run from `from` to `to` (run numbers, at most 50 runs; default: the latest 20) changes since the
   * newest older run that succeeded. Commits come from GitHub through the pipeline's binding; when GitHub can't
   * list them, that run's `commitsError` says why and the request still succeeds.
   */
  @summary("Get the changes of a range of runs")
  @get @route("changes") changes(
    @path @format("uuid") pipelineId: string,
    @query from?: int32,
    @query to?: int32,
  ): RunChangesList | NotFound | BadRequest;

  /**
   * `from` and `to` are run numbers (default: the latest 20 runs, at most 500); without `from`, `sinceVersion`
   * starts at the first run on that pipeline version or a later one. Only succeeded runs unless `includeUnsuccessful`.
   * A stage counts one pass of attempts: automatic retries are included, later reruns are not.
   */
  @summary("Get the critical path of a range of runs")
  @get @route("critical-path") criticalPath(
    @path @format("uuid") pipelineId: string,
    @query from?: int32,
    @query to?: int32,
    @query includeUnsuccessful?: boolean,
    @query sinceVersion?: int32,
  ): CriticalPathReport | NotFound | BadRequest;

  @summary("Get a run")
  @get @route("{number}") get(@path @format("uuid") pipelineId: string, @path number: int32): Run | NotFound;

  /** Cancels the run and its scheduled and in-progress attempts (their Jobs are deleted). */
  @summary("Cancel a run")
  @post @route("{number}/cancel") cancel(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
  ): Run | NotFound | BadRequest | Conflict | ServiceUnavailable;

  /**
   * Pauses a Running run that is deploying a stage: the steps of that stage finish (automatic retries included), but the
   * run starts no later stage until it is unpaused. A newer run that overtakes it supersedes it as usual.
   */
  @summary("Pause a run")
  @post @route("{number}/pause") pause(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
  ): Run | NotFound | BadRequest | Conflict | ServiceUnavailable;

  /** Lifts the pause: the run carries on from the stage where it stopped. */
  @summary("Unpause a run")
  @post @route("{number}/unpause") unpause(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
  ): Run | NotFound | BadRequest | Conflict | ServiceUnavailable;

  /** Starts a new run with the same input on the active version (`rerunOfNumber` points back). */
  @summary("Rerun a run")
  @post @route("{number}/rerun") rerun(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
  ): RunStart | NotFound | BadRequest | Conflict | ServiceUnavailable;

  /** Continues the run: completed stages are kept, the rest re-evaluates with the changed input. Fields consumed by completed steps can't change; the run's version must be active. */
  @summary("Continue a run")
  @post @route("{number}/continue") continue(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
    @body body: ContinueRun,
  ): Run | NotFound | BadRequest | Conflict | ServiceUnavailable;

  /** The run's attempts, by step and number (then id): `limit` items (100 when left out, at most 500) from `offset` (default 0). */
  @summary("List a run's attempts")
  @paged(#{ defaultLimit: 100, maxLimit: 500 })
  @get @route("{number}/attempts") attempts(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
  ): Slice<Attempt> | NotFound | BadRequest;
}

/** `step` is a step's name or a matrix cell's (`build-cli[os=linux,arch=x64]`, URL-encoded). */
@tag("Steps")
@route("/api/pipelines/{pipelineId}/runs/{number}/steps/{step}")
interface RunSteps {
  /** The step's attempts in the run, by number (then id): `limit` items (100 when left out, at most 500) from `offset` (default 0). */
  @summary("List a step's attempts in a run")
  @paged(#{ defaultLimit: 100, maxLimit: 500 })
  @get @route("attempts") attempts(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
    @path step: string,
  ): Slice<Attempt> | NotFound | BadRequest;

  /** A new attempt of the step on the run's pinned version and pool. A matrix step's name reruns every cell and returns the first cell's attempt. */
  @summary("Rerun a step")
  @post @route("rerun") rerun(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
    @path step: string,
    @body body: RerunStep,
  ): Attempt | NotFound | BadRequest | Conflict | ServiceUnavailable;

  /** Cancels the step's scheduled or in-progress attempt (its Job is deleted); a matrix step's name cancels every cell in flight and returns the first. The run ends Cancelled once the stage settles. */
  @summary("Cancel a step")
  @post @route("cancel") cancel(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
    @path step: string,
  ): Attempt | NotFound | BadRequest | Conflict | ServiceUnavailable;

  /** Gives the value of an external input of a step that waits for it. The value is validated against the input's model; once every external input is answered the step is scheduled. */
  @summary("Answer a step's external input")
  @post @route("input") answer(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
    @path step: string,
    @body body: AnswerInput,
  ): Attempt | NotFound | BadRequest | Conflict;

  /** Fails a step that waits for input without running it; the reason names who declined and the comment. */
  @summary("Decline a step's external input")
  @post @route("input/decline") decline(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
    @path step: string,
    @body body: DeclineInput,
  ): Attempt | NotFound | BadRequest | Conflict;

  /** The files an attempt stored (default: the latest successful attempt). */
  @summary("List a step's files")
  @get @route("files") files(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
    @path step: string,
    @query attempt?: int32,
  ): StepFiles | NotFound;

  #suppress "@typespec/openapi3/path-reserved-expansion" "Served as a catch-all: a file path spans segments"
  /** One stored file of an attempt (default: the latest successful attempt); a directory `dir/` downloads as `dir.tar`. */
  @summary("Download a step file")
  @get @route("files/{+path}") download(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
    @path step: string,
    @path path: string,
    @query attempt?: int32,
  ): StepFileContent | NotFound | BadRequest;

  /** The output JSON of an attempt (default: the latest successful attempt). */
  @summary("Get a step's output")
  @get @route("output") output(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
    @path step: string,
    @query attempt?: int32,
  ): StepOutput | NotFound;

  /** The attempt's log (default: the latest attempt); the live pod log while it runs. */
  @summary("Get a step's log")
  @get @route("logs") logs(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
    @path step: string,
    @query attempt?: int32,
  ): StepLog | NotFound;

  /** The attempt's log as server-sent events (default: the latest attempt): `log` chunks, then `end` once the attempt is finished. */
  @summary("Stream a step's log")
  @get @route("logs/stream") logStream(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
    @path step: string,
    @query attempt?: int32,
  ): SSEStream<LogEvent> | NotFound;
}

@tag("Attempts")
@route("/api/attempts")
interface Attempts {
  /** What is running (or waiting for input) across pipelines, oldest first (by creation, then id): `limit` items (100 when left out, at most 500) from `offset` (default 0). */
  @summary("List running attempts")
  @paged(#{ defaultLimit: 100, maxLimit: 500 })
  @get list(@query status?: AttemptFilter): Slice<ActiveAttempt> | BadRequest;
}
