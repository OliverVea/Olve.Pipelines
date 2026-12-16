import { environmentsHistory, environmentsList, type Deployment } from '@olve/api';
import { resolvePipeline } from '../address';
import { call } from '../api';
import { CliError } from '../errors';
import { short, stageName, time } from '../format';
import { table } from '../output';
import {
  PAGING_FLAGS,
  PAGING_OPTIONS,
  pageFooter,
  pagingHelp,
  readPaged,
} from '../paging';
import type { Command } from '../registry';
import { blockedCuts, printBlockedCuts } from './rollback';

/** The tags of the registry images the deploy took (its `PushedImage` inputs), or `-`. */
export function imagesOf(input: unknown): string {
  if (typeof input !== 'object' || input === null) return '-';
  const tags = Object.entries(input as Record<string, unknown>)
    .filter(([key]) => !key.startsWith('$'))
    .map(([, v]) => v)
    .filter(
      (v): v is { tag: string; digest: string } =>
        typeof v === 'object' &&
        v !== null &&
        typeof (v as { tag?: unknown }).tag === 'string' &&
        typeof (v as { digest?: unknown }).digest === 'string',
    )
    .map((v) => v.tag);
  return tags.length ? [...new Set(tags)].join(', ') : '-';
}

/** What a step's `env` may be (the server's manifest check); no other name can have deployments. */
const ENV_NAME = /^[a-z][a-z0-9-]{0,62}$/;

const stage = (d: Deployment) => stageName(d.stageName, d.stageDisplayName) || '-';

/** The image tags the server lists (both views), else read from a full record's input. */
const images = (d: Deployment) =>
  d.images ? (d.images.length ? d.images.join(', ') : '-') : imagesOf(d.input);

const row = (d: Deployment) => [
  `#${d.runNumber}@${d.attemptNumber}`,
  d.versionStamp,
  short(d.commit),
  images(d),
  time(d.deployedAt),
];

/** A record's identity across slices: its id (the attempt's), else run, step and attempt. */
const key = (d: Deployment) =>
  d.id ?? `${d.pipelineId}/${d.runNumber}/${d.step}@${d.attemptNumber}`;

/** An environment row's identity: one per pipeline, environment and deploy step (its id is its newest attempt's). */
const rowKey = (d: Deployment) => `${d.pipelineId}/${d.env}/${d.step}`;

/** How the attempt ended; a record from before attempts were recorded succeeded. */
const outcome = (d: Deployment) => d.outcome ?? 'succeeded';

/**
 * The newer attempt that did not succeed, as `#<run>@<attempt> <outcome>`, or `-`. An environment that never
 * deployed successfully shows its newest attempt as the row itself, so that is named here too.
 */
const attempted = (d: Deployment) => {
  const a = d.attempted ?? (outcome(d) === 'succeeded' ? undefined : d);
  return a ? `#${a.runNumber}@${a.attemptNumber} ${outcome(a)}` : '-';
};

