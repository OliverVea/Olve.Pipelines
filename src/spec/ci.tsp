import "@typespec/http";
import "@olivervea/typespec-csharp";
import "@typespec/sse";
import "./errors.tsp";
import "./events.tsp";
import "./runs.tsp";

using Http;
using Olve.CSharp;
using SSE;

namespace Pipelines;

enum PullState {
  open,
  merged,
  closed,
}

/** `pull`: one pull request merged onto `main`. `queue`: a merge-queue batch, its pull requests merged onto `main` in queue order. `close`: removes a pull request's preview once it closed or merged, with the definition of the run that deployed it; it reports no `olve/ci`. */
enum CiRunKind {
  pull,
  queue,
  close,
}

/** `failing`: its close run failed and is tried again. */
enum PreviewState {
  deploying,
  live,
  removing,
  removed,
  failing,
}

/** A pull request's preview: the live instance its CI runs deploy, removed when it closes or merges. */
model Preview {
  state: PreviewState;

  /** Every link the steps that deployed it gave (a frontend, an API, …), in step order; empty until a step links one. */
  links: AttemptLink[];

  /** The CI run that last deployed it. */
  deployedBy: int32;

  deployedAt: utcDateTime;
}

/** Why the service cancelled a CI run: the pull request closed or merged, or left the queue. */
enum CiCancelReason {
  closed,
  merged,
  dequeued,
}

/** A step of a CI run in the list's step strip: its stage and its status. */
model CiStepState {
  name: string;
  stage: int32;
  status: RunStepStatus;
}

/** A CI run as listed. CI runs are numbered per pipeline in a sequence of their own. */
model CiRunSummary {
  @format("uuid") id: string;
  number: int32;
  kind: CiRunKind;
  status: RunStatus;

  /** The pull requests it tests: one for a `pull` run, the batch in queue order for a `queue` run. */
  pulls: int32[];

  /** The commit tested: GitHub's merge commit of the pull request, or the head of the queue's batch branch. */
  testedSha: string;

  /** The tree of `testedSha`; succeeded steps are reused across runs of the same tree. */
  tree: string;

  /** The `main` commit it was tested on. */
  mainSha: string;

  createdAt: utcDateTime;

  /** Null while the run is Running. */
  finishedAt: utcDateTime | null;

  /** The CI run that superseded this one; null unless it is Superseded. */
  supersededByNumber: int32 | null;

  /** Why the service cancelled it; null unless it is Cancelled, and for a cancel someone asked for. */
  cancelReason: CiCancelReason | null;

  steps: CiStepState[];
}

/** A pull request a CI run tests, with the head it was tested at. */
model CiRunPull {
  number: int32;
  title: string;
  branch: string;
  headSha: string;
}

/** A CI attempt another one stands in for: the run, step (or cell) and attempt it reuses. */
model CiAttemptRef {
  run: int32;
  step: string;
  attempt: int32;
}

/** One step of a CI run: as for a CD run, and `reusedFrom` when a succeeded attempt on the same tree stands in for it. */
model CiRunStep {
  name: string;
  status: RunStepStatus;

  /** As on a CD run's step: the latest attempt's skip, failure or cancel reason, or why an `excluded` step isn't part of the run; null otherwise. */
  reason: string | null;

  attemptCount: int32;

  /** Null while the step has no attempt. */
  latestAttempt: int32 | null;

  /** Null until an attempt succeeds. */
  succeededAttempt: int32 | null;

  /** Null without an attempt, and while it is `waiting` or `scheduled` or for a scheduler skip. */
  startedAt: utcDateTime | null;

  /** Null without an attempt and until it finishes. */
  finishedAt: utcDateTime | null;

  /** Null when the latest attempt hasn't started. */
  phases?: AttemptPhases | null;

  /** Null when the attempt it shows reported none. */
  links?: AttemptLink[] | null;

  /** The attempt the latest one reuses; null when the latest attempt wasn't reused. */
  reusedFrom: CiAttemptRef | null;

  /** A matrix step's cells, in cell order; null for a plain step. */
  cells?: CiRunStepCell[] | null;
}

