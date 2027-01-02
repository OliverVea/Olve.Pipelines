# Rollback as a forward run

**Status: proposed, not built.** Oliver asked for this on 2027-01-02. It replaces the rollback
described in [Rolling Back](../setup/rollback.md) (`Pipelines.Rollbacks`, `src/spec/rollbacks.tsp`).
Nothing here is built until Oliver approves the [approval table](#approval-table). The TypeSpec
below is a proposal and `src/spec` is not changed.

## The model

Rolling back **until a stage** starts a new run of an older build (the **target**). The run starts
at the cut stage and goes forward like any run. For `pl rollback web-shop --until-stage beta --build 41`
that is Beta, Beta tests, Prod, Prod tests and Release, with build #41's packages and images.
Nothing is rebuilt: every step before the cut counts as done, with the outputs #41 recorded.

For an incident, cut at Prod. Then only Prod and the stages after it run. There is no option to
skip tests.

While it runs, the rollback run goes first at and after the cut. Deploys of other runs there are
stopped from being promoted any further, and the rollback deploys over whatever was mid-deploy.
Afterwards the cut stage's steps stay **blocked** (the ordinary step block). Unblocking a step lets
whatever is waiting at the stage take over again, including the build that was mid-deploy when
the rollback started.

### Why

The rollback on main reruns each step after the cut, one at a time, with the input the target ran
that step with (`RollbackPlanner.Rerun` reads the target run's succeeded attempt of the step). A
step the target never ran successfully is refused: `build #{target} never ran it successfully`.
Take build A, superseded at Beta by B. A never finished Beta, so no plan can ever take Beta back
to A, and "roll back B and keep A" is impossible.

A forward run has no such refusal. The target only has to have finished the stages **before** the
cut, which is normally just its build. The forward run then runs every later stage from those
outputs, as A's own run would have done if B had not superseded it.

### What it looks like

```text
$ pl rollback web-shop --until-stage beta --build 41
Roll back web-shop until stage beta with build #41 (9b1e0d4, v7)?
Runs beta, beta-test, prod, release from build #41's outputs (nothing is rebuilt).
Runs deploying at or after beta (#43, #44) stop there and wait at beta.
Blocks stage beta's steps: deploy-beta, publish-images.   [y/N] y
Started rollback run web-shop#45.
Lift the blocks when you are done:
  pl step unblock "web-shop/deploy-beta"
  pl step unblock "web-shop/publish-images"
$ pl wait run "web-shop#45"
```

## Behaviour

### Starting

`POST …/rollback {untilStage, build}` does these things in one go, under `RunSchedulingLock`:

1. **Checks the request** (4xx, nothing changes):
   - 404: the pipeline doesn't exist.
   - 400: the build is not a run, or it is a rollback run.
   - 400: `untilStage` names no stage of the target's version.
   - 409: another rollback run of the pipeline is running. This is kept as it is.
   - 409: the target did not finish the stages before the cut.
   - 409: the target's version or compiled pipeline is gone.
   - 400: the target's input excludes the cut stage (a `deployTo=beta` build cut at Prod).
2. **Blocks** every step of the cut stage (`StepBlockService.Block`, as `RollbackService.BlockCut`
   does today).
3. **Stops the runs in flight** at or after the cut ([below](#runs-in-flight)).
4. **Starts the rollback run** (`RunStartService.StartRollback`). As today it is explicit (no
   de-dup), and it starts on a disabled pipeline and during a drain, so an incident can always be
   fixed.

The reply is the new run. The request has nothing left to go stale: the build and the cut are all
it takes. So the `steps` field, its "what is deployed changed since the plan" 409 and the
plan/execute split have no job left ([API](#the-smallest-api)).

"**Finished the stages before the cut**" means the same as the stage barrier in the target's run.
Every step of every stage before the cut is, in the target run's pool (`RunPool.Get`), produced (a
succeeded attempt, even an earlier one than a failed rerun), skipped (its latest attempt), or
excluded by `when`. That is what `StageScheduler` needs before it moves past a stage. The 409 names the first step that fails the check:
`Build #40 didn't finish stage package: 'build-server' failed there.`

### Version and config: the target's

**Recommendation: the run pins the target's version, input and config**, as
`RunStartService.StartRollback` does today (`runs.Create(pipelineId, target.VersionId, target.Input, …,
configSnapshot: target.ConfigSnapshot, config: target.Config, …)`), and as continue and step rerun
keep a run's pinned version and config (`Run.ConfigSnapshot`: "Continues and step reruns keep it").

- **Why the target's.** The outputs it reuses were produced by the target's version: their models,
  the `codeHash` of its handlers, the mappers wiring stage to stage. Running later stages on the
  current version would feed old outputs into new mappers and models, and would need a
  compatibility check that doesn't exist. The target's config is what those outputs were built
  against (hostnames, registries, chart values).
- **What still comes from now.** Secrets are current values, as for every run (they live in the
  K8s Secret, not in run state). Cluster capacity and images by tag are current too.
- **Simpler launch.** `AttemptLaunchService` loads the target run for each rollback step to get its
  plan and config (`configRun = target`). When the run pins all of it, that branch goes, and a
  rollback attempt launches like any attempt.
- **Across versions.** The `"a rollback only goes back within one pipeline version"` refusal is
  there because a rerun mixes the target's inputs with steps of whatever version the stage last
  ran. A forward run is one pinned version from the cut on, like any older-version run that carries
  on after a switch (`StageScheduler`: "Runs on any version carry on once a switch is complete").
  **Recommendation: drop the refusal.** The cut is named in the target's version
  (`RollbackCut.Resolve`). The block goes on the cut stage's steps in the target's version and on
  the matching stage in the active version (`RollbackCut.IndexIn`: same id, else systemName, else a
  shared step name), so newer runs are held too. The limit: a step that only exists in a newer
  version (a new stage after the cut) is not run and not undone. *Open question 1.*

### How the run gets its upstream outputs

**Recommendation: read through, no copies.** Today `RunPool.Get(step)` reads the run's own
attempts (`attempts.ListForStep(runId, stepName)`). For a rollback run, a step in a stage before the
cut reads the **target run's** attempts instead: its latest succeeded output, skip or exclusion,
exactly as the target's own barrier saw them. `AttemptInputBuilder` then builds each later step's
`input.json` from the tagged mappings as for any run. On the target's version, a step the target
already ran gets the same input it recorded.

- File references in those outputs already name the target's run
  (`{run, step, attempt, path, sha256}`), so they resolve unchanged.
- **The alternative was copying** the target's pre-cut attempts into the new run as Succeeded
  attempts. That would duplicate records, make step history count the copies as runs of the step,
  and need a "copied from" marker. Read-through needs none of that.
- **Retention** must then keep the target run while a kept rollback run reads from it. Add the
  targets of retained rollback runs, and the earlier rollback runs a rollback action's
  `$rollback.target` came from, to `RetentionPlanner`'s pinned runs (`PinnedRuns`).
- **The run view** shows the stages before the cut as coming from the target. The run's `rollback`
  field says which build (`RunRollback.target`, below). The UI can render those stages from the
  target run's view, with no new field. *Open question 6.*

### Scheduling the rollback run

`RollbackScheduler.Advance` (stepping through planned steps in reverse) goes. The rollback run is
driven by `StageScheduler` like every run, with four differences, all keyed on `Run.Rollback`:

1. **Stages before the cut are done.** The pool reads them from the target (above), so the barrier
   passes them without scheduling anything.
2. **It ignores step blocks** (the `run.Rollback is null` check in `StageScheduler` stays). This is
   what lets it through its own block on the cut stage. *Open question 4* asks whether it should
   still honour a block an operator set by hand on a later step.
3. **It is never overtaken or superseded.** `OvertakenBy` filters `r.Rollback is null` on the
   *newer* run, so a rollback run never supersedes another run, but nothing protects the rollback
   run itself: today it is safe only because `RollbackScheduler` drives it. `StageScheduler` gets a
   guard: a rollback run skips the `OvertakenBy` check. `JobObsoletionService` already lets a
   rollback attempt win and cancels a normal attempt that loses (`cancelled: rollback run #R`); that
   stays.
4. **It runs during a drain.** `StageScheduler` starts work only while the activation is
   `Active` (`canStartWork`). A rollback run is exempt, as `StartRollback` already lets it start
   during a drain.
5. **While it runs, every normal run is held at the cut**, whatever the blocks say
   ([Runs in flight](#runs-in-flight)).
6. **Side-effect steps may run their rollback action** (next section).

A failed step fails the run at the stage barrier, as in any run.

### Steps with side effects: the rollback action

**Keep `implement(…, { rollback })`**, with a narrower rule: **a step runs its rollback action
only when the target build already ran it successfully**, in its own run or in an earlier rollback
run with the same target. **Otherwise it runs its handler**, as the target's own run would have.
The earlier rollback runs count so that a second rollback to A, after a first one released A, runs
the action and does not release A again. `$rollback.target.output` comes from that newest success.

Why publish-style steps still need the action, from the pipelines on main:

- `promote` (stage `release`, after Prod) moves release tags, moves npm dist-tags strictly
  (`moveDistTags`: it throws without `NPM_DISPATCH_TOKEN` and waits for the npm workflow) and
  creates the GitHub release (`githubRelease`). `githubRelease` reuses a release that exists (it
  looks it up by tag first, and takes a 422 as "exists"), but only a **new** release is made latest
  (`make_latest` is sent on create). So rerunning the handler for a build released once would not
  make its release the latest again, and would fail the rollback when npm or its token is away. The
  action (`promoteTo(…, 'rollback')`) moves the dist-tags best-effort and marks the existing release
  latest (`markLatestRelease`). Every rollback until Beta or Prod of `Olve.Pipelines v2` reaches
  this stage.
- That case is real but narrow: `promote`'s handler could be made idempotent instead (mark an
  existing release latest, tolerate npm being away). *Open question 9* asks whether to do that and
  drop the action altogether. `publish-sdk` and `imageBuild` (below) would then need cuts at or
  before `package`/`build` to be refused or to rebuild.
- For a target that never reached `release` (A, superseded at Beta), no release exists to mark as
  latest, so the action would fail. Releasing it for the first time is correct, so the handler runs.
  That is the reason for the narrower rule.
- `publish-sdk` (stage `package`) and `imageBuild`'s action (keep the image by digest, no rebuild)
  run only when the cut is at or before their stage. The target has always finished everything
  before the cut, so it ran them, and their actions keep working as they are.
- `publish-images` (stage `beta`) and `publish-chart` (stage `release`) have no action. Rerun, they
  move the prerelease tag back to the target's image (correct), and publish a chart versioned as
  the **rollback run's** version stamp (`chartVersion(ctx.run.version)`) that defaults to the
  target's image. That is the same as today's rerun. It is correct (the newest chart points at what
  runs), and the chart version is new.

What the action gets:

- **Input:** the input built from the pool, which is the target's recorded input on the target's
  version. No change.
- **`rollback.target`** `{run, version, output}`: the target's recorded output of the step. No
  change in shape. Under the narrower rule a success always exists when the action runs (`output` is still
  undefined for a step that records none).
- **`rollback.current`: propose to drop it.** Neither `.pipelines`, `.pipelines-test` nor the
  library reads it. It is only printed in the harness log line (`src/sdk/src/harness/main.ts:289`).
  It also needs `StepHistory`, which goes (below). It is computed today from "the build the step
  last succeeded with". In a forward run that is ill-defined, because a later stage hasn't run yet
  when the run starts.
- **When it is computed:** at launch. `AttemptLaunchService` reads the target's attempt of the step
  and adds `$rollback` to the delivered `input.json` only. This replaces the `Context` string frozen
  into `RollbackStep` at plan time. `Attempt.Input` stays the built input, as today.
- The harness mode `rollback <step>`, `olve-dev rollback` and `testHandler(…, { rollback })` stay.
  Only `current` leaves their context.

### When a test fails on the old build

The run fails at that stage's barrier, as any run does. Nothing after it runs, the cut stage's steps
stay blocked, and `onFailure` handlers of the pinned manifest fire as for any failed run
(`FailureHandlerService` acts on every Running → Failed run). The stages the rollback already
deployed **stay on the target**. For a cut at Beta where Beta tests fail on #41, Beta runs #41 and
Prod stays on the build it had, possibly the bad one, because a failed barrier stops the run.

- That is the reason to cut at Prod for an incident. The target (the last good build) already passed
  Beta and its tests in its own run, and only Prod and Prod tests run.
- **Recovery:** run a rollback again, with the same build or another. **Recommendation: a rollback
  run stays un-resumable** (`RunContinuationService` refuses rerun and continue of a rollback run
  today). A rerun of one step would also hit the active-version check whenever the target's version
  is older. *Open question 5.*

### Runs in flight

A run is **in flight past the cut** when it is Running and took a step at or after the cut (today's
`RollbackScheduler.Preempt` test: `after.Any(TookStep)`). When the rollback starts:

1. Its attempts at or after the cut that have **not started** (Scheduled, Waiting) are cancelled
   (`cancelled: rollback run #45`), as today.
2. Its attempts there that are **running** finish. **Recommendation: wait, don't cancel.** A hard
   cancel kills the pod after the grace period, which can leave a helm release pending-upgrade.
   That is what the roadmap's "Safe cancellations" fixes, and when it lands this becomes a safe
   cancel. `pl run cancel` and `pl step cancel` stay hard, and their Jobs are still deleted in the
   foreground.
3. **The run is rewound to the cut and held there, not cancelled.** This is the main behavioural
   change (today it ends `Cancelled`). Every attempt of the run at or after the cut that was created
   before the rewind no longer counts as settled, **even a succeeded one**. Without that,
   `StageScheduler.IsSettled` would skip B's Beta redeploy after unblock, because the input hash
   matches its succeeded `deploy-beta`. Once its running attempts end, the run's first unfinished
   stage is the cut stage. That stage is blocked, so the run is held there (`Run.HeldAt`), Running.
   This needs one internal field on `Run`: the time of the rewind and the cut it went back to
   (**`Run.RewoundAt`**, persisted in `run.json`, not in the API). `IsSettled`, `RetryDue` and
   `Cascade` then treat attempts at or after the cut that are older than it as stale, as they treat
   attempts older than `ResumedAt` today.
4. **While the rollback runs, every normal run is held at the cut**, whatever the blocks say:
   `StageScheduler` does not schedule a normal run's step at or after the cut while the pipeline has
   a Running rollback run, and sets `HeldAt` to the cut stage's step, as a block does. A step rerun
   or a continue at or after the cut is a 409 meanwhile
   (`Rollback run #45 is running at stage beta; wait for it (pl wait run).`). When the rollback run
   ends, for any reason, the held runs are advanced; those still blocked stay held by the block.
   So an early unblock can't race the rollback, the rewind happens once (at the start), and
   `RollbackScheduler.HandleAttemptAdded` goes. A run on a third version whose cut steps have other
   names is held the same way; for afterwards, the block also goes on the matching cut steps of the
   versions of the runs it rewound.

**Does the rollback wait before it starts?** Today it schedules nothing while *any* attempt at or
after the cut runs (`RollbackScheduler.Busy`). That makes an incident rollback at Prod wait for an
unrelated Prod test, or later a bake, to finish. **Recommendation: drop `Busy`.** `JobRunner`
already allows one InProgress attempt per (pipeline, step), and counts a stopping attempt's key as
busy until its pod is gone (`StoppingKeys`). So the rollback's `deploy-prod` starts only once B's
`deploy-prod` pod is gone. That is the overlap that matters, and it is kept without `Busy`. The gap
is a step renamed between the two versions, whose Jobs don't share a key. *Open question 2.*

### Block and unblock

- **Set:** every step of the cut stage, at the start, with the ordinary step block. This is
  unchanged (a matrix step by its own name; for a stage in a `select`, the case resolved in the
  target's version). Later stages are not blocked, as today: a run gets past the cut only through it.
- **Lift:** `pl step unblock "<pipeline>/<step>"`, one per step, as today. The server lifts nothing
  by itself. Nothing re-promotes by itself.
- **After unblock:** the held runs at the cut resume (`HandleBlockedStepsChanged` → `Advance`).
  Latest-wins applies among them: the newest held run runs the step, and older ones are superseded
  (`OvertakenBy`, `JobObsoletionService`). The rollback run never counts as newer
  (`r.Rollback is null`).

| State at unblock | What runs |
|---|---|
| B was deploying Beta or Prod when the rollback started; nothing newer | B (rewound) redeploys from Beta forward: Beta, Beta tests, Prod, … |
| B rewound, and C (pushed during the rollback) held at Beta | C runs Beta (newest wins); B is superseded |
| B had finished (Succeeded) before the rollback | Nothing: a finished run isn't rewound. The next push deploys |
| A run failed at Prod before the rollback | Nothing: only Running runs are rewound |
| Unblocked while the rollback run still runs | Nothing until the rollback run ends; then as above |

- **A refused request blocks nothing** (it is a 4xx). Today a refused plan still blocks the cut
  stage ("block anyway?"). With the refusals reduced to "this build can't be run from here", there
  is nothing useful to hold, and `pl step block` does that on its own. *Open question 3.*
- **Blocks add up**, as today: a later rollback with another cut adds its own stage's steps.

### One rollback per pipeline

Kept: while a rollback run is Running, `POST …/rollback` is a 409 that changes nothing:
`Rollback run #45 is running; wait for it (pl wait run) and roll back again.` The text changes from
`pl wait rollback` to `pl wait run`. A new rollback after a finished one simply starts.

## The smallest API

What a forward rollback needs: **pick a build and a cut stage, start a run of that build from the
cut, block the cut stage.** Everything else is a run or a block, and those have their operations.

### Before (main)

| Operation | Models |
|---|---|
| `GET /api/pipelines/{id}/rollback/plan?untilStage=&build=` → `RollbackPlan` | `RollbackPlan`, `PlannedRollbackStage`, `PlannedRollbackStep`, `RollbackAction`, `RollbackCandidate`, `RollbackCut`, `StageView` |
| `POST /api/pipelines/{id}/rollback` `{untilStage, build, steps}` → `RollbackResult` | `RollbackRequest`, `RollbackExpectedStep`, `RollbackResult` (`started` \| `nothingToDo` \| `refused`) |
| `GET /api/pipelines/{id}/rollback` → `RollbackStatus` | `RollbackStatus`, `RollbackRun`, `RollbackRunStep` |
| `RunSummary.rollback: RunRollback {cut, reverts}` | `RunRollback` |
| Events `rolled-back`, `rollback-failed` | `RolledBack`, `RollbackFailed` |

### After

```tsp
/** Where a rollback cuts the pipeline: the stage in the target's version, and the steps it blocked. */
model RollbackCut {
  ...StageView;
  versionNumber: int32;
  steps: string[];
}

/** Roll back until a stage with an older build. */
model RollbackRequest {
  /** The stage's systemName or id in the build's version; a systemName wins when a value matches both. */
  untilStage: string;

  /** The build to run from the cut: it must have finished the stages before it. */
  build: int32;
}

/** What makes a run a rollback run. */
model RunRollback {
  cut: RollbackCut;

  /** The build it runs from the cut; the stages before the cut are that build's. */
  target: int32;
}

@tag("Rollbacks")
@route("/api")
interface Rollbacks {
  /**
   * Blocks the cut stage's steps (ordinary step blocks) and starts a rollback run: a run of `build`, on its version and
   * config, from the cut stage forward. Runs deploying at or after the cut stop there and wait at the cut stage.
   * 409 while another rollback runs, or when the build didn't finish the stages before the cut.
   */
  @summary("Roll back")
  @post @route("pipelines/{pipelineId}/rollback") execute(
    @path @format("uuid") pipelineId: string,
    @body body: RollbackRequest,
  ): Run | NotFound | BadRequest | Conflict | ServiceUnavailable;
}
```

One operation and three models (two of them trimmed), down from three operations, two events and
about twenty models. `StageView` stays (the UI's manifest uses it). The reply reuses `Run`, as `cancel` and
`continue` do.

- **Picking a build** uses `GET …/runs` (the build list) and the run's own view. A build that
  can't be run from the cut gets a 409 with the reason. There is no separate candidates list.
  *Open question 7* covers the UI dialog.
- **Status** is the run: `GET …/runs/{number}`, `pl wait run`, and the `run` and `attempt` events.
  The newest rollback run is the newest run with `rollback` set.

## Inventory: kept, changed, removed

| Piece on main | Fate | Why |
|---|---|---|
| `RollbackPlanner` (plan, per-step "go back only if older" rule, `Ran`, `History`, reference plan) | **Removed**, replaced by a validation of about 60 lines in `RollbackService` | There is no per-step decision left: every stage from the cut on runs |
| Refusal "a step the target never ran successfully" | **Changed** to "didn't finish the stages before the cut" (409) | Only stages before the cut must be done; this removes the superseded-at-Beta case |
| Refusal "run / version / compiled pipeline gone" | **Kept** (409) | Still can't run it |
| Refusal "config snapshot gone" | **Removed** | The run pins `Run.Config`, the effective config already stored on the target run, not the snapshot file |
| Refusal "another pipeline version" | **Removed** (recommended) | One pinned version from the cut on; *Open question 1* |
| Refusal "input missing / not JSON" | **Removed** | Inputs are built from the pool, not read back from attempts |
| Refusal "image is a built tarball" | **Removed**, to verify | `image-build.ts:562` says a tarball is a file of the target's run, read through like any file ref while the target is retained; `rollback.md` says it is not kept for a redeploy. Which is true decides it (*Open question 10*) |
| Warnings (unset declared secret) | **Removed** | Every run meets an unset secret the same way; a rollback run is no different |
| `NothingToDo` outcome | **Removed** | A forward run always runs: the stages from the cut on deploy the target, even where they already run it |
| Per-step order (last stage first, reverse of when they ran) | **Removed** | Stages run forward; within a stage in parallel, as in any run |
| `rerun` / `override` per step (`RollbackAction`, `PlannedStep.Override/Context`) | **Changed**: the manifest's `rollback: true` stays; which one runs is decided at launch (target ran it → action, else handler) | Publish-style steps still need the action (`promote`) |
| `RollbackCandidate`, `candidates` | **Removed** | The runs list picks a build; the 409 explains a bad pick |
| Plan/execute split, `RollbackExpectedStep`, the changed-plan 409 | **Removed** | The request is two fixed values; nothing can go stale between looking and acting |
| `GET …/rollback` (`RollbackStatus`, `RollbackRun`, `RollbackRunStep`) | **Removed** | The rollback run is a run: run view, `pl wait run` |
| `RunRollback.reverts` | **Removed**, replaced by `target` | What it reverts is no longer planned per step |
| `rolled-back`, `rollback-failed` events | **Removed** | `run` events carry the run's end, like every run |
| Soft preemption (cancel not-started attempts, let running ones finish) | **Kept** | Safe cancellations come later |
| Preempted runs end `Cancelled` | **Changed**: rewound and held at the cut | Oliver: the build that was deploying deploys again after unblock |
| `RollbackScheduler.Busy` | **Removed** (recommended) | `JobRunner`'s per-step key already serialises the pods; *Open question 2* |
| `RollbackScheduler.HandleAttemptAdded` | **Removed** | Normal runs are held at the cut while the rollback runs; reruns and continues there are a 409 |
| `JobObsoletionService` rollback-wins rule | **Kept** | The rollback run deploys over what was mid-deploy |
| `StepHistory` (`Of`, `BuildOf`, `CommitOf`, `PushShaOf`) | **Removed** | Only the planner and candidates use it |
| `AttemptLaunchService` rollback branch (`configRun = target`, frozen `Context`) | **Changed**: a plain launch plus `$rollback.target` for an action | The run pins the target's version and config |
| `RollbackContext.current` (SDK) | **Removed** (recommended) | No step reads it; ill-defined for a forward run |
| One rollback per pipeline (409) | **Kept** | Oliver's rule |
| Cut stage block, unblock by hand, blocks add up | **Kept** | Unchanged |
| Legacy `RollbackBlocks` conversion in `pipeline-state.json` | **Kept** one more release, then removed | Harmless; removing it is a separate cleanup |
| `pl rollback <p> --until-stage <s> --build <n>`, `--yes` | **Kept** | The command Oliver named |
| `pl rollback <p> --until-stage <s>` (list candidates) | **Changed**: a usage error pointing at `pl run list <p>` | No candidates endpoint |
| `pl rollback <p>` (newest rollback run), `--dry-run`, `--json` plan | **Removed** | Status is the run; there is no plan to show |
| `pl wait rollback` | **Removed**; `pl wait run` | The rollback run is a run |
| UI mock, PR #255: Roll back button, stage and build picker, confirm that names the blocks | **Kept** (re-mocked) | Still the flow |
| UI mock: plan table, refused plan, nothing-to-do, changed-plan 409, "Rolls back" table, Roll back again, refusal wording for every reason | **Removed** | No plan, no per-step actions, one refusal |
| UI mock: `RollbackRun.cancelledRuns`, `RunSummary.cancelledByRollback`, `RollbackCandidate.deployedAt` null proposals | **Dropped** | Preempted runs aren't cancelled (they show today's `heldAt`); there are no candidates |

### Code that goes away (estimate)

| File | Now | After |
|---|---:|---:|
| `Pipelines/Rollbacks/RollbackPlanner.cs` | 381 | 0 |
| `Pipelines/Rollbacks/StepHistory.cs` | 105 | 0 |
| `Pipelines/Rollbacks/RollbackScheduler.cs` | 166 | ~50 (preempt + rewind) |
| `Pipelines/Rollbacks/RollbackService.cs` | 136 | ~90 (validation moves in) |
| `Pipelines/Rollbacks/RollbackHandlers.cs` | 139 | ~35 |
| `Pipelines/Rollbacks/Rollback.cs` | 60 | ~25 (`StageRef`, `RollbackInfo(Cut, TargetRunId)`) |
| `Pipelines/Rollbacks/RollbackCut.cs` | 39 | 39 |
| Rollback branches in `AttemptLaunchService`, `StageScheduler`, `ChangeEvents` | ~50 | ~25 (+ read-through in `RunPool`, rewind in `IsSettled`) |
| `src/spec/rollbacks.tsp` (+ rollback events in `events.tsp`) | 244 + ~20 | ~50 |
| `src/cli/src/commands/rollback.ts` | 273 | ~90 |
| `src/cli/src/commands/wait.ts` (rollback verb) | ~70 | 0 |
| `UnitTests/Scheduling/RollbackTests.cs` | 1037 | ~450 (flow tests: start, preempt and rewind, unblock cases, override rule, refusals) |
| `docs/setup/rollback.md` | 249 | ~110 |

About **2,000 of 2,970 lines go** (roughly two thirds), plus the PR #255 mock shrinking by about
half. The SDK changes are small (`current` out of `RollbackContext`, its docs and the harness log
line).

## Migration

- **Contract:** breaking, like #247 was (`feat(rollbacks)!`). `pl` and the UI ship with the server
  from one commit, so no client outlives it. The only other callers are scripts using `pl`.
- **Server first.** No manifest change (`rollback: true` keeps its meaning), so pipelines need no
  re-reconcile. The SDK drops `current` in a beta. A pipeline that reads it fails to type-check on
  upgrade, not at run time. None does.
- **Persisted runs:** an old `run.json` `Rollback` with `Steps` still loads. `Steps` is read only
  to find the target (the last step's `TargetRunId`, as `StartRollback` does). A finished old rollback run shows
  with `target` and its cut. **A rollback run Running across the upgrade** (the server deploys
  itself, so this can happen) is failed on load with `rollback run from before forward rollbacks;
  roll back again`. Its blocks stay, so nothing is released. Resuming a reverse-order run with the
  forward scheduler would be wrong.
- **Rolling Olve.Pipelines itself back past this release** (it deploys itself) makes an older
  server load rollback runs without `Steps`. It would ignore them as rollback runs or fail to find
  their steps. Accept it: roll the server back only to a release with forward rollbacks, or fix by
  hand.
- **Runs it had cancelled** stay Cancelled. Rewinding applies only to runs a forward rollback
  preempts.
- **Docs:** `docs/setup/rollback.md` is rewritten to the forward model. `pipelines-v2.md` (the
  Rollbacks paragraph and service map row), `CLAUDE.md` (the same), `runs-and-operations.md`,
  `cli.md`, `src/sdk/README.md` (rollback action) and the `ovea-olve-pipelines` skill (plugin
  version bump) follow in the same change. `roadmap.md`'s "After the rollback simplification" points
  here.
- **UI mock (PR #255):** re-mock on the kept pieces (button; stage and build picker from the runs
  list; confirm naming the blocks; the rollback run's page is a run page with a "rollback until Beta
  with #41" header and the stages before the cut marked as #41's). Close #255 or rework it once
  this is approved.
- **Tests:** the rollback race tests (`.pipelines-test` slow `deploy-prod`, timing-out smoke) stay
  useful: they now check that the rollback's `deploy-prod` waits for the stopping pod, and that the
  preempted run is held at the cut and redeploys after unblock.

## Fit with the roadmap

- **Safe cancellations:** step 2 of [Runs in flight](#runs-in-flight) becomes "safe-cancel the
  running attempts at or after the cut", with no other change. Until then the rollback waits per
  step (the `JobRunner` key), not for the whole tail.
- **Step cleanup definitions:** they run when a preempted attempt is cancelled, as for any cancel.
  Nothing rollback-specific.
- **Baking:** a bake is a step (or stage) after a deploy, so a rollback run bakes the target like
  any run. Without `Busy`, a bake of a preempted run no longer holds an incident rollback.
- **Rollback after baking / automated rollback:** an automatic rollback is the same `execute` with
  a build picked by rule. The forward model makes the rule easier, because the target only needs to
  have finished the stages before the cut. "The newest build that finished baking at the cut stage"
  is still Oliver's decision. One guard is needed: **a failing check on a rollback run must not
  start another rollback.** The one-rollback 409 covers the overlap, but not a failure after the
  run ended. The trigger must skip failures of rollback runs.
- **Oliver's caveat** (many small stages, several builds at once) is eased, not solved: preempted
  runs are held at one place, the cut, and released by one act, the unblock.

## Approval table

Every new or changed element. Nothing in the manifest changes. Removed elements are in the
[inventory](#inventory-kept-changed-removed).

| # | Element | Kind | Change |
|---|---|---|---|
| 1 | **`POST …/rollback` takes `{untilStage, build}` and answers `Run`** | API | Changed: `steps` and the `RollbackResult` union go |
| 2 | **`RunRollback.target: int32`** (replaces `reverts`) | API | Changed |
| 3 | **`RollbackCut`** in the target's version | API | Kept shape; which version it names changes |
| 4 | **409 "Build #n didn't finish stage s: 'step' …"** | API text | New refusal text (replaces the per-step refusals) |
| 5 | **409 running-rollback text names `pl wait run`** | API text | Changed |
| 6 | **A 4xx rollback blocks nothing** | Behaviour | Changed (today a refused plan still blocks) |
| 7 | **Rollback run = target's version, input and config from the cut forward; stages before the cut read through to the target** | Behaviour | Changed |
| 8 | **Cross-version rollbacks allowed; block also set on the matching stage of the active version** | Behaviour | Changed (recommended) |
| 9 | **Preempted runs are rewound to the cut and held, not cancelled** | Behaviour | Changed |
| 10 | **`Run.RewoundAt`** (internal, `run.json`) | Persistence | New |
| 11 | **No whole-tail wait (`Busy`); per-step `JobRunner` key only** | Behaviour | Changed (recommended) |
| 12 | **Rollback action runs only when the target ran the step successfully; else the handler** | Behaviour | Changed |
| 13 | **`RollbackContext.current` removed; `$rollback` built at launch** | SDK | Changed |
| 14 | **Retention keeps the target of a retained rollback run** | Behaviour | New |
| 15 | **A rollback run Running across the upgrade is failed on load** | Migration | New |
| 16 | **`pl rollback <p> --until-stage <s> --build <n> [--yes]`**; without `--build` a usage error pointing at `pl run list` | CLI | Changed |
| 17 | **`pl rollback <p>`, `--dry-run`, `pl wait rollback` removed** | CLI | Removed |
| 18 | **`GET …/rollback/plan`, `GET …/rollback`, `rolled-back`/`rollback-failed` events removed** | API | Removed |
| 19 | **Every stage from the cut on runs the target, even one already on it, and a later stage can move forward** (Prod on #40, rollback until Beta to #41 puts #41 on Prod) | Behaviour | Changed (today such stages stay) |
| 20 | **A `deployTo=beta` target cut at Beta leaves Prod as it is** (its input excludes Prod), possibly on the bad build | Behaviour | New consequence |
| 21 | **400 "build #n's input excludes stage s"; 409 "the version or compiled pipeline of build #n is gone"** | API text | New texts |
| 22 | **While a rollback runs, normal runs are held at the cut whatever the blocks; a step rerun or continue there is a 409** | Behaviour, API text | New |
| 23 | **A rollback run skips `OvertakenBy` and runs during a drain** (`StageScheduler` guards) | Behaviour | Kept behaviour, new guards |

## Open questions

1. **Cross-version rollbacks.** Drop the same-version refusal (recommended), or keep it for now?
   Dropping it means a step added after the target's version isn't run by the rollback.
2. **Wait or cancel, and `Busy`.** Recommended: soft (let running attempts finish) and drop the
   whole-tail wait, relying on the per-step key. Alternative: hard-cancel running attempts at or
   after the cut for an incident (faster, with the pending-upgrade risk the helm steps now clear).
3. **Block on a refused request?** Recommended: no. Today a refused plan still blocks ("block
   anyway?").
4. **Which blocks the rollback run ignores.** Today: all step blocks. Recommended: keep (simplest),
   accepting that an operator's separate hold on `deploy-prod` doesn't stop a rollback until Beta.
   Alternative: ignore only its own cut stage's blocks.
5. **Resuming a failed rollback run.** Recommended: keep it un-resumable and roll back again.
   Alternative: allow `pl step rerun` on it, which needs an exception to the active-version rule.
6. **How the run view shows stages before the cut.** The target's attempts (read through), or
   "from #41" with no attempts? No API field either way (`rollback.target` says which build).
7. **Picking a build in the UI and `pl` without a candidates list.** Recommended: the runs list,
   with the 409 for a bad pick. Alternative: keep a read-only "which builds can run from stage s"
   list. That would be a new element.
8. **Incident default.** Should `pl rollback` suggest the newest build that finished the cut stage
   (it is probably the target), or always require `--build` (recommended, as Oliver decided for
   #247)?
9. **Drop the rollback action?** Make `promote`'s handler idempotent (mark an existing release
   latest, tolerate npm being away) and remove `implement(…, { rollback })`, the harness mode and
   `$rollback`. Recommended: keep the action for now (it is built, and it keeps cuts at `package`
   and `build` from republishing or rebuilding), with the narrower rule.
10. **Image tarballs.** Is a built image tarball kept with its run (then the refusal goes), or
    not (then a step whose input names one fails at launch, and the refusal stays as a 409)?
