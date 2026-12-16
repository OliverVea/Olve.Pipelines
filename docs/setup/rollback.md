# Rolling Back

[← Index](index.md) · [Subject Index](subjects.md)

A **rollback** puts older builds back into the stages of a pipeline without rebuilding, and stops
newer builds from reaching them until someone says so:

```sh
pl rollback my-app --until-stage beta      # plan, confirm, roll back every stage from beta to the last
pl rollback my-app                         # the block and the newest rollback run
pl rollback my-app --continue              # resume a rollback that failed, from its failed step
pl unblock my-app                          # lift the block: the newest held run goes on
```

`--until-stage <stage>` names the **cut**: the stage and every stage after it are rolled back, and
promotion into the stage is **blocked**. Stages before the cut are untouched. `<stage>` is the
stage's [`systemName`](pipeline-reference.md#stages) (or its id), so name the stages you may want
to roll back to: `.stage({ systemName: 'beta' }, deployBeta)`.

## What it does

1. **Plan.** The server works out the plan; `pl rollback` prints it and asks before changing
   anything (`--yes` answers for agents and scripts). Planning only reads.
2. **Block.** Executing blocks promotion into the cut first. Runs that reach the cut are held
   there, as at a [blocked step](blocking-steps.md); only the newest held run waits, older ones are
   superseded as usual.
3. **Preempt.** Attempts running or waiting at or after the cut are cancelled, and so are the other
   runs that had reached it. The rollback run is never superseded by a normal run.
4. **Roll back each step.** **Every step from the cut on is rolled back**, whatever it does. By
   default a **rollback run** reruns each step with the input its target build ran it with (for a
   deploy: image digests, the chart's source tree), on that build's pinned pipeline version and
   config snapshot. A step may define [its own rollback action](#a-steps-own-rollback-action)
   instead, e.g. a publish step that moves a dist-tag back rather than publishing again. The last
   stage goes first, and within a stage the steps go in the reverse of the order they last ran in.
   Nothing is rebuilt. If a step's rollback fails, the rollback stops there (see below).
5. **Stay blocked** until `pl unblock`. Nothing re-promotes the reverted build by itself.

```text
$ pl rollback my-app --until-stage beta
Rollback of my-app until stage beta (v7)

STAGE  NOW  TARGET     NOTE
beta   #42  #41
prod   #41  unchanged  already on #41

Rolls back, in this order (rerun: the step again with the input its target build ran it with; override: the step's own rollback action):
  STEP         ACTION    ENV   NOW  TARGET  COMMIT   PROBLEM
  publish-sdk  override  -     #42  #41     -
  smoke-beta   rerun     -     #42  #41     -
  deploy-beta  rerun     beta  #42  #41     3f2a9c1
Reverts #42.

Block stage beta and roll back? [y/N] y
Started rollback run my-app#43; stage beta is blocked until `pl unblock`.
```

Wait for it with `pl wait rollback my-app`: it exits 0 when every step went back to its target and 1
when a step's rollback failed or the run was cancelled (the cut stays blocked).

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
- **Throwing fails the rollback there**, and the cut stays blocked: that is how an action refuses
  (a migration that can't run down, a release that can't be undone). There is no way to leave a
  step out of a rollback.
- The plan's ACTION column and `pl rollback`'s status say which steps rerun and which run their
  own action. The image-tarball refusal below applies only to reruns: an action decides itself.
- Library steps ship the action they need: `imageBuild` doesn't rebuild (it checks the target's
  image is still in its registry, by digest, and keeps it; SDK 2.0.0-beta.67 or later); the deploy
  steps rerun.
- Test it with `testHandler(step, input, { rollback: { target, current } })`, or run it locally with
  `olve-dev rollback <dir> <step> --input-file f` (the input file carries `$rollback`).

## Which build each stage goes back to

- A rollback **never moves a stage forward** unless you pick a build with `--build`. Each stage
  from the cut on goes to the **newest build healthy there** that is older than the build it runs
  now; when its last deploy did not finish (below), it goes back to the newest build healthy there
  at or before that deploy's last success instead. With neither, the plan refuses and lists the builds to pick with `--build`.
- Everything is read from **run history**; nothing marks which steps deploy, and every stage is
  treated alike. What a step runs now is the build of its newest successful attempt (a rerun of an
  older run's step counts from when it ran; a rollback run's attempt counts as the build it went back
  to).
- A build is **healthy** in a stage when its run took the stage and the latest attempt of every step
  there succeeded (a step a handler skipped did not; a rerun that failed last makes it unhealthy
  there until a rerun succeeds; a rerun that never started, such as one cancelled while it waited,
  does not count). What happened later in that run does not count: a build whose
  tests in a later stage failed is still healthy in the stage it deployed to. A build that was
  rolled back stays healthy, so it can be picked again.
- A later stage never ends up on a newer build than an earlier one. A stage that already runs the
  earlier stage's target, or an older build, stays as it is and shows as `unchanged`.
- A step whose newest attempt **did not succeed** after it started (it failed, was cancelled or
  lost, or is still running) may have left part of that build behind. An attempt that never
  started its Job (it could not launch, was cancelled while waiting, or its preflight failed) or
  that a handler skipped counts as nothing. NOW shows `#41 (tried #42)`, the stage goes back to #41 (even when a
  rollback had put it there and builds between #41 and #42 are healthy; never to #42, even when
  another step of the stage succeeded in it), and the step runs again.
