import { environmentsHistory, environmentsList, type Deployment } from '@olve/api';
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

const row = (d: Deployment) => [
  `#${d.runNumber}@${d.attemptNumber}`,
  d.versionStamp,
  short(d.commit),
  imagesOf(d.input),
  time(d.deployedAt),
];

export const envCommands: readonly Command[] = [
  {
    noun: 'env',
    verb: 'list',
    options: ['pipeline'],
    summary: 'What each environment of each pipeline runs now',
    detail: `pl env list [--pipeline <pipeline>]

  One row per pipeline, environment and deploy step: the newest succeeded deploy of a step that
  declares \`env\` (a rerun of an older run's deploy counts from when it ran). RUN is
  <run>@<attempt>; STAGE is the stage the step ran in, when the pipeline names it; IMAGE is the
  tags of the images it deployed.`,
    async run(ctx) {
      const name = ctx.args.option('pipeline');
      const pipelineId = name ? (await resolvePipeline(ctx.api, name)).id : undefined;
      const items = await call(
        environmentsList({
          client: ctx.api,
          query: pipelineId ? { pipelineId } : undefined,
        }),
      );
      ctx.out.emit(items, () => {
        if (items.length === 0) {
          ctx.out.line(
            '(no deployments: no deploy step that declares env has succeeded)',
          );
          return;
        }
        ctx.out.lines(
          table(
            [
              'PIPELINE',
              'ENV',
              'STAGE',
              'STEP',
              'RUN',
              'VERSION',
              'COMMIT',
              'IMAGE',
              'DEPLOYED',
            ],
            items.map((d) => [d.pipeline, d.env, stage(d), d.step, ...row(d)]),
          ),
        );
      });
    },
  },
  {
    noun: 'env',
    verb: 'history',
    operands: 2,
    options: ['limit'],
    summary: "An environment's deployments, newest first",
    detail: `pl env history <pipeline> <env> [--limit <n>]

  Every deployment of the environment that its runs still hold (default 20, at most 500).`,
    async run(ctx) {
      let limit: number | undefined;
      const limitText = ctx.args.option('limit');
      if (limitText !== undefined) {
        limit = Number(limitText);
        if (!/^\d+$/.test(limitText) || limit < 1)
          throw new CliError('--limit must be a positive integer.');
      }
      const env = ctx.args.operand(1) ?? '';
      if (!ENV_NAME.test(env))
        throw new CliError(
          `'${env}' is not an environment name: lowercase letters, digits and '-', starting with a letter.`,
        );
      const { id } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      const items = await call(
        environmentsHistory({
          client: ctx.api,
          path: { pipelineId: id, env },
          query: { limit },
        }),
      );
      ctx.out.emit(items, () => {
        if (items.length === 0) {
          ctx.out.line(`(no deployments of '${env}')`);
          return;
        }
        ctx.out.lines(
          table(
            ['STAGE', 'STEP', 'RUN', 'VERSION', 'COMMIT', 'IMAGE', 'DEPLOYED'],
            items.map((d) => [stage(d), d.step, ...row(d)]),
          ),
        );
      });
    },
  },
];
