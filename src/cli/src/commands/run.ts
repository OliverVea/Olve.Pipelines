import {
  runsCancel,
  runsChanges,
  runsContinue,
  runsCriticalPath,
  runsGet,
  runsList,
  runsPause,
  runsRerun,
  runsStart,
  runsUnpause,
  type CriticalPathLead,
  type Run,
  type RunChanges,
  type RunStart,
  type RunStep,
  type RunStepCell,
  type RunSummary,
} from '@olve/api';
import { formatAddress, resolvePipeline, resolveRun } from '../address';
import { call } from '../api';
import { CliError } from '../errors';
import { duration, json, short, stageName, time } from '../format';
import { buildInput, pipelineInputSchema } from '../input';
import { Output, table } from '../output';
import {
  ALL_PAGE,
  MAX_INT,
  pagingOptions,
  intOption,
  pageFooter,
  readPaged,
  type Page,
} from '../paging';
import type { Slice } from '@olve/client';
import type { Command } from '../registry';

export function printOutcome(out: Output, label: string, start: RunStart): void {
  if (start.outcome === 'started') {
    out.line(formatAddress(label, start.run.number));
    out.line(
      `started run #${start.run.number} on v${start.run.versionNumber} (${start.run.versionStamp})`,
    );
  } else if (start.outcome === 'deduplicated') {
    out.line(formatAddress(label, start.run.number));
    out.line(
      `deduplicated: run #${start.run.number} already has this input (${start.run.status})`,
    );
  } else if (start.outcome === 'queued') {
    out.line(
      'queued: the pipeline is switching versions; the run starts when the switch completes',
    );
  } else out.line((start as { outcome: string }).outcome);
}

/** The trigger's name and how its event came, or who started the run. */
function origin(d: Run): string {
  const o = d.origin;
  if (o?.trigger) return ` (${o.trigger}${o.via ? `, via ${o.via}` : ''})`;
  return o?.startedBy ? ` (by ${o.startedBy})` : '';
}

export function note(r: RunSummary): string {
  const notes: string[] = [];
  if (r.heldAt) notes.push(`held at ${r.heldAt}`);
  if (r.pausedAt && r.status === 'Running') notes.push('paused');
  if (r.supersededByNumber) notes.push(`superseded by #${r.supersededByNumber}`);
  if (r.rerunOfNumber) notes.push(`rerun of #${r.rerunOfNumber}`);
  return notes.join('; ');
}

function stepNote(s: RunStep | RunStepCell): string {
  const notes: string[] = [];
  if ('blocked' in s && s.blocked) notes.push('blocked');
  if (s.succeededAttempt !== null && s.succeededAttempt !== s.latestAttempt)
    notes.push(`uses @${s.succeededAttempt}`);
  if (s.reason) notes.push(s.reason);
  for (const l of s.links ?? [])
    notes.push(`→ ${l.url}${l.label ? ` (${l.label})` : ''}`);
  return notes.join('; ');
}

const attemptOf = (s: RunStep | RunStepCell) =>
  s.latestAttempt != null ? `@${s.latestAttempt}/${s.attemptCount}` : '-';

/** A matrix step's progress: its cells that succeeded or were skipped, out of all of them. */
const cellsDone = (cells: RunStepCell[]) =>
  `${cells.filter((c) => c.status === 'succeeded' || c.status === 'skipped').length}/${cells.length} cells`;

/** What a run changes since the newest older run that succeeded; nothing when it changes nothing. */
function printChanges(out: Output, d: Run, c: RunChanges | null | undefined): void {
  if (!c || c.sinceNumber == null) return;
  const parts = [`since #${c.sinceNumber}`];
  if (c.sinceVersionNumber !== d.versionNumber)
    parts.push(`v${c.sinceVersionNumber} → v${d.versionNumber}`);
  if ((c.sinceConfigSnapshot ?? null) !== (d.configSnapshot ?? null))
    parts.push(`config #${c.sinceConfigSnapshot ?? '-'} → #${d.configSnapshot ?? '-'}`);
  if (c.commits) parts.push(`${c.totalCommits ?? c.commits.length} commit(s)`);
  if (c.commitsError) parts.push(`commits unavailable: ${c.commitsError}`);
  out.line(`changes:   ${parts.join(' · ')}`);
  for (const x of c.commits ?? [])
    out.line(`  ${short(x.sha)}  ${x.title}  (${x.author})`);
}

