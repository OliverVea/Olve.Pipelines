import {
  bindingsStatus,
  rollbacksStatus,
  ciPullsGet,
  ciQueueGet,
  ciRunsGet,
  type CiRun,
  runsGet,
  runsList,
  type Run,
  type RunStep,
  type RunSummary,
  type RunStatus,
  type RunStepStatus,
} from '@olve/api';
import {
  formatAddress,
  formatCiAddress,
  parseAddress,
  parsePull,
  resolvePipeline,
} from '../address';
import { call } from '../api';
import { CliError, UsageError } from '../errors';
import { short } from '../format';
import type { Command, CommandContext, Option } from '../registry';
import {
  done,
  held,
  needsInput,
  pending,
  waitFor,
  withValue,
  type WaitCheck,
} from '../wait';
import { queueState, stepCounts } from './ci';
import { describePending } from './pipeline';

const clock = () => {
  const d = new Date();
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`;
};

const TERMINAL: readonly RunStatus[] = ['Succeeded', 'Failed', 'Cancelled', 'Superseded'];
const PASSED: readonly RunStepStatus[] = ['succeeded', 'skipped', 'excluded'];
const SETTLED: readonly RunStepStatus[] = [...PASSED, 'failed', 'cancelled', 'obsolete'];
/** A rerun's attempt runs on in a run that has already ended. */
const ACTIVE: readonly RunStepStatus[] = ['scheduled', 'in-progress'];
const isTerminal = (status: RunStatus) => TERMINAL.includes(status);

/** A step only a person can move on (a callback or poll answers by itself). */
const needsPerson = (step: Pick<RunStep, 'status' | 'waitingFor'>) =>
  step.status === 'waiting' && (!step.waitingFor || step.waitingFor.includes('person'));

/**
 * Paused and stopped at its barrier: nothing runs, nothing failed, and a stage is still pending. Without the last two it
 * may only be between an attempt finishing and the run moving on.
 */
const stoppedByPause = (run: Run) => {
  if (!run.pausedAt || isTerminal(run.status)) return false;
  const steps = run.stages.flatMap((s) => s.steps);
  return (
    steps.some((s) => s.status === 'pending') &&
    !steps.some(
      (s) =>
        ACTIVE.includes(s.status) ||
        ['waiting', 'failed', 'cancelled', 'obsolete'].includes(s.status),
    )
  );
};

/** Why a Running run stopped for an operator: held at a blocked step, or paused. */
const heldNote = (run: Run) =>
  run.heldAt ? `held at ${run.heldAt}` : stoppedByPause(run) ? 'paused' : undefined;

/** The run `cursor` points at, following `supersededBy` when `follow`: the newer run contains the commit. */
async function getRunFollowing(
  ctx: CommandContext,
  pipelineId: string,
  label: string,
  cursor: { value: number },
  follow: boolean,
): Promise<Run> {
  for (;;) {
    const run = await call(
      runsGet({ client: ctx.api, path: { pipelineId, number: cursor.value } }),
    );
    if (!follow || run.status !== 'Superseded' || run.supersededByNumber == null)
      return run;
    ctx.stderr(
      `${clock()}  ${formatAddress(label, cursor.value)} superseded by #${run.supersededByNumber}, following`,
    );
    cursor.value = run.supersededByNumber;
  }
}

/** A rollback run's end: succeeded, or failed or cancelled (its cut stage's steps stay blocked); while it runs, a block holding it. */
export function rollbackFinished(
  label: string,
  run: {
    number: number;
    status: RunStatus;
    cut: { id: string; systemName?: string | null };
    target: number;
    heldAt?: string | null;
  } | null,
): WaitCheck {
  if (!run) return done(`${label}: no rollback has run`, false);
  const at = formatAddress(label, run.number);
  if (!isTerminal(run.status))
    return pending(
      run.heldAt
        ? `${at}: rollback held at blocked step '${run.heldAt}' (\`pl step unblock "${label}/${run.heldAt}"\` lets it go on)`
        : `${at}: rollback ${run.status}`,
    );
  return run.status === 'Succeeded'
    ? done(`${at}  rolled back to #${run.target}`, true)
    : done(
        `${at}  rollback ${run.status}; the cut stage's steps stay blocked (roll back again with \`pl rollback ${label} --until-stage ${run.cut.systemName ?? run.cut.id} --build ${run.target}\`)`,
        false,
      );
}

