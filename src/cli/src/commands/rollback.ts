import {
  rollbacksExecute,
  rollbacksPlan,
  rollbacksStatus,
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

/** Without --build: the builds to pick the target from, and how to pick one. */
function printCandidates(out: Output, label: string, plan: RollbackPlan): void {
  out.line(
    `Builds ${label} can roll back to until stage ${cutLabel(plan.cut)} (v${plan.cut.versionNumber}), newest first, one per commit:`,
  );
  if (!plan.candidates.length) {
    out.line('  none on this pipeline version.');
    return;
  }
  out.lines(
    table(
      ['  BUILD', 'COMMIT', 'VERSION', 'DEPLOYED'],
      plan.candidates.map((c) => [
        `  #${c.run}`,
        short(c.commit),
        c.versionStamp,
        time(c.deployedAt),
      ]),
    ),
  );
  out.line();
  out.line(
    `Pick one: pl rollback ${label} --until-stage ${plan.cut.systemName ?? plan.cut.id} --build <build>`,
  );
}

/** The plan as the confirmation shows it: stages, the steps in the order they rerun, refusals. */
export function printPlan(out: Output, label: string, plan: RollbackPlan): void {
  if (plan.build == null) {
    printCandidates(out, label, plan);
    return;
  }
  out.line(
    `Rollback of ${label} until stage ${cutLabel(plan.cut)} (v${plan.cut.versionNumber}), to build #${plan.build}`,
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
        ['  STEP', 'ACTION', 'NOW', 'TARGET', 'COMMIT', 'PROBLEM'],
        plan.order.map((s) => [
          `  ${s.step}`,
          s.action,
          now(s),
          build(s.target),
          short(s.commit),
          s.problem ?? '',
        ]),
      ),
    );
    out.line(`Reverts ${plan.reverts.map((r) => `#${r}`).join(', ') || 'nothing'}.`);
  } else if (!plan.refusals.length)
    out.line(
      `Nothing to rerun: every step already runs #${plan.build} or an older build.`,
    );
  if (plan.warnings.length) {
    out.line('Warnings:');
    for (const w of plan.warnings) out.line(`  ${w}`);
  }
  if (plan.refusals.length) {
    out.line('Refused (nothing would be rerun):');
    for (const r of plan.refusals) out.line(`  ${r}`);
  }
}

/** The steps the rollback blocked (its cut stage's), and how to lift them. */
function printBlockedSteps(out: Output, label: string, cut: RollbackCut): void {
  if (!cut.steps.length) return;
  out.line(
    `Blocked the steps of stage ${cutLabel(cut)}: ${cut.steps.join(', ')}. Runs wait there (the rollback run does not); lift each when you are done:`,
  );
  for (const step of cut.steps) out.line(`  pl step unblock "${label}/${step}"`);
}

function printResult(out: Output, label: string, result: RollbackResult): void {
  switch (result.outcome) {
    case 'started':
      out.line(`Started rollback run ${label}#${result.run}.`);
      printBlockedSteps(out, label, result.plan.cut);
      break;
    case 'nothingToDo':
      out.line('Nothing to rerun.');
      printBlockedSteps(out, label, result.plan.cut);
      break;
    case 'refused':
      out.line('Refused: nothing was rerun.');
      for (const r of result.plan.refusals) out.line(`  ${r}`);
      printBlockedSteps(out, label, result.plan.cut);
      break;
  }
}

function printRun(out: Output, label: string, run: RollbackRun): void {
  out.line(
    `${label}#${run.number}  ${run.status}  rollback until ${cutLabel(run.cut)}${run.startedBy ? `  by ${run.startedBy}` : ''}  ${time(run.createdAt)}`,
  );
  out.lines(
    table(
      ['  STEP', 'ACTION', 'FROM', 'TO', 'STATUS'],
      run.steps.map((s) => [
        `  ${s.step}`,
        s.action,
        build(s.current || null),
        build(s.target),
        s.status,
      ]),
    ),
  );
  if (run.reverts.length)
    out.line(`Reverts ${run.reverts.map((r) => `#${r}`).join(', ')}.`);
}

function printStatus(out: Output, label: string, status: RollbackStatus): void {
  if (!status.latest) {
    out.line('No rollback has run.');
    return;
  }
  printRun(out, label, status.latest);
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
    flags: ['yes', 'dry-run'],
    aliases: { y: 'yes' },
    summary: "Roll a pipeline back until a stage and block that stage's steps",
    detail: `pl rollback <pipeline> --until-stage <stage> --build <build> [--yes | --dry-run]
pl rollback <pipeline> --until-stage <stage>
pl rollback <pipeline>

  --until-stage --build: plans the rollback on the server and prints it. Each step from <stage>
  to the last goes back to <build> when <build> is older than the newest build that started
  deploying there (its last success, or a newer attempt that did not succeed); every other step
  stays. A step that goes back reruns with the input <build> ran it with, on that build's
  pipeline version and config, without rebuilding. The plan names each step that can't be
  rerun (<build> never ran it successfully, its recorded input is missing, or an image is a
  built tarball) and refuses.

  After you confirm (--yes for agents), it blocks every step of <stage> (the ordinary step
  block: runs wait there, the rollback run does not) and starts a rollback run. Other runs past
  the cut are cancelled: their steps there that have not started are cancelled, running ones
  finish, and the rollback waits for them. Then it reruns the plan's steps, the last stage
  first. The blocks stay until you lift them, step by step: \`pl step unblock
  "<pipeline>/<step>"\` (it prints each). A refused plan reruns nothing; you are asked whether
  to block anyway. If what ran changed since the plan, or another rollback is running, nothing
  is rerun or blocked: plan again. If a step fails, run the same command again. <stage> is the
  stage's systemName (or its id). --dry-run prints the plan (with --json, the plan's JSON) and
  changes nothing.

  Without --build, lists the builds to pick from (every build on the same pipeline version,
  newest first, one per commit) and changes nothing.

  Without --until-stage, prints the pipeline's newest rollback run (\`pl step blocked <pipeline>\`
  lists the blocked steps).

  Wait for it with \`pl wait rollback <pipeline>\`.`,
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
      if (ctx.args.flag('dry-run') || buildNumber === undefined) {
        ctx.out.emit(plan, () => printPlan(ctx.out, label, plan));
        return;
      }
      // With --json the plan is in the result; without, it is shown before the question.
      if (!ctx.json) {
        printPlan(ctx.out, label, plan);
        ctx.out.line();
      }
      const cut = `stage ${cutLabel(plan.cut)}'s steps (${plan.cut.steps.join(', ')})`;
      await confirm(
        ctx,
        plan.refusals.length
          ? `The plan is refused. Block ${cut} anyway (nothing is rerun)?`
          : plan.order.length
            ? `Block ${cut} and roll back?`
            : `Nothing to rerun. Block ${cut}?`,
      );
      const result = await call(
        rollbacksExecute({
          client: ctx.api,
          path: { pipelineId: id },
          body: {
            untilStage: stage,
            build: buildNumber,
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
];
