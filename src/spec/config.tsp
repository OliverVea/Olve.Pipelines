import "@typespec/http";
import "@olivervea/typespec-csharp";
import "./errors.tsp";
import "./pipelines.tsp";

using Http;
using Olve.CSharp;

namespace Pipelines;

/** One saved config document, without its content (`config #number`). */
model ConfigSnapshotSummary {
  /** The snapshot's id: its number. */
  id: int32;

  number: int32;
  author: string;
  createdAt: utcDateTime;

  /** The snapshot this one restored, for a rollback; null for an ordinary save. */
  restoredFrom: int32 | null;
}

/** The config document as saved: the YAML and its snapshot (null before the first save, with empty `yaml`). */
model ConfigDocument {
  /** Null before the first save. */
  snapshot: ConfigSnapshotSummary | null;
  yaml: string;
}

/** The config document checked against one version. */
model ConfigCheck {
  version: int32;
  valid: boolean;

  /** Valid, every referenced secret set, nothing unmet: the version can run on it. */
  satisfied: boolean;

  problems: string[];
  referencedSecrets: string[];
  missingSecrets: string[];
  changedDefaults: ChangedDefault[];

  /** The effective config (canonical JSON); null when the document isn't valid for the version. */
  effective: string | null;

  /** Required entries without a value. */
  unmet: string[];
}

/** A save: the new snapshot, its checks against the active and the pending version, and the version it activated, if any. */
model ConfigSaveResult {
  snapshot: ConfigSnapshotSummary;

  /** The check against the active version; null when the pipeline has no version yet. */
  active: ConfigCheck | null;

  /** The check against the pending version; null when none waits. */
  pending: ConfigCheck | null;

  /** The pending version this save activated; null when it activated none. */
  activatedVersion: int32 | null;
}

model SetConfig {
  yaml: string;
}

model RollbackConfig {
  /** The snapshot whose content is saved again as the newest. */
  snapshot: int32;
}

@tag("Config")
@route("/api/pipelines/{pipelineId}/config")
interface Config {
  /** The document as saved and its snapshot; `snapshot` gets an older one. */
  @summary("Get the config document")
  @get get(@path @format("uuid") pipelineId: string, @query snapshot?: int32): ConfigDocument | NotFound;

  /** Saves `yaml` as the next snapshot. 400 with each problem when the active version rejects it. */
  @summary("Save the config document")
  @put set(@path @format("uuid") pipelineId: string, @body body: SetConfig): ConfigSaveResult | NotFound | BadRequest | Conflict;

  /** The snapshots, newest first (by number): `limit` items (100 when left out, at most 500) from `offset` (default 0). */
  @summary("List config snapshots")
  @paged(#{ defaultLimit: 100, maxLimit: 500 })
  @get @route("history") history(@path @format("uuid") pipelineId: string): Slice<ConfigSnapshotSummary> | NotFound | BadRequest;

  /** Saves snapshot `snapshot`'s content again as the newest. */
  @summary("Roll back the config")
  @post @route("rollback") rollback(@path @format("uuid") pipelineId: string, @body body: RollbackConfig): ConfigSaveResult | NotFound | BadRequest | Conflict;

  /** The current document against `version` (default: the pending version, else the active one). */
  @summary("Check the config")
  @get @route("check") check(@path @format("uuid") pipelineId: string, @query version?: int32): ConfigCheck | NotFound | BadRequest;
}
