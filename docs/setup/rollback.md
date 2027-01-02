# Rolling Back

[← Index](index.md) · [Subject Index](subjects.md)

A **rollback** puts an older build back into the stages of a pipeline without rebuilding, and stops
newer builds from reaching them until someone says so:

```sh
pl rollback my-app --until-stage beta                 # list the builds to go back to; changes nothing
pl rollback my-app --until-stage beta --build 41      # plan, confirm, take every stage from beta on back to #41
pl rollback my-app                                    # the newest rollback run
pl step blocked my-app                     # the steps the rollback blocked (with any others)
pl step unblock "my-app/deploy-beta"       # lift one: the runs held there go on
```

`--until-stage <stage>` names the **cut**: the stage and every stage after it are rolled back, and
the stage's steps are **blocked**. Stages before the cut are untouched. `<stage>` is the
stage's [`systemName`](pipeline-reference.md#stages) (or its id), so name the stages you may want
to roll back to: `.stage({ systemName: 'beta' }, deployBeta)`.

## What it does

1. **Plan.** The server works out the plan; `pl rollback` prints it and asks before changing
   anything (`--yes` answers for agents and scripts). Planning only reads.
2. **Block.** Executing blocks every step of the cut stage first, with the ordinary
   [step block](blocking-steps.md) (a matrix step by its own name; for a stage in a `select`, the
   steps of the case the plan resolved). Runs that reach the stage are held there, as at any
   blocked step; the steps of later stages are not blocked, so a run gets past the cut only once
   its steps are unblocked. The rollback run itself ignores step blocks.
3. **Preempt, softly.** Every other run that got past the cut ends `Cancelled` and starts no
   further step. Its attempts at or after the cut that have not started (scheduled or waiting) are
   cancelled at once (`cancelled: rollback run #<n>`); attempts already running there are left to
   finish, and the rollback run schedules nothing until none is running at or after the cut. While
   the rollback runs, a normal attempt that lands at or after the cut (a run released at the cut, a
   `pl step rerun`, a continue) is cancelled at once, and its run ends `Cancelled`, not superseded:
   `pl wait` reports it `Cancelled`. The rollback run is never superseded by a normal run.
   `pl run cancel` and `pl step cancel` stay hard: they stop running attempts too.
4. **Roll back each step.** Every step from the cut on that runs a newer build than the target
   (below) is rolled back, whatever it does. By
   default a **rollback run** reruns each step with the input the target build ran it with (for a
   deploy: image digests, the chart's source tree), on that build's pinned pipeline version and
   config snapshot. A step may define [its own rollback action](#a-steps-own-rollback-action)
   instead, e.g. a publish step that moves a dist-tag back rather than publishing again. The last
   stage goes first, and within a stage the steps go in the reverse of the order they last ran in.
   Nothing is rebuilt. If a step's rollback fails, the rollback stops there (see below).
5. **Stay blocked** until you unblock the steps (`pl step unblock "<pipeline>/<step>"`, one per
   step; `pl rollback` prints each). Nothing re-promotes the reverted build by itself.

```text
$ pl rollback my-app --until-stage beta
Builds my-app can roll back to until stage beta (v7), newest first, one per commit:
  BUILD  COMMIT   VERSION        DEPLOYED
  #42    9b1e0d4  2026.12.20.42  2026-12-20 10:02
  #41    3f2a9c1  2026.12.19.41  2026-12-19 16:40

Pick one: pl rollback my-app --until-stage beta --build <build>

$ pl rollback my-app --until-stage beta --build 41
Rollback of my-app until stage beta (v7), to build #41

STAGE  NOW  TARGET     NOTE
beta   #42  #41
prod   #41  unchanged  already on #41

Rolls back, in this order (rerun: the step again with the input its target build ran it with; override: the step's own rollback action):
  STEP         ACTION    NOW  TARGET  COMMIT   PROBLEM
  publish-sdk  override  #42  #41     -
  smoke-beta   rerun     #42  #41     -
  deploy-beta  rerun     #42  #41     3f2a9c1
Reverts #42.

Block stage beta's steps (deploy-beta, smoke-beta) and roll back? [y/N] y
Started rollback run my-app#43.
Blocked the steps of stage beta: deploy-beta, smoke-beta. Runs wait there (the rollback run does not); lift each when you are done:
  pl step unblock "my-app/deploy-beta"
  pl step unblock "my-app/smoke-beta"
```

Wait for it with `pl wait rollback my-app`: it exits 0 when every step went back to the target and 1
when a step's rollback failed or the run was cancelled (the cut stage's steps stay blocked; it
prints the command that runs the same rollback again).

## A step's own rollback action

A rerun puts most steps back: a deploy deploys the old images again, a test tests the old build. A
step for which a rerun would do the wrong thing defines its own **rollback action**, passed to
`implement` beside its handler (SDK 2.0.0-beta.66 or later; an instance older than rollback actions
rejects the step at reconcile):

```ts
export const publishSdk = implement(
  step({ name: 'publish-sdk', description: '', image: 'oven/bun:1-slim',
         input: { pkg: SdkPackage }, output: SdkRelease, secrets: [NPM_TOKEN] }),
  async ({ pkg }, ctx) => { /* publish the next free version, return { name, version } */ },
  {
    // A rerun would publish the old content as a new version: move the dist-tag back instead.
    rollback: async ({ pkg }, rollback, ctx) => {
      const target = rollback.target.output;          // what publish-sdk output in the target build
      if (!target) return ctx.skip('the target build published nothing');
      await npmDistTag(ctx, { name: target.name, version: target.version, tag: 'next' });
      // returning nothing records the target's output
    },
  },
);
```

- The action gets the **target build's recorded input** (as a rerun would), a `rollback` context
  and the handler's ctx: the step's image, declared secrets and the target build's config snapshot.
- `rollback.target` is `{ run, version, output }` of the build it goes back to; `rollback.current`
  is the same for the build the step last succeeded with, or undefined when it never succeeded. A
  newer attempt that failed or was cancelled partway isn't it (it left no output), so an action
  can't tell from it what such an attempt changed. Each `output` is the step's recorded output
  (typed as its output model), undefined when it had none. File references in them can be fetched
  with `ctx.files.fetch`.
- It returns the step's output for the rollback run, or nothing to record the target's output. A
  step rolled back by its action then counts as running the target build, like a rerun.
- **Throwing fails the rollback there**, and the cut stage's steps stay blocked: that is how an action refuses
  (a migration that can't run down, a release that can't be undone). There is no way to leave a
  step out of a rollback.
- The plan's ACTION column and `pl rollback`'s status say which steps rerun and which run their
  own action. The image-tarball refusal below applies only to reruns: an action decides itself.
- Library steps ship the action they need: `imageBuild` doesn't rebuild (it checks the target's
  image is still in its registry, by digest, and keeps it; SDK 2.0.0-beta.67 or later); the deploy
  steps rerun.
