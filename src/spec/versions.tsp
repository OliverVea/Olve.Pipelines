import "@typespec/http";
import "./errors.tsp";
import "./pipelines.tsp";

using Http;

namespace Pipelines;

/** A version without its manifest. */
model PipelineVersionSummary {
  @format("uuid") id: string;
  number: int32;
  manifestHash: string;

  /** The commit the manifest was described from; null for a version from no commit. */
  commitSha: string | null;

  /** Step name → the step's version (bumped when its content changes). */
  stepVersions: Record<int32>;

  /** Model name → the model's version. */
  modelVersions: Record<int32>;

  createdAt: utcDateTime;
}

/** One version in full; `manifest` is the canonical manifest JSON text. */
model PipelineVersion {
  ...PipelineVersionSummary;
  @format("uuid") pipelineId: string;
  manifest: string;
}

/** The pipeline's activation state (null = no version yet) and its versions, newest first. */
model PipelineVersions {
  /** The active version or the switch in progress; null when the pipeline has no version yet. */
  activation: PipelineActivation | null;
  versions: PipelineVersionSummary[];
}

/** A version as a config snapshot makes it run: each `select` replaced by the case the config picks. */
model EffectivePipeline {
  version: int32;

  /** The config snapshot it was resolved with (null = the pipeline has no config yet). */
  configSnapshot: int32 | null;

  /** Each select's reference → the case picked. */
  selected: Record<string>;

  /** The effective manifest (canonical JSON): the version's, with selects resolved. */
  manifest: string;

  /** Step name → the select cases it was picked by (`target.beta.kind=inCluster`); steps outside selects are absent. */
  cases: Record<string[]>;
}

model SwitchVersion {
  version: int32;

  /** Cancel the other versions' runs and drain first. */
  cancelRunning?: boolean;
}

@tag("Versions")
@route("/api/pipelines/{pipelineId}")
interface Versions {
  /** Every version (commit, step and model versions) and the current activation. */
  @summary("List versions")
  @get @route("versions") list(@path @format("uuid") pipelineId: string): PipelineVersions | NotFound;

  /** One version, including its canonical manifest. */
  @summary("Get a version")
  @get @route("versions/{number}") get(@path @format("uuid") pipelineId: string, @path number: int32): PipelineVersion | NotFound;

  /** The version with each `select` resolved by a config snapshot (`snapshot`; default the latest): the steps a run of it would have. */
  @summary("Get a version's effective pipeline")
  @get @route("versions/{number}/effective") effective(
    @path @format("uuid") pipelineId: string,
    @path number: int32,
    @query snapshot?: int32,
  ): EffectivePipeline | NotFound | BadRequest | Conflict;

  /** New runs start on `version`. 409, with the reasons, when the config document or a secret it references doesn't satisfy that version. */
  @summary("Switch the active version")
  @post @route("switch") switch(@path @format("uuid") pipelineId: string, @body body: SwitchVersion): PipelineActivation | NotFound | BadRequest | Conflict | ServiceUnavailable;
}

enum ManifestIssueSeverity {
  error,
  warning,
}

/** One reconcile check's finding: its code, where in the manifest, and the step it concerns. */
model ManifestIssue {
  code: string;
  severity: ManifestIssueSeverity;
  message: string;
  path: string;

  /** Null for an issue that concerns no single step. */
  step: string | null;
}

/** The reconcile checks' verdict on a manifest; `manifestHash` is set when it parses. */
model ManifestValidation {
  valid: boolean;

  /** Null when the manifest doesn't parse. */
  manifestHash: string | null;
  errors: ManifestIssue[];
  warnings: ManifestIssue[];
}

@tag("Versions")
@route("/api/manifests")
interface Manifests {
  /** Runs the reconcile checks on a manifest (`pl dev validate`). Always 200: an invalid manifest is a result, not a request error. */
  @summary("Validate a manifest")
  @post @route("validate") validate(@body manifest: unknown): ManifestValidation;
}
