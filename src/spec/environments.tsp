import "@typespec/http";
import "./errors.tsp";
import "./runs.tsp";

using Http;

namespace Pipelines;

/** How a deploy attempt ended, or that it is still deploying. `lost`: its Job vanished (a server restart found it gone) or its pod was evicted. */
enum DeploymentOutcome {
  `in-progress`: "in-progress",
  succeeded,
  failed,
  cancelled,
  lost,
}

/**
 * What an environment's newest deploy attempt says about it. `ok`: it succeeded. `deploying`: it is running.
 * `unknown`: it did not succeed, so the environment may run the last good build, the attempted one, or a mix; only a
 * later successful deploy clears it.
 */
enum EnvironmentState {
  ok,
  deploying,
  `unknown`: "unknown",
}

/**
 * An attempt of a step that declares `env` that started deploying (`outcome`); once it succeeded, a build the
 * environment got. It holds what deploying the same build again needs without rebuilding: the run's pinned version and
 * config snapshot, and the step's input as it ran (image digests, the source tree the chart is read from). A deployment
 * lives as long as its run.
 */
model Deployment {
  @format("uuid") pipelineId: string;
  pipeline: string;
  env: string;
  step: string;
  runNumber: int32;
  versionStamp: string;
  attemptNumber: int32;
  versionNumber: int32;

  /** The run's pinned config snapshot (`config #N`); null when the version declares no config. */
  configSnapshot: int32 | null;

  /** The commit deployed: the step input's `source.sha`, else the branch head the push trigger fired for; null when neither is known. */
  commit: string | null;

  /** The step's assembled input, as the attempt ran it; null when it was not kept. */
  input: unknown | null;

  /** The step's output; null for a step without an output model. */
  output: unknown | null;

  links?: AttemptLink[] | null;

  /** When the attempt finished; while it is deploying, when it started. */
  deployedAt: utcDateTime;

  /** The stage the step ran in (its id in the run's version); null when the run's version is gone. */
  @format("uuid") stageId?: string | null;

  /** That stage's systemName, when the pipeline names it. */
  stageName?: string | null;

  /** That stage's displayName, when the pipeline gives one. */
  stageDisplayName?: string | null;

  /** How the attempt ended, or `in-progress`. Absent on records from before attempts were recorded, which all succeeded. */
  outcome?: DeploymentOutcome | null;

  /**
   * In `GET /api/environments` only: the environment's state for this deploy step. The row itself is its last
   * successful deployment, or, when it never had one, its newest attempt.
   */
  state?: EnvironmentState | null;

  /** In `GET /api/environments` only: the newest attempt when it is newer than the row's successful deployment and did not succeed (or is still deploying). */
  attempted?: Deployment | null;
}

@tag("Environments")
@route("/api")
interface Environments {
  /**
   * Each environment of each pipeline, one row per deploy step: its last successful deployment (what it runs, as far as
   * the service knows), its `state`, and a newer attempt that did not succeed (`attempted`). An environment that never
   * had a successful deployment shows its newest attempt. Sorted by pipeline, environment and step.
   */
  @summary("List what each environment runs")
  @get @route("environments") list(@query @format("uuid") pipelineId?: string): Deployment[];

  /** The environment's deploy attempts, succeeded or not (`outcome`), newest first (default 20, at most 500). */
  @summary("Get an environment's deployments")
  @get @route("pipelines/{pipelineId}/environments/{env}/deployments") history(
    @path @format("uuid") pipelineId: string,
    @path env: string,
    @query limit?: int32,
  ): Deployment[] | NotFound | BadRequest;
}
