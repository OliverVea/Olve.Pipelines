import {
  rollbacksBuilds,
  rollbacksExecute,
  rollbacksPreview,
  rollbacksStatus,
  type RollbackCut,
  type RollbackPreview,
  type RollbackRun,
  type RollbackStatus,
  type RollbackStepAction,
} from '@olve/api';
import { resolvePipeline } from '../address';
import { call } from '../api';
import { CliError, UsageError } from '../errors';
import { short, time } from '../format';
import type { Output } from '../output';
import { table } from '../output';
import { pageFooter, pagingOptions, readPaged } from '../paging';
import type { Command, CommandContext } from '../registry';

const cutLabel = (cut: RollbackCut): string =>
  `${cut.displayName ?? cut.systemName ?? cut.id}${cut.systemName && cut.displayName ? ` (${cut.systemName})` : ''}`;

const cutName = (cut: RollbackCut): string => cut.systemName ?? cut.id;

const builds = (numbers: readonly number[]): string =>
  numbers.map((n) => `#${n}`).join(', ');

const actionNote: Record<RollbackStepAction, string> = {
  reuse: 'its output is reused',
  excluded: "the build's input leaves it out",
  rerun: 'runs again',
  rollbackAction: 'runs its rollback action',
  firstRun: 'runs for the first time',
};

/** What the rollback will run, step by step, and the builds it pauses. */
export function printPreview(out: Output, label: string, preview: RollbackPreview): void {
  out.line(
    `Rollback of ${label} until stage ${cutLabel(preview.cut)} to build #${preview.target}:`,
  );
  out.lines(
    table(
      ['  STAGE', 'STEP', 'ACTION', ''],
      preview.steps.map((s) => [
        `  ${s.stage}`,
        s.step,
        s.action,
        s.publishes ? `${actionNote[s.action]}: it publishes` : actionNote[s.action],
      ]),
    ),
  );
  out.line(
    preview.pauses.length
      ? `Pauses ${builds(preview.pauses)}: they started stage ${cutLabel(preview.cut)} or a later one.`
      : 'Pauses no build.',
  );
}

/** The started rollback run, and how to lift the block and the pauses it set. */
function printStarted(out: Output, label: string, run: RollbackRun): void {
  out.line(
    `Started rollback run ${label}#${run.number}: build #${run.target} from stage ${cutLabel(run.cut)} on.`,
  );
  if (run.cut.steps.length) {
    out.line(
      `Blocked the steps of stage ${cutLabel(run.cut)}: ${run.cut.steps.join(', ')}. Runs wait there (rollbacks do not); lift each when you are done:`,
    );
    for (const step of run.cut.steps) out.line(`  pl step unblock "${label}/${step}"`);
  }
  if (run.paused.length) {
    out.line(`Paused ${builds(run.paused)}; each goes on once unpaused:`);
    for (const n of run.paused) out.line(`  pl run unpause ${label}#${n}`);
  }
  out.line(`Follow it: pl wait rollback ${label}`);
}

