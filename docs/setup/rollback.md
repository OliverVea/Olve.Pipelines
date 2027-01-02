# Rolling Back

[← Index](index.md) · [Subject Index](subjects.md)

A **rollback** deploys an older build again from a stage on, and stops newer builds from reaching
that stage until someone says so:

```sh
pl rollback my-app --until-stage beta                           # the builds that can be deployed from beta on
pl rollback my-app --until-stage beta --build 41 --dry-run      # what the rollback would run; changes nothing
pl rollback my-app --until-stage beta --build 41                # confirm, then roll back
pl wait rollback my-app                                         # wait for the rollback run
pl rollback my-app                                              # the newest rollback run
pl step unblock "my-app/deploy-beta"                            # lift the block, step by step
pl run unpause my-app#42                                        # let a paused build go on
```

`--until-stage <stage>` names the **cut**: the stage the build is deployed again from. `<stage>`
is the stage's [`systemName`](pipeline-reference.md#stages) (or its id), so name the stages you
may want to roll back: `.stage({ systemName: 'beta' }, deployBeta)`. Any stage can be the cut.

## What it does

A rollback until stage S to build N does three things, at once:

1. **Blocks S.** Every step of S gets the ordinary [step block](blocking-steps.md) (a matrix step
   by its own name), so no build is promoted into S. The block stays whatever the rollback's
   outcome, until you unblock each step.
