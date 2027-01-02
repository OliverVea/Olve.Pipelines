# Olve.Pipelines v2: roadmap

What is being worked on next, agreed with Oliver, and the known gaps. The design it builds on is
[pipelines-v2.md](pipelines-v2.md), [pipeline-config.md](pipeline-config.md),
[external-inputs.md](external-inputs.md) and [caching.md](caching.md). What stands between it and other people running it: [public-readiness.md](public-readiness.md).

## State

- **v2 is the only Olve.Pipelines.** Prod serves on `pipelines-private.ovea.pro`, beta on
  `pipelines-beta.ovea.pro`, webhooks on `pipelines-hooks(-beta)`. Development is on `main`; every
  push deploys beta, runs `beta-test` (the unit suite plus beta's `v2 test fixture`, whose steps wait
  for a callback and a poll), then deploys prod.
- **No homelab dependencies**: sign-in is the bundled Dex (GitHub connector,
  `auth.allow.users: [OliverVea]` enforced by the server, device flow for `pl`), cluster access is
  `InCluster`, telemetry is standard OTLP (`none` on both instances).
- **Prod's config document** is [prod-config.example.yaml](prod-config.example.yaml): the server
  image is built to `registry.ovea.pro` and released to ghcr by digest, the harness goes to ghcr
  through the Hub cache, npm publishing is on (`next` on publish, `beta` on promote),
  `build.runtime: jit`.
- **Every repo runs on v2**: Olve.Homelab, Olve.Auth (was Olve.Authentik), Olve.AgentRuntimeManager, Olve.Trains,
  crafty, QuestionBank, homelab-dashboard, Olve.SlimeRepublics, Olve.Template.Api, and the deployer.
  crafty's `deploy` and `verify` are blocked because crafty itself is taken down (no release in
  `apps`, only its backups PVC); unblocking both brings it back.
- **Retention** deletes for real on both instances: prod on the defaults (183 days and keep 20),
  beta on 14 days and keep 3, the deployer on its own `retention` (30 days, keep 50).
- **Local checks**: `tools/check.sh` runs what the deploy checks; a pre-push hook gates `git push`
  on it.
- Shipped in 2.1: the spec-first API, `pl dev run --from`, the cached `imageBuild` (`contentTag`
  hashes the build recipe), step destination links, every quality-inventory item, step reliability,
  config editing as a form generated from the schema, matrix steps
  ([matrix-builds.md](matrix-builds.md)), and secret masking in step logs.

## Next