export function printRun(
  out: Output,
  label: string,
  d: Run,
  changes?: RunChanges | null,
): void {
  out.line(`${formatAddress(label, d.number)}  ${d.status}`);
  out.line(
    `version:   v${d.versionNumber}${d.configSnapshot != null ? `, config #${d.configSnapshot}` : ''} · ${d.versionStamp} · commit ${short(d.commitSha)}`,
  );
  out.line(
    `trigger:   ${d.triggerKind}${origin(d)} · created ${time(d.createdAt)} · finished ${time(d.finishedAt)} · took ${duration(d.createdAt, d.finishedAt)}`,
  );
  out.line(`input:     ${json(d.input)}`);
  if (d.config != null) out.line(`config:    ${d.config}`);
  const n = note(d);
  if (n) out.line(`note:      ${n}`);
  out.line(
    `continue:  ${d.continuable ? 'possible' : 'no (not on the active version, or superseded)'}`,
  );
  printChanges(out, d, changes);

  if (d.stages.length === 0) {
    out.line();
    out.line(
      "(stage layout unavailable: the pinned version's manifest could not be read)",
    );
    return;
  }
  for (const stage of d.stages) {
    out.line();
    const when = stage.when.length
      ? '  when ' +
        stage.when
          .map((c) => `${c.field} in [${c.values.map((v) => json(v)).join(', ')}]`)
          .join(' and ')
      : '';
    const name = stageName(stage.systemName, stage.displayName);
    out.line(`stage ${stage.index + 1}${name ? ` · ${name}` : ''}${when}`);
    out.lines(
      table(
        ['  STEP', 'STATUS', 'ATTEMPT', 'TOOK', 'NOTE'],
        stage.steps.flatMap((s) => [
          [
            '  ' + s.name,
            s.status,
            s.cells ? cellsDone(s.cells) : attemptOf(s),
            duration(s.startedAt, s.finishedAt),
            stepNote(s),
          ],
          ...(s.cells ?? []).map((c) => [
            '    ' + c.name,
            c.status,
            attemptOf(c),
            duration(c.startedAt, c.finishedAt),
            stepNote(c),
          ]),
        ]),
      ),
    );
  }
}

const seconds = (s: number) =>
  duration('1970-01-01T00:00:00Z', new Date(Math.max(0, s) * 1000).toISOString());