model CiRunStepCell {
  ...RunStepCell;

  /** The attempt the cell's latest one reuses; null when it wasn't reused. */
  reusedFrom: CiAttemptRef | null;
}

model CiRunStage {
  index: int32;

  /** The stage's name in commands, when the pipeline names it; null otherwise. */
  systemName?: string | null;

  /** The stage's name for people, when the pipeline gives one; null otherwise. */
  displayName?: string | null;

  when: RunStageCondition[];
  steps: CiRunStep[];
}

/** A CI run: what it tests, which definition it ran, and its stages with each step's latest attempt. */
model CiRun {
  ...CiRunSummary;
  pullHeads: CiRunPull[];

  /** The commit whose definition the run uses: `mainSha` when the tested tree leaves the definition as on `main`, else `testedSha` (a build of its own). */
  definitionSha: string;

  /** Empty until the definition is built and described; a run whose definition fails says why in `problems`. */
  stages: CiRunStage[];

  problems: string[];
}

/** One execution of one step of a CI run; a reused attempt ran no Job and points at the attempt it reuses. */
model CiAttempt {
  @format("uuid") id: string;
  runNumber: int32;
  stepName: string;
  number: int32;
  status: AttemptStatus;
  createdAt: utcDateTime;

  /** The output of a `succeeded` attempt (a reused one's is copied); null for every other status, and for a step without an output model. */
  output?: AttemptOutput | null;

  /** The assembled `input.json`; null for a scheduler skip or an attempt that failed before running. */
  input?: string | null;

  /** The Job's pod times, read when it finished; null before that, for a cancelled or reused attempt, and for one that never ran a Job. */
  timings?: AttemptTimings | null;

  /** What the attempt links to; null when it reported none (a reused attempt's are copied). */
  links?: AttemptLink[] | null;

  /**
   * The image the step runs in: as written, or resolved from an input (`repository:tag@sha256:…`). Set when the
   * launch resolves it, before the Job is created; null until then, for an attempt that never launched, for a reused
   * attempt, and for attempts recorded before 2026-12-19.
   */
  image?: string | null;

  /** The attempt this one reuses (then it is `succeeded` and ran no Job); null for an attempt that ran. */
  reusedFrom: CiAttemptRef | null;
}

/** How a pull request entered the queue: through the API, by GitHub auto-merge being turned on, or by the `olve-queue` label. */
enum QueueEntryVia {
  api,
  `auto-merge`: "auto-merge",
  label,
}

/** What every queue entry has, whatever its state. */
model QueueEntryFields {
  pull: int32;
  title: string;
  branch: string;

  /** The head it was enqueued at; a push to the pull request removes it from the queue. */
  headSha: string;

  enqueuedAt: utcDateTime;
  via: QueueEntryVia;

  /** Who asked, for an entry enqueued through the API; null for one enqueued by auto-merge or the label. */
  enqueuedBy: string | null;

  /** The queue runs that tested it, newest first. */
  runs: int32[];
}

/** Waiting for a queue run to take it. */
model QueueEntryQueued {
  state: "queued";
  ...QueueEntryFields;

  /** 1-based among the entries not yet finished. */
  position: int32;
}

/** In the queue run testing it now. */
model QueueEntryTesting {
  state: "testing";
  ...QueueEntryFields;

  /** 1-based among the entries not yet finished. */
  position: int32;
}

/** Merged by the queue. */
model QueueEntryMerged {
  state: "merged";
  ...QueueEntryFields;
  finishedAt: utcDateTime;
}

/** Taken out of the queue without merging. */
model QueueEntryRemoved {
  state: "removed";
  ...QueueEntryFields;
  finishedAt: utcDateTime;

  /** Why (`test failed`, `pushed`, `closed`, `dequeued by <login>`, `conflict`). */
  reason: string;

  /** The failed step, for an entry removed by a failed run; null otherwise. */
  failedStep: string | null;
}

