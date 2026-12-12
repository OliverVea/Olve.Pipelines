import {
  environmentsHistory,
  environmentsList,
  type Deployment,
  type DeploymentSlice,
} from '@olve/api';
import { resolvePipeline } from '../address';
import { call } from '../api';
import { CliError } from '../errors';
import { short, stageName, time } from '../format';
import { table } from '../output';
import type { Command } from '../registry';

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

/** The page size `--all` reads with: the server's maximum. */
const ALL_PAGE = 500;

/** An integer option from `min` to `max`, or undefined when it is not given. */
function intOption(
  text: string | undefined,
  name: string,
  min: number,
  max: number,
): number | undefined {
  if (text === undefined) return undefined;
  if (!/^\d+$/.test(text) || Number(text) < min || Number(text) > max)
    throw new CliError(
      max === MAX_INT
        ? `--${name} must be an integer from ${min} up.`
        : `--${name} must be an integer from ${min} to ${max}.`,
    );
  return Number(text);
}

const MAX_INT = 2_147_483_647;

/** A record's identity across slices: its id (the attempt's), else run, step and attempt. */
const key = (d: Deployment) => d.id ?? `${d.runNumber}/${d.step}@${d.attemptNumber}`;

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
    options: ['pipeline'],
    flags: ['full'],
    summary: 'What each environment of each pipeline runs now',
    detail: `pl env list [--pipeline <pipeline>] [--full]

  One row per pipeline, environment and deploy step: the newest succeeded deploy of a step that
  declares \`env\` (a rerun of an older run's deploy counts from when it ran). RUN is
  <run>@<attempt>; STAGE is the stage the step ran in, when the pipeline names it; IMAGE is the
  tags of the images it deployed.

  STATE is ok when the newest deploy attempt succeeded, deploying while one runs, and unknown
  when the newest attempt failed, was cancelled or was lost (a restart found its Job gone, or
  its pod was evicted): the environment may then run the last good build, the attempted one,
  or a mix, until a later deploy succeeds. ATTEMPTED is that newer attempt and its outcome. An
  environment that never had a successful deploy shows its newest attempt (RUN is then "-").

  --json prints each row without its input and output (they can be hundreds of kilobytes);
  --full includes them.`,
    async run(ctx) {
      const name = ctx.args.option('pipeline');
      const pipelineId = name ? (await resolvePipeline(ctx.api, name)).id : undefined;
      const items = await call(
        environmentsList({
          client: ctx.api,
          query: {
            ...(pipelineId ? { pipelineId } : {}),
            view: ctx.args.flag('full') ? 'full' : 'summary',
          },
        }),
      );
      ctx.out.emit(items, () => {
        if (items.length === 0) {
          ctx.out.line('(no deployments: no deploy step that declares env has started)');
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
      });
    },
  },
  {
    noun: 'env',
    verb: 'history',
    operands: 2,
    options: ['limit', 'offset'],
    flags: ['all', 'full'],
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
      const limit = intOption(ctx.args.option('limit'), 'limit', 1, ALL_PAGE);
      const offset = intOption(ctx.args.option('offset'), 'offset', 0, MAX_INT);
      const all = ctx.args.flag('all');
      if (all && offset !== undefined)
        throw new CliError('--all reads from the start: drop --offset.');
      const view = ctx.args.flag('full') ? 'full' : 'summary';
      const env = ctx.args.operand(1) ?? '';
      if (!ENV_NAME.test(env))
        throw new CliError(
          `'${env}' is not an environment name: lowercase letters, digits and '-', starting with a letter.`,
        );
      const { id } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      const page = (offset: number | undefined, limit: number | undefined) =>
        call(
          environmentsHistory({
            client: ctx.api,
            path: { pipelineId: id, env },
            query: { offset, limit, view },
          }),
        );

      let slice: DeploymentSlice;
      if (all) {
        // A newer attempt shifts later pages by one, so an attempt can come twice: keep the first.
        const seen = new Map<string, Deployment>();
        const size = limit ?? ALL_PAGE;
        let next = 0;
        let total = 0;
        do {
          const s = await page(next, size);
          for (const d of s.items) if (!seen.has(key(d))) seen.set(key(d), d);
          total = s.totalCount;
          next = s.offset + s.limit;
          if (s.items.length === 0) break;
        } while (next < total);
        const items = [...seen.values()];
        slice = { items, offset: 0, limit: items.length, totalCount: items.length };
      } else {
        slice = await page(offset, limit);
      }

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
        const last = slice.offset + items.length;
        const more = !all && last < slice.totalCount;
        ctx.out.line(
          `${slice.offset + 1}-${last} of ${slice.totalCount} deployment(s)` +
            (more ? ` · next: --offset ${last}` : ''),
        );
      });
    },
  },
];