export const envCommands: readonly Command[] = [
  {
    noun: 'env',
    verb: 'list',
    options: ['pipeline', ...PAGING_OPTIONS],
    flags: ['full', ...PAGING_FLAGS],
    summary: 'What each environment of each pipeline runs now',
    detail: `pl env list [--pipeline <pipeline>] [--full] [--limit <n>] [--offset <n>] [--all]

  One row per pipeline, environment and deploy step: the newest succeeded deploy of a step that
  declares \`env\` (a rerun of an older run's deploy counts from when it ran). RUN is
  <run>@<attempt>; STAGE is the stage the step ran in, when the pipeline names it; IMAGE is the
  tags of the images it deployed. Rollback redeploys count too.

  STATE is ok when the newest deploy attempt succeeded, deploying while one runs, and unknown
  when the newest attempt failed, was cancelled or was lost (a restart found its Job gone, or
  its pod was evicted): the environment may then run the last good build, the attempted one,
  or a mix, until a later deploy succeeds. ATTEMPTED is that newer attempt and its outcome. An
  environment that never had a successful deploy shows its newest attempt (RUN is then "-").

  Rows come by pipeline id, environment and step; each page is shown by pipeline name.

  --json prints the slice ({ items, offset, limit, totalCount }), each row without its input and
  output (they can be hundreds of kilobytes); --full includes them.

  Below the table: the pipelines a rollback blocked, and at which stage (\`pl unblock\` lifts
  it). --json leaves them out; \`pl rollback <pipeline> --json\` prints a pipeline's block.

${pagingHelp('Rows', 100)}`,
    async run(ctx) {
      const name = ctx.args.option('pipeline');
      const pipelineId = name ? (await resolvePipeline(ctx.api, name)).id : undefined;
      const view = ctx.args.flag('full') ? 'full' : 'summary';
      const { slice } = await readPaged(
        ctx.args,
        (page) =>
          call(
            environmentsList({
              client: ctx.api,
              query: { ...(pipelineId ? { pipelineId } : {}), view, ...page },
            }),
          ),
        rowKey,
      );
      // The API orders rows by pipeline id; shown by pipeline name.
      const items = [...slice.items].sort(
        (a, b) =>
          a.pipeline.localeCompare(b.pipeline) ||
          a.env.localeCompare(b.env) ||
          a.step.localeCompare(b.step),
      );
      const blocks = ctx.json ? [] : await blockedCuts(ctx, pipelineId);
      ctx.out.emit(slice, () => {
        if (items.length === 0) {
          ctx.out.line('(no deployments: no deploy step that declares env has started)');
          printBlockedCuts(ctx.out, blocks);
          return;
        }
        ctx.out.lines(
          table(
            [
              'PIPELINE',
              'ENV',
              'STAGE',
              'STEP',
              'STATE',
              'RUN',
              'VERSION',
              'COMMIT',
              'IMAGE',
              'DEPLOYED',
              'ATTEMPTED',
            ],
            items.map((d) => {
              const good = outcome(d) === 'succeeded';
              return [
                d.pipeline,
                d.env,
                stage(d),
                d.step,
                d.state ?? 'ok',
                ...(good ? row(d) : ['-', '-', '-', '-', '-']),
                attempted(d),
              ];
            }),
          ),
        );
        const footer = pageFooter(slice, 'row(s)');
        if (footer) ctx.out.line(footer);
        printBlockedCuts(ctx.out, blocks);
      });
    },
  },
  {
    noun: 'env',
    verb: 'history',
    operands: 2,
    options: [...PAGING_OPTIONS],
    flags: [...PAGING_FLAGS, 'full'],
    summary: "An environment's deploy attempts, newest first",
    detail: `pl env history <pipeline> <env> [--limit <n>] [--offset <n>] [--all] [--full]

  The deploy attempts of the environment that its runs still hold, succeeded or not, newest
  first by when they started deploying. OUTCOME is succeeded, in-progress, failed, cancelled or
  lost; DEPLOYED is when it finished (while in progress, when it started).

  --limit <n>    Attempts per page (default 20, at most 500)
  --offset <n>   Skip the n newest (default 0); the footer names the next page's --offset
  --all          Every attempt: reads all pages, each attempt once
  --full         Each attempt's input and output too (printed below the table; in --json,
                 the input and output fields, which are left out otherwise)`,
    async run(ctx) {
      const view = ctx.args.flag('full') ? 'full' : 'summary';
      const env = ctx.args.operand(1) ?? '';
      if (!ENV_NAME.test(env))
        throw new CliError(
          `'${env}' is not an environment name: lowercase letters, digits and '-', starting with a letter.`,
        );
      const { id } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      // A newer attempt shifts later pages by one, so with --all an attempt can come twice: readPaged keeps the first.
      const { slice } = await readPaged(
        ctx.args,
        (page) =>
          call(
            environmentsHistory({
              client: ctx.api,
              path: { pipelineId: id, env },
              query: { ...page, view },
            }),
          ),
        key,
      );

      const items = slice.items;
      ctx.out.emit(slice, () => {
        if (items.length === 0) {
          ctx.out.line(
            slice.totalCount === 0
              ? `(no deployments of '${env}')`
              : `(no deployments from offset ${slice.offset}: '${env}' has ${slice.totalCount})`,
          );
          return;
        }
        ctx.out.lines(
          table(
            ['STAGE', 'STEP', 'RUN', 'VERSION', 'COMMIT', 'IMAGE', 'DEPLOYED', 'OUTCOME'],
            items.map((d) => [stage(d), d.step, ...row(d), outcome(d)]),
          ),
        );
        if (view === 'full')
          for (const d of items) {
            ctx.out.line();
            ctx.out.line(`#${d.runNumber}@${d.attemptNumber} ${d.step} input:`);
            ctx.out.line(JSON.stringify(d.input ?? null, null, 2));
            ctx.out.line(`#${d.runNumber}@${d.attemptNumber} ${d.step} output:`);
            ctx.out.line(JSON.stringify(d.output ?? null, null, 2));
          }
        ctx.out.line();
        ctx.out.line(pageFooter(slice, 'deployment(s)', true));
      });
    },
  },
];
