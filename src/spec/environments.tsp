import "@typespec/http";
import "./errors.tsp";
import "./runs.tsp";

using Http;

namespace Pipelines;

/**
 * A build an environment got: one succeeded attempt of a step that declares `env`. It holds what deploying the same
 * build again needs without rebuilding: the run's pinned version and config snapshot, and the step's input as it ran
 * (image digests, the source tree the chart is read from). A deployment lives as long as its run.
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
  deployedAt: utcDateTime;

  /** The stage the step ran in (its id in the run's version); null when the run's version is gone. */
  @format("uuid") stageId?: string | null;

  /** That stage's systemName, when the pipeline names it. */
  stageName?: string | null;

  /** That stage's displayName, when the pipeline gives one. */
  stageDisplayName?: string | null;
}

@tag("Environments")
@route("/api")
interface Environments {
  /** The newest deployment of each environment of each pipeline, one per deploy step: what every environment runs now. Sorted by pipeline, environment and step. */
  @summary("List what each environment runs")
  @get @route("environments") list(@query @format("uuid") pipelineId?: string): Deployment[];

  /** The environment's deployments, newest first (default 20, at most 500). */
  @summary("Get an environment's deployments")
  @get @route("pipelines/{pipelineId}/environments/{env}/deployments") history(
    @path @format("uuid") pipelineId: string,
    @path env: string,
    @query limit?: int32,
  ): Deployment[] | NotFound | BadRequest;
}
