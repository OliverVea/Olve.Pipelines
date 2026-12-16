# Rolling Back

[← Index](index.md) · [Subject Index](subjects.md)

A **rollback** puts older builds back into the stages of a pipeline without rebuilding, and stops
newer builds from reaching them until someone says so:

```sh
pl rollback my-app --until-stage beta      # plan, confirm, roll back every stage from beta to the last
pl rollback my-app                         # the block and the newest rollback run
pl rollback my-app --continue              # resume a rollback that failed, from its failed step
pl unblock my-app                          # lift the block: the newest held run goes on
pl env list                                # what each environment runs now, and which pipelines are blocked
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
4. **Rerun.** **Every step from the cut on is rolled back**, whatever it does: a **rollback run**
   reruns each step with the input its target build ran it with (for a deploy: image digests, the
   chart's source tree), on that build's pinned pipeline version and config snapshot. The last
   stage goes first, and within a stage the steps go in the reverse of the order they last ran in.
   Nothing is rebuilt. A step that publishes (an npm package, a release) is rerun too; if the old
   input can't be published again, that step fails and the rollback stops there (see below).
5. **Stay blocked** until `pl unblock`. Nothing re-promotes the reverted build by itself.

```text
$ pl rollback my-app --until-stage beta
Rollback of my-app until stage beta (v7)

STAGE  NOW  TARGET     NOTE
beta   #42  #41
prod   #41  unchanged  already on #41

Reruns, in this order (each with the input its target build ran it with):
  STEP         ENV   NOW  TARGET  COMMIT   PROBLEM
  smoke-beta   -     #42  #41     -
  deploy-beta  beta  #42  #41     3f2a9c1
Reverts #42.

Block stage beta and roll back? [y/N] y
Started rollback run my-app#43; stage beta is blocked until `pl unblock`.
```

Wait for it with `pl wait rollback my-app`: it exits 0 when every step went back to its target and 1
when a rerun failed or the run was cancelled (the cut stays blocked).

## Which build each stage goes back to

- Each stage from the cut on goes to the **newest build healthy there** that is older than the
  newest build that ran there.
- A build is **healthy** in a stage when its run took the stage, every step of the stage succeeded
  (a step a handler skipped did not), and each deploy step there applied: it has a successful
  deployment. What happened later in that run does not count: a build whose tests in a later stage
  failed is still healthy in the stage it deployed to.
- A later stage never ends up on a newer build than an earlier one. A stage that already runs the
  earlier stage's target, or an older build, stays as it is and shows as `unchanged`.
- A deploy whose newest attempt **did not succeed** (it failed, was cancelled or lost, or is still
  running: the environment's state in `pl env list` is `unknown` or `deploying`) may have left
  part of that build behind. Its stage counts that build as what it runs (NOW shows
  `#41 (tried #42)`), and the step is deployed again even when its last good build is the target.
- `--build <run>` uses one build for every stage that runs a newer one; it must have been healthy
  in each. The plan lists the other builds the cut stage could go back to.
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
  `helmDeployOverSsh`: the tarball is not kept for a redeploy).

## Warnings

A plan can carry **warnings**: things the rollback does that may surprise, without refusing. Today
that is a secret a rerun step declares that isn't set. A declared secret is optional (unset means
its variable is unset), and what was set when the target ran isn't recorded, so the step reruns
without it, as any run does while it is unset. The warning names the secret and the steps it
affects; set the secret first (`pl secret set`) if the step needs it.

If what ran changes between the plan and your answer, the server refuses with a conflict and
nothing is rerun: run `pl rollback` again for a fresh plan.

## One rollback at a time

A pipeline has one block. A second `pl rollback` with the same cut or a later one **joins** the
running rollback; one with an earlier cut takes it over (the running one is cancelled).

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
builds it reverts. A deployment records the stage its step ran in (`stageId`, `stageName`,
`stageDisplayName`).

## See also

- [Blocking Steps](blocking-steps.md) — hold runs at one step
- [Runs & Operations](runs-and-operations.md#environments) — environments and deployments
- [Pipeline Reference](pipeline-reference.md#stages) — naming stages
