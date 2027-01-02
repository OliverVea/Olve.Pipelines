# Rollback as a forward run

A rollback until stage S to build N runs build N again from S on. How to use it is in
[docs/setup/rollback.md](../setup/rollback.md); this is how it works.

## The model

A rollback does three things, under the scheduling lock, once every check passed:

1. **Block S.** Every step of S gets the ordinary step block, marked as set by a rollback
   (`PipelineBlockedSteps.SetByRollback`, `StepBlockService.BlockForRollback`). A step someone had
   already blocked keeps their block. The block stays whatever the outcome.
2. **Pause the builds past the cut.** Every other Running run that started S or a later stage (found
   in its own plan, `RollbackCut.IndexIn`) is paused at the highest stage it started
   (`RunPauseService.PauseForRollback`), whether or not a step is running. The pause is the
   ordinary one: the stage finishes, no later stage starts, unpause lets it go on, and being
   superseded lifts it.
3. **Start the rollback run** (`RunStartService.StartRollback`): a new run with N's input, on N's
   version (the active one) with today's config, and `Run.Rollback` = `{cut, target, actions,
   paused}`.

Nothing else is rollback-specific. `StageScheduler` walks the rollback run like any run, with four
differences:

- it starts at the cut stage; the stages before it are left out;
- its pool (`RunPool.For`) reads the steps before the cut from N's attempts, so the steps from the
  cut on get N's outputs, files and images;
- `OvertakenBy` ignores it both ways: it deploys over newer builds, and no run is overtaken by it;
- a unit in `RollbackInfo.Actions` (N ran it successfully and its step has a rollback action) is
  scheduled without preflight or external inputs; `AttemptLaunchService` runs it in the harness's
  `rollback` mode with `$rollback` (N's output of the unit, and the newest other success's) added to
  the delivered input only.

`JobObsoletionService` leaves rollback attempts out of latest-wins: a build the rollback paused
finishes the attempts it had queued, and `JobRunner` (one attempt per key, oldest first) runs the
rollback's attempt after them. `StageScheduler.RetryDue` makes no automatic retry of a step a newer
rollback run took. An attempt of a paused build waiting for external input is not held back. A
failed step fails the run at the barrier, like any run; a rollback run is never rerun or continued.

## Rules

- **The plan** is the active version's with today's config. N must be on the active version;
  rollback to a build of an older version is the next step (below).
- **Eligible N:** finished, not a rollback run, its input includes S (S's `when` matches), and every
  unit before S has a latest attempt that Succeeded or was Skipped, or is excluded.
  `RollbackPlanner.Plan` checks it for the preview and the rollback alike; `Candidates` lists every
  eligible build for the picker.
- **Eligible N** also needs the recorded output of every succeeded unit before S whose step declares
  one. Pushed images are not checked against their registry.
- **From S on:** a unit N ran successfully uses its rollback action when its step has one, else it
  runs again; a unit N never ran runs for the first time. The preview marks a unit `publishes` when
  its step has a rollback action and N never ran it.
- **Blocks:** a rollback run passes the blocks rollbacks set and the blocks on its own cut stage's
  steps (`StepBlockService.Holds`); any other block holds it. An operator who blocks a step a
  rollback blocked makes the block theirs.
- **One rollback per pipeline at a time.** A refusal changes nothing.
- **Unblocking** advances held runs newest first (`StageScheduler.AdvanceRunning`): the newest takes
  the step, older ones are superseded without an attempt.
- **Retention** keeps the target of a retained rollback run.

## API

`GET …/rollback/builds?untilStage=` (paged), `GET …/rollback/preview?untilStage=&build=` (what each
unit does: `reuse`, `excluded`, `rerun`, `rollbackAction`, `firstRun`; the builds it pauses),
`POST …/rollback {untilStage, build}` (answers with the rollback run) and `GET …/rollback` (the newest
rollback run). A rollback run's steps before the cut have the run view status `reused`.

## Next

Rollback to a build of an older pipeline version: the rollback run would pin N's version while the
cut is named in the active one.
