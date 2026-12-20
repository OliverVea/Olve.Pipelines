import "@typespec/http";
import "./errors.tsp";
import "./pipelines.tsp";

using Http;

namespace Pipelines;

/** The outcome of the last reconcile. */
enum ReconcileResult {
  NeverRun,
  Success,
  Error,
}

model ReconcileStatus {
  result: ReconcileResult;

  /** When the last reconcile finished (succeeded or failed, a failed fetch included); null until one has. */
  lastSyncTime: utcDateTime | null;

  problems: string[];
  warnings: string[];

  /** The config commit the last reconcile attempt was for, set when it starts (so already while `NeverRun`); null until one started, and on an `Error` from a first fetch that failed. */
  sha: string | null;

  inProgress: boolean;

  /** The version the last successful reconcile switched to, kept through later errors; null until a reconcile succeeded. */
  versionNumber: int32 | null;
}

/** The newest commit on the bound branch, as the last push check read it. */
model HeadCommit {
  sha: string;

  /** The full commit message. */
  message: string;

  /** Null when GitHub didn't give the committer date. */
  committedAt: utcDateTime | null;
}

/** A pipeline's GitOps binding: the repo, branch and path it reconciles its definition from. The webhook's HMAC key never leaves the service. */
model PipelineBinding {
  @format("uuid") id: string;
  @format("uuid") pipelineId: string;
  repo: string;
  branch: string;
  path: string;

  /** The pipeline-secret key holding a GitHub token, for the authenticated rate limit; null when none is set. */
  credentialsSecret: string | null;

  /** The branch head the push trigger last saw; null until a push check read it. */
  lastPushSha: string | null;

  /** The config commit last reconciled successfully; null until one was. */
  lastReconciledSha: string | null;

  /** Null until a push check read the branch: only pipelines with a push trigger check it. */
  head: HeadCommit | null;

  status: ReconcileStatus;
  createdAt: utcDateTime;

  /** Off, the binding syncs only on reconcile-now or its webhook. */
  polls: boolean;
}

/** The last reconcile's result and commit, whether one is in progress, the resulting and the active version. */
model PipelineBindingStatus {
  @format("uuid") pipelineId: string;
  repo: string;
  branch: string;
  path: string;

  /** As on the binding: null until a push check read the branch head. */
  lastPushSha: string | null;

  /** As on the binding: null until a reconcile succeeded. */
  lastReconciledSha: string | null;

  /** Null until a push check read the branch: only pipelines with a push trigger check it. */
  head: HeadCommit | null;

  result: ReconcileResult;

  /** As `ReconcileStatus.lastSyncTime`: null until a reconcile finished. */
  lastSyncTime: utcDateTime | null;

  problems: string[];
  warnings: string[];

  /** As `ReconcileStatus.sha`: set when a reconcile starts; null until one started, and on an `Error` from a first fetch that failed. */
  reconcileSha: string | null;

  reconcileInProgress: boolean;

  /** As `ReconcileStatus.versionNumber`: kept through later errors; null until a reconcile succeeded. */
  reconciledVersion: int32 | null;

  /** The active version or the switch in progress; null when the pipeline has no version yet. */
  activation: PipelineActivation | null;

  /** A version reconcile produced that waits for its config or secrets, with the reasons; null when none waits. */
  pending?: PendingVersionInfo | null;
}

/** Creates a pipeline bound to a repo: the only way to create one. */
model CreatePipeline {
  /** `owner/name`; anything else is refused with a 400. */
  repo: string;

  /** Default `main`. */
  branch?: string | null;

  /** The directory of the pipeline definition; default `.pipelines`. */
  path?: string | null;

  credentialsSecret?: string | null;
}

model UpdateBinding {
  /** Null clears it. */
  credentialsSecret: string | null;
}

model SetBindingBranch {
  branch: string;
}

model SetBindingPolling {
  polls: boolean;
}

model Created<T> {
  @statusCode statusCode: 201;
  @body body: T;
}

@tag("Bindings")
@route("/api/pipelines")
interface Bindings {
  /** Creates a pipeline bound to `repo`; the binding watches `path` on `branch`. A failed bind leaves no pipeline behind. */
  @summary("Create a pipeline bound to a repo")
  @post create(@body body: CreatePipeline): Created<PipelineBinding> | BadRequest | Conflict;

  @summary("Get the binding")
  @get @route("{pipelineId}/binding") get(@path @format("uuid") pipelineId: string): PipelineBinding | NotFound;

  @summary("Get the binding's reconcile status")
  @get @route("{pipelineId}/binding/status") status(@path @format("uuid") pipelineId: string): PipelineBindingStatus | NotFound;

  /** Sets or clears the credentials secret key. */
  @summary("Update the binding")
  @patch(#{ implicitOptionality: false }) @route("{pipelineId}/binding") update(
    @path @format("uuid") pipelineId: string,
    @body body: UpdateBinding,
  ): PipelineBinding | NotFound | BadRequest;

  /** Binds the pipeline to another branch of the same repo, keeping its runs, versions and secrets. */
  @summary("Move the binding to another branch")
  @put @route("{pipelineId}/binding/branch") setBranch(
    @path @format("uuid") pipelineId: string,
    @body body: SetBindingBranch,
  ): PipelineBinding | NotFound | BadRequest;

  /** Off, the binding no longer polls GitHub; it syncs only on reconcile-now or its webhook. */
  @summary("Turn the binding's polling on or off")
  @put @route("{pipelineId}/binding/polling") setPolling(
    @path @format("uuid") pipelineId: string,
    @body body: SetBindingPolling,
  ): PipelineBinding | NotFound;

  /** Queues a reconcile of the bound config and returns at once; also retries a failed commit. `rebuild` reconciles the current commit again. `wait` returns once it finished: 409 with the problems when it failed. */
  @summary("Reconcile now")
  @post @route("{pipelineId}/binding/reconcile") reconcile(
    @path @format("uuid") pipelineId: string,
    @query wait?: boolean,
    @query rebuild?: boolean,
  ): OkResponse | NotFound | BadRequest | Conflict;
}
