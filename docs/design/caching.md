# Caching: steps that reuse an earlier result

Status: designed, not built. The parts it builds on are there: file refs carry a content hash, and
directory refs are deterministic tars. CI reuses steps by identical tree ([ci.md](ci.md#reuse-by-identical-tree)).
Step reliability already compares inputs by content. The API change in [§10](#10-api-the-result-shows-the-cache)
needs Oliver's approval of the spec diff alone before any code is built.

Decided: caching is off for a pipeline until it opts in ([§5](#5-turning-it-on)); in a pipeline
that opted in, a step is cached unless it says `cache: 'none'`, and reconcile warns about a cached
step that declares secrets or `clusterAccess`. A step's key is derived from its input; the result
shows that it was reused, the attempt that ran and both times; language-specific keys are
extensions; every key carries the whole-program `codeHash`.

Everything else in this doc is **proposed**: the design that follows from those decisions, awaiting
Oliver's yes. Sections and bullets that are proposals say so.

## 1. Why

Where a push's time goes was measured on 2026-12-19 with `pl run critical-path` (succeeded runs
only; SHARE is a step's part of the summed critical path):

| Pipeline | Command | Runs | Per run | Largest shares |
|---|---|---|---|---|
| Olve.Pipelines v2 | `pl run critical-path "Olve.Pipelines v2" --from 400 --to 425` | 17 | 14m25s | beta-test 25.5%, build-cli (windows) 19.0%, publish-cli 14.1%, real-system-test 9.0%, publish-images 8.1%, promote 7.1%, deploy-prod 6.7%, test 3.2%, spec 2.4%, source 2.1% |
| Olve.Trains | `pl run critical-path "Olve.Trains" --from 250 --to 269` | 12 | 14m20s | stage-engine 32.1%, test 30.8%, visual-review 11.4%, publish-engine 7.2%, publish-itch 6.8%, build 5.2%, source 3.9%, web-image 2.5% |

For Olve.Pipelines most of a push's latency is deploys, tests against the deployed beta and
publishing: steps that act on the world or check it, which a cache must never skip. **As the steps are
wired today, nothing on the critical path can hit across commits.** Every build and test step takes
`Source` whole (`spec.ts:11`, `build-cli.ts:42,58`, `test.ts:16`, and `build-sdk`, `build-frontend`,
`compile-server` alike), which is keyed on the commit ([§3.1](#31-what-is-already-content-addressed)).
Each would need these changes:

- `spec` (2.4%) takes a view of `src/spec`;
- `test` (3.2%) takes a view of the backend; it also takes `spec`'s output, which is keyed by
  content and so hits when `spec`'s view is unchanged;
- `build-cli` (20.2% with the linux cell) takes a view of the CLI and the client, and the version
  leaves what it builds. Today it reads `ctx.run.version` into the binary (`build-cli.ts:66`), unique
  per run; taking the version as an input instead would make every key unique, so the version has to
  be stamped later (by `publish-cli`, which is `none`).

With all three, the reachable win is at most about a quarter of a push (20.2 + 3.2 + 2.4 = 26%), and
only on a push that touches none of those views. It is smaller in practice: the build stage takes as
long as its slowest step that misses. A typical push here touches `src/backend`, so `test` and
`compile-server` miss while `build-cli` hits, and the stage shrinks from `build-cli`'s time to theirs.
That difference, on pushes that leave the CLI and the client alone, is the realistic CD win. And not
on every such push: every key carries the whole-program `codeHash` ([§4](#4-the-key)), so a push that
touches `src/sdk/src` or the `.pipelines` code changes every key and nothing hits.

For Olve.Trains, nothing large can hit as wired. `test` (30.8%) and `validate-shaders` take `build`'s
`Release` (`Olve.Trains/.pipelines/steps/test.ts:12`, `validate-shaders.ts:9`), and `build` stamps
`source.sha` into the build and names its files after the version (`build.ts:18-23`), so their input
changes with every commit. They hit only if `build` stops stamping the commit (open, §15).
`stage-engine` (32.1%) stamps `ctx.run.version` into its commit message (`publish-engine.ts:29`).

CI already reuses a step on an identical tree ([ci.md](ci.md#reuse-by-identical-tree)). Over the
finished CI runs #ci212–#ci307 of Olve.Pipelines v2 (95 runs, 63 distinct trees, 31 pull requests;
read with `pl ci get --json "Olve.Pipelines v2#ci<n>"`), 54 of 499 step executions were reused and
only 11 ran again on a tree where the same step had already succeeded. The other 434 ran on a tree
that differed somewhere; how many of them had a step input that did not change was not measured.
That is the work a per-step key reaches and a tree key does not. It is CI work: CD's cache is filled
by CD runs only ([§8](#8-trust-and-security)), and whether CI gets a per-step cache is open
([§15](#15-open-questions)). For CD the measured win is the push latency above, which is smaller.

Caching reuses an earlier result when a step's own input is the same. The model is Dagger's: a
function's result is cached by its content-addressed inputs, and each function sets its own cache
policy. Where this design departs from Dagger, [§13](#13-prior-art) says so.

## 2. The model: input → cache

A step's cache key is **derived from its input**. Nobody writes it by hand. It is made of what the
step declares, its input with every file compared by content
([§3](#3-content-addressed-inputs)), and the parts the server adds ([§4](#4-the-key)).

**The lookup is the server's own.** The scheduler already builds the step's `input.json` from the
pool (`AttemptInputBuilder`) and has the outputs of every earlier attempt. It hashes the key and looks
for a succeeded attempt of the same pipeline and step with the same key. Nothing runs to decide: no
pod, no secrets, no repo TypeScript. A hit makes a **reused** attempt ([§6](#6-a-hit-is-reused-never-skipped)); a miss
schedules the attempt as today, and the attempt records its key either way.

```
input.json (from the pool) ──▶ key = hash(step content, cell, code, input by content, server parts)
                                   │
                    newest succeeded attempt with this key, within its max age?
                         │ yes                       │ no
                 Succeeded (reused, no Job)     Scheduled → Job (records the key)
```

## 3. Content-addressed inputs

### 3.1 What is already content-addressed

- A file ref is `{run, step, attempt, path, sha256}` (`src/sdk/src/core/models.ts:57-66`). The
  `sha256` is the stored object's content hash.
- A directory ref is stored as a tar written deterministically: entries sorted, mtime 0, uid/gid 0
  (`src/sdk/src/util/tar.ts:1-3`, `ctx.output.dir` in `src/sdk/src/ctx/files.ts:81-89`). Equal
  content gives an equal `sha256`, so `Source.tree`'s hash is already a content hash of the whole
  repository.
- Step reliability already compares two attempts' inputs this way: it drops `run`, `step` and
  `attempt` from every file ref and hashes the rest canonically
  (`StepReliabilityService.InputIdentity`/`DropFileOrigins`,
  `src/backend/Olve.Pipelines/Pipelines/Runs/StepReliabilityService.cs:176-209`).
  `Attempt.InputHash` alone is not enough: it hashes the assembled `input.json`, origins included.

So a key on a step's whole input never hits across commits for a source-based step, for two reasons.
`Source` is `{repo, sha, tree}` (`src/sdk/src/library/models.ts:5-8`), and `sha` changes with every
commit. And `tree` hashes every file of the repository, so any change anywhere changes it. File
contents are compared correctly already; what is missing is a way to depend on only part of the
repository. A step that takes `Source` whole hits only on the same commit: a second run of it, or a
run of it after a step rerun earlier in the pipeline.

### 3.2 Per-file hashes from the source step

`gitHubSource` also outputs the repository's **index**: one entry per file with its path, mode and
git blob SHA, the values `git ls-tree -r <sha>` prints. Timestamps are no use: a checkout's
timestamps are when it was extracted, so a key on them would never hit.

Where the index comes from (open, [§15](#15-open-questions)):

- **Computed while extracting** (recommended). `gitHubSource` fetches a tarball over HTTP and has no
  git (`src/sdk/src/library/github-source.ts:89-128`). A blob SHA is
  `sha1("blob " + length + "\0" + content)`, cheap to compute for each entry, without another API
  call. Symlinks get mode `120000` and their target as content, as in git. Submodules aren't in
  GitHub's tarballs, so they aren't in the index either. The values are git's for the content the
  tarball delivered. That can differ from the commit's blobs (`export-ignore`, `export-subst`, LFS
  objects included or not, a repository setting), but key and content stay consistent, because both
  come from the delivered tarball. Changing such a setting doesn't clear the cache of a source step
  keyed on the same sha; evicting it does ([§9](#9-operating-the-cache)).
- **GitHub's trees API** (`GET /repos/{o}/{r}/git/trees/{sha}?recursive=1`). One more request; GitHub
  truncates the answer past 100,000 entries or 7 MB.

The index is a file of the step's output (`index: fileRef()` on `Source`), not inline JSON: output
JSON is capped at 64 KB, and a repository of a few thousand files is larger.

**`gitHubSource` takes a commit, not a ref** (proposed). Its `sha` input is `z.string().min(1)`
(`github-source.ts:22`), so a branch name is accepted, and a cached source keyed on `"main"` would
return a stale tree. The library step narrows it to `/^[0-9a-f]{40}$/`, as the deployer's own model
already does (`.pipelines/models.ts:7`). That is a breaking SDK change for every pipeline, opted in
or not: one that passes a branch or a short sha fails at run start once it upgrades. It goes out as a
major SDK version with a migration note. The alternative, narrowing only when the pipeline is opted
in, keeps old pipelines working but makes the input's schema depend on the switch (open, §15).

### 3.3 Filtered views of `Source`

A step that needs only part of the repository takes a **filtered view** of `Source`: include and
exclude globs, like Dagger's directory include/exclude (proposed). The key covers the files the
globs match, and the step can read only those through the SDK, so key and content agree. The globs
are still a list of dependencies an author can get wrong. A required file left out fails the step
loudly, because it isn't there. An optional one left out (`.editorconfig`, a `Directory.Build.props`
that only adds settings) is silently absent: the step behaves differently from a full checkout, and a
change to that file never changes the key.

```ts
export const testBackend = implement(step({
  name: "test-backend",
  image: "mcr.microsoft.com/dotnet/sdk:11.0@sha256:<digest>",
  input: {
    source: sourceView({
      include: ["src/backend/**", "Directory.Packages.props", "Directory.Build.props",
                "global.json", "*.slnx", ".editorconfig"],
      exclude: ["**/*.md"],
    }),
  },
}), async ({ source }, ctx) => { … });
```

- **Declared on the step's input**, so the globs are part of what the step declares (they change its
  content hash) and the manifest records them. The service applies them without running TypeScript.
  (A mapper form, `from.source.filter(…)`, recorded as a tagged mapping, is the alternative; see §15.)
- **A view is a model of its own**, `SourceView`: `{repo, tree, index, include, exclude, contentHash}`.
  `tree` and `index` are ordinary, unchanged file refs (the five fields). Wrapping the ref instead of
  widening it keeps every shape check that knows file refs working: `AttemptFileRefs`
  (`src/backend/Olve.Pipelines/Pipelines/Scheduling/AttemptFileRefs.cs:11-20`),
  `StepReliabilityService.IsFileRef` (exactly five fields, `StepReliabilityService.cs:213`) and the
  SDK's `fileRefSchema` (`src/sdk/src/core/models.ts:57-72`), which `ctx.files.fetch` parses with and
  which would strip extra fields (`src/sdk/src/ctx/files.ts:158`).
- **The view's key** (`contentHash`) is the hash of the sorted `(path, mode, blob SHA)` entries the
  globs match, plus the globs themselves. The key carries a view as its `contentHash` alone
  ([§4](#4-the-key)), never the nested `tree` and `index` refs: their `sha256` covers the whole
  repository.
- **No `sha` in a view.** A step that needs the commit takes `Source` whole (or the commit as its own
  input) and is then keyed on it. That is honest: its output may depend on the commit. This is CI's
  premise made explicit: CI's reuse leaves the input out because the input carries the commit
  (`src/backend/Olve.Pipelines/Pipelines/Ci/CiReuse.cs:5-9`).

### 3.4 What it takes in the server and the SDK

Proposed.

- **The view in the manifest and the schemas.** `SourceView` is emitted like any model, with an
  `input` and a strict `output` view (`additionalProperties: false`, `src/sdk/src/describe/schemas.ts`),
  so a step may pass a view on in its output and it validates. Its schema is marked
  `x-olve-kind: sourceView`, the way a file ref's is marked `fileRef`, and the server recognises a
  view by that mark, not by shape. Its input mapping is a new tagged
  mapping, `{view: {ref, include, exclude}}`, which `AttemptInputBuilder` resolves to the source
  output plus the globs and the computed `contentHash`. `ManifestParser` refuses unknown properties,
  so a server learns the mapping before an SDK emits it.
- **Who sees the nested refs.** Everything except the key: `AttemptFileRefs` still finds `tree` and
  `index` (the pod's `OLVE_FILE_URLS`, retention's references), and step reliability still drops
  their origins and compares the rest.
- **Computing `contentHash`.** The scheduler is synchronous and the index is a stored file. The
  service keeps parsed indexes in a cache bounded by size, keyed by the index file's `sha256`; it
  loads one when it collects a source attempt (`HarnessResultCollector`) and on demand. Views are
  hashed when they are scheduled, so a pipeline version that adds a view later still gets a key from
  an older source attempt.
- **When the index isn't loaded** (proposed). `contentHash` is part of the view in `input.json`, so a
  step can't be scheduled without it, hit or miss. `Advance` leaves such a step without an attempt,
  and starts an async load; when the load completes it calls `Advance` again. Unlike a blocked step,
  this doesn't hold the run: no `Run.HeldAt`, nothing shown as held, the run just hasn't scheduled
  that step yet. A transient storage read error retries the load with backoff and keeps waiting; only
  an index that is gone (its object missing) fails the step with a scheduler failure that names the
  source attempt. The cache is empty after every restart, and this deployer restarts prod
  on every push, so at startup the service loads the indexes of the source attempts that running runs
  use. The alternative is to persist each view's hash on the source attempt at collection: no wait,
  but a view added by a later version has no hash (open, §15).
- **Delivery.** The pod downloads the full tree tar as today; `OLVE_FILE_URLS` holds its URL. The
  SDK's view helper (`ctx.files.view(source)`) extracts only the matching entries into a directory of
  its own, keyed by the ref and the globs, so two views of one tree don't collide in the fetch cache.
  The guarantee covers code that goes through the SDK: a handler that fetches the URL itself can read
  the whole tree, and its key doesn't cover what it read outside the view. That is accepted, like any
  other read outside the step's input ([§5.4](#54-steps-that-reach-outside)). Assembling the view from
  content-addressed blobs (`blobs/<sha>`) instead would skip the full download and close this, at one
  GET per file; the full tar is simpler, and repositories here are small.
- **Reused outputs need no new delivery.** A reused attempt's output holds the origin attempt's refs,
  and a ref's storage key comes from its own run (`AttemptFileRef.StorageKey`). Consumers fetch from
  the earlier run as reruns and continues already do.

## 4. The key

What the server hashes, in canonical JSON (`CanonicalJson`). The attempt stores every part as well as
the hash ([§6.1](#61-what-a-reused-attempt-records)):

| Part | Why |
|---|---|
| Pipeline and step (or cell) name | The cache is per pipeline and step. A cell's axis values are in its name. |
| Step content | A **cache hash** of the step (proposed), computed like `ManifestVersioning.StepContentHash` but with three differences. (1) Only the variant this run schedules: a step placed in several `select` cases has one variant per case, and its content hash combines them all (`ManifestVersioning.cs:57-62`), while the pod runs the selected one (`OLVE_CASES`, `HarnessJobBuilder.cs:54`). Keyed on the combined hash, a change of config from `ssh` to `inCluster` would reuse the `ssh` variant's result. (2) Models by their content hash, not `Name.Version` (`:96`, `:115`): model versions are numbered last+1 even when the content returns to an older one (`Next`, `:187-196`), so with version numbers a revert that touches a model would miss. With content hashes a revert hits again. (3) Without `timeoutSeconds` and `retries`, which don't change what a step makes. |
| Code identity | The whole-program `codeHash` (below). |
| Input by content | Each input value; each file ref reduced to `path` + `sha256`. A view (an `x-olve-kind: sourceView` value) is reduced to its `contentHash`, and the key builder doesn't descend into it. |
| Values from uncached steps, by origin | See below. |
| The step's config values | `ctx.config` entries (`StepDescriptor.ConfigEntries`, `Manifest.cs:136`) resolved from the run's config snapshot. A changed value doesn't change the step's content, so the key has to carry it. |
| Secret generations | Per declared secret: unset, or the generation the server recorded when it was last set (below, proposed). |
| Image digest | The step's image is pinned by digest ([§5.4](#54-steps-that-reach-outside)), so it is in the step content. For a step whose image comes from an input (`imageFrom`), the resolved digest. |

**Values from uncached steps are keyed by origin, not by content.** A value from a `none` attempt
enters the key as that attempt's id, not as its content. A deploy's output is often byte-identical
every run (`HelmRelease` is `{release, namespace, image, url}`, `src/sdk/src/library/models.ts:43-54`);
keyed by content, a cached check after it would hit. Two details make the rule hold (proposed):

- **Origin follows the data, transitively.** An attempt whose own key contains an origin part is
  itself keyed by origin: its output enters later keys as its attempt id. Otherwise a cached step
  that copies a deploy's `url` into its own output would launder it, and a check consuming that
  output would hit.
- **Origin is looked up, not trusted.** The key builder decides by the attempt a value came from: a
  mapping's `{ref}` resolves through the pool to an attempt, and a file ref's `{run, step, attempt}`
  is looked up in the attempt store, whatever produced the ref. A ref passed on through a cached step,
  or written by a mapper, that names an attempt of a `none` step is keyed by that attempt.

**Code identity is the whole-program `codeHash`.** Every key includes the manifest's `codeHash`, so
a result made by older code is never reused. The cost is that any code change clears every step's
cache, a change to one handler included. The `codeHash` folds in the harness identity, `sdkHash`
over the SDK's runtime sources (`src/sdk/src/util/code-hash.ts:5-17`). The deployer depends on the
SDK by `file:../src/sdk`, so every commit to `src/sdk/src` clears its cache: 23 of the 127 commits on
`main` from 2026-11-20 to 2026-12-20, and 47 touch `src/sdk` or `.pipelines`. A pipeline on a
published SDK version clears it only when it upgrades. A per-step code hash (the step's handler and
what it imports) comes later and keeps the hits of steps whose code didn't change.

**Secrets enter the key by generation** (proposed). Secrets are resolved per attempt from the
pipeline's K8s Secret ([pipeline-config.md §3](pipeline-config.md#3-config-vs-secrets)), and the server
never holds their values at run time. It does see every change made through the API: `pl secret set`,
`delete` and `copy` bump a per-secret generation counter. The counters are new state, a
`PipelineSecretGenerations` attachment in `pipeline-state.json` beside `PipelineSecretExpiries` (which
holds only expiry times today, `PipelineSecretExpiries.cs:9`). **A delete bumps the counter and keeps
it**: a later set continues from there and never restarts at 1, so a result made under an old value
can't match a new value's generation. **The bump is durable before the value changes**: the API
handler bumps the counter, awaits `IStateDurability.SavedAsync`, and only then writes the K8s Secret.
Otherwise a restart before the timed save would reload the old counter, and one generation would
stand for two values. A failed save fails the request (503) and leaves the Secret unchanged. The key
carries, per declared secret, `unset` or its generation. So:

- a result made without a secret is not reused once it is set: `gitHubSource` falls back to an
  anonymous fetch when its token is unset (`github-source.ts:84-89`);
- a result made with a rotated or revoked secret (a signature, a registry login that decided what was
  pushed) is not reused after the change;
- the cost: rotating `GITHUB_TOKEN` makes every source step miss once. Its output is keyed by content,
  so the steps after it hit again when the tree is the same.

A Secret edited in K8s directly, bypassing the API, doesn't bump a generation. That is accepted: the
API is the documented way to set secrets, and eviction covers a mistake ([§9](#9-operating-the-cache)).

**Not in the key:** secret values, the run number, the version stamp, wall-clock time (bounded by the
max age instead, [§9](#9-operating-the-cache)), the commit unless it is an input.

**A run fact read by a cached step is a hidden input.** A handler can read `ctx.run.id`, `number`,
`attempt` and `version` (`src/sdk/src/ctx/types.ts:7-20`). A cached step whose output depends on them
would reuse a result made for another run. In a cached step they are taken away at the source
(proposed):

- **In the pod.** `HarnessJobBuilder` doesn't set `OLVE_RUN_ID`, `OLVE_RUN`, `OLVE_ATTEMPT` and
  `OLVE_VERSION_STAMP` for a cached step (it sets them for every step today,
  `src/backend/Olve.Pipelines/Kubernetes/Harness/HarnessJobBuilder.cs:197-200`). So `process.env`, a
  child started with `Bun.spawn` and `/proc` don't hold them either. The handler's own environment
  still holds the attempt's pre-signed URLs (`OLVE_RESULT_URL`, `OLVE_FILE_URLS`), whose object keys
  contain the run number (`runs/<p>/<run>/…`); a handler that parses them is reading a run fact
  outside its input, which is accepted like any other ([§5.4](#54-steps-that-reach-outside)). Children started through
  `ctx.sh`/`ctx.exec` never get them anyway: `childEnv` drops the harness's own variables
  (`src/sdk/src/ctx/sh.ts:75-79`, `PRIVATE_ENV` in `src/sdk/src/harness/env.ts:29-34`).
- **In the SDK.** In a cached step `ctx.run.id`, `number`, `attempt` and `version` throw on access:
  "step '<step>' is cached: its output can't depend on the run; take the value as an input or declare
  `cache: 'none'`". They throw rather than fall back: without the variables, `runInfoFromEnv` would
  answer its local defaults (`'local'`, `0`, `'0.0.0-local'`, `src/sdk/src/harness/env.ts:71-80`) and a
  step would stamp them silently. `ctx.run.pipeline` and `ctx.run.step` stay: they are in the key. Library code that
  takes the whole object (`imageTag(ctx.run)`, `src/sdk/src/library/image-build.ts:651`) is only
  reached on the uncached path.

What it doesn't cover: a step that derives the run from elsewhere (the date, a registry's latest
tag, the GitHub API). That is a read outside its input ([§5.4](#54-steps-that-reach-outside)).

Steps that stamp the run today, and must stop stamping it (the version leaves what they build; taken
as an input instead, it would make every key unique) or declare `none`: in the
deployer `build-server` (`.pipelines/steps/build-server.ts:29-31`), `build-cli` (`build-cli.ts:66`)
and `publish-chart` (`publish-chart.ts:40`); in Olve.Trains `stage-engine`.

## 5. Turning it on

### 5.1 A pipeline opts in

**A manifest without the cache switch is never cached** (decided). The switch is on the pipeline,
and the manifest carries it at its root (the form is proposed):

```ts
export default pipeline({
  name: "Olve.Pipelines v2",
  cache: true,
  …
});
```

- Without `cache: true`, no step of the pipeline is looked up or recorded as an entry, whatever its
  steps declare. Every manifest written before caching exists has no switch, so deploying a server
  that can cache changes nothing for them.
- **Moving to a newer SDK doesn't opt in.** The SDK release that adds caching emits the switch only
  when the definition sets it. A dependency bump (Renovate) or a `file:` SDK, as in the deployer,
  never turns caching on by itself.
- **Rollout order** (CLAUDE.md: server first, then the pipeline that needs it):
  1. the server learns the root switch, each step's `cache` field and the view mapping, and treats a
     missing switch as off;
  2. the SDK can emit them, and pins its library steps' own images by digest
     (`GITHUB_SOURCE_IMAGE` is `alpine:3.25` today, `src/sdk/src/library/github-source.ts:18`, and
     the deployer's `source` uses it, `.pipelines/steps/source.ts:4`), so a cached library step
     passes the digest rule ([§5.4](#54-steps-that-reach-outside)). Renovate keeps those digests
     current like any image string under `src/`;
  3. each pipeline opts in with one commit that sets `cache: true` and declares `cache: 'none'` on
     its own side-effect steps, after an audit like [§5.5](#55-the-audit-before-opting-in)'s.
- **Opting out again** is removing the switch: the next version is never looked up. Entries made
  while it was on stay with their attempts and age out ([§9](#9-operating-the-cache)).

### 5.2 Inside an opted-in pipeline: cached, unless a step says `none`

- **A step that doesn't say is cached.** A step opts out with `cache: 'none'` (the name is still to
  settle; see §15). The service doesn't guess: declaring secrets or `clusterAccess` doesn't make a
  step uncached.
- **Reconcile warns about a cached step that declares secrets or `clusterAccess`.** Those are the
  steps most likely to act on the world. The warning ("step 'publish-sdk' is cached and declares
  NPM_TOKEN: a cached step's side effects are skipped on a hit; declare `cache: 'none'`, or
  `cache: 'reuse'` if its result depends only on its input") is a reconcile warning like the others
  (`PipelineReconcileService`, `ManifestIssueSeverity.Warning`). A step that says `cache: 'reuse'`
  explicitly has been looked at, and gets no warning (proposed). That keeps the default as decided:
  the warning changes nothing about what is cached. Two limits: a library step that says `reuse`
  (`gitHubSource`, §5.3) silences the warning for every pipeline that uses it, which is the library
  author vouching for it; and reconcile warnings are passive. An automatic reconcile stores them on
  the binding (`ReconcileStatus.Warnings`, read with `pl binding`) and tells nobody, so the warning
  helps mostly in the opt-in commit's own reconcile report. Whether it should be louder is open (§15).
- **A forgotten side effect is skipped silently on a hit.** A custom deploy, publish or notification
  that declares no secret, no `clusterAccess` and no `none` is reused instead of run: the run shows
  it succeeded, and nothing happened. The opt-in audit, the warning, the max age and eviction
  ([§9](#9-operating-the-cache)) bound this; the authoring docs say it where they introduce `cache`.
- **Ordering is not data flow.** "Nothing downstream of an uncached step hits" follows data only. A
  stage barrier orders steps without passing data, so a cached check in a stage after a deploy,
  consuming nothing from it, hits. A step that checks the world consumes the output of the step that
  changed it, or declares `none`. In the deployer `beta-test` consumes `release`
  (`.pipelines/steps/beta-test.ts:91`), and is `none` in any case.

### 5.3 Library steps

Proposed.

- **Side effects declare `none` themselves:** `helmDeployInCluster`, `helmDeployOverSsh`,
  `composeDeploy`, `mirrorToRepo`, the static-site deploys and previews, and `imageBuild` without
  `contentTag`. That last one tags the image with the run's version and passes it as `versionArg`
  (`src/sdk/src/library/image-build.ts:634,649-651`), so its output isn't a function of its input.
- **`imageBuild` with `contentTag` is cached and takes a view of its context.** Its input is `Source`
  whole today (`image-build.ts:56`), which is keyed on the commit and would never hit across commits.
  Under `contentTag` its input becomes a `SourceView` whose include covers its `context` and
  Dockerfile, so its key changes only when what it builds from does, and a hit skips its pod. Today
  it starts the pod just to find the tag in the registry (`image-build.ts:652-660`).
- **`gitHubSource` is cached and says so** (`cache: 'reuse'`): it is pinned by a full sha
  ([§3.2](#32-per-file-hashes-from-the-source-step)), its token enters the key by generation, and its
  image is pinned by digest (§5.1).

### 5.4 Steps that reach outside

A step whose result depends on something that isn't an input is cacheable only once that thing is
pinned. Otherwise it declares `none`:

- third-party APIs and live services it reads (Olve.Trains' `changes` calls GitHub's compare API);
- floating package versions (NuGet ranges, npm without a lock file, `latest`);
- base images by tag (`FROM node:26`) instead of by digest;
- unpinned `apt-get install`;
- the date or time.

Lock files (`packages.lock.json`, `bun.lock`, `package-lock.json`) and digests in Dockerfiles make
such a step honestly cacheable: they are files in its view.

**A cached step's own image is pinned by digest** (proposed). In an opted-in pipeline, reconcile refuses a
cached step whose `image` has no `@sha256:` ("step 'test' is cached: pin its image by digest, or
declare `cache: 'none'`"). The image string is in the step content, so a pinned digest is in the key
and a moved tag can't serve a result made in another image. The alternative, resolving tags to
digests, either puts registry I/O into the synchronous scheduler or resolves at reconcile and still
misses a tag that moves before the run. Renovate already updates digests in pipeline image strings
(the regex manager's `currentDigest`, `renovate.json`), and each update makes a new pipeline version
and a new key. A step with `imageFrom` is keyed on the digest it resolves to, which
`StepImages.Resolve` already records (`Attempt.Image`).

Nothing enforces hermeticity: step pods have network, unlike Nix's or Bazel's sandboxes. That is
accepted for a homelab with few authors; the opt-in, the warning, the max age and eviction are the
mitigations.

### 5.5 The audit before opting in

Each pipeline's opt-in commit makes every row true (proposed). "Hits when" says what has to change
for a cached step to hit across commits at all. The deployer (`.pipelines/steps/`):

| Step | Decision | Hits when |
|---|---|---|
| `source` | cached (`reuse`) | same commit only: its input is the sha. The library image is pinned (§5.1) |
| `spec` | cached | it takes a view of `src/spec` instead of `Source` (`spec.ts:11`) |
| `test` | cached | it takes a view of the backend (`test.ts:16`); its `spec` input is keyed by content |
| `build-sdk`, `build-frontend`, `compile-server`, `check-cli` | cached | each takes a view of what it builds instead of `Source` |
| `build-cli` | cached | it takes a view, and the version leaves the build (`build-cli.ts:66`): stamped by `publish-cli`, not taken as an input, which would make every key unique |
| `build-harness` | cached | `imageBuild` under `contentTag` takes a view of `src/harness/base` ([§5.3](#53-library-steps)) |
| `build-server` | `none` | — reads `ctx.run.version`/`attempt` and pushes to a registry |
| `publish-chart`, `publish-images`, `publish-cli`, `publish-sdk`, `promote` | `none` | — publish to registries, npm, GitHub releases. `publish-cli` stays `none` even when `build-cli` hits on identical binaries, so a publish is never skipped |
| `real-system-test` | `none` | — deploys to real hosts; takes only `Source` (`real-system-test.ts:19`) |
| `deploy-beta`, `deploy-prod` | `none` | — library deploys |
| `beta-test` | `none` | — checks the live beta |

Every cached step's image is pinned by digest first.

Olve.Trains (`Olve.Trains/.pipelines/steps/`, its CD pipeline; the CI-only `changes` step, which reads
GitHub's compare API, is out of this audit):

| Step | Decision | Hits when |
|---|---|---|
| `source` | cached (`reuse`) | same commit only; a custom source step, its input narrowed to a full sha first |
| `build` | cached | same commit only: it stamps `source.sha` into the build and names its files after the version (`build.ts:18-23`) |
| `test` | cached | `build` stops stamping the commit, and `test` takes a view instead of `Source` (`test.ts:12`) |
| `validate-shaders` | cached | `build` stops stamping the commit: its only input is `build`'s `Release` (`validate-shaders.ts:9`) |
| `build-web` | cached | it takes a view instead of `Source` |
| `web-check` | cached | never: it consumes `build-triangle-web`, a `none` step, so it is keyed by origin |
| `build-triangle-web` | `none` | — asks GitHub what changed since the engine repository was last published |
| `web-image` | `none` | — the library's `staticSite` image build, tagged per run |
| `stage-engine` | `none`, or cached once the version leaves its output | stamps `ctx.run.version` into its commit message |
| `publish-engine`, `publish-itch` | `none` | — publish |
| `visual-review` | never cached | — has external inputs ([§5.6](#56-never-looked-up)) |
| `deploy-web-beta`, `web-smoke-beta`, `smoke-preview` | `none` | — deploy, or check a live site |

### 5.6 Never looked up

Proposed.

- **Steps with external inputs.** Their key would need the answers, which arrive after the attempt
  exists (it waits, possibly after a preflight). They are never cached, whatever they declare; the
  lookup happens only at the `Schedule` decision.
- **Rollback runs.** A rollback is an explicit action: every step it reruns runs, and a step with its
  own rollback action (`rollback: true`) runs that action. The scheduler hands rollback runs to
  `RollbackScheduler`, which never looks up.
- **Explicit step reruns.** `pl step rerun` runs the step even on a hit. A rerun of a flaky test is a
  real test.

## 6. A hit is "reused", never "skipped"

A skip propagates: a skipped step gives no result, and the steps that need its output are skipped
too. A hit is the opposite. It is a **succeeded attempt that references the earlier one**: its output
is the origin's output, so later steps consume it as if the step had run. Most tests have no output,
so reusing them costs nothing.

### 6.1 What a reused attempt records

Proposed.

`AttemptService.RecordReused(run, unit, input, key, origin)` records, under `RunSchedulingLock`:

- **status** Succeeded, `startedAt = finishedAt = now`, no Job;
- **this run's assembled input**, `Input` and `InputHash` as for any attempt. `IsSettled` treats a
  succeeded attempt as settled only when the scheduling decision's hash equals its `InputHash`
  (`src/backend/Olve.Pipelines/Pipelines/Scheduling/StageScheduler.cs:220-231`); with the origin's
  input, the next `Advance` would find it unsettled and reuse it again. Rollback also reads a run's
  recorded input (`StepHistory`, `RollbackPlanner`);
- **the origin**: the attempt id and its run number, step and attempt number, and its `startedAt` and
  `finishedAt`;
- **the key and its parts** ([§4](#4-the-key)), in `runs/<p>/<run>/<step>/<attempt>/cache-key.json`,
  with the hash on the attempt;
- **the output**: the origin's output, refs unchanged.

Every attempt of a cached step that runs records its key and parts the same way, so a miss can be
compared with the attempt it didn't hit ([§9](#9-operating-the-cache)).

### 6.2 The lookup

Proposed: newest wins, the index, and where the lookup sits in `Advance`.

- **Only succeeded attempts are reused.** Failed, cancelled, obsolete and skipped attempts never are,
  a handler's `ctx.skip` included. `IsSettled` treats Succeeded and Skipped alike, so the lookup
  filters for Succeeded itself.
- **The newest wins.** Among several succeeded attempts with the key, the newest that is within the
  step's max age, not evicted, and in a run retention keeps.
- **Chains resolve to the attempt that ran.** Reusing a reused attempt points at its origin, as CI's
  `CiReuse` does (`src/backend/Olve.Pipelines/Pipelines/Ci/CiRun.cs:159-160`). The max age counts
  from the origin's finish, so a chain never extends an entry's life.
- **An index, not a scan.** `AttemptService` keeps a key → attempts index, built from the attempts'
  stored keys at load like its other lookup indexes.
- **In the scheduler.** `StageScheduler.Advance` decides `Schedule` as today; `when`, skip
  propagation and blocked steps apply first, and a blocked step gets no attempt, reused or not. Then
  it looks the key up and on a hit records a reused attempt.
- **Automatic retries** never apply: a reused attempt can't fail.

### 6.3 Across runs

A reused attempt counts as taking its step (`TookStep`, `StageScheduler.cs:198-207`), like any
succeeded attempt, so the supersession rule is unchanged: a run is superseded when a newer run
already took a step it is about to start (`OvertakenBy`, `StageScheduler.cs:187-192`). An older build
still never deploys after a newer one.

What changes is timing. A run that hits reaches later steps sooner, so a newer run overtakes older
ones earlier and more often than today. Example: run #1 (backend changed) runs `test` for five
minutes; run #2 (the change reverted) hits `test` from run #0 and starts `deploy-beta` first; run #1
is superseded at `deploy-beta` and never deploys. Under a stream of pushes fewer intermediate builds
reach prod, and the newest arrives sooner. The cost is the case where the newer run then fails after
overtaking: the older run is already superseded, and nothing deploys until the next push. That is
today's behaviour when a newer run overtakes; caching makes it more frequent.

### 6.4 The rest

- **Rollback.** `StepHistory` counts a reused attempt as its own run's build: the run took the stage
  with that result. A rollback run itself never looks up ([§5.6](#56-never-looked-up)).
- **Step reliability** leaves reused attempts out, as CI's reliability does: they say nothing about
  how the step behaves.
- **Logs and files** are the origin's. `pl step logs` of a reused attempt shows the origin's log under
  a line naming it.
- **A queued attempt doesn't become a hit.** The lookup is at the `Schedule` decision, so two runs
  with the same key close together both schedule the step, and the rules that apply today decide:
  - the older run's attempt is still Scheduled or Waiting: `JobObsoletionService` makes it Obsolete
    and supersedes its run (`src/backend/Olve.Pipelines/Jobs/JobObsoletionService.cs:19-61`), as
    today; the newer attempt runs and makes the entry;
  - the older run's attempt is already InProgress: the newer one waits (one InProgress attempt per
    pipeline and step, `JobRunner`) and then runs too, although an entry with its key now exists.
  A reused attempt is Succeeded when it is recorded, so it never contends. Whether a queued attempt
  should become a hit is open (§15).

## 7. Caching is not a no-op

A deploy of an image that is already deployed is a **no-op inside the deploy step**: the step checks
the live release and does nothing. That is not a cache hit. The deploy still runs, and its output is
still unique to its attempt, so the tests after it run too. The tests check the live system, and a
no-op deploy doesn't show that it is healthy.

`helmDeploy` doesn't check this today: it runs `helm upgrade --install` every time
(`src/sdk/src/library/helm-deploy.ts:484-500`). Making the library's deploys idempotent (compare the
live release's chart, values and image digests first) is a separate library improvement.

## 8. Trust and security

Proposed.

**Who writes entries.** An entry is a succeeded attempt of a CD run of the same pipeline. Nothing
else writes one:

- **Per pipeline.** A key starts with the pipeline; a pipeline never reuses another's attempt.
- **CI never writes CD entries.** CI runs a pull request's own definition (PR-defined code); an
  attempt of a CI run is never a CD entry, whatever CI does with its own reuse. This is GitHub
  Actions' rule that a pull request can't write a cache the default branch reads, and Bazel's advice
  that only trusted CI writes the remote cache.
- **No branch scope within a pipeline.** A CD pipeline is bound to one branch, and its runs all run
  that pipeline's definition, so there is no second branch to separate.
- **Manual runs write entries.** An authenticated operator can start a run with any input, a fork
  pull request's sha included, which GitHub's tarball endpoint for the base repository serves.
  Content addressing bounds what that can poison: such an entry is reused only for the same content,
  by the same code, so the harm is limited to results that depend on things outside the key (the
  network, the date). Operators are the people on the instance's allow-list; this is accepted.

**Removing a bad entry.** Eviction ([§9](#9-operating-the-cache)) marks entries as not reusable; the
max age ends every entry's reuse.

**Secrets.** Outputs derived from a secret are not reused across a rotation or a revocation done
through the API ([§4](#4-the-key)). Dagger goes further: a function that uses secrets is cached only
within one session. Here a cached step that declares secrets gets a reconcile warning instead
([§5.2](#52-inside-an-opted-in-pipeline-cached-unless-a-step-says-none)).

## 9. Operating the cache

Proposed.

- **Why it hit, or missed.** Every attempt of a cached step stores its key's parts
  ([§6.1](#61-what-a-reused-attempt-records)). `pl step key "<p>#<run>/<step>"` prints them;
  `pl step key A B` compares two attempts' parts and names the ones that differ (Turborepo's
  `--summarize` serves the same purpose). It reads a new contract operation ([§10](#10-api-the-result-shows-the-cache)).
- **Forcing a run.** A step rerun always runs ([§5.6](#56-never-looked-up)). For a bad entry,
  `pl step evict "<p>" <step> [--key <hash> | --all]` marks the matching attempts as not reusable
  (a flag on the attempt; nothing is deleted, the run keeps its history), so the next run misses and
  makes a fresh entry. Whether a whole run also gets `--no-cache` is open (§15).
- **Max age.** An entry is reused for at most 7 days after its origin finished, the same as Dagger's
  default and GitHub Actions' eviction of caches unused for 7 days. It bounds what the key can't see:
  the date, the network, a forgotten side effect. The cost is one run per step and key per week. A
  step may set a shorter or longer age (`cache: { maxAge: "1d" }`); whether a longer one is allowed is
  open (§15).
- **Retention.** A reused attempt stores no files; its output refs point into the origin's run.
  `RetentionPlanner.RunObjects` deletes an expired run's objects wholesale
  (`src/backend/Olve.Pipelines/Pipelines/Retention/RetentionPlanner.cs:197-201`), so the planner keeps
  every run whose files a retained attempt's input or output references, the way it keeps
  `PinnedRuns`. A pinned run keeps all of its objects, not only the referenced ones. The lookup never
  reuses an attempt whose run is past retention's thresholds (beyond the latest 20 and older than 183
  days, or the pipeline's own `retention`), whether or not retention runs as a dry run: a reused
  attempt must not be what keeps an expired run alive.
- **Storage growth.** Bounded by the max age. An origin finished at most 7 days before the attempt
  that reused it, so it outlives retention's own rule (beyond the latest 20 and older than 183 days)
  by at most those 7 days, until the reusing run expires too. The extra runs kept at any time are the
  origins of the runs retention is about to delete: a handful. Reused attempts add no files. The
  key → attempt index holds one entry per succeeded attempt of a cached step in the retained runs,
  and each key file is a few KB.
- **Images.** A cached `imageBuild` under `contentTag` reuses an output that names an image in a
  registry. A registry can delete it; within the max age that is unlikely, and a consumer pulling it
  fails visibly. Registry garbage collection is open (§15).

## 10. API: the result shows the cache

The cache is shown on the attempt, not inside output models. `PushedImage.cached`
(`src/sdk/src/library/models.ts:33-41`) stays as what it is: `imageBuild`'s own registry lookup
inside a run of the step.

For each attempt, the API and the run view show whether it was reused, a link to the attempt that
actually ran (`run #n`), when that attempt started and finished, and when this run evaluated the step.
"Reused" is `reusedFrom` being set; a separate boolean would say the same thing twice. This run's
evaluation time is the reused attempt's own `startedAt`/`finishedAt`.

**The TypeSpec change, to be approved as a spec diff on its own first** (CLAUDE.md: a spec change
needs Oliver's approval of the spec alone). `reusedFrom` with the origin and its times carries the
decided display; `cacheKey`, `CacheKeyPart` and the two operations after the block are proposed, for
§9. In `src/spec/runs.tsp`:

```tsp
/** The attempt that ran, which a reused attempt stands for. Its step is the reusing attempt's. */
model ReusedAttempt {
  run: int32;
  attempt: int32;

  /** When the attempt that ran started. */
  startedAt: utcDateTime;

  /** When the attempt that ran finished. */
  finishedAt: utcDateTime;
}

/** One part of an attempt's cache key. */
model CacheKeyPart {
  id: string;
  name: string;
  value: unknown;
}

model Attempt {
  …
  /** Set when the attempt reused an earlier one's result instead of running. */
  reusedFrom?: ReusedAttempt | null;

  /** The attempt's cache key; unset for a step that isn't cached. */
  cacheKey?: string | null;
}

model RunStep {
  …
  /** The succeeded attempt's origin, when it was reused. */
  reusedFrom?: ReusedAttempt | null;
}

model RunStepCell {
  …
  reusedFrom?: ReusedAttempt | null;
}
```

Plus two operations: `GET …/runs/{number}/steps/{step}/attempts/{attempt}/cache-key` (`@paged`, the
parts) and `POST …/steps/{step}/cache/evict` (body: a key, or all).

`Attempt` is `runs.tsp:371`, `RunStep` `runs.tsp:184`, `RunStepCell` `runs.tsp:214`. CI's
`CiAttemptRef` (`src/spec/ci.tsp:97-102`) is the same idea without the times. Whether
`ReusedAttempt` replaces it depends on §15's CI question.

**Elsewhere:** the run view's tile says "reused from #412" with the link and the origin's start and
duration; `pl run get` prints `succeeded (reused #412@1, ran 2026-12-18 14:02, 1m12s)`. Change
notices are the usual `attempt` events.

## 11. Language-specific keys are extensions

Core stays language-agnostic: a key is the step's input by content. A finer key for one ecosystem is
a **key provider**: a packaged step that outputs a key and that a cached step takes as input. For
example, a .NET provider asks MSBuild for every file a build reads and the resolved package graph
from `project.assets.json`. It belongs with the roadmap's packaged steps and a public `defineStep`,
in a later version. Nothing in the server knows about it.

## 12. Steps that run in an image built in the run

A step whose image comes from an input (`imageFrom`, [step-images.md](step-images.md)) is keyed on the
resolved image digest as well ([§4](#4-the-key)). Together with a cached `imageBuild` under
`contentTag` that takes a view of its context ([§5.3](#53-library-steps)), a build-image stage in
front of a pipeline costs no pod when the image's context hasn't changed.

## 13. Prior art

| System | What it does | Known failure | Here |
|---|---|---|---|
| Dagger ([function caching](https://docs.dagger.io/extending/function-caching/), [cache control for modules](https://dagger.io/blog/cache-control-for-modules/)) | Function results cached by content-addressed inputs; per-function policy (default, `session`, `never`); default TTL 7 days, also the maximum. Modules from before default caching got `disableDefaultFunctionCaching` until migrated. A function that uses secrets behaves as `session`. | A function with side effects left on the default is skipped. | Same model and the same opt-out (`none`). Same migration idea: off until opted in (§5.1). 7-day default max age (§9). Secrets: key by generation plus a warning instead of session scope, because a CD run is not a client session. |
| Bazel remote cache ([remote caching](https://bazel.build/remote/caching)) | Action results keyed by inputs; the docs advise that only CI writes the remote cache (`--remote_upload_local_results=false` elsewhere). Sandboxed actions; stamping keeps build info out of action keys (from memory). | A non-hermetic action uploads a result others reuse. | Only CD runs of the pipeline write (§8). Run facts are removed from cached steps (§4), the same problem stamping addresses. No sandbox: accepted (§5.4). |
| Nix (from memory) | Derivations keyed by all inputs; builds sandboxed without network; only fixed-output derivations (content known in advance) may fetch. | Impure fetches are refused, at the cost of declaring hashes. | No network isolation; lock files and digests play the fixed-output role (§5.4). |
| Turborepo ([environment variables](https://turborepo.dev/docs/crafting-your-repository/using-environment-variables)) | Task hash over declared inputs; strict env mode passes only declared variables to a task; `--summarize` shows a hash's inputs. | An undeclared variable read by a task gives a wrong hit (a preview URL restored into a production build); a task that tolerates a missing variable still hits. | The cached step's pod doesn't get the run's variables (§4); secrets are keyed by set/unset and generation (§4); stored key parts and `pl step key` (§9). |
| GitHub Actions cache ([dependency caching](https://docs.github.com/en/actions/reference/workflows-and-actions/dependency-caching)) | Explicit keys; scoped by branch, a pull request reads the default branch's caches but writes only its own; entries unused for 7 days are evicted; a 10 GB default size, configurable and billed beyond. | Poisoning through workflows that write the default branch's cache from untrusted input. | CI never writes CD entries (§8). Keys are derived, not written. Max age 7 days (§9). |

## 14. Overlap with what exists

- **`reuse: false`** (`src/sdk/src/core/steps.ts:141-145`, `StepDescriptor.NeverReused`,
  `Manifest.cs:142-143`) tells CI to always run a step. `cache: 'none'` says the same for CD. One flag
  for both is the likely end state; see §15.
- **CI's reuse** (`CiReuseService`) keys on (pipeline, tree, `codeHash`, step) and ignores input,
  which is why it needs the `ci-reused-reads-pull` check. Step caching keys on input, so a step that
  reads `input.pull` is keyed on it and needs no check.
- **CD stays self-contained.** CD doesn't read CI results ([ci.md](ci.md#cd-stays-self-contained)).
  The CD cache is per pipeline and filled by CD runs only (§8).

## 15. Open questions

- **CI.** Does step caching replace `CiReuse`? If it does, CI uses the same key and lookup with its
  own entries (it never writes CD's, §8), `reuse: false` becomes `cache: 'none'`, and `CiAttemptRef`
  becomes `ReusedAttempt`. Open as well: may CI read CD's entries (a pull request reading the default
  branch's cache, as in GitHub Actions)? If not, the two stay apart and the flag names should still
  match.
- **`Source.sha`.** Should whole `Source` input be keyed on its `tree` alone, which hits on an
  identical tree at another commit (CI's premise), or on `sha` too (as designed: every input value is
  in the key)?
- **The name.** `cache: 'none'` / `'reuse'`, or one flag shared with CI (`reuse: false`).
- **The filter's form.** On the step's input (`sourceView({ include, exclude })`, as designed) or in
  the mapper (`from.source.filter(…)`).
- **The index.** Computed while extracting (recommended) or from GitHub's trees API (§3.2).
- **Max age.** Whether a step may set more than 7 days, and whether the default should differ per
  kind of step.
- **Forcing a whole run.** Whether `pl run trigger` and reruns of a whole run get a `--no-cache`, or a
  step rerun and eviction are enough.
- **Queued attempts.** Whether a Scheduled attempt that hasn't started becomes a hit when an attempt
  with its key succeeds meanwhile (§6.4), or the duplicate run is accepted.
- **Ordering without data.** Whether reconcile also warns about a cached step in a stage after a
  `none` step that consumes nothing from it (§5.2), or the authoring rule is enough.
- **Images.** Registry garbage collection for `contentTag` images, and whether a hit should check that
  the image still exists.
- **View hashes.** Computed at scheduling from the parsed index, with `Advance` waiting while it
  loads (proposed, §3.4), or persisted per view on the source attempt at collection (no wait, but a
  view a later version adds gets no hash).
- **`gitHubSource`'s sha.** Narrow it to a full sha for every pipeline (a breaking SDK change, as
  proposed in §3.2), or only in pipelines that opted in.
- **Olve.Trains `build`.** Whether it stops stamping `source.sha` and naming its files after the
  version, so that `test` and `validate-shaders` can hit (§1, §5.5); the same question for the
  deployer's `build-cli` and its version.
- **Louder warnings.** Whether a reconcile warning about a cached step with secrets or `clusterAccess`
  should reach someone (a failed check on the opt-in commit, a notice) instead of only the binding's
  status (§5.2).
