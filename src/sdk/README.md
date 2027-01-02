# @olivervea/pipelines

The [Olve.Pipelines](https://github.com/OliverVea/Olve.Pipelines) v2 SDK. It has four parts:

- the **authoring API**: models, steps, handlers and the typed pipeline builder;
- the **step harness**: the runtime compiled into each pipeline's single executable (`describe`, `run`, `map-trigger`);
- the **build tool** (`olve-build`), which turns a pipeline directory into `step.tar.zst` and `manifest.json`;
- the **dev runner** (`olve-dev`), which runs the same harness path from source (used by `pl dev`).

Design: [`docs/design/pipelines-v2.md`](https://github.com/OliverVea/Olve.Pipelines/blob/main/docs/design/pipelines-v2.md).
The manifest format is in [`manifest.schema.json`](manifest.schema.json), generated from [`src/describe/manifest-schema.ts`](src/describe/manifest-schema.ts).

```
src/sdk/
  src/index.ts            authoring API (`@olivervea/pipelines`)
  src/core/               models, secrets, config, steps, implement()
  src/builder/            pipeline builder (types + runtime records), Ref<T>
  src/library/            library steps (gitHubSource, imageBuild, helmDeployOverSsh, helmDeployInCluster, composeDeploy, mirrorToRepo, staticSite), their exported helpers (httpHealthCheck, sshSession, checkSpa) and SDK models; public API only
  src/describe/           describe: manifest, checks, mapper recording + source analysis, manifest schema
  src/harness/            harness CLI modes, env contract, envelope, result upload (`@olivervea/pipelines/harness`)
  src/ctx/                the ctx handed to handlers
  src/testing/            testHandler (`@olivervea/pipelines/testing`)
  src/build/              olve-build
  src/dev/                olve-dev
  examples/self-deploy/   fixture pipeline (the self-deploy shape) used by the tests
  tests/compile-fail/     type errors that must happen (checked by scripts/check-compile-fail.ts)
  tests/compile-pass/     type-level assertions that must hold
  tests/runtime/          bun tests
```

## Install

The package is `@olivervea/pipelines` on npm; a pipeline directory's `package.json` depends on it by that name:

```json
{
  "type": "module",
  "dependencies": { "@olivervea/pipelines": "2.0.0-beta.3" },
  "devDependencies": { "@types/bun": "1.4.3", "typescript": "7.0.2" }
}
```

```sh
bun install                    # commit bun.lock: the build Job installs with --frozen-lockfile
bunx olve-dev describe .
bunx olve-build . --out .olve/out
```

- The package ships TypeScript sources (Bun runs them directly; `harness.sdkHash` hashes them), so the
  same version gives the same `sdkHash` and `codeHash` from npm or from `file:../src/sdk`.
- Inside this repo, `.pipelines/` and `.pipelines-test/` use `"@olivervea/pipelines": "file:../src/sdk"`.

### Releases

Versions are `2.0.0-beta.N` on the `beta` dist-tag (`publishConfig`), and nobody bumps them by hand: once
a run of `main` reaches prod, the self-deploy's `publish-sdk` step compares the packed SDK with the newest
`2.0.0-beta.N` on npm (ignoring the version field). The same content publishes nothing; other content is
published as the next free N. `version` in `package.json` is a floor: set above everything on npm, it is
published as it is. npm accepts publishes of this package only from the repo's `npm-publish` GitHub
workflow (`.github/workflows/npm-publish.yml`, npm trusted publishing): `publish-sdk` dispatches it,
and the workflow packs `main` itself and publishes only the content `publish-sdk` asked for.
Published versions: `npm view @olivervea/pipelines versions`.

## Authoring

A pipeline directory (the binding path, `.pipelines/` by default) is an ordinary Bun package. `main` in `package.json` is required and names the entry point, which default-exports the pipeline; every other name is yours. A step carries its implementation, `implement(step({ … }), fn)`, and is imported and staged like any value.

Describe evaluates the entry point and everything it imports, so top-level code must be deterministic: no env, time or network. Scripts are embedded with `import s from "./x.sh" with { type: "file" }`.

### Models, secrets, steps

```ts
import { model, z, fileRef, optional, external, secret, step, steps, Source } from "@olivervea/pipelines";

export const BuildArtifact = model("BuildArtifact", z.object({
  version: z.string(),
  image: fileRef(),            // a file in some step attempt's output
  chart: fileRef(),            // a directory (path ends with "/")
}));
export const SSH_PRIVATE_KEY = secret("SSH_PRIVATE_KEY", "SSH key for the host.");

export const deployBeta = step({
  name: "deploy-beta",                         // identity: lower-case kebab, ≤ 63 chars
  description: "Deploys to beta.",             // required (may be ""); shown in the UI, not versioned
  image: "alpine:3.24",                        // any image (the harness brings its own runtime), or fromInput(key)
  input: { artifact: BuildArtifact },          // model | optional(model) | cells(model) | plain zod schema | external(model, …)
  output: BetaDeployment,                      // a model, or omitted (no output)
  secrets: [SSH_PRIVATE_KEY],                  // only these are mounted; ctx.secrets is typed to them
  timeoutSeconds: 900,                         // optional
  retries: 1,                                  // optional: a failed attempt is retried (fresh pod) up to n times
});
```

Rules:

- `step()` is the contract. A pipeline stages `implement(step, fn)`; a staged step without an implementation is a describe error.
- Models are **nominal**: two models with the same shape are not interchangeable.
- There is **one schema per model name**. Two different schemas registered under the same name is a describe error.
- **Outputs are validated strictly**: unknown keys are rejected at any depth, not stripped.
- **Trigger mappers** produce `z.input`, so fields with defaults may be left out. **Handlers, mapper refs and `when`** see `z.output`.
- A **plain-schema input** has no model to match on, so the step needs a mapper.
- **`optional(M)`** means "maybe skipped": `M` must still have an earlier producer.
- **`image: fromInput(key)`** runs the step in the image its input `key` names, pulled as `repository:tag@digest` (e.g. an `imageBuild` with `push: true` earlier in the run). The input must be a required model input with `PushedImage`'s fields: `optional`, `cells`, external, plain-schema and `BuiltImage` (a tarball) inputs are type errors (`❌ fromInput needs a required PushedImage input`), and a key the step doesn't declare is one too. Describe checks the same by shape (a pipeline's own model with string `repository`, `tag` and `digest` counts) and refuses `fromInput` on a failure handler. The handler still gets the input.
- **`cells(M)`** reads every cell of a matrix step whose output is `M` (see "Matrix steps").
- **`external(M, { title, description?, from? })`** is answered from outside the run; `from` lists `callback()` (another system POSTs to the URL an earlier step gets from `ctx.inputUrl(step, input)`), `poll({ url, valuePath, intervalSeconds? })` and `person()` (the default). It needs no producer and no mapper entry; the step waits until it is answered, then the value (validated against `M`) is in its input like any other. Failure handlers can't have one. `link: { input, path?, label? }` is the link shown on the step while it waits: `input` is one of the same step's regular (non-external) inputs (typed to their names), `path` a dot path inside its value (`url` → `input.review.url`; none = the value itself is the URL), `label` defaults to `title`. A value that is not an absolute http(s) URL sets no link; the step waits all the same.
- **`implement(step, handler, { preflight: async (input, ctx) => … })`** runs before a step with an external input waits: it hands the work and `ctx.inputUrl(step, input)` to whatever answers, and its `ctx.link` links join the waiting links. It gets the step's regular inputs only, and the handler's `ctx` without `output` and `skip`. Throwing fails the attempt without waiting. Only a step with an external input takes one (a type error, and a describe problem otherwise).
- **`implement(step, handler, { rollback: async (input, rollback, ctx) => … })`** is the step's own rollback action: a rollback past the step runs it instead of rerunning the step with the target build's recorded input. It gets that input, `rollback.target` and `rollback.current` (`{ run, version, output }`; `current` undefined when the step never succeeded) and the handler's `ctx`; it returns the step's output, or nothing to record the target's output. Throwing fails the rollback at that step (the cut stays blocked). Any step may define one except a failure handler. `testHandler(step, input, { rollback })` runs it. See `docs/setup/rollback.md`.

### Config

Values that differ per deployment (hosts, namespaces, which identity provider) are **config**: typed entries the pipeline declares, whose values live on the instance (one YAML document per pipeline, edited with `pl config` or the dashboard), not in the repo.

```ts
import { config, secret, secretRef, step, z } from "@olivervea/pipelines";

export const DEX_CLIENT_SECRET = secret("DEX_CLIENT_SECRET", "Dex client secret.");
export const AUTH = config("auth", "How users authenticate.", z.discriminatedUnion("mode", [
  z.object({ mode: z.literal("none") }),
  z.object({ mode: z.literal("dex"), issuer: z.string().url(), clientSecret: secretRef(DEX_CLIENT_SECRET) }),
]));
export const TARGET = config("target", "Where the release is deployed.",
  z.object({ host: z.string(), namespace: z.string().default("olve-pipelines") }));

export const deploy = step({ name: "deploy", description: "Deploys the release.", image: "alpine:3.22",
  config: [AUTH, TARGET],              // ctx.config is typed to exactly these
  secrets: [DEX_CLIENT_SECRET] });     // a secretRef's secret must be declared too
```

```yaml
# the instance's config document for this pipeline
auth: { mode: dex, issuer: https://dex.example.com, clientSecret: { secret: DEX_CLIENT_SECRET } }
target: { host: deploy@box }
```

- `config(name, description, schema)` mirrors `secret(...)`. Names match `^[a-z][a-zA-Z0-9]*$` (they are YAML keys).
- An entry whose schema accepts `undefined` (`.optional()`, `.default(…)`) is optional; every other entry is required. Defaults are applied when config is read, never written into the document.
- Handlers see `ctx.config` with the output view (defaults applied); a discriminated union narrows as usual.
- `secretRef(S)` is a field whose value is `{ secret: "<S.name>" }`: it names a secret, never holds its value. The handler reads the value from `ctx.secrets`. A step that receives an entry containing a `secretRef` must declare that secret.
- Config is per **run**: the run pins a config snapshot at start; continues and step reruns reuse it. Secrets are per attempt.
- Library steps (and any step's `settings`) take **config references** in place of values: `host: TARGET.host`, `target: TARGET.beta`. A reference is a typed proxy (`ConfigRef<T>`, `T` = the field's output type; `Configurable<T> = T | ConfigRef<T>`), so a `number` field or an optional field can't go where a `string` is required. Fields named `kind`, `name`, `description` or `schema` (the entry's own properties) are reached through `$` (`TARGET.$.name`); `TARGET.$` and `TARGET` itself reference the whole entry. The step's `config` gets every entry referenced in its `settings` (`configEntries` in the manifest); the manifest records each reference as `{"$config": "<entry>.<path>"}` (field names must not contain `.`; literal keys starting with `$` are reserved); the handler resolves them with `resolveConfigRefs(value, ctx.config)` (defaults applied). `describe` and reconcile reject a reference to an entry the step doesn't receive or a field the entry doesn't have.
- `clusterAccess: true` on a step asks for the instance's step ServiceAccount token (`Kubernetes:StepServiceAccount`; manifest `clusterAccess: true`, omitted otherwise). Without the instance setting the pod gets no token, like every step. A CI step declaring it is a describe problem.

### Library steps

Library steps carry their own implementation and image; they take typed settings and use the SDK models `Source`, `BuiltImage`, `PushedImage`, `HelmRelease`, `Snapshot` and `MirroredCommit`. Each is a function returning `implement(step({ kind, settings, … }), handler)`, built on the public API only (a test enforces it), so a step package outside the SDK is written the same way (see [Reusable steps](#reusable-steps)). The set grows from real use: a step or an option exists because several pipelines use it; what one pipeline needs stays a custom step there.

| Step | Image | Input → output | Config |
|---|---|---|---|
| `steps.gitHubSource` | `alpine:3.22` (work happens in the harness) | `{ repo: "owner/name", sha }` (plain schemas: needs a mapper) → `Source` | `token?: Secret` (sent as `Authorization: Bearer` when set; unset = anonymous; becomes the step's secret), `apiUrl?` (default `https://api.github.com`) |
| `steps.imageBuild` | `ghcr.io/osscontainertools/kaniko:v1.29.3-debug` (the maintained kaniko fork), pinned by digest | `{ source: Source }` → `BuiltImage { repository, tag, digest, tar }`; with `push`: `PushedImage { repository, tag, digest, cached }` | `repository` (image name; tag = run version, `-attempt<n>` on reruns), `context?` (dir in the source tree with the `Dockerfile`; default the root), `push?` (push to `repository` instead of a tarball), `contentTag?` (with `push`: tag `src-<hash>` of the context and the build recipe; skip when the registry has it, with `cached: true`), `registryMap?` (kaniko `--registry-map`: registry → mirror prefix; default none), `cacheRepo?` (kaniko's layer cache repository; default `<repository>/cache` with `push`, none for a tarball; `false` = off), `stallTimeoutSeconds?` (default 300, 0 = off), `retries?` (default 2), `registryAuth?` (`{ username, password: Secret }`: log in to the `repository` registry; or a config reference to `{ username, password: { secret: NAME } }`, with `NAME` in `secrets`), `insecureRegistry?` (that registry is plain HTTP), `secrets?` (declared secrets a config `registryAuth` may name), `enabled?` (`false` skips the step), `buildArgs?` (kaniko `--build-arg`s, literal or a config reference; with `contentTag` part of the hash), `versionArg?` (a build arg set to the run's version; not with `contentTag`) |
| `steps.helmDeployOverSsh` | `alpine:3.22` (+ `apk add openssh-client` at run time) | `{ source: Source, <key>: BuiltImage }` per `images` (`PushedImage` with `fromRegistry`) → `HelmRelease { release, namespace, image? }` (`image`: the first image; absent without images) | `host` (`user@host`), `hostKey` (the host's public key as `ssh-keyscan` prints it, or `false` to skip verifying the host), `sshKey: Secret`, `release`, `namespace`, `chart` (dir in the source), `values?` (chart-relative `-f`), `set?`, `images?` (input key → values prefix; default `{ image: "image" }`; `{}` = the chart alone), `fromRegistry?`, `imageRefs?` (`PushedImage` input key → values prefix: set as `<prefix>.repository`/`.tag`/`.digest`, not pulled; works next to tarball `images`), `deployments?` (default `[release]`, none without images), `rolloutTimeoutSeconds?` (default 120), `dependencies?` (pull `Chart.yaml`'s dependencies on the host), `helmWait?` / `atomic?` (`helm --wait` / `--atomic`), `healthUrl?` (URL or `{ url, attempts?, delaySeconds? }`) |
| `steps.helmDeployInCluster` (and the `target` form of `helmDeployOverSsh`) | `alpine/helm:4.3.2` (ssh: `alpine:3.22`) | `{ source: Source, <key>: PushedImage }` per `images`, `<key>: optional(PushedImage)` per `imageRefs` → `HelmRelease` (`image`: `repository:tag@digest` of the first image) | `target` (a `select` case's reference to a `helmTarget()` variant: `{ kind: "inCluster", namespace, release, values, set, url? }` for helmDeployInCluster, the same plus `host` and `hostKey` with `kind: "ssh"` for helmDeployOverSsh; `url` is where step pods reach the release, default its in-cluster Service URL, and is passed on in `HelmRelease.url`), `sshKey: Secret` (ssh only), `chart`, `inlineValues?` (objects written as values files after the target's; a resolved `secretRef`, `{ secret: NAME }`, becomes that secret's value, and the file holding it is deleted after the upgrade), `secrets?` (the secrets those `secretRef`s name; the step declares them), `images?`, `imageRefs?`, `deployments?` (ssh), `rolloutTimeoutSeconds?` (default 120), `atomic?` (roll back a failed upgrade: helm waits up to `rolloutTimeoutSeconds`, then restores the previous revision; `--rollback-on-failure` in-cluster, `--atomic` over SSH, which helm 3 and 4 accept; a failed first install is uninstalled), `healthPath?`; helmDeployInCluster declares `clusterAccess` |
| `steps.composeDeploy` | `alpine:3.22` (work happens in the harness) | `{ image: PushedImage }` → `HelmRelease { release: <service>, namespace: "compose", image: <repository>@<digest> }` | `target` (a `select` case's reference to the compose variant of `deployTarget()`: `{ kind: "compose", deployerUrl, service, token: { secret }, healthUrl? }`), `token: Secret` (must be the secret the target names; the step's only secret), `timeoutSeconds?` |
| `steps.mirrorToRepo` | `debian:trixie-slim` (+ `apt-get install ca-certificates curl git openssh-client` at run time) | `{ snapshot: Snapshot { tree, message } }`, plus `source: Source` with `rules` → `MirroredCommit { repository, commit }` | `repository` (`owner/name`), `deployKey: Secret`, `author: { name, email }`, `hostKey?` (default GitHub's ed25519 key), `base?` (a branch of `repository` whose files go under the snapshot's; not `main`), `rules?` (gitleaks TOML path in the source tree), `canaries?` (rule id → sample line; needs `rules`) |
| `steps.staticSite` | kaniko (`image`), `alpine/helm:4.3.2` (deploys, previews), `node:24-trixie-slim` (`pages`) | `site.image`: `{ site: Site { root } }` → `PushedImage`; `site.deploy(…)`: `{ image: PushedImage }` → `HelmRelease`; `site.preview(…)`: `{ deploy, remove }` reading `CiInput` | `name`, `repository?` (needed by `image`), `wasm?`, `spa?`, `dir?`, `registryMap?`, `registryAuth?`; deploy: `target`, `sshKey?`, `ingress?`; preview: `kubeconfig`, `namespace`, `domain`, `tlsSecret?`, `className?`, `annotations?`, `release?`; pages: `accountId`, `project`, `apiToken`, `link?`, `branch?` (`{ site: Site }` → `PagesDeployment`) |

- `gitHubSource` downloads `<apiUrl>/repos/<repo>/tarball/<sha>` (retrying 5xx), strips the top-level directory and outputs it as `tree`.
- `imageBuild` copies the tree to `/kaniko/build-context` (kaniko wipes other directories between multi-stage builds), builds `--context=/kaniko/build-context[/<context>] --dockerfile=<that>/Dockerfile` with `--no-push --tar-path --digest-file`, and outputs the tarball. A missing context or Dockerfile fails the step before kaniko starts. `repository` in the output is fully qualified the way a runtime names a loaded image (`x` → `docker.io/library/x`). A **stall watchdog** kills kaniko when it prints nothing for `stallTimeoutSeconds` (a base-image pull can stall on an idle connection at "Unpacking rootfs", and kaniko has no read timeout), failing the attempt; `retries` then starts a fresh attempt. The retry is deliberately a new pod, never a second kaniko in the same container: kaniko unpacks the base image over the container root and does not clean up when killed.
- **Caches never block a build.** `registryMap` maps registries to pull-through caches (e.g. `{ "mcr.microsoft.com": "mcr-cache.example.com" }`; kaniko under gVisor can stall pulling from mcr.microsoft.com directly, a nearby cache doesn't). There is none by default. Before kaniko starts, every mirror host gets a 5 s `GET https://<host>/v2/` (200 or 401 = up); one that doesn't answer is dropped with a log line (`<cache> unreachable; pulling from <registry> directly`). After that, kaniko itself copes: it falls back to the original registry when a mirror can't serve an image's manifest (`RetrieveRemoteImage`; `--skip-default-registry-fallback` is never set). A cache that dies mid-download (after the manifest came from it) fails or stalls the attempt; `retries` starts a fresh one, which probes again. The layer cache (`cacheRepo`) is probed the same way and left out when its registry doesn't answer (`<host> unreachable; building without the layer cache`); kaniko treats a cache lookup error as a miss and a failed cache push as a warning.
- **Registry mode** (`push: true`, for images too big for the step's ~1 GiB scratch space and Garage): kaniko runs without `--no-push`/`--tar-path`, pushes to `repository` (it must start with a registry host; anonymous unless `registryAuth`) and the output is a `PushedImage` with the digest from `--digest-file`. With `contentTag`, the tag is `src-` + the first 12 hex of the sha256 of the context directory's deterministic tar (the bytes `ctx.output.dir` would write), computed from the fetched tree; a `HEAD https://<host>/v2/<path>/manifests/<tag>` (answering a Basic or Bearer challenge: anonymous token, or the `registryAuth` login; an anonymous lookup that is denied counts as "not there") that answers a `Docker-Content-Digest` skips kaniko and outputs that digest. With `registryAuth`, the step declares the password secret and writes `$DOCKER_CONFIG/config.json` (`/kaniko/.docker` in the kaniko image) for that registry before kaniko runs, so pushes and base-image pulls from it are logged in. `insecureRegistry` makes the lookups plain HTTP and adds kaniko `--insecure --insecure-registry=<host>`.
- `helmDeployOverSsh` gets each image into the host's **k3s** containerd: a `BuiltImage` tar is streamed in (`nerdctl --address /run/k3s/containerd/containerd.sock --namespace k8s.io load`), a `PushedImage` (`fromRegistry`) is pulled there (`… pull -q`, so the rollout doesn't wait on the pull). It copies the chart to `/tmp/<release>-helm-<namespace>`, runs `helm upgrade --install` from inside it (values, then `set`, then per image `<prefix>.repository`/`.tag`/`.pullPolicy` — `Never` for tarballs, `IfNotPresent` for registry images — which always win), waits for `kubectl rollout status` of each of `deployments` in order (`deploy/<name>` for a bare name), and with `healthUrl` polls it (5 × 5 s unless given) from the harness. `images: {}` deploys the chart alone: the step's only input is `source`, no image is imported and no image flag set, and nothing is waited on unless `deployments` names it. `dependencies: true` runs `helm pull <name> --repo <repository> --version <version>` (or the `oci://` reference) into the copied chart's `charts/` for each dependency in `Chart.yaml`; `helmWait` / `atomic` add `--wait` / `--atomic` with `--timeout=<rolloutTimeoutSeconds>s` and make `deployments` default to none. Several images (one chart, two Deployments):

  ```ts
  steps.helmDeployOverSsh({ name: "deploy-beta", description: "", host: "deploy@host.example.com", hostKey: HOST_KEY, sshKey: SSH_PRIVATE_KEY,
    release: "olve-slimerepublics", namespace: "apps-beta", chart: "helm",
    images: { server: "image", web: "web.image" }, deployments: ["olve-slimerepublics-server", "olve-slimerepublics-web"] });
  ```

- **Deploy targets.** `helmTarget(defaults?, extend?)` is the `inCluster | ssh` union. `deployTarget({ namespace?, release?, extend?, composeToken, optional? })` adds `compose` (`{ deployerUrl, service, token: secretRef(composeToken), healthUrl?, …extend }`) and, with `optional: true`, `none` (`{ kind: "none" }`, no other fields; its `select` case usually has no steps). A library step that references a target narrowed to one case needs only that case's secrets: the helm steps don't declare the compose `token`.
- `composeDeploy` resolves its target, checks `kind` is `compose` and that `token.secret` is the declared secret, then `POST <deployerUrl>/v1/deploy` `{ service, image: "<repository>@<digest>" }` with `Authorization: Bearer <token>`. Each line of the answer's `log` is logged as `deployer: …`; anything but HTTP 2xx with `status: "deployed"` fails the step with the deployer's status and message. With `healthUrl` it then runs `httpHealthCheck` (12 × 5 s). The deployer itself (`compose/deployer`) and its API: [docs/setup/compose-deploy.md](../docs/setup/compose-deploy.md).
- `mirrorToRepo` refuses a snapshot with a top-level `.git` or `.gitleaksignore`, installs the tools with apt, downloads gitleaks 8.30.1 and checks its sha256 (`sha256sum -c`), then scans with `gitleaks dir --config <rules> --no-banner --redact --ignore-gitleaks-allow --gitleaks-ignore-path <a path holding nothing> --exit-code 0 --report-format json` (no inline `gitleaks:allow` or `.gitleaksignore` can silence a finding) and decides from the report (a gitleaks error still exits non-zero). Without `rules`, `--config` is a file holding `[extend] useDefault = true`, so a `.gitleaks.toml` in the snapshot is never read. With `base`, the deploy key goes to `<tmpDir>/ssh/id` (0600) and `hostKey` to a `known_hosts` beside it first; in the work directory `git init`, `git ls-remote --exit-code git@github.com:<repository>.git refs/heads/<base>` (exit 2 fails with `branch '<base>' not found in <repository>`), `git fetch --depth 1` of that ref and `git checkout FETCH_HEAD`, then its `.git` is removed and a top-level `.gitleaksignore` fails with `branch '<base>' has a .gitleaksignore: remove it`; a path that is a file in both trees fails with `the snapshot and branch '<base>' both have: <paths, sorted, at most 10 then …>: keep each file in one of them`. With `canaries`, each sample is written to a temp directory and scanned first; every listed rule id must be in that report. The snapshot is then copied to the work directory (over the base files) and scanned; findings fail the step with `gitleaks found <n> secret(s) in the snapshot; nothing was pushed:` (`in the snapshot and branch '<base>'` with `base`) and one `<rule id> in <file>:<line>` per finding. Only then: the deploy key and `known_hosts` are written (unless `base` wrote them), and `git init -b main`, `git add -A`, `git commit -F <message file>` (author from the settings), `git push --force git@github.com:<repository>.git main` with `GIT_SSH_COMMAND` = `ssh -i <key> -o IdentitiesOnly=yes -o StrictHostKeyChecking=yes … -o HostKeyAlias=olve-ssh-host`. Output: the repository and `git rev-parse HEAD`; the step links `https://github.com/<repository>`.
- `staticSite` writes its Dockerfile (Caddy pinned by digest, copied onto `scratch`, user 65532, port 8080), a Caddyfile generated from `wasm` and `spa`, and the `wwwroot` into a build context and builds it like `imageBuild` with `push`; `index.html` must exist in the site root. Deploys write the bundled chart (Deployment, Service, NetworkPolicy, and an Ingress when `ingress.host` is set) to a temp directory and install it like `helmDeployInCluster` or `helmDeployOverSsh`, pinned by digest; a target's `values` files are refused. A preview installs `<release>-<pull>` in `namespace` with the kubeconfig in a 0600 file passed as `KUBECONFIG` (never on argv), serves `pr-<pull>.<domain>` (https with `tlsSecret`) and links it; `remove` uninstalls the same release. `pages` copies the site without the `.br`/`.gz` copies of files it holds, writes `_headers` (the Caddyfile's headers) and, unless `spa`, a `404.html`, reads the Cloudflare project with the API token (creating it with production branch `main` on a 404), runs `npx wrangler@<pinned> pages deploy <dir> --project-name <project> --branch main` with the token and account id in the environment, checks `https://<project subdomain>` answers 2xx and links `link` or that URL; a site with its own `_headers` is refused.

**Helpers.** General functions the library steps are built on, exported for custom handlers:

| Helper | What it does |
|---|---|
| `httpHealthCheck(ctx, url, { attempts?, delaySeconds?, headers? })` | GETs `url` until it returns 2xx (redirects followed), retrying network errors and non-2xx statuses; defaults 5 attempts, 5 s apart. Throws the last error when the attempts run out. Runs in the harness, so the image needs no curl. `helmDeployOverSsh`'s `healthUrl` uses it. |
| `serviceUrl(release)` | `http://<release>.<namespace>.svc.cluster.local` for a `HelmRelease` (charts that name the Service after the release). |
| `checkSpa(ctx, url)` | `GET <url>/` must reference an `/assets/*.js` bundle (Vite's layout) and the bundle must be served as JavaScript; returns `{ html, bundle }` for app-specific checks. |
| `sshSession(ctx, { host, key, hostKey })` | Installs openssh-client when the image has no ssh (apk or apt-get), writes the key to `<tmpDir>/ssh/id` (trailing newline, mode 600) and the host key to `<tmpDir>/ssh/known_hosts`, and returns `{ run(remote, { tty? }), text(remote), copy(local, remote), shell(remote) }`; `shell` is the quoted ssh command for pipes (`ctx.sh(`printf '%s' "$V" \| ${s.shell("kubectl apply -f -")}`)`). `helmDeployOverSsh` uses it. `hostKey` is one or more public keys as `ssh-keyscan` prints them (a leading host name column, `# ` comments and blank lines are ignored); ssh accepts only a host presenting one of them (`StrictHostKeyChecking=yes`, looked up under a fixed `HostKeyAlias`, so `host` may be a name or an IP). An empty or malformed `hostKey` throws before connecting; `false` connects without verifying the host. |

```ts
import { httpHealthCheck, implement, step } from "@olivervea/pipelines";
export const smoke = implement(step({ name: "smoke", description: "", image: "alpine:3.22" }), async (_, ctx) => { await httpHealthCheck(ctx, "http://app.ns.svc.cluster.local/api/health", { attempts: 10 }); });
```

### Reusable steps

A step several pipelines use is a function returning `implement(step(…), handler)`, staged directly. The library steps are written this way, so a module in a repo or a package of its own works the same.

```ts
import { implement, resolveConfigRefs, serviceUrl, step, HelmRelease, type Configurable, type LiteralName } from "@olivervea/pipelines";

export function smokeTest<const N extends string>(def: { name: LiteralName<N>; description: string; path: Configurable<string> }) {
  return implement(
    step({ name: def.name, description: def.description, kind: "smokeTest", image: "alpine:3.22", input: { release: HelmRelease }, settings: { path: def.path } }),
    async ({ release }, ctx) => void (await ctx.http.expectOk(`${release.url ?? serviceUrl(release)}${resolveConfigRefs(def.path, ctx.config)}`)),
  );
}
```

- **`kind`**: a label, `custom` unless the step names one. Prefix a package's kinds (`acme/smokeTest`).
- **`settings`**: what the step was set up with, recorded as the step's manifest `config` (so part of its version). JSON values and config references; the step receives every entry its settings reference.
- `implement` refuses a step that already carries an implementation.

### Matrix steps

```ts
import { cascadeFailure, cells, implement, step } from "@olivervea/pipelines";

export const buildCli = implement(step({
  name: "build-cli", description: "", image: "oven/bun:1.4.3-slim",
  input: { source: Source }, output: BuiltBinary,
  matrix: {
    axes: { os: ["linux", "windows", "macos"], arch: ["x64", "arm64"] },   // key order is the axis order
    exclude: [{ os: "windows", arch: "arm64" }],                          // names one or more axes
    failure: cascadeFailure(),                                            // default keepRunning()
    maxParallel: 2,                                                       // optional
  },
}), async ({ source }, ctx) => {
  const { os, arch } = ctx.cell;          // { os: "linux" | "windows" | "macos"; arch: "x64" | "arm64" }
  // …
});

export const publish = implement(step({
  name: "publish", description: "", image: "alpine", input: { binaries: cells(BuiltBinary) },
}), async ({ binaries }) => { for (const { cell, output } of binaries) { /* … */ } });
```

- **Cells.** The step runs once per cell: the cross product of the axes (first axis outermost) minus the excludes. 1 to 4 axes, 1 to 64 cells. An axis name matches `^[a-z][a-zA-Z0-9]{0,30}$`, a value `^[A-Za-z0-9][A-Za-z0-9._-]{0,62}$`, values unique per axis. Exclude keys and values are type-checked against the axes.
- **`ctx.cell`** is the cell, typed from the axes' literals. It exists only on a matrix step's ctx.
- **A cell's name** is `build-cli[os=linux,arch=x64]`: `ctx.run.step` and the `step` of the cell's file references hold it.
- **Failure.** `keepRunning()` lets every cell run to the end; `cascadeFailure()` cancels the cells still running or waiting once a cell has failed its last allowed attempt.
- **Reading a matrix step.** A later step reads it only through `cells(M)`, matched by model like other inputs or wired whole with a mapper (`[publish, from => ({ binaries: from["build-cli"] })]`; a field of a matrix step is a type error). The value is `{ cell, output }[]` in cell order, one entry per cell with an output; `cell` is `Readonly<Record<string, string>>`. A matrix step can't be read as one output, and a matrix step inside a `when` can't be read by `cells` (it may be skipped).
- **Failure handlers** can't be matrix steps.

### Handlers

```ts
import { implement, step } from "@olivervea/pipelines";
import deployScript from "./scripts/deploy.sh" with { type: "file" };

export const deployBeta = implement(step({ name: "deploy-beta", /* … */ }), async ({ artifact }, ctx) => {
  await ctx.sh(deployScript, { env: { IMAGE_TAR: await ctx.files.fetch(artifact.image), CHART_DIR: await ctx.files.fetch(artifact.chart) } });
  await ctx.retry({ attempts: 5, delaySeconds: 5 }, () => ctx.http.expectOk("https://pipelines-beta.example.com/api/health"));
  ctx.link("https://pipelines-beta.example.com", "beta");                       // shown on the step card and in pl run get
  return { release: "olve-pipelines", version: artifact.version, url: "https://pipelines-beta.example.com" };   // or ctx.skip("reason")
});
```

| `ctx.` | |
|---|---|
| `sh(cmd \| script, { env, cwd, args })`, `sh.text(…)` | Runs a command string, or an embedded script, through the image's shell. The script is copied to `$OLVE_DIR/tmp/scripts/` first. The shell is the first of `/bin/sh`, `/busybox/sh`, `/bin/bash` that exists; a shell-less image gets a clear `ShellNotFoundError`. A script's shebang is honoured when its interpreter exists. A string counts as an embedded script when it is a `/$bunfs/…` path, or an absolute path to an existing `*.sh` or `*.bash` file. Pass `{ script }` to force script mode. `args` are the script's arguments, or `$1`, `$2`… of a command string. A non-zero exit throws a `CommandError` that carries `exitCode`. |
| `exec([argv…], { env, cwd, idleTimeoutSeconds })` | Runs a binary directly, with no shell (works on distroless). `idleTimeoutSeconds` (also on `sh`) is an inactivity watchdog: no stdout/stderr output for that long → SIGTERM, SIGKILL 10 s later, and a `CommandStalledError`. Once a command exits, its output is read for at most 5 s more, so a leftover background child holding the pipes doesn't hang the step. |
| `readText(path)`, `readJson(path)` | Paths are relative to the cwd. |
| `files.fetch(ref)` | Downloads a file reference and verifies its sha256. Directory refs are extracted. Returns a local path. |
| `output.write(name, content)`, `output.file(path, { name })`, `output.dir(path, { name })` | Adds a file to the step's output and returns its `FileRef`. A directory becomes a deterministic tar. |
| `http.fetch`, `http.getJson(url, { headers })`, `http.expectOk(url, { method, headers })` | Bound to `ctx.signal`. A non-2xx status throws a readable error, with the URL redacted after `?`. |
| `retry({ attempts, delaySeconds, backoff? }, fn)` | Retries `fn`. Can be cancelled. |
| `secrets.NAME` | Typed to the step's declared secrets. Read from the env var `NAME`. Throws if the variable is missing. |
| `config.<entry>` | Typed to the step's declared config entries (output view, defaults applied). From input.json's `$config`. An optional entry that is not set is `undefined`. |
| `log(message, fields?)` | Writes a `message k=v …` line to stderr. |
| `signal` | Aborted on SIGTERM/SIGINT. Running commands are sent SIGTERM. |
| `run` | `{ pipeline, id, number, attempt, step, version }` (from the env, see below). For a matrix step `step` is the cell's name. |
| `cell` | Matrix steps only: the cell being run, in axis order (from `OLVE_CELL`). |
| `tmpDir` | A writable scratch directory (`$OLVE_DIR/tmp`). Kaniko has no `/tmp`. |
| `skip(reason)` | Produce no output (prefer `when`). |

### Pipeline

```ts
export default pipeline({ name: "Olve.Pipelines", description: "…", input: M.DeployRequest })
  .onPush(e => ({ repo: e.repository.full_name, sha: e.after, deployTo: e.ref === "refs/heads/main" ? "prod" : "beta" }))
  .onPoll({ url: "https://api.github.com/repos/o/r/commits/main", secrets: [GITHUB_TOKEN],
            headers: { Authorization: "$SECRET:GITHUB_TOKEN" }, valuePath: "sha", intervalSeconds: 300 },
          value => ({ sha: value }))
  .stage([checkout, from => ({ repo: from.input.repo, sha: from.input.sha })])   // [step, mapper] tuple
  .stage(build, test)                                                           // inputs matched by model
  .stage(deployBeta)
  .when({ deployTo: "prod" }, p => p.stage(deployProd).when({ publishCli: true }, p => p.stage(publishCli)))
  .stage(summary)                                                               // optional(ProdDeployment) etc.
  .onFailure(aoeTriage, { steps: [deployProd] });
```

- **Stage forms.** `.stage(a)`, `.stage(a, b)`, `.stage([a, from => ({…})])` and `.stage([a, mapA], [b, mapB])` are accepted, and tuples can be mixed with plain steps. The old `.stage(step, mapper)` form is a type error and a describe error.
- **The `from` argument.** It is keyed by step name, plus `input` for the pipeline input. It holds `Ref<T>` values, so only property access and literals compile. Use `from["deploy-beta"].url` for names that contain hyphens.
- **Describe checks the mapper twice.** It records the mapper with proxies, and it statically analyses the mapper's source. The source must be an object literal of member chains, literals, constant arrays and nested object literals. Ternaries, `&&`, `||`, `??`, `!`, comparisons, arithmetic, template strings, calls, spread and optional chaining are all rejected. Free identifiers such as module constants are allowed; they are recorded as `{const}`.
- **Triggers.** A pipeline may call `onPush` at most once. Each `onPoll` and `onWebhook` needs a distinct `name` (`onPoll` defaults to `"poll"`). `onWebhook({ name, verify }, ({ headers, body }) => input | null)` maps a delivery to `/api/hooks/<pipeline id>/<name>`; `verify` is `hmacSha256({ secret, header, prefix? })`, `githubSignature(secret)` or `bearer(secret)`, and `null` ignores the delivery.
- **`select` (branch on config).** `.select(TARGET.prod, { ssh: (p, prod) => p.stage(…), inCluster: (p, prod) => p.stage(…) })`: the first argument references a `z.discriminatedUnion` in a config entry (`DiscriminatorOf<U>` is its one literal field; a union with no or several literal fields is a type error). Cases are exhaustive and checked at compile time; each gets the reference narrowed to its variant (`ConfigNode<VariantOf<U, D, V>>`), recorded as `{"$config": "target.prod", "$case": "target.prod.kind=ssh"}` and usable only inside that case. The manifest records `{select, discriminator, cases}`; the service resolves it per run from the pinned config snapshot (`when` is per run input). The same step name may appear in several cases (same output model; not two different custom steps, since handlers pair by name); a step every case has is definitely available afterwards, one only some have is maybe-available. The harness picks the variant of a same-named step from `OLVE_CASES` (a JSON array of the case conditions the step sits in, set by the service).
- **Retention.** `pipeline({ …, retention: { keepLatestRuns?, minRunAgeDays?, buildGraceDays? } })` overrides the instance's retention thresholds for this pipeline's runs and binaries, field by field (non-negative integers; unset = the instance's value). Recorded on the manifest root as `retention`; the service applies the active version's.
- **Image pull credentials.** `pipeline({ …, imagePull: { "ghcr.io": { username: "bot", password: TOKEN } } })` maps registry hosts (`host` or `host:port`, lower case) to a username (a string or a `Secret`) and a password `Secret`. The secrets become pipeline secrets; the service builds a pull Secret from them and names it in every step pod, for fixed and `fromInput` images alike.
- **Failure handlers.** `.onFailure(handler, { steps? })` takes a step whose inputs are all `FailureContext`. When a run fails, the service runs each handler whose scope (default: any step) contains a failed step, once per failure: `run <handler>` in the handler's image with its declared secrets, from the run's pinned binary. It is untracked and best-effort — not an attempt of the run, never retried, and its own failure triggers nothing; its log is kept at `runs/<p>/<run>/_failure/<handler>/<id>/log`. `FailureContext` carries `pipeline {id, name}`, `run {id, number, address, versionStamp, trigger, url}`, `version {number, commit}`, the run's `input`, a one-line `reason`, and `failedSteps[]` (`step, attempt, address, reason, logUrl`) — only the steps in the handler's scope, never empty.

### CI

A pipeline's CI checks pull requests into the binding's branch, apart from its runs. Declare it with `checks()`, usually in a file of its own, and export it as `ci` from the package's entry point:

```ts
// ci.ts
export const ci = checks({ description: "…", secrets: [GITHUB_TOKEN] })
  .stage([checkout, from => ({ repo: from.input.repo, sha: from.input.sha })])
  .stage(build, test);

// the entry point (package.json `main`)
export { ci } from "./ci";
export default pipeline({ … });
```

- **Input.** `checks()` has no name, input model or triggers. Its input is `CiInput` `{ repo, sha, kind, pull }`: the repository, the commit tested, the run's kind (`pull`, `queue` or `close`) and the pull request (0 for a queue run). `.stage` and `.when` work as on a pipeline; `.when` matches `CiInput` fields.
- **Secrets.** `secrets` lists the pipeline secrets CI steps may declare; a CI step declaring any other is a describe problem, and so is a listed secret no step declares.
- **Shared steps.** A step in both the pipeline and CI is one step: it must declare the same things (its mappings aside) and carry the same implementation, so stage the same value in both. CI steps can't have external inputs.
- **Reuse.** A CI step that already succeeded on the same tree with the same `codeHash` isn't run again; the service reuses its output and files. So in CI no step output may depend on which commit with that tree it ran on: `gitHubSource`'s `sha` and `ctx.run.version` are those of the run that ran it. A step declaring `reuse: false` always runs; a reused step may not read `input.pull` or the output of one (reconcile refuses it).
- **Previews.** Steps that deploy a pull request's preview declare `reuse: false` and sit under `.when({ kind: "pull" }, …)`; `.onClose(...)` declares the one stage a close run runs once the pull request closes or merges, with the definition of the run that deployed the preview. It sees only `CiInput` and its steps are never reused:

  ```ts
  export const ci = checks({ secrets: [PREVIEW_KUBECONFIG] })
    .stage([source, (from) => ({ repo: from.input.repo, sha: from.input.sha })])
    .stage(imageBuild, test)
    .when({ kind: "pull" }, (c) => c.stage([deployPreview, (from) => ({ image: from.imageBuild, pull: from.input.pull })]))
    .onClose([removePreview, (from) => ({ pull: from.input.pull })]);
  ```

### Testing handlers

```ts
import { testHandler, testFileRef } from "@olivervea/pipelines/testing";
import { deployBeta } from "../steps/deploy-beta";

const r = await testHandler(deployBeta, { artifact }, { secrets: { SSH_PRIVATE_KEY: "k" }, config: { target: { host: "h" } }, ctx: { http: fakeHttp }, run: { number: 412 } });
expect(r).toMatchObject({ status: "succeeded", output: { release: "olve-pipelines" } });   // r.filesDir, r.logs, r.exitCode
```

A matrix step takes the cell to run: `testHandler(buildCli, { source }, { cell: { os: "linux", arch: "x64" } })`; without one it fails with `kind: "input"` and exit code 65, like a pod without `OLVE_CELL`.

`testHandler` uses the same validation path as a real run. Invalid input gives `status: "failed"` with `kind: "input"`; an invalid return value gives `kind: "output"`. Any part of `ctx` can be replaced; whatever you don't replace is the real implementation. `testHandler` takes any implementation: a custom step, a library step or a reusable step.

## Harness contract (service ⇄ step binary)

This section is everything the C# side needs in order to run the binary.

### Invocation

```
/olve/lib/ld-linux-x86-64.so.2 --library-path /olve/lib /olve/step <mode> [arg]
```

| Mode | Reads | Writes | Notes |
|---|---|---|---|
| `describe [--sentinels]` | the binary itself | stdout: the manifest (canonical JSON) | With `--sentinels`, stdout gets the manifest between `---OLVE-MANIFEST-BEGIN---` and `---OLVE-MANIFEST-END---`. Needs no env and no files. |
| `run <step>` | `$OLVE_DIR/input.json` | `$OLVE_DIR/work/output.json`, `$OLVE_DIR/work/files/…` | Steps in stages, failure-handler steps and CI's steps. A matrix step's cell runs as `run <step>` (the step's own name) with `OLVE_CELL`. |
| `preflight <step>` | `$OLVE_DIR/input.json` | `$OLVE_DIR/work/output.json` | A step's preflight (manifest `preflight: true`). Validates only the step's regular inputs (external values already in the input are ignored) and writes `{"status":"succeeded","output":null}` with the preflight's `links`, or a failed envelope whose message names the preflight. Keeps no files; the service sets no `OLVE_RESULT_URL` and reads the envelope from the log. |
| `rollback <step>` | `$OLVE_DIR/input.json` | `$OLVE_DIR/work/output.json` | A step's own rollback action (manifest `rollback: true`), in a rollback run. The input is the target build's recorded input plus `$rollback`: `{"target": {"run", "version", "output"}, "current": {…} \| null}` (an output is null when the step had none). Validates the input without `$rollback`, runs the action and validates what it returns as the step's output; nothing returned = `target.output`. A missing `$rollback` is an input error (65); a step without an action exits 78. Uploads its result like `run`. |
| `map-trigger <trigger>` | `$OLVE_DIR/input.json` (the event) | `$OLVE_DIR/work/output.json` | `<trigger>` is the trigger's `name` from the manifest. |

`run`, `preflight`, `rollback` and `map-trigger` also print the envelope on stdout, as one compact JSON line between `---OLVE-RESULT-BEGIN---` and `---OLVE-RESULT-END---`. The block always comes last. Use it as a fallback channel from the pod log. User output and stderr logs also go to the pod log, so never parse anything outside the sentinels.

### Files (`$OLVE_DIR`, default `/olve`)

| Path | Who | What |
|---|---|---|
| `input.json` | service (via olve-init) | **run**: a JSON object with exactly the step's input keys, built from the manifest's `input` mappings. Leave out a key whose ref root step was skipped; this is allowed only for `optional` inputs. Unknown keys → exit 65. For a step with `configEntries`, the reserved key `"$config"` holds `{ <entry>: <value> }` from the run's config (entries that are not set are left out); each entry is parsed with its schema, and a missing required entry or an invalid value → exit 65 (`config.<entry>…`). Other steps ignore `$config`. A `cells` input is a list in cell order, one entry per cell whose latest successful attempt has an output: `[{"cell": {"os": "linux", "arch": "x64"}, "output": {…}}, …]`. **map-trigger push**: `{"ref": "refs/heads/<branch>", "after": "<sha>", "repository": {"full_name": "<owner>/<repo>"}}` (`PushEvent`). **map-trigger poll**: `{"value": "<extracted value as string>"}`. **map-trigger webhook**: `{"headers": {…}, "body": …}` (`WebhookEvent`). |
| `work/output.json` | harness | The envelope. Any stale copy is deleted at start, and the new file is written atomically. |
| `work/files/<object path>` | harness | Output files and directory tars (see "File references"). |
| `tmp/` | harness | Scratch space. Point `TMPDIR` here. |
| `files.json` | service, optional | Same format as `OLVE_FILE_URLS`, for when the URL map is too large for an env var. |

### Environment

| Variable | Required | Meaning |
|---|---|---|
| `OLVE_DIR` | yes (default `/olve`) | IO root. |
| `TMPDIR` | recommended | `/olve/tmp`. |
| `OLVE_PIPELINE` | run | Pipeline id → `ctx.run.pipeline`. |
| `OLVE_RUN_ID` | run | Run id → `ctx.run.id`. |
| `OLVE_RUN` | run | Run number (integer ≥ 0). Written into produced file refs. Default 0. |
| `OLVE_ATTEMPT` | run | Attempt number (integer ≥ 1). Written into produced file refs. Default 1. |
| `OLVE_VERSION_STAMP` | run | Derived version, e.g. `2026.10.21.412` → `ctx.run.version`. |
| `OLVE_SECRETS` | run | The step's declared secret names, comma-separated: the values the binary masks in its output (above). Unset or empty: no masking. |
| `OLVE_CELL` | run | Only for a matrix step: the cell, as compact JSON in axis order (`{"os":"linux","arch":"x64"}`) → `ctx.cell`. Missing, or not one of the step's cells → exit 65. `ctx.run.step` and produced file refs carry the cell's name, `build-cli[os=linux,arch=x64]`. |
| `OLVE_CASES` | run | Only for a step inside a `select`: a JSON array of the case conditions it sits in (`["target.prod.kind=ssh"]`); `run <step>` uses it to pick the variant of a name several cases use. |
| `<SECRET_NAME>` | per step | Each declared secret as an env var of the **same name**: `secretKeyRef` key = name. Mount only the step's `secrets` (for poll triggers, the poll's `secrets`). Child processes inherit them. The mount is optional: an unset secret leaves the variable unset and `ctx.secrets.<NAME>` throws on access, so a handler can check `process.env.<NAME>` first and skip. |
| `OLVE_RESULT_URL` | optional | Pre-signed **PUT** for `result.tar.gz` (see below). Unset means no upload. |
| `OLVE_CALLBACK_URLS` | optional | JSON object mapping `<step>/<input>` → this run's callback URL of that external input (`ctx.inputUrl`). Set when the pipeline has `callback()` inputs and the instance has a public base URL. |
| `OLVE_FILE_URLS` | optional | JSON object mapping file key → pre-signed **GET** URL, one entry per file ref in the input. The key is `<run>/<step>/<attempt>/<path>` (`path` exactly as in the ref, including a trailing `/` for directories). The URL points at the stored object (see the storage rule). |
| `OLVE_FILES_BASE_URL` (+ `OLVE_FILES_TOKEN`) | optional | Fallback: `GET <base>/<run>/<step>/<attempt>/<object path>` with an optional `Authorization: Bearer <token>`. |
| `OLVE_FILES_DIR` | dev | Local pool laid out as `<run>/<step>/<attempt>/files/<object path>`. |

The variables in this table (the `OLVE_*` contract, credentials included) are removed from the environment of child processes `ctx.sh` and `ctx.exec` start; declared secrets are not. URLs are never logged past `?`.

**Secret masking** (`run`): with `OLVE_SECRETS` set, the binary runs the step as its own child and replaces every value of those secrets with `***` in the child's stdout and stderr, a line at a time, from the pipeline's first import to its exit. That covers every way of printing: logs, `console`, direct writes, commands and the processes they start. The envelope's failure message, skip reason and links are masked too; outputs and files are data and aren't. A multi-line value is masked line by line, and values (or lines) shorter than 4 characters are left alone. Not masked: a value the step transforms before printing (escaped, encoded, cut short) and a process writing to the pod's stdout directly (`/proc/1/fd/1`).

An error nothing catches (a rejected promise, a throw in a timer) fails the step.

`ctx.files.fetch` looks for a file in this order:

1. the attempt's own `work/files`;
2. `OLVE_FILE_URLS` / `files.json`;
3. `OLVE_FILES_DIR`;
4. `OLVE_FILES_BASE_URL`.

It retries network errors, 5xx, 408 and 429. It always verifies `sha256`.

### Envelope (`work/output.json`)

```json
{ "status": "succeeded", "output": { … } }        // output: the z.output value; null for steps without an output model
{ "status": "skipped",   "reason": "…" }
{ "status": "failed",    "error": { "kind": "handler" | "input" | "output", "message": "…" } }
```

Any of the three may carry `"links": [{ "url": "https://…", "label": "…" }]`, what the handler passed to `ctx.link` (absolute http(s) URLs of at most 2048 characters, labels of at most 100, at most 10). The key is left out when there are none. The server refuses an envelope whose links break these limits. The attempt keeps the links its external inputs' `link` gave it while it waited first, then adds the envelope's, leaving out a URL already there.

For `map-trigger`, `output` is the pipeline input after it has been parsed by the input model, so defaults are applied. Validate it again server-side.

### Exit codes

| Code | Meaning | Envelope |
|---|---|---|
| 0 | ok (succeeded or skipped) | yes |
| 1 | the handler or trigger mapper threw | failed / `handler` |
| 64 | usage: unknown mode, step or trigger | none |
| 65 | `input.json` missing, not JSON, or invalid for the step (or event), including its `$config`; a matrix step's `OLVE_CELL` missing or not one of its cells | failed / `input` |
| 66 | the return value failed strict validation, or an own file ref is missing or changed | failed / `output` |
| 74 | the `result.tar.gz` upload failed after retries. Used only when the step itself succeeded; otherwise the step's own code wins. | yes (printed) |
| 78 | the pipeline is invalid (describe problems, or a step without an implementation) | none |
| 130 / 143 | the handler failed after SIGINT / SIGTERM (cancellation, `activeDeadlineSeconds`) | failed / `handler` |

### Result upload (`OLVE_RESULT_URL`)

After writing the envelope, the harness packs `output.json` and `files/` into a deterministic `result.tar.gz`. It does this for **succeeded, skipped and failed** results alike. It then sends the archive with a single `PUT <OLVE_RESULT_URL>` and no extra headers.

- Network errors, 5xx, 408 and 429 are retried up to 5 times, with backoff of 1, 2, 4 and 8 s.
- Any other 4xx fails immediately.

The service unpacks the archive into `runs/<p>/<run>/<step>/<attempt>/`.

### File references

```json
{ "run": 412, "step": "build", "attempt": 1, "path": "chart/", "sha256": "<64 hex>" }
```

- `step` is the step's name, or a matrix cell's name (`build-cli[os=linux,arch=x64]`).

- In JSON Schema, a reference is marked `"x-olve-kind": "fileRef"`.
- `path` is relative, with no `.`/`..` segments, no `\`, no NUL and no leading `/`. The pattern is in the schema. A **trailing `/` means a directory**.
- **Storage rule:** the object path is `path` for files. For directories, it is `path` without the trailing `/`, plus `.tar`: `chart/` → `chart.tar`, an uncompressed deterministic tar.
- Objects live at `work/files/<object path>` in the pod and at `runs/<p>/<run>/<step>/<attempt>/files/<object path>` in Garage.
- `sha256` is the hash of the object (the tar, for directories).

## Manifest

Exact format: [`manifest.schema.json`](manifest.schema.json) (JSON Schema 2020-12, `$defs` `Manifest`, `Step`, `Stage`, `Mapping`, `Trigger`, `InputType`, `ModelSchemas`, `Matrix`). The text is canonical JSON: sorted keys, 2-space indent, a trailing newline, and no `$schema` in the model schemas. Hash the text as printed.

- **`apiVersion`** is `"2.0"`.
- **`harness`** is `{ bun, sdk, sdkHash }`.
- **`models[name]`** is `{ output, input? }`.
- **Step `kind`** is `custom` by default, or what a reusable step names (`imageBuild`, `composeDeploy`, a package's `acme/…`). To the service it is a label: any non-empty kind is accepted, so a new library or package step needs no service change.
  - `output` is the `z.output` view, with `additionalProperties: false` on every object. It validates outputs, the pool and trigger results.
  - `input` is the `z.input` view (defaults optional). Use it for trigger forms and manual input. It is emitted only when it differs from `output` beyond `additionalProperties`.
- **Step `input`** maps each input key to a mapping:
  - `{"ref": "<root>[.<field>…]"}`, where the root is `input`, a step name, or `failure` (failure handlers only);
  - `{"const": <json>}`;
  - a nested object of mappings.

  An object whose only key is `ref` (with a string value) or `const` is a tag. Describe never emits a nested object with exactly that key set. Model-matched inputs are emitted already resolved (`{"ref": "build"}`).
- **Step `externalInputs`** (when present) maps each external input key to `{model, title, description, from, link?}`, `from` being `{kind: "person"}`, `{kind: "callback"}` or `{kind: "poll", url, valuePath, intervalSeconds}`, and `link` `{input, path?, label?}` (omitted when not set, as are its `path` and `label`). Those keys are not in `input` or `inputTypes`; the service merges the answers into `input.json`.
- **Step `image` or `imageFrom`**: exactly one. `image` is the fixed image; `imageFrom` names the input whose `PushedImage` the step runs in, resolved when its Job is created. A step version hashes the key, not the image.
- **Step `preflight: true`** (omitted otherwise): the step runs `preflight <step>` before it waits for its external inputs.
- **Step `rollback: true`** (omitted otherwise): the step defines its own rollback action, which a rollback run runs (`rollback <step>`) instead of `run <step>`. Never on a failure handler.
- **`inputTypes`** declares each input key: `{model, optional}`, `{model, optional: false, cells: true}` for a `cells` input (mapped with a whole-step ref to a matrix step whose output is that model), or `{schema: {output, input?}}` for a plain schema.
- **Step `matrix`** (matrix steps only, never a failure handler) is `{axes: [{name, values}…], exclude?: [{axis: value…}…], failure: {kind: "keepRunning" | "cascadeFailure"}, maxParallel?}`. `axes` is a list because canonical JSON sorts keys; `exclude` is omitted when empty; `failure.kind` is always written. All of it is part of what the step declares.
- **`codeHash`** is the build's identity: `sha256(canonical {bundle, harness})`. `bundle` hashes the entry point bundled with everything it imports, with `@olivervea/pipelines` external. It is tree-shaken and includes embedded scripts and dependencies, so any change to code in use changes it, and with it the manifest, which makes a new pipeline version. A step version covers what the step declares: image, `inputTypes`/model versions, `output` model version, `secrets`, `configEntries` (and those entries' schemas), `input` mappings and `config`.
- **Step `env`** was removed: the SDK no longer accepts it, and the service accepts and ignores it in manifests written before.
- **`stages`** is an array whose items are either `{steps: [Step…], systemName?, displayName?}` (parallel, with a barrier; the names need 2.0.0-beta.63 or later), `{when: {field: [values]}, stages: [...]}` or a `select`, `{select, discriminator, cases}` (see `select` above).
- **`triggers`**:
  - `{kind: "push", name: "push"}`;
  - `{kind: "poll", name, url, headers, secrets, valuePath, intervalSeconds}`, where header values may contain `$SECRET:NAME`;
  - `{kind: "webhook", name, verify: {scheme: "hmac-sha256", secret, header, prefix} | {scheme: "bearer", secret}}`. The `map-trigger` event is `{headers, body}`; a `null` mapping yields a `skipped` envelope (the delivery is ignored).
- **`failureHandlers`** is a list of `{step: Step, steps: [names] | null}`. Each handler's inputs are all FailureContext (`{"ref": "failure"}`).
- **`imagePull`** (when present) maps registry hosts to `{username: string | {secret}, password: {secret}}`; its secrets are in `secrets`. Omitted when the definition sets none.
- **`retention`** (when present) is `{keepLatestRuns?, minRunAgeDays?, buildGraceDays?}`, non-negative integers that replace the instance's thresholds for this pipeline. Omitted when the definition sets none.
- **`ci`** (when present) is `{description?, input, secrets, stages}`: the checks run on pull requests. `input` is a model, `secrets` the sorted names CI steps may declare (each one a pipeline secret), `stages` shaped like the pipeline's. A step name in both the pipeline and `ci` is one step: everything it declares but its `input` mappings must match. CI steps can't have external inputs. Omitted when there is no CI.
- **`secrets`** lists every secret used by steps, polls, webhooks and `imagePull`, sorted, as `{name, description}`.
- **`config`** lists every config entry steps declare, sorted by name, as `{name, description, required, schema}`. `schema` is the `z.input` view (defaults listed); it validates the entry's value in the config document. `required` is false when the schema accepts a missing value. A `secretRef` field is marked `"x-olve-kind": "secretRef"`, with the secret's name as `properties.secret.const`. Omitted when there are no entries.
- **Step `configEntries`** names the entries the step receives (sorted; omitted when none). It is part of the step's content, like `secrets`. The step key `config` is the step's `settings`.

Describe runs these checks; reconcile should re-run the manifest-level ones:

- step name format and reserved names (`input`, `failure`), and duplicate step names;
- one schema per model name, and JSON-representable models;
- a staged step without an implementation, and an empty step kind;
- availability, ambiguity, maybe-available as required, `optional` without a producer, plain schema without a mapper;
- mapper source analysis and recording, unknown fields in refs, mapper keys that are missing or extra;
- `when` on an unknown or non-literal field, or with an invalid value;
- an external input's `link` naming anything but one of the step's regular inputs, an empty path segment, a label that is empty or over 100 characters;
- a preflight on a step without an external input;
- a step with no image or an empty one, and `fromInput` naming an input it doesn't have, an external input or one that isn't a required `PushedImage`-shaped model, or on a failure handler;
- an `imagePull` host that isn't `host` or `host:port` in lower case;
- a poll header referencing an undeclared secret, duplicate triggers;
- conflicting secret descriptions;
- config names, one description and schema per config name, a step receiving a `secretRef` without declaring its secret, and input keys starting with `$` (reserved);
- an `onFailure` scope naming an unknown step, and failure-handler inputs;
- a matrix's axes, values, excludes, cell count, failure strategy and `maxParallel`, a matrix failure handler, and reading a matrix step other than whole through a `cells` input (or a `cells` input reading anything else).

## Build tool

```
olve-build <pipelineDir> --out <dir> [--target bun-linux-x64|bun-linux-x64-musl] [--upload-url <presigned PUT>] [--sentinels]
olve-build <pipelineDir> --hash-only          # print the code hash (diagnostics)
```

1. Read the entry point from `main` in `package.json` (a missing `main`, or a `main` whose file is missing, is an error) and hash the build (see `codeHash`).
2. Generate `<pipelineDir>/.olve/gen/entry.ts`, which imports the pipeline and calls `runHarness` with it, the code hash and the harness info. Add `.olve/` to `.gitignore`.
3. Run `bun build --compile --target=bun-linux-x64 --no-compile-autoload-dotenv --no-compile-autoload-bunfig --bytecode --format=esm` → `<out>/step`. The output is never minified, because mapper source analysis needs real source.
4. Check that `PT_INTERP` is `/lib64/ld-linux-x86-64.so.2`. On alpine, Bun silently produces a musl binary; the check fails it.
5. Run `<out>/step describe` → `<out>/manifest.json`. A describe problem is a build failure with exit 78. **A step with no implementation is an error.**
6. Write `<out>/step.tar.zst` (a deterministic tar, `step` at the root, mode 0755, zstd level 3: it unpacks in the step pod far faster than gzip; harness-base also still unpacks the gzip archives of older SDKs; from 2.0.0-beta.7 the SDK needs an instance whose harness-base unpacks zstd, i.e. one deployed on or after 2026-10-25) and `<out>/build.json` (diagnostics).
7. With `--upload-url`, PUT `step.tar.zst`, using the same retry rules as the result upload. With `--sentinels`, print the manifest between the manifest sentinels.

Exit codes: 0 ok, 1 build failure, 64 usage, 78 pipeline invalid.

**Build/describe Job recipe**, on `oven/bun:<pinned>-slim` (never alpine):

```sh
# fetch the repo tarball, then in the binding path's package root:
bun install --frozen-lockfile
bunx olve-build .pipelines --out /work/out --upload-url "$STEP_PUT_URL" --sentinels
```

From npm, nothing else is needed. A local `file:`/`link:` dependency (`"@olivervea/pipelines": "file:../src/sdk"`, as Olve.Pipelines' own `.pipelines/` does) resolves to its **source directory**, not the copy in `node_modules`, so its own dependencies must be installed there too: the build Job runs `bun install --frozen-lockfile --production` in every local dependency of the binding's `package.json` that is inside the repo, before building.

The repo depends on the SDK as a normal package. It resolves through `exports` (`@olivervea/pipelines`, `@olivervea/pipelines/harness`, `@olivervea/pipelines/testing`), and the tests cover this with a `file:` install. `bun` must be on `PATH`, because the bins use `#!/usr/bin/env bun`. A consumer `tsconfig.json` has to include the dot-directory explicitly (`"include": [".pipelines/**/*.ts"]`), and should exclude `.pipelines/.olve`.

How the service runs it (reconcile, `BuildJobBuilder`): one Job per (pipeline, config commit), named `olve-build-<pipeline12>-<sha12>`. The repo tarball comes from `codeload.github.com/<repo>/tar.gz/<sha>` anonymously (public repos), or from the GitHub API tarball endpoint with the binding's credentials key from the pipeline Secret. The archive is PUT to `versions/<pipeline>/builds/<sha>/step.tar.gz` (the key predates zstd; the init container tells the formats apart by content), and a version added from that build keeps this key as its `BinaryKey`. The in-repo fixture `.pipelines-test/` (bound on v2 beta) uses exactly this layout.

The manifest is the text between the sentinels in the pod log. The manifest text is identical across checkouts. The binary and archive bytes are identical for the same checkout layout.

## Dev runner

```
olve-dev describe <dir> [--sentinels]                     # same bytes as the compiled binary's describe
olve-dev run <dir> <step> [--input-file f] [--config-file f] [--olve-dir d] [--secret NAME=value]...
olve-dev preflight <dir> <step> [same options as run]
olve-dev rollback <dir> <step> [same options as run]     # the input file carries $rollback
olve-dev map-trigger <dir> <trigger> --event-file f [--olve-dir d]
```

`olve-dev` runs handlers from source, through the same validation path as the binary. `$OLVE_DIR` defaults to `<dir>/.olve`, and outputs land in `<dir>/.olve/work/`. Set `OLVE_FILES_DIR` to a local pool to fetch file refs. `--config-file` (a JSON object of config entries) becomes the input's `$config`. A matrix step's cell comes from `OLVE_CELL` in the environment, as in the pod.

## Development

```sh
bun install
bunx tsc --noEmit -p .                         # type-check (TS 7)
bun scripts/check-compile-fail.ts              # compile-fail cases (also run by bun test)
bun test                                       # runtime + build/e2e tests
bun scripts/gen-manifest-schema.ts             # after changing src/describe/manifest-schema.ts
```

The type-level builder's inference is fragile; see the comments in `src/builder/pipeline.ts`. Keep the compile-fail checker green on both TypeScript lines.