const runFinishedSummary = (label: string, run: RunSummary): WaitCheck =>
  isTerminal(run.status)
    ? done(
        `${formatAddress(label, run.number)}  ${run.status}`,
        run.status === 'Succeeded',
      )
    : pending(`${formatAddress(label, run.number)}: ${run.status}`);

/** Like the summary's, but a run that waits for a person or is held is reported as such. */
export function runFinished(label: string, run: Run): WaitCheck {
  const address = formatAddress(label, run.number);
  if (isTerminal(run.status)) return runFinishedSummary(label, run);
  const waiting = run.stages.flatMap((s) => s.steps).find(needsPerson);
  if (waiting) return needsInput(`${address}/${waiting.name}  waiting for input`);
  const note = heldNote(run);
  if (note) return held(`${address}  ${note}`);
  return runFinishedSummary(label, run);
}

function runState(label: string, run: Run, until: string): WaitCheck {
  const address = formatAddress(label, run.number);
  switch (until) {
    case 'started':
      return done(`${address}  ${run.status}`, true);
    case 'held':
      if (heldNote(run)) return done(`${address}  ${heldNote(run)}`, true);
      if (isTerminal(run.status))
        return done(`${address}  ${run.status} (never held)`, false);
      return pending(`${address}: ${run.status}, not held`);
    default:
      return runFinished(label, run);
  }
}

function stepState(
  label: string,
  run: Run,
  step: string,
  attempt: number | undefined,
  until: string,
): WaitCheck {
  const steps = run.stages.flatMap((s) => s.steps);
  const view =
    steps.find((s) => s.name === step) ??
    steps.flatMap((s) => s.cells ?? []).find((c) => c.name === step);
  if (!view) throw new CliError(`Run #${run.number} has no step '${step}'.`);
  const name = `${formatAddress(label, run.number)}/${step}`;
  if (attempt !== undefined && attempt !== view.latestAttempt)
    throw new CliError(
      `pl wait follows the latest attempt: ${name} is at @${view.latestAttempt ?? 0}, not @${attempt}.`,
    );
  const line = `${name}  ${view.status}${view.reason ? ` (${view.reason})` : ''}`;
  const settled = SETTLED.includes(view.status);
  const runEnded = () =>
    isTerminal(run.status) && !ACTIVE.includes(view.status)
      ? done(`${line} (run ${run.status})`, false)
      : undefined;
  if (needsPerson(view) && until !== 'started')
    return needsInput(`${name}  waiting for input`);
  if (until === 'started')
    return view.attemptCount > 0 || settled
      ? done(line, view.status !== 'failed' && view.status !== 'cancelled')
      : (runEnded() ?? pending(`${name}: ${view.status}`));
  if (until === 'held')
    return view.status === 'held'
      ? done(line, true)
      : settled
        ? done(`${line} (never held)`, false)
        : (runEnded() ?? pending(`${name}: ${view.status}`));
  if (settled) return done(line, PASSED.includes(view.status));
  const note = heldNote(run);
  if (note && !isTerminal(run.status) && !ACTIVE.includes(view.status))
    return held(`${name}  ${note}`);
  return runEnded() ?? pending(`${name}: ${view.status}`);
}