2. **Pauses the builds past the cut.** Every Running build that started S or a later stage is
   [paused](runs-and-operations.md#operating-runs) where it is: the steps it is running finish, but
   it starts no later stage until you unpause it. A build held at a blocked step past the cut is
   paused too. Builds in stages before S carry on and wait at S's block.
3. **Starts the rollback run**: a new run, marked *rollback of #N*, that starts at S and goes
   forward like any run. It uses N's input, N's pipeline version and today's config. For the steps
   before S it runs nothing: it takes N's outputs (files, images) as they are, and the run view
   shows those steps as `reused from #N`. From S on, every step runs:
   - a step N ran successfully runs its [rollback action](#a-steps-own-rollback-action) when it
     has one (e.g. a publish step moves a tag back), else it runs again;
   - a step N never ran runs for the first time, so a build that never reached promote creates its
     release then.

The rollback run deploys over newer builds: the check that stops an older build deploying over a
newer one ignores it. It passes the blocks rollbacks set (its own cut stage's, and an earlier
rollback's), but a block someone set on a later step holds it like any run. If a step fails, the
rollback run fails there and the block stays. A paused build's step that is running or queued when
the rollback reaches that step finishes first, and the rollback deploys after it; the paused build
makes no automatic retry of a step the rollback took. A step of it waiting for someone's answer is
not held back: answered later, it deploys over the rollback.

```text
$ pl rollback my-app --until-stage beta --build 41
Rollback of my-app until stage beta to build #41:
  STAGE    STEP         ACTION          
  build    build        reuse           its output is reused
  build    test         reuse           its output is reused
  beta     deploy-beta  rerun           runs again
  prod     deploy-prod  rerun           runs again
  publish  publish-sdk  rollbackAction  runs its rollback action
Pauses #43: they started stage beta or a later one.

Block stage beta's steps (deploy-beta), pause #43 and deploy #41 from stage beta on? [y/N] y
Started rollback run my-app#44: build #41 from stage beta on.
Blocked the steps of stage beta: deploy-beta. Runs wait there (rollbacks do not); lift each when you are done:
  pl step unblock "my-app/deploy-beta"
Paused #43; each goes on once unpaused:
  pl run unpause my-app#43
Follow it: pl wait rollback my-app
```

`pl wait rollback my-app` exits 0 when the rollback run succeeded and 1 when it failed or was
cancelled; while it is held at someone's block it says which.

## Which builds qualify

`pl rollback <pipeline> --until-stage <stage>` lists the builds that can be deployed from the
stage on, newest first (`--limit`, `--offset`, `--all`). A build qualifies when:

- it finished (it isn't running, paused or held) and is not itself a rollback run;
- it ran on the active pipeline version;
- its input includes the stage (a build that only went to beta can't be rolled back until prod);
- every step and matrix cell before the stage has a latest attempt that succeeded or was skipped,
  or its `when` left it out. This is judged on the rollback's own plan: the build's pipeline
  version with today's config.

So a build only has to have been built: one that a newer build superseded before it reached beta
can be rolled back until beta. Its later steps then run for the first time.

## Refusals

A rollback that can't run is refused with the reason, and nothing changes (no block, no pause):

| Reason | Message |
|---|---|
| The stage doesn't exist | `Version 7 has no stage 'nope' (a stage's systemName or id).` |
| The build doesn't exist (retention removed it) | `Run #9 not found.` |
| The build is still running | `Build #43 is still running; a rollback deploys a finished build.` |
| The build is a rollback run | `Run #44 is a rollback run, not a build: name the build it deployed, #41.` |
| The build ran on another pipeline version | `Build #38 ran on pipeline version 6; a rollback deploys a build of the active version 7.` |
| The build's input leaves the stage out | `Build #40 doesn't include stage 'prod': when deployTo ∉ [prod].` |
| The build didn't finish a step before the stage | `Build #39 didn't finish step 'test' before stage 'beta': it is failed.` |
| The build's output of a step before the stage is gone | `The output of step 'build' in build #41 is gone.` |
| The build's compiled pipeline is gone | `The compiled pipeline version 7 of build #41 is gone.` |
| Another rollback is running | `Rollback run #44 is running; wait for it (`pl wait rollback`).` |
| The pipeline is switching versions | `The pipeline is switching versions; roll back once the switch completes.` |

One rollback runs per pipeline at a time. Rolling back again (to the same build or another) is a
new rollback with the same checks. A rollback run is never rerun or continued: roll back again.

## A step's own rollback action

Running a step again puts most steps back: a deploy deploys the build's images again, a test tests
it. A step for which that would do the wrong thing defines its own **rollback action**, passed to
`implement` beside its handler:

```ts
export const publishSdk = implement(
  step({ name: 'publish-sdk', description: '', image: 'oven/bun:1-slim',
         input: { pkg: SdkPackage }, output: SdkRelease, secrets: [NPM_TOKEN] }),
  async ({ pkg }, ctx) => { /* publish the next free version, return { name, version } */ },
  {
    // Running again would publish the old content as a new version: move the dist-tag back instead.
    rollback: async ({ pkg }, rollback, ctx) => {
      const target = rollback.target.output;          // what publish-sdk output in the target build
      if (!target) return ctx.skip('the target build published nothing');
      await npmDistTag(ctx, { name: target.name, version: target.version, tag: 'next' });
      // returning nothing records the target's output
    },
  },
);
```

- The action runs only for a step the target build ran successfully; otherwise the step runs
  normally, for the first time.
- It gets the input the rollback run builds for the step (from the target's outputs before the
  cut, and the rollback run's own from the cut on), a `rollback` context and the handler's ctx:
  the step's image, declared secrets and today's config. It runs at once: no preflight, no waiting
  for external inputs.
- `rollback.target` is `{ run, version, output }` of the target build; `rollback.current` is the
  same for the build the step last succeeded with (a rollback run's counts as the build it
  deployed), or undefined when it never succeeded. Each `output` is the step's recorded output,
  undefined when it had none; file references in it can be fetched with `ctx.files.fetch`.
- It returns the step's output for the rollback run, or nothing to record the target's output;
  later steps get that output like any step's.
- Throwing fails the rollback there, and the block stays: that is how an action refuses.
- Library steps ship the action they need: `imageBuild` doesn't rebuild (it checks the target's
  image is still in its registry, by digest, and keeps it); the deploy steps run again, and
  `helmDeployInCluster`/`helmDeployOverSsh` first roll back a release left stuck in
  `pending-upgrade`.
- Test it with `testHandler(step, input, { rollback: { target, current } })`, or run it locally
  with `olve-dev rollback <dir> <step> --input-file f` (the input file carries `$rollback`).

## After the rollback

The rollback leaves S blocked and the builds it paused paused. When you are ready (usually once a
fix is pushed):

1. `pl step unblock "<pipeline>/<step>"` for each step of S (`pl rollback` printed each;
   `pl step blocked <pipeline>` lists them). The builds held at S go on; the newest held build
   deploys first and older held ones are superseded.
2. `pl run unpause <pipeline>#<n>` for each paused build (`pl rollback` printed each). A paused
   build carries on from its next stage and deploys over the rollback there; a stage it already
   passed stays on the rolled-back build until the next build reaches it. A paused build a newer
   build overtakes is superseded, and its pause goes with it.

## API

| Operation | |
|---|---|
| `GET /api/pipelines/{pipelineId}/rollback/builds?untilStage=` | The builds that can be deployed from the stage on (paged) |
| `GET /api/pipelines/{pipelineId}/rollback/preview?untilStage=&build=` | What the rollback would run, step by step (`reuse`, `excluded`, `rerun`, `rollbackAction`, `firstRun`, and `publishes` for a step with a rollback action the build never ran), and the builds it would pause; read-only, refuses as the rollback would |
| `POST /api/pipelines/{pipelineId}/rollback` | Roll back: `{ untilStage, build }`; answers with the rollback run |
| `GET /api/pipelines/{pipelineId}/rollback` | The newest rollback run |
| `POST /api/pipelines/{pipelineId}/steps/{step}/unblock` | Lift one step's block |
| `POST /api/pipelines/{pipelineId}/runs/{number}/unpause` | Let a paused build go on |

The event stream (`GET /api/events`) carries `blocked` (the blocked steps changed), `rolled-back`
and `rollback-failed` (a rollback run ended). A rollback run's `rollback` field (on the run views)
names its cut and its target; its steps before the cut have the status `reused`.

## See also

- [Blocking Steps](blocking-steps.md) — hold runs at one step
- [Runs & Operations](runs-and-operations.md) — runs, pausing and retention
- [Pipeline Reference](pipeline-reference.md#stages) — naming stages