function printStatus(out: Output, label: string, status: RollbackStatus): void {
  const run = status.latest;
  if (!run) {
    out.line('No rollback has run.');
    return;
  }
  out.line(
    `${label}#${run.number}  ${run.status}  rollback until ${cutLabel(run.cut)} to #${run.target}${run.startedBy ? `  by ${run.startedBy}` : ''}  ${time(run.createdAt)}`,
  );
  if (run.heldAt) out.line(`Held at blocked step '${run.heldAt}'.`);
  if (run.paused.length) out.line(`Paused ${builds(run.paused)} when it started.`);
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
    aliases: { y: 'yes' },
    summary: 'Roll a pipeline back until a stage to an older build',
    args: '<pipeline>',
    usage:
      '<pipeline> [--until-stage <stage>] [--build <run>] [--yes | --dry-run] [--limit <n>] [--offset <n>] [--all]',
    options: {
      'until-stage': {
        value: 'stage',
        help: 'First stage the build deploys again, by systemName; its steps are blocked',
      },
      build: {
        value: 'run',
        help: 'Build to deploy (without it: list the builds)',
      },
      yes: { help: "Don't ask before rolling back" },
      'dry-run': { help: 'Print what the rollback would run and change nothing' },
      ...pagingOptions('Builds', 20),
    },
    examples: [
      'pl rollback my-app --until-stage beta',
      'pl rollback my-app --until-stage beta --build 41',
    ],
    async run(ctx) {
      const { id, label } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      const stage = ctx.args.option('until-stage');
      const buildText = ctx.args.option('build');
      if (stage !== undefined && !stage.trim())
        throw new UsageError('--until-stage needs a stage (its systemName or id).');
      if (ctx.args.flag('dry-run') && (ctx.args.flag('yes') || !stage))
        throw new UsageError('--dry-run needs --until-stage and takes no --yes.');
      if (stage && buildText === undefined && ctx.args.flag('yes'))
        throw new UsageError(
          '--yes needs --build: without it, pl rollback lists the builds to pick from.',
        );
      if (!stage) {
        if (buildText) throw new UsageError('--build needs --until-stage.');
        const status = await call(
          rollbacksStatus({ client: ctx.api, path: { pipelineId: id } }),
        );
        ctx.out.emit(status, () => printStatus(ctx.out, label, status));
        return;
      }
      if (buildText === undefined) {
        const { slice } = await readPaged(ctx.args, (page) =>
          call(
            rollbacksBuilds({
              client: ctx.api,
              path: { pipelineId: id },
              query: { untilStage: stage, ...page },
            }),
          ),
        );
        ctx.out.emit(slice, () => {
          ctx.out.line(
            `Builds ${label} can deploy from stage ${stage} on, newest first:`,
          );
          if (!slice.items.length) ctx.out.line('  none.');
          else
            ctx.out.lines(
              table(
                ['  BUILD', 'STATUS', 'COMMIT', 'VERSION', 'FINISHED'],
                slice.items.map((c) => [
                  `  #${c.run}`,
                  c.status,
                  short(c.commit),
                  c.versionStamp,
                  time(c.finishedAt ?? c.createdAt),
                ]),
              ),
            );
          const footer = pageFooter(slice, 'builds');
          if (footer) ctx.out.line(footer);
          ctx.out.line(
            `Pick one: pl rollback ${label} --until-stage ${stage} --build <build>`,
          );
        });
        return;
      }
      const buildNumber = /^#?\d{1,9}$/.test(buildText)
        ? Number(buildText.replace(/^#/, ''))
        : NaN;
      if (!Number.isInteger(buildNumber) || buildNumber < 1)
        throw new UsageError('--build must be a run number.');
      const preview = await call(
        rollbacksPreview({
          client: ctx.api,
          path: { pipelineId: id },
          query: { untilStage: stage, build: buildNumber },
        }),
      );
      if (ctx.args.flag('dry-run')) {
        ctx.out.emit(preview, () => printPreview(ctx.out, label, preview));
        return;
      }
      // With --json the preview is left out; without, it is shown before the question.
      if (!ctx.json) {
        printPreview(ctx.out, label, preview);
        ctx.out.line();
      }
      const pausing = preview.pauses.length ? `, pause ${builds(preview.pauses)}` : '';
      await confirm(
        ctx,
        `Block stage ${cutLabel(preview.cut)}'s steps (${preview.cut.steps.join(', ')})${pausing} and deploy #${preview.target} from stage ${cutName(preview.cut)} on?`,
      );
      const run = await call(
        rollbacksExecute({
          client: ctx.api,
          path: { pipelineId: id },
          body: { untilStage: stage, build: buildNumber },
        }),
      );
      ctx.out.emit(run, () => printStarted(ctx.out, label, run));
    },
  },
];