/** A CI run's outcome: the failed steps or why it was cancelled; pending with its steps passed. */
export function ciRunFinished(label: string, run: CiRun): WaitCheck {
  const address = formatCiAddress(label, run.number);
  if (!isTerminal(run.status))
    return pending(
      run.stages.length
        ? `${address}: ${run.status} (${stepCounts(run.steps)} steps)`
        : `${address}: ${run.status} (building its definition)`,
    );
  const failed = run.steps.filter((s) => s.status === 'failed').map((s) => s.name);
  const why =
    run.status === 'Failed'
      ? failed.length
        ? failed.join(', ')
        : run.problems.join('; ')
      : run.status === 'Cancelled'
        ? (run.cancelReason ?? '')
        : run.status === 'Superseded' && run.supersededByNumber != null
          ? `by #ci${run.supersededByNumber}`
          : '';
  return done(
    `${address}  ${run.status}${why ? ` (${why})` : ''}`,
    run.status === 'Succeeded',
  );
}

const inputSha = (run: Run) => (typeof run.input.sha === 'string' ? run.input.sha : '');

/** Until the pull request's latest queue entry merged (success) or was removed. */
function waitQueue(
  ctx: CommandContext,
  pipelineId: string,
  label: string,
  pull: number,
): Promise<void> {
  const pr = `${label} #${pull}`;
  return waitFor(ctx, pipelineId, new Set(['ci-queue', 'pull']), async () => {
    const queue = await call(ciQueueGet({ client: ctx.api, path: { pipelineId } }));
    const entry = [...queue.entries, ...queue.finished].find((e) => e.pull === pull);
    if (!entry) return done(`${pr}  not in the queue`, false);
    if (entry.state === 'merged' || entry.state === 'removed')
      return withValue(
        done(`${pr}  ${queueState(entry)}`, entry.state === 'merged'),
        entry,
      );
    return pending(`${pr}: ${queueState(entry)}`);
  });
}

const timeout: Option = {
  value: 'dur',
  help: 'Give up after this long (90s, 30m, 2h): exit 124',
};
const noFollow: Option = {
  help: 'Stop at a superseded run (exit 1) instead of following it',
};

