# Caching: steps that reuse an earlier result

Status: designed, not built. The parts it builds on are there: file refs carry a content hash, and
directory refs are deterministic tars. CI reuses steps by identical tree ([ci.md](ci.md#reuse-by-identical-tree)).
Step reliability already compares inputs by content. The API change in [§8](#8-api-the-result-shows-the-cache)
needs Oliver's approval of the spec diff alone before any code is built.

## 1. Why

Where a push's time goes was measured on 2026-12-19 with `pl run critical-path` (succeeded runs
only; SHARE is a step's part of the summed critical path):

| Pipeline | Command | Runs | Per run | Largest shares |
|---|---|---|---|---|
| Olve.Pipelines v2 | `pl run critical-path "Olve.Pipelines v2" --from 400 --to 425` | 17 | 14m25s | beta-test 25.5%, build-cli (windows) 19.0%, publish-cli 14.1%, real-system-test 9.0%, publish-images 8.1%, promote 7.1%, deploy-prod 6.7%, test 3.2%, spec 2.4%, source 2.1% |
| Olve.Trains | `pl run critical-path "Olve.Trains" --from 250 --to 269` | 12 | 14m20s | stage-engine 32.1%, test 30.8%, visual-review 11.4%, publish-engine 7.2%, publish-itch 6.8%, build 5.2%, source 3.9%, web-image 2.5% |

For Olve.Pipelines most of a push's latency is deploys, tests against the deployed beta and
publishing: steps that act on the world or check it, which a cache must never skip. The work a cache
could reuse is at most about a quarter: build-cli (20.2% with the linux cell), test and spec. And
build-cli reads `ctx.run.version` into the binary, so its input differs on every run; it hits only
once the version stops being part of what it builds. For Olve.Trains the picture is different: test
(30.8%) and possibly stage-engine (32.1%) are large, and where their input is unchanged a cache
shortens a push.

CI already reuses a step on an identical tree ([ci.md](ci.md#reuse-by-identical-tree)). Over the
finished CI runs #ci212–#ci307 of Olve.Pipelines v2 (95 runs, 63 distinct trees, 31 pull requests;
read with `pl ci get --json "Olve.Pipelines v2#ci<n>"`), 54 of 499 step executions were reused and
only 11 ran again on a tree where the same step had already succeeded. The other 434 ran on a tree
that differed somewhere; how many of them had a step input that did not change was not measured. That
is the work a per-step key reaches and a tree key does not: the same steps across pull requests and
reruns. So caching's larger win is likely total compute rather than push latency.

Caching reuses an earlier result when a step's own input is the same.

The model follows Dagger's: a function's result is cached by its content-addressed inputs, and each
function sets its own cache policy (per-function cache control since Dagger 0.19.4, from the blog post
"Cache control for modules", March 2026).

## 2. The model: input → cache

A step's cache key is **derived from its input**. Nobody writes it by hand. It is made of:

- the step's version (`<id>.<version>`: image, input and output model versions, declared secrets,
  mappings, settings; `ManifestVersioning`), and the step or cell name;
- the values of the step's input, with every file compared by content ([§3](#3-content-addressed-inputs));
- the parts the server adds ([§4](#4-the-key)).

**The lookup is the server's own.** The scheduler already builds the step's `input.json` from the
pool (`AttemptInputBuilder`) and has the outputs of every earlier attempt. It hashes the key and looks
for a succeeded attempt of the same pipeline and step with the same key. Nothing runs to decide: no
pod, no secrets, no repo TypeScript. A hit makes a **reused** attempt ([§6](#6-a-hit-is-reused-never-skipped)); a miss
schedules the attempt as today.

```
input.json (from the pool) ──▶ key = hash(step version, cell, input by content, server parts)
                                   │
                    earlier succeeded attempt with this key?
                         │ yes                       │ no
                 Succeeded (reused, no Job)     Scheduled → Job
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
  `Attempt.InputHash` alone is not enough: it hashes the assembled `input.json`, origins included, and
  it is taken before external answers are added (the comment on `InputIdentity` there).

So a key on a step's whole input never hits for a source-based step, for two reasons. `Source` is
`{repo, sha, tree}` (`src/sdk/src/library/models.ts:5-8`), and `sha` changes with every commit. And
`tree` hashes every file of the repository, so any change anywhere changes it. File contents are
compared correctly already; what is missing is a way to depend on only part of the repository.

### 3.2 Per-file hashes from the source step

`gitHubSource` also outputs the repository's **index**: one entry per file with its path, mode and
git blob SHA, the values `git ls-tree -r <sha>` prints. Timestamps are no use: a checkout's
timestamps are when it was extracted, so a key on them would never hit.

Where the index comes from (an open choice, [§12](#12-open-questions)):

- **Computed while extracting** (recommended). `gitHubSource` fetches a tarball over HTTP and has no
  git (`src/sdk/src/library/github-source.ts:89-128`). A blob SHA is
  `sha1("blob " + length + "\0" + content)`, cheap to compute for each entry, and it gives exactly
  git's values without another API call. Symlinks get mode `120000` and their target as content, as
  in git. Submodules aren't in GitHub's tarballs, so they aren't in the index either.
- **GitHub's trees API** (`GET /repos/{o}/{r}/git/trees/{sha}?recursive=1`). One more request; GitHub
  truncates the answer past 100,000 entries or 7 MB.

The index is a file of the step's output (`index: fileRef()` on `Source`), not inline JSON: output
JSON is capped at 64 KB, and a repository of a few thousand files is larger.

### 3.3 Filtered views of `Source`

A step that needs only part of the repository takes a **filtered view** of `Source`: include and
exclude globs, like Dagger's directory include/exclude. Its key covers exactly the files it can read,
so the key is correct by construction: there is no list of dependencies that could be wrong.

```ts
export const testBackend = implement(step({
  name: "test-backend",
  image: "mcr.microsoft.com/dotnet/sdk:11.0",
  input: {
    source: sourceView({
      include: ["src/backend/**", "Directory.Packages.props", "global.json", "*.slnx"],
      exclude: ["**/*.md"],
    }),
  },
}), async ({ source }, ctx) => { … });
```

- **Declared on the step's input**, so the globs are part of what the step declares (they bump its
  version) and the manifest records them. The service applies them without running TypeScript. (A
  mapper form, `from.source.filter(…)`, recorded as a tagged mapping, is the alternative; see §12.)
- **The view's key** is the hash of the sorted `(path, mode, blob SHA)` entries the globs match, plus
  the globs themselves.
- **No `sha` in a view.** A view is `{repo, tree}`. A step that needs the commit takes `Source` whole
  (or the commit as its own input) and is then keyed on it. That is honest: its output may depend on
  the commit. This is CI's premise made explicit: CI's reuse leaves the input out because the input
  carries the commit (`src/backend/Olve.Pipelines/Pipelines/Ci/CiReuse.cs:5-9`).

### 3.4 What it takes in the server and the harness

- **File ref shape.** A filtered view's `tree` is a ref with a filter:
  `{run, step, attempt, path, sha256, include?, exclude?, contentHash}`. `sha256` stays the stored
  object's hash (the full tree tar, so downloads are still verified). `contentHash` is the view's key.
  `AttemptFileRefs` (`src/backend/Olve.Pipelines/Pipelines/Scheduling/AttemptFileRefs.cs:11-20`)
  recognises a ref by shape, so it learns the optional fields. The URL it hands the pod
  (`OLVE_FILE_URLS`) is the full tree's.
- **Delivery.** The pod downloads the full tree tar as today. `ctx.files.fetch` of a filtered ref
  extracts only the matching entries, so the step's filesystem holds exactly what its key covers. Open
  choice: assembling the view from content-addressed blobs instead (`blobs/<sha>`) skips the full
  download but costs one GET per file. The full tar is simpler, and repositories here are small.
- **Computing the view's key.** The scheduler is synchronous and the index is a stored file. The
  service reads a source attempt's index once, when it collects the result
  (`HarnessResultCollector`), and keeps the per-filter hashes the pinned manifest's views need on the
  attempt. Open choice: keep the parsed index instead and hash views when they are scheduled.
- **Reused outputs need no new delivery.** A reused attempt's output holds the origin attempt's refs,
  and a ref's storage key comes from its own run (`AttemptFileRef.StorageKey`). Consumers fetch from
  the earlier run as reruns and continues already do.
- **Retention pins referenced runs.** `RetentionPlanner.RunObjects` deletes an expired run's objects
  wholesale (`src/backend/Olve.Pipelines/Pipelines/Retention/RetentionPlanner.cs:197-201`), so a
  retained attempt's ref into it would dangle. The planner keeps every run whose files a retained
  attempt's input or output references, the way it keeps `PinnedRuns`. A lookup never reuses an
  attempt whose run retention is about to delete.

## 4. The key

What the server hashes, in canonical JSON (`CanonicalJson`):

| Part | Why |
|---|---|
| Pipeline and step (or cell) name | The cache is per step. A cell's axis values are in its name. |
| Step version | What the step declares. A change here clears its cache. |
| Code identity | The whole-program `codeHash` (below). |
| Input by content | Each input value; each file ref reduced to `path` + `sha256`, a filtered view to its `contentHash`. |
| Values from uncached steps, by origin | See below. |
| The step's config values | `ctx.config` entries (`StepDescriptor.ConfigEntries`, `Manifest.cs:136`) resolved from the run's config snapshot. A changed value doesn't bump the step's version, so the key has to carry it. |
| External answers | For a step with external inputs: the answers it runs with. Such a step is keyed after it is answered. |
| Image digest | For a step whose image comes from an earlier step (`imageFrom`, issue #205): the resolved digest, so a new image never reuses an old result. |

**Values from uncached steps are keyed by origin, not by content.** A value a `none` attempt
produced enters the key as that attempt's identity (run, step, attempt), not as its content. The
outputs of cached steps (run or reused) are keyed by content. This rule is what makes §5's guarantee
hold. A deploy's output is often byte-identical every run (`HelmRelease` is
`{release, namespace, image, url}`, `src/sdk/src/library/models.ts:43-54`), so keyed by content, the
smoke tests after it would hit.

**Code identity is the whole-program `codeHash`.** Every key includes the manifest's `codeHash`, so a
result made by older code is never reused. The cost is that any code change clears every step's
cache, a change to one handler included. A per-step code hash (the step's handler and what it
imports) comes later and keeps the hits of steps whose code didn't change.

**Not in the key:** secret values (the server never sees them; rotating a token doesn't clear the
cache), the run number, the version stamp, timestamps, the commit unless it is an input.

**A run fact read by a cached step is a hidden input.** Every handler can read `ctx.run.number`,
`attempt` and `version` (`src/sdk/src/ctx/types.ts:7-20`). A cached step whose output depends on
them would reuse a result made for another run. The deployer has three such steps: `build-server`
(`.pipelines/steps/build-server.ts:29-31`), `build-cli` (`build-cli.ts:66`) and `publish-chart`
(`publish-chart.ts:40`) all stamp `ctx.run.version` into what they make. The proposal: in a cached
step these properties throw on access ("step '<step>' is cached: its output can't depend on the run;
take the value as an input or declare `cache: 'none'`"); the alternatives are in §12. The file refs
a step writes still carry its run and attempt. They are compared by content, so that is harmless.

**Secrets are not in the key, so a step must not behave differently by whether one is set.** A
declared secret that isn't set leaves its env var unset, and a handler may check for it and do less
(`gitHubSource` fetches anonymously). A result made without the secret would then be reused after it
is set. Such a step either fails without the secret or declares `none`.

## 5. Defaults: cached, unless a step says `none`

- **A step that doesn't say is cached.** A step opts out with `cache: 'none'` (the name is still to
  settle; see §12). The service doesn't guess: declaring secrets or `clusterAccess` doesn't make a
  step uncached. `gitHubSource` declares a secret (`github-source.ts:71`) and is cached: it is pinned
  by its `sha`, and its token only grants access.
- **A user's own step with side effects must say `none`.** A custom deploy, publish or notification
  that forgets it is reused instead of run: the run shows it succeeded, and nothing happened. This is
  the price of the plain default, and the authoring docs say it where they introduce `cache`.
- **Library steps with side effects declare `none` themselves:** `helmDeployInCluster`,
  `helmDeployOverSsh`, `composeDeploy`, `mirrorToRepo`, the static-site deploys and previews, and
  `imageBuild` without `contentTag`. That last one tags the image with the run's version and passes
  it as `versionArg` (`src/sdk/src/library/image-build.ts:634,649-651`), so its output isn't a function
  of its input. `imageBuild` with `contentTag` is cacheable: its tag hashes the context and build
  recipe, and a hit skips its pod. Today it still starts the pod just to find the tag in the registry
  (`image-build.ts:652-660`).
- **Durations** (Dagger's TTLs) can come later; see §12.

**Nothing downstream of an uncached step hits.** A fresh attempt of a `none` step gives an output
unique to that attempt (§4), so every step that consumes it, directly or through other steps, gets a
new key and runs. In the deployer: `test` takes only `Source` and is cached; the smoke tests after
`deploy-beta` (`beta-test`) always run, because `deploy-beta` is `none`.

### 5.1 Steps that reach outside

A step whose result depends on something that isn't an input is cacheable only once that thing is
pinned. Otherwise it declares `none`:

- third-party APIs and live services it reads;
- floating package versions (NuGet ranges, npm without a lock file, `latest`);
- base images by tag (`FROM node:26`) instead of by digest;
- unpinned `apt-get install`.

Lock files (`packages.lock.json`, `bun.lock`, `package-lock.json`) and image digests make such a
step honestly cacheable: they are files in its filtered view. Renovate keeps them current.

## 6. A hit is "reused", never "skipped"

A skip propagates: a skipped step gives no result, and the steps that need its output are skipped
too. A hit is the opposite. It is a **succeeded attempt that references the earlier one**: its output
is the origin's output, so later steps consume it as if the step had run. Most tests have no output,
so reusing them costs nothing.

- **Only succeeded attempts are reused.** Failed, cancelled, obsolete and skipped attempts never are,
  a handler's `ctx.skip` included. `IsSettled` treats Succeeded and Skipped alike
  (`StageScheduler.cs:221`), so the lookup filters for Succeeded itself.
- **Chains resolve to the attempt that ran.** Reusing a reused attempt points at its origin, as
  CI's `CiReuse` does (`src/backend/Olve.Pipelines/Pipelines/Ci/CiRun.cs:159-160`).
- **In the scheduler.** `StageScheduler.Advance` decides `Schedule` as today. Under
  `RunSchedulingLock` it looks the key up and on a hit records a reused attempt
  (`AttemptService.RecordReused(run, step, key, origin)`): status Succeeded with
  `startedAt = finishedAt = now`, the origin's output, no Job. `when`, skip propagation and blocked
  steps apply first. A blocked step gets no attempt, reused or not.
- **Across runs.** A reused attempt counts as taking its step (`TookStep`, `StageScheduler.cs:190`),
  like any succeeded attempt. Cached steps have no side effects, so this changes nothing in practice;
  it keeps one rule.
- **Explicit actions always run.** A step rerun (`pl step rerun`) runs the step even on a hit. A
  rerun of a flaky test is a real test. Automatic retries never apply: a reused attempt can't fail.
- **Rollback.** `StepHistory` counts a reused attempt as its own run's build: the run took the stage
  with that result. A rollback reruns a cached step with its target's input, which may hit; that is
  harmless for a step without side effects.
- **Step reliability** leaves reused attempts out, as CI's reliability does: they say nothing about
  how the step behaves.
- **Logs and files** are the origin's. `pl step logs` of a reused attempt shows the origin's log under
  a line naming it.

## 7. Caching is not a no-op

A deploy of an image that is already deployed is a **no-op inside the deploy step**: the step checks
the live release and does nothing. That is not a cache hit. The deploy still runs, and its output is
still unique to its attempt, so the tests after it run too. The tests check the live system, and a
no-op deploy doesn't show that it is healthy.

`helmDeploy` doesn't check this today: it runs `helm upgrade --install` every time
(`src/sdk/src/library/helm-deploy.ts:484-500`). Making the library's deploys idempotent (compare the
live release's chart, values and image digests first) is a separate library improvement.

## 8. API: the result shows the cache

The cache is shown on the attempt, not inside output models. `PushedImage.cached`
(`src/sdk/src/library/models.ts:33-41`) stays as what it is: `imageBuild`'s own registry lookup
inside a run of the step.

For each attempt, the API and the run view show whether it was reused, a link to the attempt that
actually ran (`run #n`), when that attempt was evaluated, and when this run evaluated the step.
"Reused" is `reusedFrom` being set; a separate boolean would say the same thing twice. This run's
evaluation time is the reused attempt's own `startedAt`/`finishedAt`.

**The TypeSpec change, to be approved as a spec diff on its own first** (CLAUDE.md: a spec change
needs Oliver's approval of the spec alone). In `src/spec/runs.tsp`:

```tsp
/** The attempt that ran, which a reused attempt stands for. */
model ReusedAttempt {
  run: int32;
  step: string;
  attempt: int32;

  /** When the attempt that ran finished. */
  evaluatedAt: utcDateTime;
}

model Attempt {
  …
  /** Set when the attempt reused an earlier one's result instead of running. */
  reusedFrom?: ReusedAttempt | null;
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

`Attempt` is `runs.tsp:371`, `RunStep` `runs.tsp:184`. CI's `CiAttemptRef` (`src/spec/ci.tsp:97-102`)
is the same idea without the time. Whether `ReusedAttempt` replaces it depends on §12's CI question.

**Elsewhere:** the run view's tile says "reused from #412" with the link; `pl run get` prints
`succeeded (reused #412/test@1)`. Change notices are the usual `attempt` events.

## 9. Language-specific keys are extensions

Core stays language-agnostic: a key is the step's input by content. A finer key for one ecosystem is
a **key provider**: a packaged step that outputs a key and that a cached step takes as input. For
example, a .NET provider asks MSBuild for every file a build reads and the resolved package graph
from `project.assets.json`. It belongs with the roadmap's packaged steps and a public `defineStep`,
in a later version. Nothing in the server knows about it.

## 10. Steps that run in an image built in the run

A step whose image comes from an earlier step of the run (`imageFrom`, issue #205, designed
separately) is keyed on the resolved image digest as well (§4). Together with a cached `imageBuild`
under `contentTag`, a build-image stage in front of a pipeline costs no pod when the image hasn't
changed, which is what #205 asks for.

## 11. Overlap with what exists

- **`reuse: false`** (`src/sdk/src/core/steps.ts:141-145`, `StepDescriptor.NeverReused`,
  `Manifest.cs:142-143`) tells CI to always run a step. `cache: 'none'` says the same for CD. One flag
  for both is the likely end state; see §12.
- **CI's reuse** (`CiReuseService`) keys on (pipeline, tree, `codeHash`, step) and ignores input,
  which is why it needs the `ci-reused-reads-pull` check. Step caching keys on input, so a step that
  reads `input.pull` is keyed on it and needs no check.
- **CD stays self-contained.** CD doesn't read CI results ([ci.md](ci.md#cd-stays-self-contained)).
  The CD cache is per pipeline and filled by CD runs only.

## 12. Open questions

- **Durations and garbage collection.** TTLs per step; a maximum age for reuse; and what happens when
  a reused output's files or images are gone (files: retention pins them, §3.4; images: a registry
  can delete a `contentTag` image, so a hit on an image the registry no longer has should miss,
  which needs a check the server can make, or a TTL).
- **CI's reuse.** Does step caching replace `CiReuse`? If it does, CI uses the same key and lookup
  (scoped to CI runs, so CD stays self-contained), `reuse: false` becomes `cache: 'none'`, and
  `CiAttemptRef` becomes `ReusedAttempt`. If not, the two stay apart and the flag names should
  still match.
- **`Source.sha`.** Left out of filtered views (as designed in §3.3), or kept and never hit. And
  should whole `Source` input be keyed on its `tree` alone, which hits only on an identical tree
  (CI's premise), or on `sha` too?
- **The name.** `cache: 'none'`, or one flag shared with CI (`reuse: false`).
- **The filter's form.** On the step's input (`sourceView({ include, exclude })`, as designed) or in
  the mapper (`from.source.filter(…)`).
- **The index.** Computed while extracting, or from GitHub's trees API (§3.2). The view's key:
  per-filter hashes kept at collection, or the parsed index kept and hashed at scheduling (§3.4).
- **Run facts in cached steps.** Throw on access to `ctx.run.number`/`attempt`/`version` in a
  cached step (proposed, §4); treat a step that reads them as uncached (only known at run time, so
  its result is recorded as not reusable rather than caught at describe); or take them away from
  every handler and require the version as an input (mapped from the run, so the key includes it and
  such a step never hits across runs). The deployer's `build-server`, `build-cli` and
  `publish-chart` read `ctx.run.version` today.
- **Forcing a run.** Whether `pl run trigger` and reruns of a whole run get a `--no-cache`, or a step
  rerun is enough.
