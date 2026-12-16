import {
  rollbacksBlocks,
  rollbacksContinueRollback,
  rollbacksExecute,
  rollbacksPlan,
  rollbacksStatus,
  rollbacksUnblock,
  type RollbackBlock,
  type RollbackCut,
  type PlannedRollbackStep,
  type RollbackPlan,
  type RollbackResult,
  type RollbackRun,
  type RollbackStatus,
  type StageView,
} from '@olve/api';
import { resolvePipeline } from '../address';
import { call } from '../api';
import { CliError, UsageError } from '../errors';
import { short, stageName, time } from '../format';
import type { Output } from '../output';
import { table } from '../output';
import type { Command, CommandContext } from '../registry';

/** A stage's name for people: its displayName, else its systemName, else its id. */
export const stageLabel = (stage: StageView): string =>
  stage.displayName ?? stage.systemName ?? stage.id;

const cutLabel = (cut: RollbackCut): string =>
  `${stageLabel(cut)}${cut.systemName && cut.displayName ? ` (${cut.systemName})` : ''}`;

const build = (n: number | null | undefined): string => (n == null ? '-' : `#${n}`);

/** What a step ran last: its last good build, and a newer deploy attempt that did not succeed. */
const now = (s: PlannedRollbackStep): string => {
  const good = s.current > 0 ? `#${s.current}` : '-';
  return s.attempted != null ? `${good} (tried #${s.attempted})` : good;
};

/** The plan as the confirmation shows it: stages, the steps in the order they rerun, refusals. */
export function printPlan(out: Output, label: string, plan: RollbackPlan): void {
  out.line(
    `Rollback of ${label} until stage ${cutLabel(plan.cut)} (v${plan.cut.versionNumber})${plan.build != null ? `, to build #${plan.build}` : ''}`,
  );
  if (plan.blocked)
    out.line(
      `  already blocked at ${cutLabel(plan.blocked.cut)} since ${time(plan.blocked.since)}${plan.blocked.by ? ` by ${plan.blocked.by}` : ''}`,
    );
  out.line();
  if (plan.stages.length) {
    out.lines(
      table(
        ['STAGE', 'NOW', 'TARGET', 'NOTE'],
        plan.stages.map((s) => [
          stageName(s.stage.systemName, s.stage.displayName) || s.stage.id,
          build(s.current),
          s.target == null ? 'unchanged' : build(s.target),
          s.reason ?? '',
        ]),
      ),
    );
    out.line();
  }
  if (plan.order.length) {
    out.line(
      "Rolls back, in this order (rerun: the step again with the input its target build ran it with; override: the step's own rollback action):",
    );
    out.lines(
      table(
        ['  STEP', 'ACTION', 'ENV', 'NOW', 'TARGET', 'COMMIT', 'PROBLEM'],
        plan.order.map((s) => [
          `  ${s.step}`,
          s.action,
          s.env ?? '-',
          now(s),
          build(s.target),
          short(s.commit),
          s.problem ?? '',
        ]),
      ),
    );
    out.line(`Reverts ${plan.reverts.map((r) => `#${r}`).join(', ') || 'nothing'}.`);
  } else if (!plan.refusals.length)
    out.line('Nothing to rerun: every stage already runs its target.');
  if (plan.warnings.length) {
    out.line('Warnings:');
    for (const w of plan.warnings) out.line(`  ${w}`);
  }
  if (plan.refusals.length) {
    out.line('Refused (nothing would be rerun):');
    for (const r of plan.refusals) out.line(`  ${r}`);
  }
  if (plan.candidates.length) {
    out.line(
      `Other builds stage ${stageLabel(plan.cut)} could go back to (--build): ${plan.candidates
        .map((c) => `#${c.run}`)
        .join(', ')}`,
    );
  }
}

/**
 * The stage blocked after executing `plan`: its cut, unless the pipeline was already blocked at an earlier stage (one
 * the plan, which starts at its cut, doesn't list): a rollback never moves a block to a later stage.
 */
export function blockedAfter(plan: RollbackPlan): RollbackCut {
  const blocked = plan.blocked?.cut;
  if (!blocked) return plan.cut;
  const later = plan.stages
    .slice(1)
    .some(
      (s) =>
        s.stage.id === blocked.id ||
        (blocked.systemName != null && s.stage.systemName === blocked.systemName),
    );
  const same =
    blocked.id === plan.cut.id ||
    (blocked.systemName != null && blocked.systemName === plan.cut.systemName);
  return later || same ? plan.cut : blocked;
}

function printResult(out: Output, label: string, result: RollbackResult): void {
  const cut = cutLabel(blockedAfter(result.plan));
  switch (result.outcome) {
    case 'started':
      out.line(
        `Started rollback run ${label}#${result.run}; stage ${cut} is blocked until \`pl unblock\`.`,
      );
      break;
    case 'joined':
      out.line(
        `A rollback was already running at the same or an earlier stage: joined ${label}#${result.run}. Its block stays (\`pl rollback ${label}\` shows it).`,
      );
      break;
    case 'nothingToDo':
      out.line(`Nothing to rerun. Stage ${cut} is blocked until \`pl unblock\`.`);
      break;
    case 'refused':
      out.line(
        `Refused: nothing was rerun. Stage ${cut} is blocked until \`pl unblock\`.`,
      );
      for (const r of result.plan.refusals) out.line(`  ${r}`);
      break;
  }
}