1. **Caching.** Spend less time redoing work that hasn't changed. Start from where the time goes
   (`pl run critical-path`), then:
   - **Output caching** ([caching.md](caching.md)): a step's cache key is derived from its input
     (step content, input values with files compared by content, and parts the server adds), and
     the server looks it up in its own record of succeeded attempts. A pipeline opts in; then a step
     is cached unless it declares `cache: 'none'` (the library's deploys, `mirrorToRepo`), and
     nothing downstream of a fresh `none` attempt hits. `gitHubSource` outputs per-file hashes, and a
     step that needs part of the repository takes a filtered view of `Source`, so its key covers the
     files it reads. A hit is a reused attempt (succeeded, linked to the attempt that ran), never a
     skip.
   - **Build caching**: `imageBuild` reuses kaniko layers from `cacheRepo` (by default next to a
     pushed image).
   - **Dependency caches are not planned.** In a gVisor step pod, downloading is the small part of
     an install: `npm ci` of the frontend takes 5.2 s cold and 3.4 s with nothing to download,
     `dotnet restore` of the server 9.3 s and 5.3 s. A package proxy would save 2 to 4 s a step;
     the rest is unpacking, which only skipping the step saves.
   - **BuildKit** in place of kaniko, which is no longer developed: faster builds, parallel stages
     and `RUN --mount=type=cache`. Rootless BuildKit needs user namespaces and relaxed
     seccomp/AppArmor, which the gVisor step pods and PSS baseline don't give, so it is likely a
     long-running builder service with its own volume that steps send builds to. That is an
     infrastructure and security decision first.
2. **Step images from the run** ([step-images.md](step-images.md)): a step runs in an image an
   earlier step of the run pushed (`image: fromInput("build")`), pinned by digest, with pull
   credentials from the pipeline's own secrets.
3. **Packaged steps** with a public `defineStep(def, impl)`:
   - Built-in steps use the same API: internal tooling = public tooling. The closed `StepKind`
     list goes away.
   - Every step is versioned by its bundled code + config.
   - Steps carry provenance (package, version, author, repository, docs; optionally verified npm
     provenance).

## After the rollback simplification

The next part of the vision. These are ideas, not designs: each needs design work, and Oliver's yes
on it, before anything is built. They touch preemption, scheduling, the helm steps and rollback, so
they build on the rollback simplification (Olve Platform's PR in flight) and come after it lands.
Oliver decides the order.

1. **Safe cancellations.** A cancel lets the running step finish, then stops the run. A cancel is
   hard today: the attempt is marked Cancelled, its Job is deleted and the pod is killed after the
   grace period, which can leave a helm release pending-upgrade or a VM half-installed.
2. **Step cleanup definitions.** A step says how to clean up after it is interrupted, the way it can
   override its rollback action. Library steps ship their own, such as the helm steps clearing a
   pending-upgrade release.
3. **Baking.** After a deploy, a build soaks for a while before it counts as good or is promoted.
4. **Rollback after baking.** A build that goes bad while it bakes is rolled back.
5. **Automated rollback.** A failing check starts a rollback by itself. The simplified rollback
   requires `--build`, so an automatic one needs a rule for picking its build (for example the last
   build that finished baking in those stages); that rule is Oliver's decision.

Oliver's caveat on baking and rollback: it clashes with the pipeline layout, or it creates many
small separate stages where odd things can happen when several builds go through the pipeline at
once.

## npm trusted publishing

The SDK reaches npm through npm trusted publishing: `publish-sdk` and `promote` dispatch the
`npm-publish` GitHub workflow with `NPM_DISPATCH_TOKEN` (a fine-grained token with Actions write
only) and wait for it. The workflow checks its inputs before npm (tag, commit on `main`, the next
version, the pipeline's files digest, and `src/sdk` unchanged on `main` as fetched at publish time)
and publishes with OIDC; a rollback moves the dist-tags best-effort and never waits on GitHub.

Limits:
- Actions write also lets a token holder re-run old runs (the workflow refuses any attempt but the
  first), delete runs and disable the workflow. The Actions history is therefore no record of what
  was published; npm's provenance on each version is.
- Runs go one at a time in one concurrency group, in dispatch order, so a late dist-tag run can't
  undo a newer one. GitHub keeps one pending run per group and cancels an older pending one; its
  step then fails, or in a rollback warns.
- A dispatch whose answer is lost is looked for by its request id until the step's deadline, and
  cancelled if found then. A run GitHub lists only after that last look runs unattended; the
  concurrency group still orders it, and `npm view @olivervea/pipelines dist-tags` shows where the
  tags ended.

What is left to switch it on:

- the GitHub environment `npm-publish` (`main` only) and `NPM_DISPATCH_TOKEN` set with `--expires`;
- `action=verify` on `main`, then the trusted publisher on npmjs.com (workflow `npm-publish.yml`,
  environment `npm-publish`, npm publish and npm dist-tag allowed) and a first real publish within
  its two days;
- the OIDC exchange probe: whether npm refuses a missing or mismatched environment claim;
- "Require two-factor authentication and disallow tokens" on the package, and `NPM_TOKEN` revoked
  and deleted;
- Olve.Utilities' packages (`typespec-csharp`, `olve-session`) moved the same way by their owner.

## Parked

Not planned; picked up only when a need shows.

- Config UI: preview a change before saving, the effective pipeline on the overview (which `select`
  branch is chosen), the run's pinned config in the run view, every case in the manifest view.
- Manifest preview of a `.pipelines/` change before pushing.
- Event-stream filtering, OpenObserve metrics, tags.
- Problem types lifted into Olve.MinimalApi.
- External inputs' open ideas (`at`, another run): [external-inputs.md](external-inputs.md).
- Per-pipeline ServiceAccounts (steps declare their namespaces; a Role scoped to them), modelled
  permissions and roles.
- Rollback, next pieces after manual `pl rollback --until-stage` and steps' own rollback actions
  ([rollback.md](../setup/rollback.md)): a declarative refusal an action can make at planning time
  (today an action refuses only when it runs, failing the rollback run with the cut stage's steps blocked);
  rollback across pipeline versions; recording which secrets were set per attempt, so a rollback
  knows whether its target ran with a secret that is now unset.
- Approval and rollback, rollback monitoring: a deploy step declares what healthy means and for how
  long (`monitor: { forSeconds, checks, onBreach: "rollback" }`, checks as typed library pieces);
  the service runs the checks after the step succeeds, and a breach reruns the deploy with the last
  healthy build's recorded input.
- Teardown: every step states its teardown (library deploys bring theirs: `helm uninstall`, compose
  stop), and deleting a pipeline runs them forward in stage order on the active version, each fed the
  step's last successful output; data stays.
- A Triggers page in the UI.
- A default `{repo, sha}` mapping for `gitHubSource` (every pipeline writes the same mapper).
- Docs and v1-residue cleanup (e.g. the `olve-pipelines-minio` secret name).
- Pluggable runtimes (`kubernetes | docker | process`), Gitea / Forgejo sources.
- Bringing crafty back: unblock `deploy` and `verify`, then run it.

## Known gaps

- Switching back to a version whose binary retention removed fails at launch (only a version no
  retained run used, after the build grace).
- A failure handler whose dispatch is lost to a crash between the run failing and its Job being
  created is not retried (handlers are best-effort).
- Step reliability: the failure kind is counted but not shown on an attempt; matching executions
  across runs needs upstream files to be byte-identical, so non-deterministic artifacts (tarballs
  with mtimes) leave later steps unmatched between runs.
- `JobQueueService` and `JobLogService` are named after Jobs but serve attempts.

## Design rules agreed

- Never branch on config inside a step. Use `select`, so each step declares only what it uses.
- Configure a step's implementation through a small, stable contract (thin step plus a service
  behind it), so a bad implementation is fixed without editing pipelines.
- Verify early, build once, promote the same artifact.
- Defaults should just work for a fresh self-hosted install, but secure by default comes first.
