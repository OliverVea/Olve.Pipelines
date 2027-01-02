# Pipeline Reference

[← Index](index.md) · [Subject Index](subjects.md)

How to write a v2 pipeline. The SDK's own reference —
[`src/sdk/README.md`](https://github.com/OliverVea/Olve.Pipelines/blob/main/src/sdk/README.md) — has every
`ctx` helper, the harness contract and the manifest format; this page covers what you need to author
a pipeline.

## Layout

The binding path (`.pipelines/` by default) is an ordinary Bun package, and the file and folder
names are yours. `main` in `package.json` is required and names the entry point, which default-exports the
pipeline. A step carries its implementation, so it is imported and staged like any other value:

```ts
// ci/steps/test.ts
import { implement, Source, step } from "@olivervea/pipelines";

export const test = implement(
  step({ name: "test", description: "Runs the tests.", image: "mcr.microsoft.com/dotnet/sdk:10.0-noble", input: { source: Source } }),
  async ({ source }, ctx) => {
    const tree = await ctx.files.fetch(source.tree);
    await ctx.sh("dotnet test", { cwd: tree });
  },
);

// ci/main.ts
import { pipeline, steps } from "@olivervea/pipelines";
import { test } from "./steps/test";

export default pipeline({ name: "my-app", description: "…", input: DeployRequest })
  .stage([source, from => ({ repo: from.input.repo, sha: from.input.sha })])
  .stage(test);
```

- **Importing the entry point has to be deterministic.** It and everything it imports are evaluated
  to produce the manifest ("describe"), so top-level code can't read the environment, the time or
  the network. Handlers can.
- **Scripts are embedded** into the compiled binary with
  `import s from "./x.sh" with { type: "file" }`. The repo is *not* in the step container: a step
  that needs the source gets it as a file reference (`Source.tree`).

## Models

```ts
import { model, z, fileRef } from "@olivervea/pipelines";

export const BuildArtifact = model("BuildArtifact", z.object({
  version: z.string(),
  image: fileRef(),     // a file in some step's output
  chart: fileRef(),     // a directory (its path ends with "/")
}));
```

- **Nominal**: `BetaDeployment` and `ProdDeployment` with the same shape are not interchangeable.
- **One schema per model name.** Two different schemas under one name is a describe error.
- **Outputs are validated strictly**: unknown keys are rejected at any depth, not stripped. An output
  is capped at 64 KB of JSON — put large data in files.
- **Files are references** (`fileRef()`), not inline data: `{ run, step, attempt, path, sha256 }`.
  A later step downloads one with `ctx.files.fetch(ref)`, which verifies the hash.
- **Two views**: trigger mappers and manual input produce `z.input` (fields with defaults may be
  left out); handlers, mapper refs and `when` see `z.output` (defaults applied).
- SDK models shared by the library steps: `Source { repo, sha, tree }`, `BuiltImage { repository,
  tag, digest, tar }` (an image tarball), `PushedImage { repository, tag, digest }` (an image in a
  registry), `HelmRelease { release, namespace, image?, url? }`, `FailureContext`.

## Secrets

```ts
export const SSH_PRIVATE_KEY = secret("SSH_PRIVATE_KEY", "SSH key for the deploy host.");
```

Declared by name and description only. Values are set with `pl secret set <pipelineId> <NAME>` and
live in the pipeline's Kubernetes Secret. **A step gets only the secrets it declares**, as env vars
of the same name; `ctx.secrets` is typed to exactly that set.

A declared secret's value never shows in the step's log or failure message: everything the step
and the commands it starts print passes through a filter that replaces it with `***`. Values shorter
than 4 characters aren't masked, a multi-line value is masked line by line, and a value the step
transforms first (base64, URL-encoded, escaped, cut short) isn't recognised. Outputs are data and
aren't masked, so never return a secret.

## Config

```ts
export const TARGET = config("target", "Where the release goes.",
  z.object({ host: z.string(), namespace: z.string().default("olve-pipelines") }));
```

Values that differ per instance (hosts, namespaces, domains) are **config**: typed entries the
pipeline declares, with values stored on the instance as one YAML document per pipeline
(`pl config set`). A step lists the entries it uses (`config: [TARGET]`) and reads them as
`ctx.config`, typed to exactly that set. A field can name a secret with `secretRef(SECRET)`. A version
whose config isn't satisfied yet stays pending instead of activating. Full page:
[Pipeline Config](configuration.md).

Library steps take **config references** where they take values: `host: TARGET.host`. The reference
is typed (it must have the field's type), the step receives the entry automatically, and the value
is read from the run's config when the step runs. See [Library steps](#library-steps) and
[Reusable steps](#reusable-steps).

## Steps

```ts
export const deployBeta = step({
  name: "deploy-beta",                  // identity: lower-case kebab, ≤ 63 chars; not "input"/"failure"
  description: "Deploys to beta.",      // required (may be ""); shown in the UI
  image: "alpine:3.22",                 // any x86-64 image (the harness brings its own runtime), or fromInput(key)
  input: { artifact: M.BuildArtifact }, // model | optional(model) | cells(model) | plain zod schema | external(model, …)
  output: M.BetaDeployment,             // a model, or omitted (no output)
  secrets: [SSH_PRIVATE_KEY],
  config: [TARGET],                     // optional: config entries, read as ctx.config
  timeoutSeconds: 900,                  // optional; default 3600, capped at 21600
  retries: 1,                           // optional: retry a failed attempt (fresh pod) up to n times
  clusterAccess: true,                  // optional: a Kubernetes API token in the pod, if the instance grants one
  reuse: false,                         // optional: CI always runs it, even on a tree that already passed
});
```

- **`step()` is the contract.** A pipeline stages `implement(step, fn)` (see [Handlers](#handlers));
  a staged step without an implementation is a describe error.
- The **name is the step's identity**: history, scheduling, gates and addresses are keyed on it.
  Renaming a step starts a new history.
- The **description** is required but may be empty. It is display-only: changing it makes a new
  pipeline version but does not bump the step's version.
- An input entry that is a **plain schema** (`{ repo: z.string() }`) has no model to match on, so the
  stage must give the step a mapper.
- An **external input** is answered from outside the run instead of by an earlier step:

  ```ts
  input: { screenshots: M.Screenshots, verdict: external(M.Verdict, { title: "Screenshots accepted?", from: [callback()] }) },
  ```

  The step waits (status `waiting`) until it is answered by one of the sources in `from`:

  | Source | Answered by |
  |---|---|
  | `callback()` | another system, POSTing the value as JSON to the run's callback URL for the input. The step's preflight (below) or an earlier step hands it over: `ctx.inputUrl(reviewStep, "verdict")`. The URL is the credential (anonymous, under `Webhooks:PublicBaseUrl`) and works while the step waits for that input or runs its preflight: a POST before then gets 409, so callers retry. `{"$decline": "reason"}` declines. |
  | `poll({ url, valuePath, intervalSeconds? })` | the service: it GETs `url` every `intervalSeconds` (default 30, at least 10) while the step waits, and answers with the JSON at `valuePath` (`.` = the whole body) once it validates. `{run.id}` and `{run.number}` in the URL are filled in. Like poll triggers it only reaches public addresses, unless the instance allows the host (`ExternalInputs:Poll:AllowedHosts`). |
  | `person()` (the default) | a signed-in user, in the UI or with `pl input answer`. |

  `link` shows a link on the step while it waits, taken from one of its regular inputs:

  ```ts
  input: { review: M.Review, verdict: external(M.Verdict, { title: "Screenshots accepted?", from: [callback()],
    link: { input: "review", path: "url", label: "Review in VR" } }) },
  ```

  `input` names one of the step's inputs that is not external, `path` a dot path inside its value (no
  path = the value itself is the URL), `label` defaults to the title. The link is on the step's tile
  and in the step view while it waits, and stays first among the step's links once the handler has
  added its own. A value that is not an absolute http(s) URL shows no link (the server logs a
  warning); the step waits all the same.

  A **preflight** hands the work to whatever answers, from the same step. Pass it to `implement`:

  ```ts
  export const visualReview = implement(review, ({ verdict }) => { if (!verdict.accepted) throw new Error("rejected"); }, {
    preflight: async ({ screenshots }, ctx) => {
      const submitted = await submit(screenshots, ctx.inputUrl(review, "verdict"));
      ctx.link(submitted.url, "Review in VR");
    },
  });
  ```

  Only a step with an external input may have one. Once the step's other inputs are available, its
  attempt runs the preflight first, as a short Job of its own (the step's image, secrets and timeout;
  the attempt shows as in progress). The preflight gets the step's regular inputs (the external values
  don't exist yet) and the handler's `ctx` without `output` and `skip`. When it returns, the step
  waits as above, with no pod up; the preflight's `ctx.link` links join the waiting links (a URL
  already there is not repeated) and stay on the attempt once the handler has run. Throwing fails the
  attempt without waiting. A value that arrives while the preflight still runs is kept and answers the
  step once the preflight succeeds; a decline then gets 409. A rerun runs the preflight again, with
  the same callback URL (it is the run's). A step runs one attempt at a time, so a newer run's
  preflight starts once an older run's preflight of the step has ended; the older attempt is then
  replaced as soon as it would start waiting, and its run is superseded. Cancelling what the older
  preflight handed over is the answering tool's business.

  The first value that validates against the model answers; it arrives in the handler like any other
  input, and the attempt records it with its source. Only a listed source may answer or decline.
  Declining fails the step without running it. A newer run reaching the same step replaces the older
  waiting one, and there is no time limit. External inputs need no producer and no mapper entry, and
  failure handlers can't have them. Keep them for answers only something outside the run can give; a
  manual "deploy to prod?" step defeats a pipeline that should flow on its own.
- The image needs a shell only if the handler runs shell commands (`ctx.sh`); `ctx.exec` works on
  distroless images.
- **`image: fromInput(key)`** runs the step in an image built earlier in the run: the `PushedImage`
  its input `key` holds, pulled as `repository:tag@digest`.

  ```ts
  const buildImage = steps.imageBuild({ name: "build-image", description: "", repository: "registry.example.com/app-build", push: true, contentTag: true, context: ".pipelines/images/build" });
  const test = implement(step({ name: "test", description: "Runs the tests.", image: fromInput("build"), input: { build: PushedImage, source: Source } }),
    async ({ build }, ctx) => { /* runs inside build.repository:build.tag@build.digest */ });
  ```

  The input must be a required model input with the fields of `PushedImage` (`repository`, `tag`,
  `digest`; a model of the pipeline's own with them counts): not `optional(…)`, `cells(…)`, external
  or a `BuiltImage` tarball, which has no digest a registry serves. The image is resolved when the
  attempt's Job is created and recorded on the attempt (`pl step attempts`, the attempt panel); a
  digest that isn't `sha256:<64 hex>` fails the attempt before it starts. A new image is run data, so
  it doesn't bump the step's version; rollbacks and reruns run in the image their input names. A
  matrix step's cells share the image; a failure handler can't use `fromInput`. A private registry
  needs [pull credentials](#image-pull-credentials).
- **`retries: n`** is an idempotency claim: a failed attempt is retried automatically, as a new
  attempt in a fresh pod, until the step has failed 1 + n times in a row. Cancelled and obsolete
  attempts and scheduler-side failures are never retried; a continue resets the count. Without it,
  nothing is retried automatically.
- **`clusterAccess: true`** asks for a Kubernetes API token in the step pod: the instance's step
  ServiceAccount (`Kubernetes:StepServiceAccount`), with whatever RBAC the operator gave it (e.g.
  admin of the namespaces it deploys to; helm's `--wait` watches the release's resources, so it needs
  `list` and `watch` on them). On an instance that grants none the pod gets no token, like
  every other step pod. `steps.helmDeployInCluster` declares it. A CI step can't: a pull request's
  code never gets the token.
  **There is one such account per instance:** every step that declares `clusterAccess`, in every
  pipeline bound on the instance, runs with the same token and so has that account's whole RBAC
  reach. Grant it only rights every bound repository may use, and keep the namespaces it can write
  to free of anything else.

- **`reuse: false`** makes CI run the step on every run, even on a tree that already passed (see
  [CI reuse](binding-and-reconcile.md#how-changes-are-noticed)): a preview deploy, or any step whose
  input reads `input.pull`. A reused CI step may not read `input.pull` or the output of a `reuse:
  false` step; reconcile refuses it. CD ignores the flag.
- A step has no **`env`**: it was removed in 2026-12, since [rollback](rollback.md) reads run history
  alone. Delete it from steps and library deploys; an older SDK accepted it, and the service ignores it
  in manifests written before.

## Matrix steps

A matrix step runs once per **cell**: one combination of its axes' values. It is one step in its
stage, and the stage's barrier waits for every cell.

```ts
import { cascadeFailure, cells, implement, step } from "@olivervea/pipelines";

export const buildCli = implement(
  step({
    name: "build-cli",
    description: "Builds pl for one platform.",
    image: "oven/bun:1.4.3-slim",
    input: { source: Source },
    output: M.BuiltBinary,
    matrix: {
      axes: { os: ["linux", "windows", "macos"], arch: ["x64", "arm64"] },
      exclude: [{ os: "windows", arch: "arm64" }],
      failure: cascadeFailure(), // default keepRunning()
      maxParallel: 2,            // optional
    },
  }),
  async ({ source }, ctx) => {
    const { os, arch } = ctx.cell; // { os: "linux" | "windows" | "macos"; arch: "x64" | "arm64" }
    // …
  },
);
```

- **Axes** are a static list in code: 1 to 4, in key order. The cells are their cross product, first
  axis outermost, minus the excludes: at least 1, at most 64. An axis name matches
  `^[a-z][a-zA-Z0-9]{0,30}$`, a value `^[A-Za-z0-9][A-Za-z0-9._-]{0,62}$`; values are unique per axis.
- **`exclude`**: each entry names one or more axes with one of their values, and leaves out every
  cell that matches all of them (`{ os: "windows" }` drops every windows cell). Keys and values are
  type-checked against the axes.
- **Every cell gets the step's input**; the handler reads its cell from `ctx.cell`, typed from the
  axes' values. `ctx.cell` exists only on a matrix step.
- **`failure`** says what a failed cell does to the others:
  - `keepRunning()` (the default): every cell runs to the end.
  - `cascadeFailure()`: once a cell has failed its last allowed attempt (its `retries` used up), the
    step's cells still running or waiting are cancelled, each with the reason
    `cancelled: <label> failed`.
- **Status.** A failed cell fails the step, a cell still going keeps it going, and the step succeeds
  when every cell did. Its reason names the failed cell: `windows · x64 failed: …`.
- **`maxParallel`** holds heavy cells back: at most that many of the step's cells run at once in a
  run. Each cell is its own Job and counts against the instance's `Jobs:MaxConcurrent`.
- **Cell names and addresses.** A cell is `<step>[<axis>=<value>,…]` in axis order; its attempts,
  logs, files and reruns use that name, and `ctx.run.step` holds it. Its label is the values joined
  with ` · ` (`linux · x64`). Quote addresses in the shell, since `[…]` is a glob in zsh:
  `pl step rerun 'Olve.Pipelines v2#412/build-cli[os=linux,arch=x64]'`.
- **Reading a matrix step.** A later step reads every cell with a `cells(Model)` input, matched by
  model like other inputs, or wired whole with a mapper:

  ```ts
  const publish = implement(
    step({ name: "publish", description: "", image: "alpine", input: { binaries: cells(M.BuiltBinary) } }),
    async ({ binaries }) => {
      for (const { cell, output } of binaries) { /* cell.os, output.… */ }
    },
  );
  pipeline.stage(publish);                                               // matched by model
  pipeline.stage([publish, from => ({ binaries: from["build-cli"] })]); // or wired whole
  ```

  The value is a list in cell order, one `{ cell, output }` per cell that has an output (`cell` is a
  `Record<string, string>`). A matrix step can be read only through `cells(…)`, never as one output or
  by a field, and a `cells(…)` input reads only a matrix step. A matrix step inside a `when` can't be
  read by `cells(…)`, since it may be skipped.
- Failure handlers can't be matrix steps.
- Tests run a cell with `testHandler(buildCli, input, { cell: { os: "linux", arch: "x64" } })`, and
  `pl dev run build-cli` runs every cell in turn, or one with `--cell os=linux,arch=x64`.

## Library steps

SDK steps that carry their own handler, with typed settings: stage them directly. They are written
the same way as any [reusable step](#reusable-steps). The set grows from what several pipelines use;
a step only one pipeline needs stays a custom step there.

| Step | Image | Input → output | Config |
|---|---|---|---|
| `steps.gitHubSource` | `alpine:3.22` | `{ repo: "owner/name", sha }` (plain schema: **needs a mapper**) → `Source` | `token?: Secret` (private repos; raises the rate limit), `apiUrl?` (GitHub Enterprise) |
| `steps.imageBuild` | `ghcr.io/osscontainertools/kaniko:v1.29.3-debug` (the maintained kaniko fork), pinned by digest | `{ source: Source }` → `BuiltImage`, or `PushedImage` with `push` | `repository`, `context?` (dir in the source with the `Dockerfile`), `push?`, `contentTag?` (with `push`), `registryMap?` (base-image pull-through caches; none by default), `cacheRepo?` (layer cache: unchanged layers are reused; default `<repository>/cache` with `push`, none for a tarball, `false` = off), `stallTimeoutSeconds?` (default 300, 0 = off), `retries?`, `registryAuth?` (`{ username, password: Secret }`, or a config reference whose password is a `secretRef` named in `secrets`), `insecureRegistry?`, `secrets?`, `enabled?` (false skips the step), `buildArgs?` (kaniko `--build-arg`s), `versionArg?` (a build arg set to the run's version) |
| `steps.helmDeployOverSsh` | `alpine:3.22` | `{ source: Source, image: BuiltImage }` (per `images`; `PushedImage` with `fromRegistry`) → `HelmRelease` | `host` (`user@host`), `hostKey` (the host's public key, or `false`), `sshKey`, `release`, `namespace`, `chart` (dir in the source), `values?`, `set?`, `images?` (`{}`: the chart alone), `fromRegistry?`, `imageRefs?`, `deployments?`, `rolloutTimeoutSeconds?`, `dependencies?`, `helmWait?`, `atomic?`, `healthUrl?`, `link?` (the public URL the step links to after the deploy); or the target form: `target` (an ssh `deployTarget()` value, with `host` and `hostKey`; its optional `url` is where step pods reach the release, for the health check and `HelmRelease.url`, and its optional `link` the public URL the step links to), `sshKey`, `chart`, `inlineValues?`, `secrets?` (what `secretRef`s in `inlineValues` name), `images?` (`PushedImage`), `imageRefs?` (`optional(PushedImage)`), `deployments?`, `rolloutTimeoutSeconds?`, `atomic?` (`helm --atomic`), `healthPath?` |
| `steps.helmDeployInCluster` | `alpine/helm:4.3.2` | `{ source: Source, image: PushedImage }` (per `images`; `imageRefs` are `optional(PushedImage)`) → `HelmRelease` | `target` (an inCluster `helmTarget()` value; its optional `link` is the public URL the step links to), `chart`, `inlineValues?`, `secrets?`, `images?`, `imageRefs?`, `rolloutTimeoutSeconds?`, `atomic?` (`helm --rollback-on-failure`: a failed upgrade is rolled back), `healthPath?`; declares `clusterAccess` |
| `steps.composeDeploy` | `alpine:3.22` | `{ image: PushedImage }` → `HelmRelease` (`release` = the service, `namespace` = `compose`) | `target` (a compose `deployTarget()` value), `token` (the secret the target's `token` names), `timeoutSeconds?` |
| `steps.mirrorToRepo` | `debian:trixie-slim` | `{ snapshot: Snapshot }`, plus `source: Source` with `rules` → `MirroredCommit { repository, commit }` | `repository` (`owner/name` on GitHub), `deployKey: Secret` (a deploy key with write access), `author: { name, email }`, `hostKey?` (default GitHub's published ed25519 key), `base?` (a branch of the repository whose files go under the snapshot's), `rules?` (a gitleaks TOML in the source tree), `canaries?` (rule id → a sample line that must trip it; needs `rules`) |
| `steps.staticSite` | kaniko (`image`), `alpine/helm:4.3.2` (deploys, previews), `node:24-trixie-slim` (`pages`) | `{ site: Site }` → `PushedImage`; `{ image: PushedImage }` → `HelmRelease`; previews also read `CiInput`; `pages`: `{ site: Site }` → `PagesDeployment` | `name` (step name prefix), `repository?` (needed by `image`), `registryMap?`, `registryAuth?`, `secrets?`, `wasm?`, `spa?`, `dir?`; then `deploy({ name, target, sshKey?, ingress?, healthPath?, env?, … })`, `preview({ kubeconfig, namespace, domain, tlsSecret?, className?, annotations?, release? })` and `pages({ name, accountId, project, apiToken, link?, branch?, env? })` |

All take `name`, `description` and `timeoutSeconds?`. Fields that don't change the step's inputs or
output take a config reference instead of a literal (`repository: PUBLISH.server.repository`); `push`,
`contentTag`, `images`, `imageRefs`, `fromRegistry` and `chart` stay literals. A reference is recorded
in the manifest as `{"$config": "publish.server.repository"}`; keys starting with `$` in literal
config are reserved.

- **`steps.imageBuild`** builds `<context>/Dockerfile` (default: the source root) with kaniko (`--no-push`) and outputs the image tarball. The tag is the run's version stamp (`2026.10.22.6`), plus
  `-attempt<n>` on reruns. A stall watchdog kills kaniko when it prints nothing for
  `stallTimeoutSeconds` (a base-image pull can hang at "Unpacking rootfs"), failing the attempt;
  with `retries` a fresh attempt follows. `registryMap` (kaniko `--registry-map`) pulls base
  images through pull-through caches (`{ "mcr.microsoft.com": "mcr-cache.example.com" }`); there are
  none by default. Under gVisor, kaniko's pulls from mcr.microsoft.com stall often; a nearby cache
  doesn't, so set one when your runners use gVisor. Caches never
  block a build: an unreachable cache is skipped with a log line and kaniko pulls upstream, and
  kaniko falls back upstream when a mirror lacks an image.
  **`push: true`** is for images too big to travel as a file (the step's scratch space is ~2 GiB):
  kaniko pushes to `repository` (which must name a registry host) and the output is a `PushedImage`.
  With **`contentTag: true`** the tag is `src-<hash>` of the build context's content and the build
  recipe (the pinned kaniko image and its flags), and the build is skipped when the registry already
  has that tag; the output's `cached` is then `true`. A new SDK that changes the recipe rebuilds each
  such image once.
  **`buildArgs`** passes the Dockerfile's `ARG`s (kaniko `--build-arg`), as literals or a config
  reference; with `contentTag` they join the hashed recipe. **`versionArg`** names one more build arg
  that gets the run's version stamp, so the image can report the version it was deployed as
  (`versionArg: "VERSION"` with `ARG VERSION` in the Dockerfile). It changes every run, so it can't go
  with `contentTag`:

  ```ts
  export const build = steps.imageBuild({
    name: "build", description: "…", repository: "registry.example.com/app/api", push: true,
    versionArg: "VERSION",
  });
  export const buildFigures = steps.imageBuild({
    name: "build-figures", description: "…", repository: "registry.example.com/app/figure-service",
    context: "services/figure-service", push: true, contentTag: true,
  });
  ```
- **`steps.helmDeployOverSsh`** streams each image tar into the host's k3s containerd (with
  `fromRegistry`: pulls each `PushedImage` there), runs `helm upgrade --install` (your `values`, then
  `set`, then per image `<prefix>.repository`/`.tag`/`.pullPolicy`, which always win: `Never` for
  tarballs, `IfNotPresent` for registry images), waits for each rollout (`deployments`, default the
  release; `rolloutTimeoutSeconds`, default 120), and with `healthUrl` GETs it until 2xx (5 × 5 s, or
  `{ url, attempts, delaySeconds }`). `images` maps step input keys to values prefixes (default
  `{ image: "image" }`). **`images: {}` deploys the chart alone** (no image inputs or flags, and no
  rollout wait unless `deployments` names one; `HelmRelease.image` is left out). `dependencies: true`
  pulls the charts `Chart.yaml` lists into the chart's `charts/` on the host before installing
  (`helm pull`; http(s) and `oci://` repositories), for a chart whose `charts/` isn't committed.
  `helmWait: true` passes `helm --wait` (helm waits for all of the release's resources, within
  `rolloutTimeoutSeconds`) and `atomic: true` `helm --atomic` (the same, and a failed upgrade is rolled
  back); with either, `deployments` defaults to none. Two images of one chart:

  ```ts
  const HOST_KEY = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAA…"; // ssh-keyscan host.example.com
  export const deployBeta = steps.helmDeployOverSsh({
    name: "deploy-beta", description: "…", host: "deploy@host.example.com", hostKey: HOST_KEY, sshKey: SSH_PRIVATE_KEY,
    release: "olve-slimerepublics", namespace: "apps-beta", chart: "helm",
    images: { server: "image", web: "web.image" },
    deployments: ["olve-slimerepublics-server", "olve-slimerepublics-web"],
  });
  // two BuiltImage producers, so a mapper picks them:
  .stage([deployBeta, from => ({ source: from.source, server: from["build-server"], web: from["build-web"] })])
  ```
- **The SSH host key.** Every SSH connection the library makes (`helmDeployOverSsh` in both forms,
  `sshSession`) verifies the host: `hostKey` is the host's public key as `ssh-keyscan <host>` prints
  it. Paste its output (one line per key type; the host name column may stay) or a single
  `ssh-ed25519 AAAA…` key; on the host itself, `cat /etc/ssh/ssh_host_ed25519_key.pub` prints it.
  Run `ssh-keyscan` over a network you trust: it records whatever answers. A host that presents
  another key fails the step with ssh's `Host key verification failed.` `hostKey: false` connects
  without verifying the host; nothing defaults to it. A host key is public, so it goes in config or
  the pipeline, not in a secret.
- **Deploying to a target from config.** `helmTarget(defaults?, extend?)` is the schema of a deploy
  target for your config entry: a union on `kind`, `inCluster` or `ssh` (with `host` and `hostKey`), each with
  `namespace`, `release`, `values` (chart-relative files), `set` and `url?`. `deployTarget(options)`
  adds `kind: compose` (see below) and, with `optional: true`, `kind: none` (not deployed: give its
  `select` case no steps, `none: p => p`). `select` on it, and give each case its step: **`steps.helmDeployInCluster`** runs `helm upgrade --install --wait` in the step pod against
  its own cluster with the step ServiceAccount's token (`clusterAccess`); the target form of
  **`steps.helmDeployOverSsh`** pulls the images on the host and runs helm there. Each declares only
  what it uses: no SSH key in-cluster, no cluster token over SSH. Both deploy registry images pinned
  by digest (`<prefix>.repository`, `.tag`, `.digest`, `.pullPolicy=IfNotPresent`), write
  `inlineValues` as values files after the target's (config references resolved, undefined members
  dropped), and with `healthPath` GET `http://<release>.<namespace>.svc.cluster.local<healthPath>`
  until 2xx.

  ```ts
  export const TARGET = config("target", "Where to deploy.", z.object({ beta: helmTarget({ release: "app" }) }));
  const deploy = { chart: "helm", inlineValues: [{ auth: AUTH }], images: { server: "image" }, healthPath: "/api/health" } as const;

  .select(TARGET.beta, {
    ssh: (p, beta) => p.stage([steps.helmDeployOverSsh({ name: "deploy-beta", description: "…", target: beta, sshKey: SSH_PRIVATE_KEY, ...deploy }), from => ({ … })]),
    inCluster: (p, beta) => p.stage([steps.helmDeployInCluster({ name: "deploy-beta", description: "…", target: beta, ...deploy }), from => ({ … })]),
  })
  ```

  **A pipeline secret into the chart**: a `secretRef` in a config entry the `inlineValues` reference
  becomes the secret's value in its values file, so the chart can render its own Secret. The step
  declares the secret in `secrets` (reconcile checks it); the values file holding it is deleted
  after the upgrade, and Helm's release record keeps the value, as for any Helm value.

  ```ts
  export const ANTHROPIC_API_KEY = secret("ANTHROPIC_API_KEY", "The app's API key.");
  export const AI = config("ai", "The app's AI.", z.object({ apiKey: secretRef(ANTHROPIC_API_KEY) }));
  steps.helmDeployOverSsh({ …, target: beta, sshKey: SSH_PRIVATE_KEY, inlineValues: [{ ai: AI }], secrets: [ANTHROPIC_API_KEY] })
  // config: ai: { apiKey: { secret: ANTHROPIC_API_KEY } }   →   values: ai.apiKey = <the key>
  ```
- **`steps.composeDeploy`** asks a Docker Compose deployer to recreate a service with the image
  (`POST <deployerUrl>/v1/deploy`, bearer token); the deployer pulls it, waits for the service's
  health and rolls back if it fails. The target is `{ kind: "compose", deployerUrl, service, token:
  { secret }, healthUrl?, link? }`. Running the deployer, the API and an example: [Deploying to Docker
  Compose](compose-deploy.md).
- **`steps.mirrorToRepo`** publishes a directory to a GitHub repository as one commit on `main`,
  force-pushed: the repository holds that snapshot and no history. A step of yours builds the
  `Snapshot` (`{ tree, message }`: a directory output and the commit message). Before anything is pushed,
  [gitleaks](https://github.com/gitleaks/gitleaks) 8.30.1 (checksum-pinned) scans the snapshot (with the `base` files), and
  there is no option to skip it: any finding fails the step with each finding's rule id, file and line
  (never the secret), and nothing is pushed. Inline `gitleaks:allow` comments are ignored, and a snapshot holding a `.git` or a `.gitleaksignore` is
  refused. Without `rules` the scan uses gitleaks' default rules. **`rules`** is a gitleaks TOML
  (`[extend] useDefault = true` keeps the defaults, then your `[[rules]]` with `id`, `regex` and
  `keywords`) read from the `Source` input, never from the snapshot: it names the strings it guards,
  such as private host names, so it must not be published. gitleaks matches `keywords` against
  lowercased text, so write them in lowercase. **`canaries`** prove the custom rules work on every
  run: each sample line is scanned first, and a rule that doesn't fire on its sample fails the step
  (`rule 'private-host' didn't fire on its canary: check its regex and keywords (keywords must be
  lowercase)`). Canaries land in the manifest (`settings`) and are as sensitive as the rules, so keep
  the pipeline code that holds them out of the snapshot. The deploy key is written to a file in the
  attempt's temp directory, and git connects with `StrictHostKeyChecking=yes` against `hostKey`. The
  step links to the repository.

  **`base`** names a branch of the same repository that holds the public repository's own files
  (its README, LICENSE, its own `.pipelines/`), which the snapshot doesn't carry. The step fetches
  that branch's tip (shallow, over the same deploy key) before scanning, keeps its files without its
  history, and lays the snapshot on top; the scan then covers both. A file present in both fails the
  step before anything is scanned (`the snapshot and branch 'public' both have: LICENSE, README.md:
  keep each file in one of them`); directories may be shared. A branch the repository doesn't have
  fails with `branch 'public' not found in example/public-mirror`. A `.gitleaksignore` on the branch is refused like one
  in the snapshot (`branch 'public' has a .gitleaksignore: remove it`). `base` can't be `main`, the
  branch the step replaces.

  ```ts
  export const MIRROR_DEPLOY_KEY = secret("MIRROR_DEPLOY_KEY", "Deploy key of the public mirror.");
  export const publish = steps.mirrorToRepo({
    name: "publish", description: "…", repository: "example/public-mirror",
    deployKey: MIRROR_DEPLOY_KEY, author: { name: "Mirror Bot", email: "mirror@example.com" },
    rules: ".mirror/gitleaks.toml",
    canaries: { "private-host": "see https://pipelines-private.example.com" },
  });
  // .mirror/gitleaks.toml in the source tree:
  // [extend]
  // useDefault = true
  // [[rules]]
  // id = "private-host"
  // regex = '''-private\.example\.com'''
  // keywords = ["-private.example.com"]
  ```

- **`steps.staticSite`** serves a directory of static files. The pipeline produces the files as a
  `Site` (`{ root }`, a directory reference holding `index.html`; `dir` picks a subdirectory, e.g.
  `site` when the root is a source tree) and the SDK brings the rest: `site.image` (`<name>-image`)
  builds an image of the Caddy binary (pinned by digest) on `scratch`, running as 65532 on port 8080,
  with a generated Caddyfile (no admin API, precompressed `br`/`gzip` files, `X-Content-Type-Options`,
  `Referrer-Policy`, `Cross-Origin-Opener-Policy`, a CSP and `Cache-Control: no-cache`, so browsers and
  CDNs revalidate every file and a deploy shows on the next load; `wasm: true` adds `'wasm-unsafe-eval'` to
  `script-src`, `spa: true` answers unknown paths with `/index.html`), and pushes it like
  `imageBuild` with `push`. `site.deploy(…)` installs the bundled chart (a Deployment, a Service, a
  NetworkPolicy that admits traefik and step pods, and an Ingress when `ingress.host` is set) on a
  `helmTarget()` target, pinned by digest: without `sshKey` it is an inCluster deploy, with one an ssh
  deploy, so each `select` case calls it with its narrowed target. The target's `set` applies; its
  `values` files can't (the chart is not in your source). `ingress` takes a config reference to a
  `siteIngress()` value: `host`, `tlsSecret?`, `className?`, `annotations?`.
  `site.preview(…)` returns `{ deploy, remove }` for `checks()`: `deploy` (`<name>-preview`,
  `reuse: false`) installs release `<release>-<pull>` in `namespace` with the kubeconfig secret
  (written to a file, never on a command line), serves it at `pr-<pull>.<domain>` (TLS with
  `tlsSecret` when set) and links it; `remove` (`<name>-preview-remove`) uninstalls it in `onClose`.
  `release` defaults to `<repository name>-<site name>-preview`.
  `site.pages(…)` publishes the same files to Cloudflare Pages instead, with no image and no cluster
  (so no `repository`):
  it uploads the site with wrangler as the production deploy of `project` (created on the first deploy,
  with `main` as its production branch), writes the same headers as the Caddyfile into `_headers`,
  leaves out the precompressed copies (Pages compresses on its own) and, unless `spa`, adds a `404.html`
  so an unknown path is a 404 rather than `index.html`. A site with its own `_headers` is refused.
  `apiToken` is a secret holding a Cloudflare API token with Account → Cloudflare Pages → Edit; the step
  checks the project's `pages.dev` URL answers and links `link` (the custom domain, attached to the
  project in Cloudflare) or that URL. Pages clears its cache on every deploy.
  `branch` (default `main`, the production branch) deploys a preview instead: Pages serves the newest
  deploy of a branch at its alias `https://<branch>.<the project's pages.dev host>`, which the step checks and links
  (`link` stays the production site's). The branch must be a DNS label of at most 28 characters, the
  length of an alias; a longer one is refused when the pipeline is described.
  Hosts, namespaces, accounts and certificate names come from config:

  ```ts
  export const WEB = config("web", "Where the site is pushed and deployed.", z.object({
    repository: z.string(),
    beta: helmTarget({ release: "web" }, { ingress: siteIngress().optional() }),
    preview: z.object({ namespace: z.string(), domain: z.string(), tlsSecret: z.string().optional() }),
  }));
  export const site = steps.staticSite({ name: "web", repository: WEB.repository, wasm: true });

  // pipeline: build-web outputs a Site; every input is matched by model
  .stage(buildWeb)
  .stage(site.image)
  .select(WEB.beta, {
    ssh: (p, beta) => p.stage(site.deploy({ name: "deploy-web-beta", target: beta, sshKey: SSH_PRIVATE_KEY, ingress: beta.ingress })),
    inCluster: (p, beta) => p.stage(site.deploy({ name: "deploy-web-beta", target: beta, ingress: beta.ingress })),
  })

  // ci: a preview per pull request, removed when it closes
  const preview = site.preview({
    kubeconfig: PREVIEW_KUBECONFIG, namespace: WEB.preview.namespace,
    domain: WEB.preview.domain, tlsSecret: WEB.preview.tlsSecret,
  });
  checks({ secrets: [PREVIEW_KUBECONFIG] })
    .stage(buildWeb)
    .when({ kind: "pull" }, c => c.stage(site.image).stage(preview.deploy))
    .onClose(preview.remove);
  // config: preview: { namespace: previews, domain: preview.example.com, tlsSecret: preview-wildcard }

  // or on Cloudflare Pages: config pages: { accountId, project, link: https://www.example.com }
  .stage(buildWeb)
  .stage(site.pages({ name: "publish-web", accountId: WEB.pages.accountId, project: WEB.pages.project,
    apiToken: CLOUDFLARE_API_TOKEN, link: WEB.pages.link }))
  ```
- **Helpers for custom handlers:** `httpHealthCheck(ctx, url, { attempts?, delaySeconds?, headers? })`;
  `serviceUrl(release)` (`http://<release>.<namespace>.svc.cluster.local` from a `HelmRelease`);
  `checkSpa(ctx, url)` (the page references an `/assets/*.js` bundle served as JavaScript; returns
  `{ html, bundle }`); `sshSession(ctx, { host, key, hostKey })` (`run`, `text`, `copy`, `shell` over SSH,
  as `helmDeployOverSsh` uses it; installs openssh-client with apk or apt-get when the image has no `ssh`).

Exact behaviour: [src/sdk/README.md "Library steps"](https://github.com/OliverVea/Olve.Pipelines/blob/main/src/sdk/README.md#library-steps).

## Reusable steps

A step that several pipelines use is written once, as a function that returns
`implement(step(…), handler)`. That is how the library steps are written, with the public API only,
so a module in your repo or a package of your own works the same way.

```ts
// steps/smoke.ts (or a package)
import { HelmRelease, implement, resolveConfigRefs, serviceUrl, step, type Configurable, type LiteralName } from "@olivervea/pipelines";

export function smokeTest<const N extends string>(def: { name: LiteralName<N>; description: string; path: Configurable<string> }) {
  return implement(
    step({
      name: def.name,
      description: def.description,
      kind: "smokeTest",                         // a label; packages prefix theirs ("acme/smokeTest")
      image: "alpine:3.22",
      input: { release: HelmRelease },
      settings: { path: def.path },             // shown in the manifest; part of the step's identity
    }),
    async ({ release }, ctx) => {
      const path = resolveConfigRefs(def.path, ctx.config);
      await ctx.http.expectOk(`${release.url ?? serviceUrl(release)}${path}`);
    },
  );
}

// pipeline.ts
.stage(smokeTest({ name: "beta-smoke", description: "…", path: "/health" }))
```

- **Stage the result directly.** It carries its handler.
- **`kind`** is a label, `custom` unless the step names one. To the service it is only a label.
- **`settings`** are what the step was set up with. They are recorded in the manifest's step
  `config`, so a change makes a new step version. They may hold config references
  (`path: TARGET.beta.healthPath`): the step receives each entry it references, and
  `resolveConfigRefs(value, ctx.config)` reads the values in the handler.
- **Testing:** `testHandler(smokeTest({ … }), input)` from `@olivervea/pipelines/testing`, as for
  any step.

## Handlers

```ts
export const test = implement(
  step({ name: "test", description: "Runs the tests.", image: "mcr.microsoft.com/dotnet/sdk:10.0-noble", input: { source: Source } }),
  async ({ source }, ctx) => {
    const tree = await ctx.files.fetch(source.tree);        // directory refs are extracted
    await ctx.sh("dotnet test", { cwd: tree });
  },
);
```

A handler returns a valid output (validated strictly against the output model) or calls
`ctx.skip(reason)`. Throwing fails the attempt. The main `ctx` members:

| `ctx.` | |
|---|---|
| `sh(cmd \| script, { env, cwd, args })`, `sh.text(…)` | Run a command or an embedded script through the image's shell. Non-zero exit throws. |
| `exec([argv…], { env, cwd, idleTimeoutSeconds })` | Run a binary with no shell. `idleTimeoutSeconds` (also on `sh`) kills a command that prints nothing for that long. |
| `files.fetch(ref)` | Download a file reference (sha256-verified); returns a local path. |
| `output.file(path, { name })`, `output.dir(…)`, `output.write(name, content)` | Add a file to the step's output; returns the `FileRef` to put in the output. |
| `http.getJson`, `http.expectOk`, `http.fetch` | HTTP, bound to cancellation. |
| `retry({ attempts, delaySeconds }, fn)` | Retry a function. |
| `link(url, label?)` | Link to what the step made or deployed (a site, a release, a dashboard). The links show on the step's card, the step page and in `pl run get`. An absolute http(s) URL of at most 2048 characters, a label of at most 100, at most 10 links per attempt; anything else throws. Links are kept whether the step succeeds, skips or fails. |
| `secrets.NAME`, `log(msg, fields)`, `run` (`{ pipeline, id, number, attempt, step, version }`), `tmpDir`, `signal` | |

Test handlers with `testHandler(step, input, { ctx })` from `@olivervea/pipelines/testing` under `bun test`.

**Rollback.** A [rollback](rollback.md) past a step reruns it with the input its target build ran it
with. When a rerun would do the wrong thing (a publish step would publish again), give the step its
own action: `implement(step, handler, { rollback: async (input, { target, current }, ctx) => … })`.
It gets the target's recorded input and both builds' recorded outputs, returns the step's output (or
nothing for the target's), and refuses by throwing. In a rollback run `ctx.run` is the rollback run
itself (its number and version stamp), not the build it goes back to: that is `target.run` and
`target.version`. See [A step's own rollback action](rollback.md#a-steps-own-rollback-action).

## The pipeline

```ts
export default pipeline({ name: "my-app", description: "…", input: M.DeployRequest })
  .onPush(e => ({ repo: e.repository.full_name, sha: e.after }))
  .stage([source, from => ({ repo: from.input.repo, sha: from.input.sha })])
  .stage(build, test)
  .when({ deployTo: "beta" }, p => p.stage(deployBeta))
  .onFailure(notify, { steps: [deployBeta] });
```

`name` becomes the pipeline's name in `pl` and the UI.

### Retention

`retention` sets how long the instance keeps this pipeline's runs and binaries, overriding the
instance's defaults field by field (see [Runs & Operations](runs-and-operations.md#retention)):

```ts
export default pipeline({
  name: "my-app", description: "…", input: M.DeployRequest,
  retention: { keepLatestRuns: 50, minRunAgeDays: 30, buildGraceDays: 3 },
})
```

| Field | Meaning |
|---|---|
| `keepLatestRuns` | a run is never deleted while among the pipeline's newest N runs |
| `minRunAgeDays` | a run is never deleted while younger than this |
| `buildGraceDays` | an unused compiled binary is deleted this long after it was last written |

Each field is a non-negative integer; a field left out keeps the instance's value. The policy that
applies is the active version's. The window of builds a [rollback](rollback.md) can go back to is
the pipeline's retained runs. Changing it makes a new version like any other change to the
definition.

### Image pull credentials

`imagePull` maps registry hosts to credentials from the pipeline's secrets, for every step image
pulled from that host, fixed or `fromInput`, and for failure handlers:

```ts
const REGISTRY_TOKEN = secret("REGISTRY_TOKEN", "Pull token for ghcr.io");
export default pipeline({
  name: "my-app", description: "…", input: M.DeployRequest,
  imagePull: { "ghcr.io": { username: "my-bot", password: REGISTRY_TOKEN } },
})
```

The host is `host` or `host:port`, lower case. `password` is a secret; `username` is a string or a
secret. The secrets become pipeline secrets like a step's, set with `pl secret set`; the service
builds a pull Secret from them and the active version's `imagePull` and names it in every step pod.
Without `imagePull` the node's own registry configuration does the pull.

### Stages

Stages run in order; the steps of one stage run in parallel. A stage is a **barrier**: the next stage
starts only when every step of this one succeeded or was skipped. That is what gates a deploy on the
tests — `build` and `test` in one stage, `deploy` in the next.

A stage can be named: `.stage({ systemName: 'beta', displayName: 'Beta' }, deployBeta, smokeBeta)`
(the plain `.stage(a, b)` form stays). Every stage also gets an id when its version is reconciled,
fixed for that stage in that version. `systemName` (lowercase letters, digits and `-`, starting with
a letter) is the stage's name in commands; it is unique in the pipeline, except across the cases of
one `select`, since only one case runs (beta over helm and beta over SSH may both be `beta`).
`displayName` (1-100 characters) is the name for people. Name at least the stages you deploy from.
Stage names need SDK 2.0.0-beta.63 or later.

`pl` shows the names where it shows stages, as `Beta (beta)` (the displayName, then the
systemName): `pl run get` and `pl ci get` (`stage 3 · Beta (beta)`), `pl dev describe` and
`pl pipeline describe`, and `pl rollback`. The API has them as `systemName` / `displayName` on a
run's and a CI run's stages.

### Input matching and mappers

By default each step input is **matched by model** against what is available: the pipeline input
plus the outputs of earlier stages. Give a mapper as a `[step, mapper]` tuple when you need one:

- `.stage(a)`, `.stage(a, b)` — matched by model.
- `.stage([a, from => ({ … })])`, `.stage([a, mapA], [b, mapB])`, or tuples mixed with plain steps.
- `from` is keyed by step name, plus `input` for the pipeline input: `from.input.sha`,
  `from.build.image`, `from["deploy-beta"].url`.

A mapper is needed for plain-schema inputs (e.g. `gitHubSource`), when two earlier steps produce the
same model, or to fix constants. Mappers are recorded into the manifest as data, never run by the
service, so the body must be **an object literal of property accesses and literals** (module
constants, constant arrays and nested object literals are fine). Comparisons, `!`, `&&`, `||`, `??`,
ternaries, arithmetic, template strings, calls, spread and optional chaining are rejected.

### `when` blocks

```ts
.when({ deployTo: "prod" }, p => p.stage(deployProd))
.when({ deployTo: ["beta", "prod"] }, p => …)
```

A declarative match on **literal-like fields of the pipeline input** (enums, booleans, literals;
a value or an array of values). Conditions are data: the service matches them without running pipeline code.
Blocks nest.

- A step whose `when` doesn't match is **not part of the run**: it gets no attempt and no output, and
  shows as "not in run". A later step that requires that output is skipped, with a chained reason.
- An output produced inside a `when` is only *maybe* available afterwards. A later step must declare
  it `optional(Model)` (the handler sees `T | undefined`), or it is a compile error. `optional` still
  needs an earlier producer of the model.

### `select` blocks

```ts
.select(TARGET.prod, {
  ssh:       (p, prod) => p.stage(steps.helmDeployOverSsh({ name: "deploy-prod", target: prod, sshKey: SSH_PRIVATE_KEY, … })),
  inCluster: (p, prod) => p.stage(steps.helmDeployInCluster({ name: "deploy-prod", target: prod, … })),
})
```

A branch on **config**, where `when` is a branch on run input. The first argument references a
`z.discriminatedUnion` in a config entry; each case gets the pipeline and that reference **narrowed to
its variant** (typed as exactly that variant, so passing it to a step that wants another is a compile
error). Exactly one case runs, picked by the run's pinned config snapshot.

- **Exhaustive:** a missing case or one that isn't a value of the discriminator is a compile error.
- **Every case is in the manifest**, but each instance runs its **effective pipeline**: the version
  with each `select` resolved by its config. `pl run get` and the run view list only the selected
  case's steps; `pl pipeline manifest --effective` shows the effective pipeline, `pl pipeline manifest`
  every case.
- **The same step name may appear in several cases** (`deploy-prod` in both above), with the same output
  model: only one exists in any run, and history, blocks and addresses stay keyed on the name. A name
  may not repeat anywhere else.
- A step every case has is available afterwards like any other; a step only some cases have is
  *maybe* available, as after a `when`.
- A case's reference can only be used inside that case.
- The activation gate looks only at the selected cases: a step there that declares `clusterAccess`
  needs the instance's step ServiceAccount; a step in an unselected case needs nothing. Changing the
  discriminator in the config document re-runs the gate for the new branch. It is not a new pipeline
  version.
- `when` and `select` nest in each other.

### Triggers

**Push.** `.onPush(e => input)` maps a push of the bound branch to the pipeline input (the model's
`z.input` view, type-checked). The event is `{ ref, after, repository: { full_name } }` (the SDK's
`PushEvent`): the branch ref, the new head sha and the `owner/repo` name. A pipeline calls `onPush` at most once; without it, pushes are ignored.
Pushes come from the binding (webhook or deploy poll), see
[Binding & Reconcile](binding-and-reconcile.md#how-changes-are-noticed).

**Poll.** `.onPoll(config, value => input)` GETs a URL on an interval, extracts a value by dot-path,
and starts a run when it changes:

```ts
export const GITHUB_TOKEN = secret("GITHUB_TOKEN", "Read token for the commits API.");

.onPoll({ name: "upstream", url: "https://api.github.com/repos/o/r/commits/main",
          secrets: [GITHUB_TOKEN], headers: { Authorization: "Bearer $SECRET:GITHUB_TOKEN" },
          valuePath: "sha", intervalSeconds: 300 },
        value => ({ sha: value }))
```

- `name` defaults to `"poll"` and must be unique per pipeline.
- Header values may reference `$SECRET:NAME`; the name must be in the poll's own `secrets`
  (type-checked).
- The URL must answer with JSON (at most 1 MB) from a public address: the service runs the GET
  itself, so private, loopback, link-local and CGNAT addresses are refused, and redirects are not
  followed (a 3xx is a failed poll).
- The last value is persisted, so a change during a restart still triggers. A new trigger or a
  changed URL only records the first value.

**Webhook.** `.onWebhook(config, event => input | null)` starts a run from an HTTP delivery to
`<public base>/api/hooks/<pipeline id>/<name>`, authenticated by a declared secret:

```ts
export const RELEASE_HOOK = secret("RELEASE_HOOK", "HMAC key of the GitHub release webhook.");

.onWebhook({ name: "release", verify: githubSignature(RELEASE_HOOK) },
           ({ headers, body }) => headers["x-github-event"] === "release"
             ? { sha: (body as { release: { target_commitish: string } }).release.target_commitish }
             : null)
```

- `verify` is `hmacSha256({ secret, header, prefix? })`, `githubSignature(secret)` (HMAC in
  `X-Hub-Signature-256: sha256=…`) or `bearer(secret)` (`Authorization: Bearer …`). A bad signature
  is a 401; nothing is mapped.
- The event is `{ headers, body }`: header names lower-cased, without `authorization`, cookies and
  the signature header; the body as parsed JSON, or the raw text. Return `null` to ignore a delivery.
- The service answers `202` at once and maps in the background (a `map-trigger` Job), so senders with
  short timeouts (GitHub: 10 s) are fine. Runs started this way are automatic: they are de-duplicated
  like push and poll runs.
- At most 8 deliveries are mapped at once; beyond that the answer is `429` and the sender retries.
  A GitHub redelivery (same `X-GitHub-Delivery`) is accepted and ignored. A rotated secret is picked
  up within a minute.
- `name` is unique among the pipeline's triggers. Point the sender at the URL above and give it the
  secret's value (`pl secret set`). The path needs the instance's public ingress.

**Manual.** `pl trigger <pipeline> --field k=v` or the UI's trigger form (generated from the input
model). Input is validated before anything starts; invalid input is a 400, never a half-run.

Trigger mappers are code: each automatic event runs a short `map-trigger` Job on the compiled
binary, and the service re-validates the result.

### Failure handlers

```ts
export const notify = implement(
  step({ name: "notify", description: "Posts the failure to a webhook.", image: "alpine:3.22", input: { failure: FailureContext }, secrets: [WEBHOOK_URL] }),
  async ({ failure }, ctx) => { await ctx.http.expectOk(ctx.secrets.WEBHOOK_URL, { method: "POST" }); },
);
// …
  .onFailure(notify, { steps: [deployBeta] })   // omit `steps` for any step
```

When a run fails, the service runs each handler whose scope contains a failed step, once per
failure, in the handler's image with its declared secrets. It is best-effort and untracked: not an
attempt of the run, never retried, invisible in the API/UI (its log is kept in storage under
`runs/<p>/<run>/_failure/`). `FailureContext` carries `pipeline {id, name}`, `run {id, number,
address, versionStamp, trigger, url}`, `version {number, commit}`, `input`, `reason` and
`failedSteps[] {step, attempt, address, reason, logUrl}` (only steps in the handler's scope). Links
use the instance's `Links:BaseUrl`.

## Checks that reject a pipeline

Enforced by TypeScript, by describe (`pl dev describe`, the build Job) and again by the service at
reconcile (`pl dev validate`). A pipeline that fails any check never becomes a version.

| Check | Caught by |
|---|---|
| Input model or mapped ref not available at that stage (including same-stage siblings) | TS, reconcile |
| Two earlier producers of a model, no mapper (ambiguous) | TS, reconcile |
| A maybe-available (inside `when`) output used as a required input | TS, reconcile |
| `optional(M)` with no earlier producer of `M` | TS, reconcile |
| Plain-schema input without a mapper; mapper type mismatch or missing field | TS, reconcile |
| Mapper key the step doesn't declare | reconcile |
| Logic on refs (`===`, `+`, templates, calls; truthiness, `!`, `??`, `\|\|`, ternaries) | TS / describe source analysis |
| `when` on an unknown or non-literal field, or an invalid value | TS, reconcile |
| Undeclared secret; poll `$SECRET:` header not in the poll's `secrets` | TS, reconcile |
| Duplicate step name; reserved name | TS, describe, reconcile |
| Two schemas under one model name | describe |
| Config entry name not `^[a-z][a-zA-Z0-9]*$`; two schemas or descriptions under one entry name | describe, reconcile |
| A step uses a config entry the pipeline doesn't declare | TS, reconcile |
| A step receives a config entry with a `secretRef` but doesn't declare that secret (a library step only the secrets of the parts it references, in its `select` case); a `secretRef` to an undeclared secret | describe, reconcile |
| A matrix with no or more than 4 axes, an axis or value outside its pattern, a repeated value, an exclude naming an unknown axis or value, more than 64 cells or none, `maxParallel` below 1; a matrix failure handler; external inputs on a matrix step | reconcile |
| A matrix step read other than whole through a `cells` input; a `cells` input of a plain step, or of a matrix step inside a `when`; select cases disagreeing on whether a step is a matrix step | reconcile |
| An input key starting with `$` (reserved) | describe |
| A preflight on a step without an external input | TS, describe, reconcile |
| A staged step without an implementation | describe |
| A matrix exclude naming an unknown axis or value | TS, describe, reconcile |
| A matrix with 0 or more than 4 axes, a bad axis name or value, a repeated value, no cells or more than 64, an unknown failure strategy, `maxParallel` below 1; a matrix failure handler | describe, reconcile |
| A matrix step read other than whole through `cells(…)`, or `cells(…)` reading anything but a matrix step | TS, describe, reconcile |
| `fromInput(key)` naming an input that isn't a required `PushedImage`-shaped model (optional, `cells`, external, plain schema, a tarball for TS), or no input at all; `fromInput` on a failure handler | TS, describe, reconcile |
| An `imagePull` host that isn't `host` or `host:port` in lower case; a credential secret that isn't a pipeline secret | describe, reconcile |
| No `main` in `package.json`, or a `main` whose file is missing | build |
| Output nothing consumes | reconcile **warning** only (fine for gate steps like `test`) |

## What makes a new version

The service hashes the manifest, which carries one `codeHash` for the whole build (its code, embedded
scripts and dependencies, plus the Bun and SDK versions), so any change adds a version. Steps and
models also get their own versions (`deploy-beta.3`, `BuildArtifact.2`), bumped only when what they
declare changes. A code change alone bumps neither; `git diff` between two versions' commits shows it.

- a model: its JSON Schema;
- a step: image, input/output model versions, secrets, the schemas of its config entries, mappings,
  settings, its external inputs, whether it has a preflight, and its matrix (axes, excludes, failure
  strategy, `maxParallel`);
- stage placement and `when` wrapping are pipeline changes, not step changes.

Only commits that touch the binding path or one of its local package dependencies (`file:` /
`link:` entries in its `package.json`, e.g. `file:../sdk`) are built; other commits run on the
active version.