- Test it with `testHandler(step, input, { rollback: { target, current } })`, or run it locally with
  `olve-dev rollback <dir> <step> --input-file f` (the input file carries `$rollback`).

## Which steps go back

- **You pick one target build** with `--build`. Without it, `pl rollback <pipeline> --until-stage
  <stage>` lists the builds to pick from and changes nothing (`--yes` without `--build` is a usage
  error). The list offers every build on the pipeline version the stages run now, newest first, the
  newest one per commit, whatever happened in it: the plan refuses a step the build can't put back.
- **A step goes back only when the target is older than the newest build that started deploying
  there**: its last successful attempt, or a newer attempt that started and did not succeed.
  Every other step stays as it is; a stage all of whose steps stay shows `unchanged` and says why
  (`already on #41`, or `already on #40, older than #41`). When every step stays, nothing runs and
  only the cut stage's steps are blocked.
- Everything is read from **run history**; nothing marks which steps deploy, and every stage is
  treated alike. What a step runs now is the build of its newest successful attempt (a rerun of an
  older run's step counts from when it ran; a rollback run's attempt counts as the build it went back
  to).
- A step whose newest attempt **did not succeed** after it started (it failed, timed out, was
  cancelled or lost, or is still running) may have left part of that build behind. NOW shows
  `#41 (tried #42)`, and the step is redeployed even when its last good build is the target. An
  attempt that never started its Job (it could not launch, was cancelled while waiting, or its
  preflight failed) or that a handler skipped counts as nothing.
- Only builds of the **same pipeline version** as the one the stage runs now are targets: a
  rollback never redeploys a build whose pipeline definition differs.

## Refusals

A plan that can't be carried out safely is **refused**, and nothing is rerun. Executing it still
blocks the cut stage's steps (the CLI asks first: "block anyway?") and exits 1. The plan names each step that
can't be rerun in its PROBLEM column, before anything changes. The reasons:

