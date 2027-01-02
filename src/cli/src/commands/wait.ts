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
import type { Command, CommandContext } from '../registry';
import { done, held, needsInput, pending, waitFor, type WaitCheck } from '../wait';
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

/** A rollback run's end: succeeded (its steps went back to the target), or failed or cancelled (its cut stage's steps stay blocked). */
export function rollbackFinished(
  label: string,
  run: {
    number: number;
    status: RunStatus;
    cut: { id: string; systemName?: string | null };
    steps: readonly { target: number }[];
  } | null,
): WaitCheck {
  if (!run) return done(`${label}: no rollback has run`, false);
  const at = formatAddress(label, run.number);
  if (!isTerminal(run.status)) return pending(`${at}: rollback ${run.status}`);
  return run.status === 'Succeeded'
    ? done(`${at}  rolled back`, true)
    : done(
        `${at}  rollback ${run.status}; the cut stage's steps stay blocked (plan again with \`pl rollback ${label} --until-stage ${run.cut.systemName ?? run.cut.id} --build ${run.steps[0]?.target ?? '<build>'}\`)`,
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
  if (run.heldAt) return held(`${address}  held at ${run.heldAt}`);
  return runFinishedSummary(label, run);
}

function runState(label: string, run: Run, until: string): WaitCheck {
  const address = formatAddress(label, run.number);
  switch (until) {
    case 'started':
      return done(`${address}  ${run.status}`, true);
    case 'held':
      if (run.heldAt) return done(`${address}  held at ${run.heldAt}`, true);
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
  if (run.heldAt && !isTerminal(run.status) && !ACTIVE.includes(view.status))
    return held(`${name}  held at ${run.heldAt}`);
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
      return done(`${pr}  ${queueState(entry)}`, entry.state === 'merged');
    return pending(`${pr}: ${queueState(entry)}`);
  });
}