- `--build <run>` uses one build for every stage that runs a newer one; it must have been healthy
  in each. It may be newer than the default target; a stage that already runs it, or an older
  build, stays as it is. The plan lists the other builds the cut stage could go back to, newest
  first and one per commit (the newest build of each).
- Only builds of the **same pipeline version** as the one the stage runs now are targets: a
  rollback never redeploys a build whose pipeline definition differs.

## Refusals

A plan that can't be carried out safely is **refused**, and nothing is rerun. Executing it still
blocks the cut (the CLI asks first: "block anyway?") and exits 1. The plan names each step that
can't be rerun in its PROBLEM column, before anything changes. The reasons:

- no healthy older build in a stage (or `--build` was never healthy there);
- the target build's run, pipeline version, compiled pipeline or config snapshot is gone
  ([retention](runs-and-operations.md#retention) keeps deployed builds for 183 days or the newest 20 runs);
- the target is on another pipeline version than the step ran last (a rollback only goes back
  within one pipeline version; across versions, use `helm rollback` for now);
- the step can't be rerun with the target's input: the input is missing, or an image in it is a
  built image tarball rather than a registry digest (the image-tarball form of
  `helmDeployOverSsh`: the tarball is not kept for a redeploy). When it is the default target that
  can't be redeployed, the refusal names the other builds the cut stage could go back to: pick one
  with `--build <run>`.

A step's own rollback action can't be asked at planning time (planning runs nothing): an action
that refuses fails the rollback run at that step, and the cut stays blocked.

## Warnings

A plan can carry **warnings**: things the rollback does that may surprise, without refusing. Today
that is a secret a step after the cut declares that isn't set. A declared secret is optional (unset
means its variable is unset), and what was set when the target ran isn't recorded, so the step is
rolled back without it (rerun or its own action), as any run does while it is unset. The warning names the secret and the steps it
affects; set the secret first (`pl secret set`) if the step needs it.

If what ran changes between the plan and your answer, the server refuses with a conflict and
nothing is rerun: run `pl rollback` again for a fresh plan.

## One rollback at a time

A pipeline has one block. A second `pl rollback` with the same cut or a later one **joins** the
running rollback (unless its plan refuses: it then says why and exits 1); one with an earlier cut
takes it over (the running one is cancelled). A rollback never moves the block to a later stage:
once no rollback runs, one with a later cut starts, and the block stays at the earlier cut until
`pl unblock`.

If a step fails, the rollback run fails there, the cut stays blocked and `pl rollback <pipeline>`
shows each step's status. Fix the cause, then `pl rollback <pipeline> --continue` resumes from the
failed step.

While the cut is blocked, nothing gets into it or a later stage another way either: `pl step rerun`
of a step there is refused, and a run reopened by a rerun or `pl run continue` is held before it
starts anything there. A rollback run itself is resumed only with `pl rollback --continue`.
A run whose pipeline version has no such stage (it was removed or reshaped) is held at its start:
a version change never lifts the block.

`pl rollback <pipeline> --until-stage <stage> --dry-run` prints the plan (with `--json`, its JSON)
and changes nothing.

## Unblocking

`pl unblock <pipeline>` lifts the block. The newest run held at the cut goes on, even if it is the
build you rolled back from, so push the fix first. Older held runs become obsolete. Unblocking is
refused while a rollback run is running.

## API

| Operation | |
|---|---|
| `GET /api/pipelines/{pipelineId}/rollback/plan?untilStage=&build=` | The plan; read-only |
| `POST /api/pipelines/{pipelineId}/rollback` | Execute: `{ untilStage, build, steps }`, `steps` being the plan's `order` |
| `POST /api/pipelines/{pipelineId}/rollback/continue` | Resume a failed or cancelled rollback run |
| `GET /api/pipelines/{pipelineId}/rollback` | The block and the newest rollback run |
| `POST /api/pipelines/{pipelineId}/unblock` | Lift the block |
| `GET /api/rollback-blocks?pipelineId=&offset=&limit=` | Every blocked pipeline, paged |

The plan's `warnings` lists its warnings. The event stream (`GET /api/events`) carries
`rollback-blocked` (a cut was blocked; with the rollback run, or the refusal), `rolled-back` and
`rollback-failed` (a rollback run ended) and `rollback-unblocked`.

A rollback run's `rollback` field (on `GET /api/pipelines/{pipelineId}/runs`) names its cut and the
builds it reverts.

## See also

- [Blocking Steps](blocking-steps.md) — hold runs at one step
- [Runs & Operations](runs-and-operations.md) — runs, attempts and retention
- [Pipeline Reference](pipeline-reference.md#stages) — naming stages