function printRun(out: Output, label: string, run: RollbackRun): void {
  out.line(
    `${label}#${run.number}  ${run.status}  rollback until ${cutLabel(run.cut)}${run.startedBy ? `  by ${run.startedBy}` : ''}  ${time(run.createdAt)}`,
  );
  out.lines(
    table(
      ['  STEP', 'ACTION', 'ENV', 'FROM', 'TO', 'STATUS'],
      run.steps.map((s) => [
        `  ${s.step}`,
        s.action,
        s.env ?? '-',
        build(s.current || null),
        build(s.target),
        s.status,
      ]),
    ),
  );
  if (run.reverts.length)
    out.line(`Reverts ${run.reverts.map((r) => `#${r}`).join(', ')}.`);
}

function printBlock(out: Output, block: RollbackBlock | null): void {
  if (!block) {
    out.line('Not blocked.');
    return;
  }
  out.line(
    `Blocked at stage ${cutLabel(block.cut)} since ${time(block.since)}${block.by ? ` by ${block.by}` : ''}${block.run != null ? ` (rollback #${block.run})` : ''}.`,
  );
  if (block.refusal) out.line(`  The rollback refused: ${block.refusal}`);
}

function printStatus(out: Output, label: string, status: RollbackStatus): void {
  printBlock(out, status.block);
  if (status.latest) {
    out.line();
    printRun(out, label, status.latest);
  }
}

/**
 * The blocked cuts (every page), for `pl env list`. An instance from before rollbacks has none to show: anything but a
 * slice of blocks reads as none, so `pl env list` keeps working against it.
 */
export async function blockedCuts(
  ctx: CommandContext,
  pipelineId?: string,
): Promise<RollbackBlock[]> {
  const blocks: RollbackBlock[] = [];
  const seen = new Set<string>();
  for (let offset = 0; ;) {
    let page;
    try {
      page = await call(
        rollbacksBlocks({
          client: ctx.api,
          query: { ...(pipelineId ? { pipelineId } : {}), offset, limit: 500 },
        }),
      );
    } catch (e) {
      // An instance without the operation answers 404: nothing to show. A 5xx or no connection is still an error.
      if (e instanceof CliError && !e.retryable && blocks.length === 0) return [];
      throw e;
    }
    const items: unknown = (page as { items?: unknown })?.items;
    if (!Array.isArray(items)) return blocks;
    for (const b of items as RollbackBlock[])
      if (b?.cut && !seen.has(b.id) && seen.add(b.id)) blocks.push(b);
    offset += items.length;
    if (items.length === 0 || offset >= page.totalCount) return blocks;
  }
}

export function printBlockedCuts(out: Output, blocks: readonly RollbackBlock[]): void {
  if (!blocks.length) return;
  out.line();
  out.line(
    'Blocked (nothing is promoted into the stage or a later one until `pl unblock`):',
  );
  out.lines(
    table(
      ['  PIPELINE', 'STAGE', 'SINCE', 'BY', 'ROLLBACK', 'NOTE'],
      blocks.map((b) => [
        `  ${b.pipeline}`,
        cutLabel(b.cut),
        time(b.since),
        b.by ?? '-',
        build(b.run),
        b.refusal ? `refused: ${b.refusal}` : '',
      ]),
    ),
  );
}

async function confirm(ctx: CommandContext, question: string): Promise<void> {
  if (ctx.args.flag('yes')) return;
  if (!ctx.stdinIsTerminal)
    throw new CliError(`${question} No terminal to confirm on; pass --yes.`);
  const answer = (await ctx.prompt(`${question} [y/N] `)).trim().toLowerCase();
  if (answer !== 'y' && answer !== 'yes')
    throw new CliError('Not confirmed; nothing changed.');
}

export const rollbackCommands: readonly Command[] = [
  {
    noun: 'rollback',
    operands: 1,
    options: ['until-stage', 'build'],
    flags: ['yes', 'continue', 'dry-run'],
    aliases: { y: 'yes' },
    summary: 'Roll a pipeline back until a stage and block promotion into it',
    detail: `pl rollback <pipeline> --until-stage <stage> [--build <run>] [--yes | --dry-run]
pl rollback <pipeline> --continue
pl rollback <pipeline>

  --until-stage: plans the rollback on the server and prints it. Every stage from <stage> to the
  last goes back to the newest build healthy there (every step of the stage succeeded in that
  run and its deploys applied) that is older than what it ran last, and never newer than an
  earlier stage's target; --build uses one build for every stage instead. Every step of those
  stages is rolled back: it reruns with the input its target build ran it with, on that
  build's pipeline version and config, without rebuilding. A deploy whose last attempt did not
  succeed is rerun even when its last good build is the target. The plan names each step that
  can't be rerun (its recorded input is missing, or an image is a built tarball) and refuses.

  After you confirm (--yes for agents), it blocks promotion into <stage>, cancels every attempt
  at or after it, and reruns the plan's steps, the last stage first. The block stays until
  \`pl unblock\`. A refused plan reruns nothing; you are asked whether to block anyway. If what
  ran changed since the plan, nothing is rerun: plan again. <stage> is the stage's systemName
  (or its id). --dry-run prints the plan (with --json, the plan's JSON) and changes nothing.

  --continue: resumes the newest failed or cancelled rollback run from its failed step.

  With neither, prints the pipeline's block and newest rollback run.

  Wait for it with \`pl wait rollback <pipeline>\`.`,
    async run(ctx) {
      const { id, label } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      const stage = ctx.args.option('until-stage');
      const buildText = ctx.args.option('build');
      if (stage !== undefined && !stage.trim())
        throw new UsageError('--until-stage needs a stage (its systemName or id).');
      if (ctx.args.flag('dry-run') && (ctx.args.flag('yes') || !stage))
        throw new UsageError('--dry-run needs --until-stage and takes no --yes.');
      if (ctx.args.flag('continue')) {
        if (stage || buildText)
          throw new UsageError('--continue takes no --until-stage or --build.');
        const run = await call(
          rollbacksContinueRollback({ client: ctx.api, path: { pipelineId: id } }),
        );
        ctx.out.emit(run, () => {
          ctx.out.line(`Continuing rollback run ${label}#${run.number}.`);
          printRun(ctx.out, label, run);
        });
        return;
      }
      if (!stage) {
        if (buildText) throw new UsageError('--build needs --until-stage.');
        const status = await call(
          rollbacksStatus({ client: ctx.api, path: { pipelineId: id } }),
        );
        ctx.out.emit(status, () => printStatus(ctx.out, label, status));
        return;
      }
      let buildNumber: number | undefined;
      if (buildText !== undefined) {
        buildNumber = /^#?\d{1,9}$/.test(buildText)
          ? Number(buildText.replace(/^#/, ''))
          : NaN;
        if (!Number.isInteger(buildNumber) || buildNumber < 1)
          throw new UsageError('--build must be a run number.');
      }
      const plan = await call(
        rollbacksPlan({
          client: ctx.api,
          path: { pipelineId: id },
          query: { untilStage: stage, build: buildNumber },
        }),
      );
      if (ctx.args.flag('dry-run')) {
        ctx.out.emit(plan, () => printPlan(ctx.out, label, plan));
        return;
      }
      // With --json the plan is in the result; without, it is shown before the question.
      if (!ctx.json) {
        printPlan(ctx.out, label, plan);
        ctx.out.line();
      }
      const cut = cutLabel(blockedAfter(plan));
      await confirm(
        ctx,
        plan.refusals.length
          ? `The plan is refused. Block stage ${cut} anyway (nothing is rerun)?`
          : plan.order.length
            ? `Block stage ${cut} and roll back?`
            : `Nothing to rerun. Block stage ${cut}?`,
      );
      const result = await call(
        rollbacksExecute({
          client: ctx.api,
          path: { pipelineId: id },
          body: {
            untilStage: stage,
            build: buildNumber ?? null,
            steps: plan.order
              .filter((s) => s.target != null)
              .map((s) => ({ step: s.step, current: s.current, target: s.target! })),
          },
        }),
      );
      ctx.out.emit(result, () => printResult(ctx.out, label, result));
      if (result.outcome === 'refused') ctx.exitCode = 1;
    },
  },
  {
    noun: 'unblock',
    operands: 1,
    summary: "Lift a pipeline's rollback block: the newest held run goes on",
    detail: `pl unblock <pipeline>

  Lifts the block a rollback set (one per pipeline). The newest run held at the cut goes on;
  older held runs become obsolete. Refused while a rollback runs.`,
    async run(ctx) {
      const { id, label } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      const status = await call(
        rollbacksUnblock({ client: ctx.api, path: { pipelineId: id } }),
      );
      ctx.out.emit(status, () => {
        ctx.out.line(`Unblocked ${label}.`);
        if (status.latest) {
          ctx.out.line();
          printRun(ctx.out, label, status.latest);
        }
      });
    },
  },
];
