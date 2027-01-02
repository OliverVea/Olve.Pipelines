import type { Run, RunStage, RunSummary } from '@olve/api';

type StageName = Pick<RunStage, 'index' | 'displayName' | 'systemName'>;

const EXECUTING = new Set(['scheduled', 'waiting', 'in-progress']);

/** A stage as people read it: its display name, else its system name, else its place. */
export function stageName(s: StageName): string {
  return s.displayName || s.systemName || `stage ${s.index + 1}`;
}

const sentence = (s: string) => s.charAt(0).toUpperCase() + s.slice(1);

/** Whether a step status means the run is still executing it. */
export function isExecuting(status: string | null | undefined): boolean {
  return EXECUTING.has(status ?? '');
}

/** A paused run shows the status `paused` once nothing of it executes. */
export function shownStatus(
  run: RunSummary,
  executing: boolean,
): RunSummary['status'] | 'paused' {
  return run.pausedAt && run.status === 'Running' && !executing ? 'paused' : run.status;
}

/** Pause is offered on a running, unpaused, non-rollback run that is deploying a stage. */
export function canPause(run: RunSummary, executing: boolean): boolean {
  return run.status === 'Running' && !run.pausedAt && !run.rollback && executing;
}

/** Unpause is offered on any paused run a newer one hasn't superseded. */
export function canUnpause(run: RunSummary): boolean {
  return !!run.pausedAt && run.status !== 'Superseded';
}

/** Who paused the run: a person, or the rollback run that paused it. */
export function pausedBy(run: RunSummary): string {
  if (run.pausedByRollback != null) return `by rollback run #${run.pausedByRollback}`;
  return run.pausedBy ? `by ${run.pausedBy}` : '';
}

/** The paused stage and the one it won't promote to, when the run's stages are known. */
export function pauseStages(
  run: RunSummary,
  stages: readonly StageName[],
): { at: StageName; next: StageName | null } | null {
  if (run.pausedStage == null) return null;
  const at = stages.find((s) => s.index === run.pausedStage);
  if (!at) return null;
  return { at, next: stages.find((s) => s.index === run.pausedStage! + 1) ?? null };
}

export function pauseConfirm(
  number: number,
  at: StageName | null,
  next: StageName | null,
): string {
  return at && next
    ? `Pause run #${number}? ${sentence(stageName(at))}'s steps finish, but ${stageName(next)} won't start until you unpause it.`
    : `Pause run #${number}? Its current stage finishes, but no later stage starts until you unpause it.`;
}

/**
 * Unpause text: what starts when. On a running run, `next` with its steps starts at once unless the
 * paused stage is still `executing`; a finished run carries on only once a step of it is rerun.
 */
export function unpauseConfirm(
  run: RunSummary,
  at: StageName | null,
  next: (StageName & { steps?: readonly { name?: string | null }[] }) | null,
  executing: boolean,
): string {
  const head = `Unpause run #${run.number}?`;
  if (run.status !== 'Running')
    return `${head} A rerun of it then carries on${at ? ` past ${stageName(at)}` : ''}.`;
  if (!next) return `${head} It carries on with its next stage.`;
  if (executing && at)
    return `${head} It goes on to ${stageName(next)} once ${stageName(at)}'s steps finish.`;
  const steps = (next.steps ?? []).map((s) => s.name).filter((n): n is string => !!n);
  const list =
    steps.length > 1
      ? `${steps.slice(0, -1).join(', ')} and ${steps[steps.length - 1]}`
      : steps[0];
  return `${head} ${sentence(stageName(next))} starts right away${list ? `: ${list}` : ''}.`;
}

/** The steps of the stage a paused run won't start, each with the paused runs waiting before it. */
export function heldBeforeSteps(
  runs: readonly Pick<Run, 'number' | 'pausedStage' | 'stages'>[],
): Map<string, number[]> {
  const out = new Map<string, number[]>();
  for (const r of runs) {
    if (r.pausedStage == null) continue;
    const next = (r.stages ?? []).find((s) => s.index === r.pausedStage! + 1);
    for (const s of next?.steps ?? [])
      if (s.name) out.set(s.name, [...(out.get(s.name) ?? []), r.number]);
  }
  return out;
}