function positive(text: string | undefined, option: string): number | undefined {
  if (text === undefined) return undefined;
  const n = Number(text.replace(/^[#v]/, ''));
  if (!/^[#v]?\d+$/.test(text) || n < 1)
    throw new CliError(`--${option} must be a positive number.`);
  return n;
}

export const runCommands: Command[] = [
  {
    noun: 'trigger',
    operands: 1,
    summary: "Start a run on the pipeline's current version and print its address",
    args: '<pipeline>',
    options: {
      input: {
        value: 'json|@file|@-',
        help: 'The whole input as a JSON object, a file or stdin',
      },
      field: {
        value: 'k=v',
        help: 'Set one input field, typed by the input model',
        repeatable: true,
      },
    },
    examples: ['pl trigger olve-pipelines --field deployTo=beta --field sha=65bdc91'],
    async run(ctx) {
      const { id, label } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      const fields = ctx.args.options('field');
      const schema = fields.length ? await pipelineInputSchema(ctx, id) : undefined;
      const input = await buildInput(ctx.args.option('input'), fields, schema, ctx.stdin);
      const start = await call(
        runsStart({ client: ctx.api, path: { pipelineId: id }, body: input }),
      );
      ctx.out.emit(start, () => printOutcome(ctx.out, label, start));
    },
  },
  {
    noun: 'run',
    verb: 'list',
    operands: 1,
    summary: "List a pipeline's runs, newest first",
    args: '<pipeline>',
    options: {
      ...pagingOptions('Runs', 20),
      page: { value: 'n', help: 'Older form of --offset: skips page * page-size runs' },
      'page-size': { value: 'n', help: 'Older form of --limit', default: '20' },
    },
    async run(ctx) {
      const { id } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      const fetchPage = (page: Page) =>
        call(
          runsList({
            client: ctx.api,
            path: { pipelineId: id },
            query: { ...page, limit: page.limit ?? 20 },
          }),
        );
      const pageText = ctx.args.option('page');
      const sizeText = ctx.args.option('page-size');
      let slice: Slice<RunSummary>;
      if (pageText !== undefined || sizeText !== undefined) {
        if (
          ctx.args.option('limit') !== undefined ||
          ctx.args.option('offset') !== undefined ||
          ctx.args.flag('all')
        )
          throw new CliError(
            '--page and --page-size are the older form of --offset and --limit: use one or the other.',
          );
        const page = intOption(pageText, 'page', 0, MAX_INT) ?? 0;
        const pageSize = intOption(sizeText, 'page-size', 1, ALL_PAGE) ?? 20;
        slice = await fetchPage({ offset: page * pageSize, limit: pageSize });
      } else {
        ({ slice } = await readPaged(ctx.args, fetchPage));
      }
      const runs = slice;
      ctx.out.emit(runs, () => {
        ctx.out.lines(
          table(
            ['RUN', 'STATUS', 'TRIGGER', 'VERSION', 'CREATED', 'TOOK', 'NOTE'],
            runs.items.map((r) => [
              `#${r.number}`,
              r.status,
              r.triggerKind,
              `v${r.versionNumber}`,
              time(r.createdAt),
              duration(r.createdAt, r.finishedAt),
              note(r),
            ]),
          ),
        );
        ctx.out.line();
        ctx.out.line(pageFooter(slice, 'run(s)', true));
      });
    },
  },
  {
    noun: 'run',
    verb: 'get',
    operands: 1,
    summary: 'Show a run: input, version, each stage and step',
    args: '<pipeline>#<run>',
    async run(ctx) {
      const { id, label, address } = await resolveRun(ctx.api, ctx.args.operand(0)!);
      const n = address.run;
      const [run, changes] = await Promise.all([
        call(runsGet({ client: ctx.api, path: { pipelineId: id, number: n } })),
        runsChanges({
          client: ctx.api,
          path: { pipelineId: id },
          query: { from: n, to: n },
        })
          .then((r) => r.data?.items?.[0] ?? null)
          .catch(() => null),
      ]);
      ctx.out.emit(run, () => printRun(ctx.out, label, run, changes));
    },
  },
  {
    noun: 'run',
    verb: 'cancel',
    operands: 1,
    summary: 'Cancel a run and its scheduled and in-progress attempts',
    args: '<pipeline>#<run>',
    async run(ctx) {
      const { id, label, address } = await resolveRun(ctx.api, ctx.args.operand(0)!);
      const run = await call(
        runsCancel({ client: ctx.api, path: { pipelineId: id, number: address.run } }),
      );
      ctx.out.emit(run, () =>
        ctx.out.line(`${formatAddress(label, run.number)}  ${run.status}`),
      );
    },
  },
  {
    noun: 'run',
    verb: 'pause',
    operands: 1,
    summary: 'Pause a run: its current stage finishes, no later one starts',
    args: '<pipeline>#<run>',
    async run(ctx) {
      const { id, label, address } = await resolveRun(ctx.api, ctx.args.operand(0)!);
      const run = await call(
        runsPause({ client: ctx.api, path: { pipelineId: id, number: address.run } }),
      );
      const at = formatAddress(label, run.number);
      ctx.out.emit(run, () =>
        ctx.out.line(
          run.pausedAt
            ? `${at}  paused: its current stage finishes; unpause with \`pl run unpause ${at}\``
            : `${at}  ${run.status}`,
        ),
      );
    },
  },
  {
    noun: 'run',
    verb: 'unpause',
    operands: 1,
    summary: 'Unpause a run: it carries on where it stopped',
    args: '<pipeline>#<run>',
    async run(ctx) {
      const { id, label, address } = await resolveRun(ctx.api, ctx.args.operand(0)!);
      const run = await call(
        runsUnpause({ client: ctx.api, path: { pipelineId: id, number: address.run } }),
      );
      ctx.out.emit(run, () =>
        ctx.out.line(`${formatAddress(label, run.number)}  ${run.status}`),
      );
    },
  },
  {
    noun: 'run',
    verb: 'rerun',
    operands: 1,
    summary: 'Start a new run with the same input on the current version',
    args: '<pipeline>#<run>',
    async run(ctx) {
      const { id, label, address } = await resolveRun(ctx.api, ctx.args.operand(0)!);
      const start = await call(
        runsRerun({ client: ctx.api, path: { pipelineId: id, number: address.run } }),
      );
      ctx.out.emit(start, () => printOutcome(ctx.out, label, start));
    },
  },
  {
    noun: 'run',
    verb: 'continue',
    operands: 1,
    summary: 'Continue a run past where it stopped, optionally changing input fields',
    args: '<pipeline>#<run>',
    options: {
      field: {
        value: 'k=v',
        help: 'Change one input field, typed by the input model',
        repeatable: true,
      },
      input: {
        value: 'json|@file|@-',
        help: 'Fields to change as a JSON object, a file or stdin',
      },
    },
    examples: ['pl run continue olve-pipelines#412 --field deployTo=prod'],
    async run(ctx) {
      const { id, label, address } = await resolveRun(ctx.api, ctx.args.operand(0)!);
      const fields = ctx.args.options('field');
      let changes: Record<string, unknown> | undefined;
      if (fields.length || ctx.args.option('input') !== undefined) {
        // Type --field values by the run's *pinned* input model.
        let schema;
        if (fields.length) {
          const run = await call(
            runsGet({ client: ctx.api, path: { pipelineId: id, number: address.run } }),
          ).catch(() => undefined);
          if (run) schema = await pipelineInputSchema(ctx, id, run.versionNumber);
        }
        changes = await buildInput(ctx.args.option('input'), fields, schema, ctx.stdin);
      }
      const run = await call(
        runsContinue({
          client: ctx.api,
          path: { pipelineId: id, number: address.run },
          body: changes ? { input: changes } : {},
        }),
      );
      ctx.out.emit(run, () =>
        ctx.out.line(
          `${formatAddress(label, run.number)}  ${run.status} (input ${json(run.input)})`,
        ),
      );
    },
  },
  {
    noun: 'run',
    verb: 'critical-path',
    operands: 1,
    summary: 'Show the critical path of a range of runs: where the time goes',
    args: '<pipeline>',
    usage:
      '<pipeline> [--from <run> | --since-version <v>] [--to <run>] [--step <name>] [--all]',
    options: {
      from: {
        value: 'run',
        help: 'First run of the range, at most 500 runs',
        default: 'the latest 20',
      },
      'since-version': {
        value: 'v',
        help: 'From the first run on pipeline version v or later',
      },
      to: { value: 'run', help: 'Last run of the range', default: 'the latest' },
      step: { value: 'name', help: 'Also list the runs where this step was on the path' },
      all: { help: 'Include failed and cancelled runs (default: succeeded only)' },
    },
    async run(ctx) {
      const from = positive(ctx.args.option('from'), 'from');
      const to = positive(ctx.args.option('to'), 'to');
      const sinceVersion = positive(ctx.args.option('since-version'), 'since-version');
      const { id } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      const report = await call(
        runsCriticalPath({
          client: ctx.api,
          path: { pipelineId: id },
          query: {
            from,
            to,
            includeUnsuccessful: ctx.args.flag('all') || undefined,
            sinceVersion,
          },
        }),
      );
      const step = ctx.args.option('step');
      ctx.out.emit(report, () => {
        if (report.runs.length === 0) {
          ctx.out.line(`(no runs to report in #${report.from}..#${report.to})`);
          for (const skip of report.skipped)
            ctx.out.line(`#${skip.number}: ${skip.reason}`);
          return;
        }
        ctx.out.lines(
          table(
            ['RUN', 'STATUS', 'LEAD', 'PATH', 'IDLE', 'INPUT', 'CRITICAL PATH'],
            report.runs.map((r) => [
              `#${r.number}`,
              r.status,
              r.lead ? seconds(r.lead.seconds) : '-',
              seconds(r.seconds),
              r.idleSeconds >= 1 ? seconds(r.idleSeconds) : '-',
              r.inputSeconds >= 1 ? seconds(r.inputSeconds) : '-',
              r.path
                .map(
                  (p) =>
                    `${p.step}${p.attempts > 1 ? `×${p.attempts}` : ''} ${seconds(p.seconds)}`,
                )
                .join(' → '),
            ]),
          ),
        );
        ctx.out.line();
        const known = report.runs.filter((r) => r.activeSeconds != null);
        const overhead = known.length
          ? `; overhead ${seconds(known.reduce((sum, r) => sum + r.seconds - r.path.reduce((w, p) => w + p.waitSeconds, 0) - r.activeSeconds!, 0) / known.length)} per run (${known.length} with timings)`
          : '';
        ctx.out.line(
          `${report.runs.length} run(s) in #${report.from}..#${report.to}: ${seconds(report.totalSeconds)} on the critical path, ${seconds(report.averageSeconds)} per run${overhead}`,
        );
        const leads = report.runs.flatMap((r) => (r.lead ? [r.lead] : []));
        if (leads.length) {
          const part = (pick: (l: CriticalPathLead) => number | null | undefined) => {
            const values = leads.map(pick).filter((v): v is number => v != null);
            return values.length
              ? seconds(values.reduce((a, b) => a + b, 0) / values.length)
              : '?';
          };
          ctx.out.line(
            `lead (push to first step), average of ${leads.length}: ${seconds(leads.reduce((a, l) => a + l.seconds, 0) / leads.length)} = detect ${part((l) => l.detect)} + check ${part((l) => l.check)} + map ${part((l) => l.map)} + start ${part((l) => l.start)}`,
          );
        }
        ctx.out.line();
        ctx.out.lines(
          table(
            ['STEP', 'ON PATH', 'TOTAL', 'SHARE', 'AVG WHEN ON', 'WAIT', 'AVG OVERHEAD'],
            report.steps.map((s) => [
              s.step,
              `${s.runs}/${report.runs.length}`,
              seconds(s.seconds),
              `${(s.share * 100).toFixed(1)}%`,
              seconds(s.averageSeconds),
              seconds(s.waitSeconds),
              s.overheadSeconds != null ? seconds(s.overheadSeconds) : '-',
            ]),
          ),
        );
        const notes = [
          ...report.runs.flatMap((r) => r.notes.map((n) => `#${r.number}: ${n}`)),
          ...report.skipped.map((s) => `#${s.number}: not reported (${s.reason})`),
        ];
        if (notes.length) {
          ctx.out.line();
          ctx.out.lines(notes);
        }
        if (step !== undefined) {
          const runs = report.steps.find((s) => s.step === step)?.runNumbers ?? [];
          const onPath = new Map(
            report.runs.map((r) => [
              r.number,
              r.path
                .filter((p) => p.step === step)
                .reduce((sum, p) => sum + p.seconds, 0),
            ]),
          );
          ctx.out.line();
          ctx.out.line(
            `${step} was on the critical path in ${runs.length}/${report.runs.length} run(s)` +
              (runs.length
                ? ': ' +
                  runs.map((n) => `#${n} (${seconds(onPath.get(n) ?? 0)})`).join(', ')
                : ''),
          );
        }
      });
    },
  },
];
