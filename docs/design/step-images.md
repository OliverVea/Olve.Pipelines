# Step images: a step runs in an image built earlier in the run

Status: the server runs a step with `imageFrom` (§3–§6), records each attempt's image and shows it (`pl step attempts`, the run view; §8) and builds a
pipeline's pull Secret from `imagePull` (§7) (issue #205). The SDK's
`fromInput` and `imagePull`, and `pl dev` (§9) are not built. The API change in [§8](#8-showing-the-image) needs
Oliver's approval of the spec diff alone before any code is built.

Paths below are relative to `src/backend/Olve.Pipelines/` when they are C#, to `src/sdk/src/` when
they are SDK; line numbers are those of `main` at `72c30986`.

## 1. Why

A step's image is a string fixed in the pipeline's code. A repository that builds its own CI image
has to copy the image's tag into the pipeline by hand. Olve.Trains does this:

- `BUILD_IMAGE = registry.ovea.pro/olve-trains-build:src-<content hash>` in `.pipelines/lib/build-image.ts`;
- a `build-image` step (`imageBuild`, `contentTag: true`) builds `.pipelines/images/build`;
- a `build-image-pinned` step fails until someone copies the new tag into the constant.

So every Renovate bump of that image needs a hand edit and can't automerge, and a pull request that
changes the image is built and tested in the *old* one.

With this design a step names one of its inputs as its image. The step runs in exactly the image an
earlier step of the same run pushed, pinned by digest. `BUILD_IMAGE`, `build-image-pinned` and the
manual step go away, and any repository that builds its own image gets the same.

## 2. Authoring

A step's `image` is either a fixed string or `fromInput("<input key>")`:

```ts
const buildImage = imageBuild({
  name: "build-image",
  push: true,
  contentTag: true,
  repository: "registry.ovea.pro/olve-trains-build",
  context: ".pipelines/images/build",
});

const test = implement(step({
  name: "test",
  description: "Runs the tests",
  image: fromInput("build"),
  input: { build: PushedImage, source: Source },
}), async ({ build, source }, ctx) => { /* … */ });
```

- `fromInput(key)` returns a branded `ImageFrom<K>`; `StepDef.image` becomes
  `string | ImageFrom<keyof I & string>`, so a key the step doesn't declare is a type error.
- The input must be a **required `PushedImage`**: not `optional(PushedImage)`, not `cells`, not
  external, not `BuiltImage` (a tarball has no registry digest for the kubelet to pull). Anything else
  fails the type check with a readable message, the way `LiteralName` (`core/steps.ts:108-109`) and
  `ExternalLinksCheck` (`core/steps.ts:45-53`) do, e.g.
  `'❌ fromInput needs a required PushedImage input'`. The compile-fail tests cover each case.
- **Any `PushedImage` counts.** There are no named image models. Wiring the wrong image fails at run
  time (`dotnet: not found`), which is good enough; what is inside an image is not checked.
- **The handler still receives the input**, so it can log the image it runs in.
- **Wiring is unchanged.** The input is matched by model when only one earlier step outputs a
  `PushedImage`, otherwise wired with a mapper over `from["step-name"]`, which is already type-checked
  (a misspelled step name is TS2551). There is no `from(step)` helper.

## 3. Manifest

The step descriptor keeps `image` and gains a separate optional `imageFrom: "<input key>"`. Exactly
one of the two is present.

```json
{ "name": "test", "kind": "custom", "imageFrom": "build",
  "inputTypes": { "build": { "model": "PushedImage", "optional": false }, … }, … }
```

- `describe/manifest-schema.ts:143`: `image` becomes optional, `imageFrom: z.string().min(1).optional()`
  is added; regenerate `manifest.schema.json` (`bun scripts/gen-manifest-schema.ts`).
- `ManifestParser.cs:366`: `image` moves from the required to the optional properties and
  `imageFrom` joins them. The parser refuses unknown properties (`ManifestParser.cs:616-620`), which
  sets the rollout order (§12).
- `Manifest.cs:126`: `StepDescriptor.Image` becomes `string?` and `string? ImageFrom` is added. A
  union on `image` was rejected because every consumer treats `image` as a string.
- `ManifestWriter.cs:231` and `ManifestVersioning.StepContentHash` (`ManifestVersioning.cs:87`) write
  `image` when it is set and `imageFrom` only when it is set. An existing manifest therefore writes
  and hashes exactly as before: no step version bumps when the server with this change deploys.
- Readers of `Image` that stay on fixed images: the failure-handler Job reads `dispatch.Handler.Image`
  (`Kubernetes/Harness/HarnessJobFactory.cs:67`). Handlers can't use `imageFrom` (§4), so that line
  only needs a null guard for the compiler.

## 4. Validation

Both the SDK's describe (`describe/step.ts:46-47`) and `ManifestValidator.CheckStep`
(`ManifestValidator.cs:409`) check the same rules. Each has its own code and a row in
`ManifestIssueTests`:

| Code | Rule | Message (validator) |
|---|---|---|
| `step-image-empty` (exists) | `image: ""` | `step 'test': image must not be empty` |
| `step-image-missing` | neither `image` nor `imageFrom` | `step 'test': give image or imageFrom` |
| `step-image-both` | both | `step 'test': give image or imageFrom, not both` |
| `step-image-from-external` | `imageFrom` names an external input | `step 'test': imageFrom 'build' is an external input; the image must be known when the Job is created` |
| `step-image-from-unknown` | the key is not in `inputTypes` | `step 'test': imageFrom 'build' is not one of its inputs` |
| `step-image-from-type` | the input is not a required, non-`cells` model input whose output view has required string `repository`, `tag` and `digest` | `step 'test': imageFrom 'build' must be a required PushedImage input` |
| `step-image-from-handler` | on a failure handler | `failure handler 'notify': imageFrom is not allowed on a failure handler` |

- **External before unknown.** External inputs are not in `inputTypes`: describe filters them out
  before building the types (`describe/step.ts:49-52`), and the descriptor carries them separately.
  Both checks look at the external inputs first, so the message says *external*, not *unknown*.
- **Shape, not name.** Model names are nominal, so the shape check looks at the model's output view
  in the manifest, not at the name `PushedImage`. A pipeline's own model with the same shape passes.
- **The digest format is checked at run time.** `PushedImage.digest` is a plain `z.string()`
  (`library/models.ts:33-41`), so its schema can't say `sha256:`. Adding a pattern would bump the
  `PushedImage` model version and with it every consuming step's version. `StepImages.Resolve` checks
  the digest when the Job is created (§6).
- **Matrix steps may use `imageFrom`**: every cell runs in the same image. An image per cell is out
  of scope.
- **Failure handlers can't**: they get a `FailureContext`, not step outputs. Describe already refuses
  matrix and rollback on handlers (`describe/step.ts:73-74,94-95`); this is one more such rule.

## 5. Versioning and step identity

`StepContentHash` hashes `imageFrom`, the input key, not the image value. The image a run uses is run
data, like any other input value. So **a new image doesn't bump the step version**: step history and
step reliability span image changes, the same way they span code changes covered by `codeHash`.

That is decided, and it is safe for caching: the caching design ([caching.md §4](caching.md#4-the-key) and [§10](caching.md#10-steps-that-run-in-an-image-built-in-the-run))
adds the resolved image digest to the key of a step with `imageFrom`, so a new image never reuses a
result computed in the old one. The image an attempt ran in is shown per attempt (§8).

## 6. Resolution at Job creation

A pure function resolves the image from the attempt's input:

```csharp
public static class StepImages
{
    public static Result<string> Resolve(StepDescriptor step, JsonElement input);
}
```

- A fixed `image` is returned as is.
- With `imageFrom`, it reads `input[imageFrom]`, requires `digest` to match `^sha256:[0-9a-f]{64}$`
  (the rule `imageBuild` uses, `library/image-build.ts:389`) and a non-empty `repository`, and returns
  `repository:tag@digest`, or `repository@digest` when `tag` is not a valid tag. Kubernetes pulls by
  digest; the tag is kept for people reading the reference.
- Called in both `Launch()`s, the CD one (`CdHarnessAttempt`, `Jobs/HarnessAttempt.cs:84-92`) and
  the CI one (`Pipelines/Ci/CiHarnessAttempt.cs:23-40`), and carried as a new
  `HarnessLaunch.Image` (`Jobs/HarnessAttempt.cs:12`).
- `HarnessJobFactory.CreateStepJobAsync` uses `launch.Image` in place of `step.Image`
  (`HarnessJobFactory.cs:44`), and the Job log line prints it (`Jobs/KubernetesJobExecutor.cs:147-149`).
- A failure is a failed `Launch()`, which already fails the attempt as `LaunchFailed`
  (`KubernetesJobExecutor.cs:111-115`), e.g.
  `cannot launch: input 'build' of step 'test' has no sha256 digest`.
  `HarnessJobBuilder`'s empty-image check (`Kubernetes/Harness/HarnessJobBuilder.cs:157-158`) stays as
  a backstop.
- The step container's pull policy is `IfNotPresent` (as the harness containers are,
  `HarnessJobBuilder.cs:229`); with a digest reference a node that has the image doesn't pull again.
- **A preflight runs in the same resolved image.** It launches through the same factory path
  (`HarnessJobFactory.cs:31-32`) and only starts once the earlier stages are done, so the image input
  is already there. External inputs can't be the image (§4), so the preflight never waits on it.
- **Rollback actions** (`rollback <step>`) run in the image resolved from the delivered input, which
  is the target's recorded input (§10).

## 7. Private registries

Today a step pod has no `imagePullSecrets` (`K8sPodSpec`, `Kubernetes/KubernetesJsonContext.cs:28-39`,
has no such field), so the node's own registry configuration does every pull. That works for
`registry.ovea.pro`, which allows anonymous pulls over the tailnet, and fails for a private ghcr
image. Steps that run images pipelines push make this common, so pipelines get pull credentials, kept
in the pipeline's own secrets.

### 7.1 Authoring

A pipeline maps registry hosts to credentials from its declared secrets:

```ts
const REGISTRY_PASSWORD = secret("REGISTRY_PASSWORD", "Push and pull token for registry.ovea.pro");

export default pipeline({
  name: "Olve.Trains",
  imagePull: {
    "registry.ovea.pro": { username: "olve-trains", password: REGISTRY_PASSWORD },
  },
  …
});
```

- `password` is a `Secret`; `username` is a string or a `Secret`. `imageBuild`'s `registryAuth`
  has a plain-string `username` and a `Secret` password (`library/image-build.ts:60-63`), so a
  pipeline can reuse the same secret for pushing and pulling.
- The manifest gets a root field `imagePull: { "<host>": { username: string | { secret }, password: { secret } } }`.
  The name is still to settle (§14).
- Checked when the pipeline is built, like other secret references: describe and the validator
  refuse a secret that isn't declared (`image-pull-secret-undeclared`, beside `poll-secret-undeclared`
  in `Pipelines/Manifests/ManifestIssue.cs:107`) and a host that isn't a registry host
  (`image-pull-host-invalid`), each with a `ManifestIssueTests` row.
- It applies to every step image, fixed or `imageFrom`, and to failure-handler Jobs.

### 7.2 The pull Secret

Kubernetes reads `imagePullSecrets` only from a `kubernetes.io/dockerconfigjson` Secret, while a
pipeline's secrets are one Opaque Secret, `olve-pipeline-{id:N}` (`Pipelines/PipelineSecretService.cs:12`).
So Olve.Pipelines writes a second Secret per pipeline, `olve-pipeline-{id:N}-pull`, holding
`.dockerconfigjson` with one `auths` entry per mapped host whose secrets are set. Step pods name it in
`imagePullSecrets`; it is never mounted or put in a container's environment, so step containers never
see it. Pipeline secrets keep their rule: values are written to Kubernetes by the server when someone
sets them, and never pass through the server when a step runs.

The Secret is rebuilt whole from (the active version's `imagePull` mapping, the pipeline Secret's
current values) whenever either changes. `PipelinePullSecretService.SyncAsync(pipelineId)` does it,
reading the values server-side the way `PipelineSecretCopyService` already does
(`Kubernetes/PipelineSecretCopyService.cs:30-48`: values never leave the cluster and the app, and are
never returned or logged). It is awaited in the paths that already do secret I/O at their async
boundary, so the pull Secret is current before the next Job of the changed pipeline is created:

| When | Where it is awaited |
|---|---|
| A secret is set or deleted (`pl secret set` / `delete` → `PUT`/`DELETE /api/pipelines/{id}/secrets/{name}`, `Kubernetes/Api/SecretHandlers.cs:24-75`) | in `PipelineSecretService.SetAsync` / `DeleteAsync` (`Pipelines/PipelineSecretService.cs:100-145`), after the edit and before `OnChanged`; the handlers' activation recheck (`SecretHandlers.cs:31,60`) comes after |
| Secrets are copied from another pipeline (`pl secret copy`) | in `PipelineSecretCopyService.CopyAsync`, after the edit and before `OnChanged` (`PipelineSecretCopyService.cs:37-59`) |
| Reconcile activates a version | in `PipelineReconcileService`, after the gate activates it (`Pipelines/Sync/PipelineReconcileService.cs:50,114`) |
| An explicit switch (`pl pipeline switch`) | in the switch handler, after `gate.Switch` (`Pipelines/Versions/VersionHandlers.cs:86`) |
| A config change activates a pending version | in `ConfigService`, after its recheck (`Pipelines/Configs/ConfigService.cs:114-142`) |
| The pipeline is deleted | beside `PipelineSecretService.DeleteAllAsync` (`PipelineSecretService.cs:148`), which deletes `olve-pipeline-{id:N}` |
| The server starts | a startup sweep over every pipeline, so a sync that failed is put right without waiting for the next change |

- A version activation matters on its own: a new version can add or change a host while its secrets
  are already set. There is no activation event to subscribe to, and `PipelineSecretEvents.OnChanged`
  has only the SSE broadcast as a subscriber (`Streaming/ChangeEventRegistration.cs:71`), with no
  ordering against the next Job. So the sync is awaited in place rather than hung on an event.
- A failed sync is logged with the pipeline's name; it doesn't fail the secret change or the switch.
  The next change or the startup sweep retries it.
- A mapping with no set secrets writes no entry; a pipeline with no entries has no pull Secret.
- `IKubernetesClient` only creates Opaque Secrets (`CreateSecretAsync(ns, name, data)`); it gets a
  typed upsert for this one.
- The name stays under the `olve-pipeline-` prefix, which retention never sweeps
  (`PipelineSecretService.cs:147`).
- `PipelineSecretService.Declared` lists the users of a pull secret as `imagePull:<host>`, so
  `pl secret list` shows them as needed (`PipelineSecretService.cs:176-222`).
- `HarnessJobBuilder` adds `imagePullSecrets: [{ name }]` to the pod spec when the attempt's pinned
  manifest has an `imagePull` mapping: the manifest decides, so building a Job needs no Kubernetes
  lookup. A named pull Secret that doesn't exist (none of its secrets set) doesn't stop the pod; the
  kubelet pulls without it, and a registry that needs a login fails the pull with `ErrImagePull` (§10).
- **CI** runs a pull request's own definition, but uses the pipeline's pull Secret, built from the
  active version. A pull request that adds a host can pull from it only once it has landed.

Shared, instance-registered credentials (register a registry once, grant it to pipelines) are out of
scope: they belong to a later rethink of secrets.

## 8. Showing the image

Each attempt shows the image it ran in: in the API, in the run view's attempt panel and in
`pl step attempts`. The step sheet shows `Image: from input build` for a step with `imageFrom`
(`src/frontend/src/components/step-sheet.ts:325`, `ManifestStep` in
`src/frontend/src/model/manifest.ts:56`).

The image is **recorded on the attempt when its Job is created**, not derived in the view. A rollback
attempt resolves against the target run's plan and recorded input
(`Pipelines/Scheduling/AttemptLaunchService.cs:61-76`), so recomputing it from the run's pinned
version would be wrong. `KubernetesJobExecutor` sets `Attempt.Image` before the attempt is saved
(`KubernetesJobExecutor.cs:135`), the same save that a Job always waits for; `CiAttempt` likewise. A
fixed image is recorded as written. The attempt JSON types are registered in the source-gen contexts.

**The TypeSpec change, to be approved as a spec diff on its own first** (CLAUDE.md: a spec change
needs Oliver's approval of the spec alone). It can go in the same spec diff as caching's `reusedFrom`
([caching.md §8](caching.md#8-api-the-result-shows-the-cache)).

```tsp
// src/spec/runs.tsp
model Attempt {
  …
  /** The image the step ran in: as written, or resolved from an input (`repository:tag@sha256:…`). Null until its Job is created. */
  image?: string | null;
}

// src/spec/ci.tsp
model CiAttempt {
  …
  /** The image the step ran in. Null until its Job is created. */
  image?: string | null;
}
```

`Attempt` is `runs.tsp:371`, `CiAttempt` `ci.tsp:153`. The manifest crosses the API as opaque
canonical JSON text (`versions.tsp:25-30`), so `imageFrom` needs no contract change.

## 9. `pl dev`

- `src/cli/src/dev/manifest.ts:184` reads `imageFrom` beside `image`.
- `src/cli/src/dev/render.ts:143` prints `from input build` in place of the image.
- `src/cli/src/dev/session.ts:221` resolves the image from the session's `input.json` with the same
  rule as `StepImages.Resolve`, ported to TypeScript and shared with the SDK's tests.
- `pl dev run --image <ref>` overrides it, e.g. for an image built locally that no registry has.
- Docker pulls with the developer's own registry login; `imagePull` doesn't apply locally.

## 10. Behaviour

- **Rollback** reruns a step with its target's recorded input
  (`Pipelines/Rollbacks/RollbackScheduler.cs:52`, `AttemptLaunchService.cs:61-97`). The `PushedImage`
  and its digest are part of that input, so the step runs in exactly the image the target ran in. The
  existing refusal of a recorded image that is a tarball or has no digest still applies
  (`Pipelines/Rollbacks/RollbackPlanner.cs:409,427-445`).
- **Rerun and continue.** A rerun of the step uses the same pool, so the same image. Rerunning
  `build-image` and continuing gives the steps after it the new digest.
- **Skip.** A skipped `build-image` (`enabled: false` → `ctx.skip`, `library/image-build.ts:621`)
  leaves no output, so the consumer's required input skips it through skip propagation
  (`Pipelines/Scheduling/StageScheduler.cs:18-19`), with a chained reason rather than a failed pull.
- **CI reuse** keys on pipeline, tree, `codeHash` and unit and ignores input
  (`Pipelines/Ci/CiReuse.cs:5-25`). A reused consumer ran in the image built from the same tree, so
  reuse stays correct.
- **Superseding and obsolescence** are keyed on the step name and don't change.
- **An image the registry no longer has** fails the pull with `ErrImagePull`, a fatal waiting reason
  (`Kubernetes/Harness/HarnessFailures.cs:63`), classified `PodFailed`, which step reliability counts
  as infrastructure (`Pipelines/Runs/AttemptFailureKind.cs:62-68`). The same holds for a missing or
  wrong pull credential. Rerunning `build-image` and continuing is the fix.

## 11. Caching

Not part of this feature. `build-image` takes `Source` filtered to its context, so the caching design
([caching.md](caching.md)) reuses its result while the context is unchanged: a build-image stage in
front of its consumers costs no pod. `contentTag` stays as a second layer: on a cache miss,
`imageBuild` still finds the image in the registry and skips the build
(`library/image-build.ts:649-660`).

## 12. Rollout

The server goes first: `ManifestParser` refuses unknown properties, so a pipeline using `imageFrom`
or `imagePull` would fail reconcile on an older server.

| Phase | What | Size | Lands as |
|---|---|---|---|
| 0 | The spec diff of §8 (with caching's fields if they are ready) | S (hours) | a PR holding only the `src/spec/` diff, for Oliver's approval |
| 1 | Server: `imageFrom` and `imagePull` in parser, descriptor, writer, versioning and validator with the issue rows; `StepImages.Resolve` in both `Launch()`s, `HarnessLaunch.Image`, the log line; `Attempt.Image`/`CiAttempt.Image` persisted and served; the pull Secret service and `imagePullSecrets`; docs (`docs/setup/pipeline-reference.md`) | M–L (4–5 days) | its own push; wait until it reaches prod |
| 2 | SDK: `fromInput` with its type check and compile-fail tests, describe rules, `imagePull`, the manifest schema regenerated; `pl dev`; step sheet and attempt panel; `src/sdk/README.md`; the `ovea-olve-pipelines` skill with a plugin version bump | M (2–3 days) | after phase 1 is on prod; SDK release |
| 3 | Pipelines: Olve.Trains takes the image from `build-image` in CI, CD and synth, then deletes `BUILD_IMAGE`, `build-image-pinned` and the manual step in its CLAUDE.md | S (half a day) | after the SDK release, in Olve.Trains |

## 13. Alternatives considered

- **A compile-time pin with a Bun macro.** The SDK would export `contentTagOf` as a macro and a
  pipeline would write `` image: `registry…:${contentTag("./images/build")}` ``, computed by
  `bun build --compile` in the build Job. It needs no server change, but pins by tag rather than
  digest, works only for contexts under the config cursor's watched paths, can differ from the tag
  computed in a step on another platform, and leaves nothing that ties the consumer to the build step.
- **A cache only for steps like `imageBuild`.** A step cache keyed on the compile-time content tag
  would skip the build-image pod. The generic caching design covers it, and the service doesn't have
  to understand a kind.
- **The server checks the registry itself.** It would need the registry credentials at run time,
  which never pass through the server, and would make `imageBuild` a kind the service knows.
- **A union type on `image`.** Every consumer of `StepDescriptor.Image` treats it as a string; a
  separate `imageFrom` keeps them working and leaves existing manifests' hashes alone.
- **Named image models** (a `TrainsBuildImage` model per image). They catch wiring the wrong image
  at compile time, at the cost of a model per image. Mapping by step name already makes the wrong
  image unlikely, and a run-time failure is clear.

## 14. Open questions

- The name of the pipeline's pull-credential field: `imagePull`, `registries` or `pullCredentials`.
- Should `registry.ovea.pro` require a login to pull? It allows anonymous pulls today, reachable
  over the tailnet. That is a homelab change, after pull credentials ship.