/** A pull request's place in the merge queue, discriminated on `state`. */
@discriminated(#{ envelope: "none", discriminatorPropertyName: "state" })
union QueueEntry {
  queued: QueueEntryQueued,
  testing: QueueEntryTesting,
  merged: QueueEntryMerged,
  removed: QueueEntryRemoved,
}

/** The merge queue: entries still to merge in order, then those merged or removed in the last day, newest first. */
model Queue {
  entries: QueueEntry[];
  finished: QueueEntry[];
}

/** A pull request into `main` and its CI. */
model Pull {
  /** The pull request's id: its number. */
  id: int32;

  number: int32;
  title: string;
  branch: string;
  headSha: string;
  draft: boolean;
  state: PullState;

  /** GitHub can't merge it onto `main`: it gets no run until a push lets it merge. */
  conflict: boolean;

  /** The latest run was tested on a `main` that has moved since. */
  stale: boolean;

  /** Null when the pull request has no CI run. */
  latestRun: CiRunSummary | null;

  /** Its merge-queue entry, also a finished one still listed; null when it has none. */
  queue: QueueEntry | null;

  /** Null when the pull request never had one. */
  preview: Preview | null;

  updatedAt: utcDateTime;
}

/** A pull request and every CI run of it, newest first (queue and close runs included). */
model PullDetail {
  ...Pull;
  runs: CiRunSummary[];
}

model EnqueuePull {
  pull: int32;
}

@tag("CI")
@route("/api/pipelines/{pipelineId}/ci/pulls")
interface CiPulls {
  /** Pull requests with their latest CI run, open ones or closed and merged ones (`state`), newest first by number: `limit` items (50 when left out, at most 500) from `offset` (default 0). */
  @summary("List pull requests")
  @paged(#{ defaultLimit: 50, maxLimit: 500 })
  @get list(
    @path @format("uuid") pipelineId: string,
    @query state?: "open" | "closed",
  ): Slice<Pull> | NotFound | BadRequest;

  @summary("Get a pull request")
  @get @route("{pull}") get(@path @format("uuid") pipelineId: string, @path pull: int32): PullDetail | NotFound;

  /** Runs the pull request's head again; steps that already succeeded on the same tree are reused, so only the rest run. Supersedes its running run. */
  @summary("Run a pull request again")
  @post @route("{pull}/runs") run(
    @path @format("uuid") pipelineId: string,
    @path pull: int32,
  ): CiRun | NotFound | BadRequest | Conflict | ServiceUnavailable;
}

/** A flaky CI failure: a step (or cell) failed, and the same step passed on the same tree with the same code. */
model CiFlakyFailure {
  /** The failed attempt. */
  failed: CiAttemptRef;

  /** An attempt of the same step on the same tree and code that succeeded. */
  passed: CiAttemptRef;

  /** The pull requests the failed run tested. */
  pulls: int32[];

  failedAt: utcDateTime;
}

/**
 * One step's CI attempts that ran and reached an outcome; reused attempts are left out. A step's failure is judged by
 * what happened to the same step on the same tree with the same code hash.
 */
model CiStepReliability {
  /** The step, or a matrix cell (`build-cli[os=linux,arch=x64]`). */
  step: string;

  attempts: int32;

  /** `ownFailures` + `infrastructureFailures` + `timeouts`. */
  failures: int32;

  ownFailures: int32;
  infrastructureFailures: int32;
  timeouts: int32;

  /** Own failures or timeouts where the same step later or earlier succeeded on the same tree and code. */
  flakyFailures: int32;

  /** Own failures or timeouts where the same tree and code failed again and never succeeded. */
  reproducedFailures: int32;

  /**
   * Own failures where the tree and code never ran that step again, but a later head of the same pull request passed it:
   * the code changed and the step went green, so the failure most likely caught a real problem.
   */
  caughtFailures: int32;

  /** Own failures or timeouts with none of the above: the tree never ran the step again and no later head passed it. */
  unverifiedFailures: int32;

  /** `flakyFailures` over `attempts`. */
  flakyRate: float64;

  /** The flaky failures, newest first (at most 20). */
  flaky: CiFlakyFailure[];
}

/**
 * How reliable a pipeline's CI steps were over its latest CI runs. The flakiest steps come first; a step that fails
 * often because it catches real problems (reproduced or caught failures) is not unreliable.
 */
model CiReliabilityReport {
  fromRun: int32;
  toRun: int32;
  runs: int32;
  requestedRuns: int32;
  steps: CiStepReliability[];

  /** What the report couldn't work out. */
  notes: string[];
}

@tag("CI")
@route("/api/pipelines/{pipelineId}/ci/runs")
interface CiRuns {
  /**
   * `runs` is how many of the latest CI runs to cover (default 200, at most 1000). A flaky failure needs the same tree
   * to run the step again (a rerun, a supersede back, a queue run of the same tree), so the count is a lower bound.
   */
  @summary("Get the reliability of a pipeline's CI steps")
  @get @route("reliability") reliability(
    @path @format("uuid") pipelineId: string,
    @query runs?: int32,
  ): CiReliabilityReport | NotFound | BadRequest;

  @summary("Get a CI run")
  @get @route("{number}") get(@path @format("uuid") pipelineId: string, @path number: int32): CiRun | NotFound;

  /** Cancels the CI run and its scheduled and in-progress attempts (their Jobs are deleted). Cancelling a queue run removes its pull requests from the queue. */
  @summary("Cancel a CI run")
  @post @route("{number}/cancel") cancel(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
  ): CiRun | NotFound | Conflict | ServiceUnavailable;

  /** The CI run's attempts, by step and number (then id): `limit` items (100 when left out, at most 500) from `offset` (default 0). */
  @summary("List a CI run's attempts")
  @paged(#{ defaultLimit: 100, maxLimit: 500 })
  @get @route("{number}/attempts") attempts(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
  ): Slice<CiAttempt> | NotFound | BadRequest;
}

/** `step` is a step's name or a matrix cell's (URL-encoded). A reused attempt's output, files and log are those of the attempt it reuses. */
@tag("CI")
@route("/api/pipelines/{pipelineId}/ci/runs/{number}/steps/{step}")
interface CiRunSteps {
  /** The files an attempt stored (default: the latest successful attempt). */
  @summary("List a CI step's files")
  @get @route("files") files(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
    @path step: string,
    @query attempt?: int32,
  ): StepFiles | NotFound;

  #suppress "@typespec/openapi3/path-reserved-expansion" "Served as a catch-all: a file path spans segments"
  /** One stored file of an attempt (default: the latest successful attempt); a directory `dir/` downloads as `dir.tar`. */
  @summary("Download a CI step file")
  @get @route("files/{+path}") download(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
    @path step: string,
    @path path: string,
    @query attempt?: int32,
  ): StepFileContent | NotFound | BadRequest;

  /** The output JSON of an attempt (default: the latest successful attempt). */
  @summary("Get a CI step's output")
  @get @route("output") output(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
    @path step: string,
    @query attempt?: int32,
  ): StepOutput | NotFound;

  /** The attempt's log (default: the latest attempt); the live pod log while it runs. */
  @summary("Get a CI step's log")
  @get @route("logs") logs(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
    @path step: string,
    @query attempt?: int32,
  ): StepLog | NotFound;

  /** The attempt's log as server-sent events (default: the latest attempt): `log` chunks, then `end` once the attempt is finished. */
  @summary("Stream a CI step's log")
  @get @route("logs/stream") logStream(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
    @path step: string,
    @query attempt?: int32,
  ): SSEStream<LogEvent> | NotFound;
}

@tag("CI")
@route("/api/pipelines/{pipelineId}/ci/queue")
interface CiQueue {
  @summary("Get the merge queue")
  @get get(@path @format("uuid") pipelineId: string): Queue | NotFound;

  /** Adds an open pull request into `main` to the merge queue. Refused for a draft, a conflicting pull request and one from a fork; the binding's token must be able to write. */
  @summary("Enqueue a pull request")
  @post enqueue(
    @path @format("uuid") pipelineId: string,
    @body body: EnqueuePull,
  ): QueueEntry | NotFound | BadRequest | Conflict | ServiceUnavailable;

  /** Takes the pull request out of the queue; a queue run testing it is cancelled and the rest of its batch queued again. */
  @summary("Dequeue a pull request")
  @delete @route("{pull}") dequeue(
    @path @format("uuid") pipelineId: string,
    @path pull: int32,
  ): QueueEntry | NotFound | Conflict | ServiceUnavailable;
}