export const waitCommands: Command[] = [
  {
    noun: 'wait',
    verb: 'run',
    operands: 1,
    options: ['until', 'timeout'],
    flags: ['no-follow'],
    summary:
      'Wait for a run or step to finish (or --until started/held); exit 0 on success',
    detail: `pl wait run <pipeline>#<run>[/<step>[@<attempt>]] [--until finished|started|held] [--timeout 45m] [--no-follow]

  <step> may be a matrix cell, quoted: 'olve-pipelines#412/build-cli[os=linux,arch=x64]'. A matrix
  step's own name waits for all its cells (its status is rolled up from them).

  Blocks until the run (or the step) reaches the state, then prints it. Re-checks on the
  pipeline's live events, and every minute in case the stream stalls. A superseded run is
  followed to the run that superseded it (printed on stderr); the result is that run's. A step
  wait follows its latest attempt, also when that is a rerun in a run that has already ended;
  @<attempt> must name that attempt.

  --until finished  (default) run: Succeeded → exit 0; Failed or Cancelled → 1.
                    step: succeeded, skipped or excluded → 0; failed or cancelled, or the run
                    ended without running it → 1. A step waiting for a person → 3 (answer it
                    with pl input answer, or decline it). A run held at a blocked step → 4
                    (a person has to unblock it; wait again afterwards).
  --until started   the step has an attempt (or the run exists).
  --until held      the run is held at a blocked step; exits 1 if it finishes first.
  --timeout <dur>   give up after 90s / 30m / 2h: exit 124.
  --no-follow       stop at a superseded run instead: exit 1.

  Progress goes to stderr, the result to stdout.`,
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
        return address.step !== undefined
          ? stepState(address.pipeline, run, address.step, address.attempt, until)
          : until === 'finished'
            ? runFinished(address.pipeline, run)
            : runState(address.pipeline, run, until);
      });
    },
  },
  {
    noun: 'wait',
    verb: 'push',
    operands: 2,
    options: ['until', 'timeout'],
    flags: ['no-follow'],
    summary:
      'Wait for a run of a commit to start (or --until finished); prints its address',
    detail: `pl wait push <pipeline> <sha> [--until started|finished] [--timeout 30m] [--no-follow]

  Blocks until the run the push trigger started for <sha> (a prefix is enough) exists, and
  prints its address (e.g. olve-pipelines#412): addr=$(pl wait push olve-pipelines 6881313).
  A run started otherwise counts when its input field \`sha\` is <sha> and it is among the
  newest 15 runs.
  --until finished keeps waiting until that run finishes, waits for input or is held (exit
  as \`pl wait run\`). When a
  newer push supersedes it, the wait follows the newer run, which contains the commit;
  --no-follow stops there instead (exit 1).
  Exits 1 when the binding's reconcile of that commit failed (no run will start).`,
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
        if (found)
          return runFinished(label, await getRunFollowing(ctx, id, label, found, follow));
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
            return done(formatAddress(label, summary.number), true);
          found = { value: summary.number };
          ctx.stderr(
            `${clock()}  ${formatAddress(label, summary.number)} is the run of ${sha}`,
          );
          if (follow && run.status === 'Superseded')
            run = await getRunFollowing(ctx, id, label, found, follow);
          return runFinished(label, run);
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
          return done(
            `reconcile of ${sha} failed: ${binding.problems.join('; ')}`,
            false,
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
    options: ['timeout'],
    flags: ['no-follow', 'queue'],
    summary: "Wait for a pull request's latest CI run to finish (--queue: to merge)",
    detail: `pl wait ci <pipeline> <pr> [--timeout 30m] [--no-follow]
pl wait ci <pipeline> <pr> --queue [--timeout 2h]

  Blocks until the CI run of the pull request's current head finishes, and prints its address
  and status (e.g. olve-pipelines#ci12  Succeeded). Right after a push, the run of the new
  head starts once the head has been still for a minute: until then the wait keeps waiting
  rather than report the previous head's result. A pull request the instance hasn't seen yet
  (just opened) is waited for too; one that never gets CI keeps the wait going until
  --timeout. A superseded run is followed to the run
  that superseded it (printed on stderr); --no-follow stops there instead (exit 1).

  Exit 0: Succeeded. Exit 1: Failed or Cancelled, or no run of the head can come: the PR
  conflicts with main (no run until a push lets it merge), or it closed without one. A run of
  the head that started before main moved on still counts. 124: --timeout elapsed.

  --queue waits for the pull request's latest merge-queue entry instead: exit 0 once it merged,
  1 when it was removed (prints why, and the failed step when a run failed) or the pull request
  is not in the queue.`,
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
        if (locked !== undefined) return ciRunFinished(label, await getRun(locked));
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
        return ciRunFinished(label, run);
      });
    },
  },
  {
    noun: 'wait',
    verb: 'rollback',
    operands: 1,
    options: ['timeout'],
    summary: "Wait for the pipeline's rollback run to end; exit 1 if it fails",
    detail: `pl wait rollback <pipeline> [--timeout 30m]

  Blocks until the pipeline's latest rollback run (\`pl rollback --until-stage\`) ends. Exits 0
  when every step went back to its target, 1 when a rerun failed or the run was cancelled (the
  cut stage's steps stay blocked) or no rollback has run.`,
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
    options: ['timeout'],
    summary:
      'Wait for the binding to apply a config commit; exit 1 if its reconcile fails',
    detail: `pl wait reconcile <pipeline> <sha> [--timeout 20m]

  Blocks until the binding has applied config commit <sha> (a prefix is enough): prints the
  version it switched to. Exits 1 when that commit's reconcile fails. <sha> must touch the
  binding path (or its local dependencies); other commits are never reconciled.`,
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
          return done(
            b.pending && !b.pending.held && b.pending.version === b.reconciledVersion
              ? `${label}: ${short(b.lastReconciledSha)} applied; ${describePending(b.pending)}`
              : `${label}: ${short(b.lastReconciledSha)} applied (v${b.reconciledVersion})`,
            true,
          );
        if (is(b.reconcileSha) && b.result === 'Error' && !b.reconcileInProgress)
          return done(
            `${label}: reconcile of ${short(b.reconcileSha)} failed: ${b.problems.join('; ')}`,
            false,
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