export const waitCommands: Command[] = [
  {
    noun: 'wait',
    verb: 'run',
    operands: 1,
    summary: 'Wait for a run or step to finish (exit 0 ok, 1 failed, 3 input, 4 held)',
    args: '<pipeline>#<run>[/<step>[@<attempt>]]',
    options: {
      until: {
        value: 'state',
        help: 'Wait until finished, started or held',
        default: 'finished',
      },
      timeout,
      'no-follow': noFollow,
    },
    async run(ctx) {
      const address = parseAddress(ctx.args.operand(0)!);
      const { id } = await resolvePipeline(ctx.api, address.pipeline);
      const until = ctx.args.optionOr('until', 'finished');
      if (!['finished', 'started', 'held'].includes(until))
        throw new CliError(`--until must be finished, started or held, got '${until}'.`);
      const cursor = { value: address.run };
      const follow = !ctx.args.flag('no-follow');
      await waitFor(ctx, id, new Set(['run', 'attempt']), async () => {
        const run = await getRunFollowing(ctx, id, address.pipeline, cursor, follow);
        return withValue(
          address.step !== undefined
            ? stepState(address.pipeline, run, address.step, address.attempt, until)
            : until === 'finished'
              ? runFinished(address.pipeline, run)
              : runState(address.pipeline, run, until),
          run,
        );
      });
    },
  },
  {
    noun: 'wait',
    verb: 'push',
    operands: 2,
    summary: 'Wait for the run a pushed commit started, and print its address',
    args: '<pipeline> <sha>',
    options: {
      until: {
        value: 'state',
        help: 'Wait until started, or finished and exit as pl wait run does',
        default: 'started',
      },
      timeout,
      'no-follow': noFollow,
    },
    examples: ['addr=$(pl wait push olve-pipelines 6881313)'],
    async run(ctx) {
      const { id, label } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      const sha = ctx.args.operand(1)!.toLowerCase();
      const until = ctx.args.optionOr('until', 'started');
      if (!['started', 'finished'].includes(until))
        throw new CliError(`--until must be started or finished, got '${until}'.`);
      const notIt = new Set<number>();
      let found: { value: number } | undefined;
      const follow = !ctx.args.flag('no-follow');
      await waitFor(ctx, id, new Set(['run', 'attempt', 'binding']), async () => {
        if (found) {
          const run = await getRunFollowing(ctx, id, label, found, follow);
          return withValue(runFinished(label, run), run);
        }
        const pushed = await call(
          runsList({
            client: ctx.api,
            path: { pipelineId: id },
            query: { offset: 0, limit: 1, pushSha: sha },
          }),
        );
        // A server that doesn't record push shas ignores the filter: then only the input decides.
        const byPush = pushed.items.filter((r) =>
          r.pushSha?.toLowerCase().startsWith(sha),
        );
        const page = byPush.length
          ? pushed
          : await call(
              runsList({
                client: ctx.api,
                path: { pipelineId: id },
                query: { offset: 0, limit: 15 },
              }),
            );
        const candidates = byPush.length
          ? byPush
          : page.items.filter((r) => !notIt.has(r.number));
        for (const summary of candidates) {
          let run = await call(
            runsGet({
              client: ctx.api,
              path: { pipelineId: id, number: summary.number },
            }),
          );
          if (!byPush.length && !inputSha(run).toLowerCase().startsWith(sha)) {
            notIt.add(summary.number);
            continue;
          }
          if (until === 'started')
            return withValue(done(formatAddress(label, summary.number), true), run);
          found = { value: summary.number };
          ctx.stderr(
            `${clock()}  ${formatAddress(label, summary.number)} is the run of ${sha}`,
          );
          if (follow && run.status === 'Superseded')
            run = await getRunFollowing(ctx, id, label, found, follow);
          return withValue(runFinished(label, run), run);
        }
        let binding;
        try {
          binding = await call(
            bindingsStatus({ client: ctx.api, path: { pipelineId: id } }),
          );
        } catch {
          return pending(`no run of ${sha} yet`);
        }
        if (
          binding.result === 'Error' &&
          binding.reconcileSha?.toLowerCase().startsWith(sha)
        )
          return withValue(
            done(`reconcile of ${sha} failed: ${binding.problems.join('; ')}`, false),
            binding,
          );
        return pending(
          binding.reconcileInProgress
            ? `no run of ${sha} yet (reconciling)`
            : `no run of ${sha} yet`,
        );
      });
    },
  },
  {
    noun: 'wait',
    verb: 'ci',
    operands: 2,
    summary: "Wait for the CI run of a pull request's head, or with --queue its merge",
    args: '<pipeline> <pr>',
    usage: '<pipeline> <pr> [--timeout <dur>] [--no-follow | --queue]',
    options: {
      timeout,
      'no-follow': noFollow,
      queue: { help: 'Wait for its merge-queue entry: exit 0 merged, 1 removed' },
    },
    async run(ctx) {
      const number = parsePull(ctx.args.operand(1)!);
      if (ctx.args.flag('queue') && ctx.args.flag('no-follow'))
        throw new UsageError('--no-follow does not apply to --queue.');
      const { id, label } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      if (ctx.args.flag('queue')) return waitQueue(ctx, id, label, number);
      const follow = !ctx.args.flag('no-follow');
      const pr = `${label} #${number}`;
      const getRun = (n: number) =>
        call(ciRunsGet({ client: ctx.api, path: { pipelineId: id, number: n } }));
      let locked: number | undefined;
      let following: { number: number; running: boolean } | undefined;
      await waitFor(ctx, id, new Set(['pull', 'ci-run', 'ci-attempt']), async () => {
        if (locked !== undefined) {
          const run = await getRun(locked);
          return withValue(ciRunFinished(label, run), run);
        }
        const answer = await ciPullsGet({
          client: ctx.api,
          path: { pipelineId: id, pull: number },
        });
        if (answer.response?.status === 404)
          return pending(
            `${pr}: not tracked yet (CI comes to a pull request into the bound branch, from the same repo, by an author in the instance's CI authors)`,
          );
        const pull = await call(Promise.resolve(answer));
        const conflict = `${pr}  conflict: no CI run until a push lets it merge onto main`;
        if (!pull.latestRun)
          return pull.conflict
            ? done(conflict, false)
            : pull.state === 'open'
              ? pending(`${pr}: no CI run yet`)
              : done(`${pr}  ${pull.state} without a CI run`, false);
        let run = await getRun(pull.latestRun.number);
        while (follow && run.status === 'Superseded' && run.supersededByNumber != null)
          run = await getRun(run.supersededByNumber);
        if (following && following.number !== run.number && following.running)
          ctx.stderr(
            `${clock()}  ${formatCiAddress(label, following.number)} superseded by #ci${run.number}, following`,
          );
        following = { number: run.number, running: !isTerminal(run.status) };
        const tested = run.pullHeads.find((p) => p.number === number)?.headSha;
        if (pull.state === 'open' && tested !== pull.headSha)
          return pull.conflict
            ? done(conflict, false)
            : pending(
                `${pr}: waiting for a CI run of ${short(pull.headSha)} (${formatCiAddress(label, run.number)} tested ${short(tested)})`,
              );
        if (!follow) locked = run.number;
        return withValue(ciRunFinished(label, run), run);
      });
    },
  },
  {
    noun: 'wait',
    verb: 'rollback',
    operands: 1,
    summary: "Wait for the pipeline's latest rollback run to end (exit 1 if it fails)",
    args: '<pipeline>',
    options: { timeout },
    async run(ctx) {
      const { id, label } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      let locked: number | undefined;
      await waitFor(
        ctx,
        id,
        new Set(['run', 'rolled-back', 'rollback-failed']),
        async () => {
          const status = await call(
            rollbacksStatus({ client: ctx.api, path: { pipelineId: id } }),
          );
          const run = status.latest;
          // Keep to the run the wait started on; a newer rollback is another wait.
          if (run && locked !== undefined && run.number !== locked)
            return done(
              `${formatAddress(label, locked)}  replaced by rollback #${run.number}`,
              false,
            );
          if (run) locked = run.number;
          return rollbackFinished(label, run);
        },
      );
    },
  },
  {
    noun: 'wait',
    verb: 'reconcile',
    operands: 2,
    summary: 'Wait for the binding to apply a config commit (exit 1 if it fails)',
    args: '<pipeline> <sha>',
    options: { timeout },
    async run(ctx) {
      const { id, label } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      const sha = ctx.args.operand(1)!.toLowerCase();
      await waitFor(ctx, id, new Set(['binding', 'version']), async () => {
        const b = await call(
          bindingsStatus({ client: ctx.api, path: { pipelineId: id } }),
        );
        const is = (s: string | null | undefined) =>
          !!s && s.toLowerCase().startsWith(sha);
        if (is(b.lastReconciledSha) && b.result === 'Success')
          return withValue(
            done(
              b.pending && !b.pending.held && b.pending.version === b.reconciledVersion
                ? `${label}: ${short(b.lastReconciledSha)} applied; ${describePending(b.pending)}`
                : `${label}: ${short(b.lastReconciledSha)} applied (v${b.reconciledVersion})`,
              true,
            ),
            b,
          );
        if (is(b.reconcileSha) && b.result === 'Error' && !b.reconcileInProgress)
          return withValue(
            done(
              `${label}: reconcile of ${short(b.reconcileSha)} failed: ${b.problems.join('; ')}`,
              false,
            ),
            b,
          );
        return pending(
          b.reconcileInProgress
            ? `${label}: reconciling ${short(b.reconcileSha)}`
            : `${label}: at ${short(b.lastReconciledSha)}, waiting for ${sha}`,
        );
      });
    },
  },
];