- a step needs the target, but the target build never ran it successfully (it failed there, or
  never got that far: a build that failed beta can't put prod back); the plan names the step;
- the target build's run, pipeline version, compiled pipeline or config snapshot is gone
  ([retention](runs-and-operations.md#retention) keeps deployed builds for 183 days or the newest 20 runs);
- the target is on another pipeline version than the step ran last (a rollback only goes back
  within one pipeline version; across versions, use `helm rollback` for now);
- the step can't be rerun with the target's input: the input is missing, or an image in it is a
  built image tarball rather than a registry digest (the image-tarball form of
  `helmDeployOverSsh`: the tarball is not kept for a redeploy). Pick another build with `--build`.

A step's own rollback action can't be asked at planning time (planning runs nothing): an action
that refuses fails the rollback run at that step, and the cut stage's steps stay blocked.

## Warnings

A plan can carry **warnings**: things the rollback does that may surprise, without refusing. Today
that is a secret a step after the cut declares that isn't set. A declared secret is optional (unset
means its variable is unset), and what was set when the target ran isn't recorded, so the step is
rolled back without it (rerun or its own action), as any run does while it is unset. The warning names the secret and the steps it
affects; set the secret first (`pl secret set`) if the step needs it.

If what ran changes between the plan and your answer, the server refuses with a conflict and
nothing is rerun: run `pl rollback` again for a fresh plan.

## One rollback at a time

While a rollback runs, any other `pl rollback` request is refused with a conflict that changes
nothing (it blocks nothing either): `Rollback run #<n> is running; wait for it (`pl wait rollback`)
and plan again.` Blocks only add up: once no rollback runs, one with a later cut starts and blocks
its own stage's steps, and the steps an earlier rollback blocked stay blocked until you unblock
them.

If a step fails, the rollback run fails there, the cut stage's steps stay blocked and
`pl rollback <pipeline>` shows each step's status. Fix the cause, then run the same rollback again
(`pl rollback <pipeline> --until-stage <stage> --build <target>`; `pl wait rollback` prints it): the
plan reads run history, so the steps the failed rollback already put back stay, and it finishes the
rest.

A redeploy never starts while the step's previous pod is still shutting down: a cancelled step's
Job is deleted in the foreground, and the next attempt of that step waits until it is gone. The
library helm deploys (`helmDeployInCluster`, `helmDeployOverSsh`) first roll back a release left
stuck in `pending-upgrade` (by an upgrade killed halfway), so the redeploy isn't refused by helm.

The blocks are ordinary step blocks, so they hold what any blocked step holds: a run that reaches
the cut stage waits there (each held run waits, and the stage's unblocked steps still run; see
[Blocking Steps](blocking-steps.md)), and `pl step rerun` of a blocked step is refused. A step of a
**later** stage is not blocked: once the rollback run finished, rerunning it, or a run continued
past the cut stage, goes ahead. A rollback run itself is never resumed: run the rollback again.

`pl rollback <pipeline> --until-stage <stage> --build <build> --dry-run` prints the plan (with
`--json`, its JSON) and changes nothing.

## Unblocking

`pl step unblock "<pipeline>/<step>"` lifts one step's block; `pl rollback` printed the command for
each step it blocked, and `pl step blocked <pipeline>` lists them. Each unblock releases that step
to the held runs at once, while the stage's other blocked steps stay held: the newest held run runs
it (latest-wins; older held runs are superseded), even if it is the build you rolled back from. So
push the fix first, and unblock a stage's deploy steps only when you are ready for them to run.

Unblock after the rollback run finished (`pl wait rollback <pipeline>`): while it runs it wins over
every other run past the cut, so a run you release then is cancelled as soon as it gets there. A
block also holds only what reaches the step after it is set: an attempt already scheduled there
when the rollback blocked the stage still runs unless an executed rollback cancels it; a refused
or nothing-to-do rollback cancels nothing.

Before rollbacks blocked steps, a rollback set one block on the whole pipeline at its cut
(`pl unblock`). An instance upgraded from then turns such a block into step blocks on its cut
stage's steps, found in the pipeline's active version (else the steps the stage had when the
rollback ran), so nothing it held is released by the upgrade.

## API

| Operation | |
|---|---|
| `GET /api/pipelines/{pipelineId}/rollback/plan?untilStage=&build=` | The plan (without `build`, only the `candidates`); read-only |
| `POST /api/pipelines/{pipelineId}/rollback` | Execute: `{ untilStage, build, steps }` (`build` required), `steps` being the plan's `order`; 409 while another rollback runs or when what ran changed |
| `GET /api/pipelines/{pipelineId}/rollback` | The newest rollback run |
| `GET /api/pipelines/{pipelineId}/blocked-steps` | The blocked steps, a rollback's among them |
| `POST /api/pipelines/{pipelineId}/steps/{step}/unblock` | Lift one step's block |

The plan's `warnings` lists its warnings. The event stream (`GET /api/events`) carries `blocked`
(the blocked steps changed, a rollback's blocks too), `rolled-back` and `rollback-failed` (a
rollback run ended).

A rollback run's `rollback` field (on `GET /api/pipelines/{pipelineId}/runs`) names its cut (with
the steps it blocked) and the builds it reverts.

## See also

- [Blocking Steps](blocking-steps.md) — hold runs at one step
- [Runs & Operations](runs-and-operations.md) — runs, attempts and retention
- [Pipeline Reference](pipeline-reference.md#stages) — naming stages
