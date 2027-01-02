import {
  attemptsList,
  runsGet,
  runStepsAnswer,
  runStepsDecline,
  versionsGet,
  type Attempt,
} from '@olve/api';
import { formatAddress, resolveStep, type ResolvedAddress } from '../address';
import { call } from '../api';
import { CliError } from '../errors';
import { time } from '../format';
import { buildInput, type Schema } from '../input';
import { table } from '../output';
import { pagingOptions, pageFooter, readPaged } from '../paging';
import type { Command, CommandContext } from '../registry';

const attemptLine = (label: string, a: Attempt) =>
  `${formatAddress(label, a.runNumber, a.stepName, a.number)}  ${a.status.type}`;

type ManifestNode = {
  name?: string;
  steps?: ManifestNode[];
  stages?: ManifestNode[];
  cases?: Record<string, ManifestNode[]>;
  externalInputs?: Record<string, { model?: string }>;
};

function findStep(
  stages: ManifestNode[] | undefined,
  step: string,
): ManifestNode | undefined {
  for (const stage of stages ?? []) {
    for (const s of stage.steps ?? []) if (s.name === step) return s;
    const nested = findStep(stage.stages, step);
    if (nested) return nested;
    for (const branch of Object.values(stage.cases ?? {})) {
      const inCase = findStep(branch, step);
      if (inCase) return inCase;
    }
  }
  return undefined;
}

/** The external input's model schema in the run's pinned manifest, to type --field values. Best-effort. */
async function modelSchema(
  ctx: CommandContext,
  addr: ResolvedAddress & { address: { step: string } },
  name: string | undefined,
): Promise<Schema | undefined> {
  try {
    const run = await call(
      runsGet({
        client: ctx.api,
        path: { pipelineId: addr.id, number: addr.address.run },
      }),
    );
    const version = await call(
      versionsGet({
        client: ctx.api,
        path: { pipelineId: addr.id, number: run.versionNumber },
      }),
    );
    const manifest = JSON.parse(version.manifest) as {
      stages?: ManifestNode[];
      models?: Record<string, { input?: Schema; output?: Schema }>;
    };
    const inputs = findStep(manifest.stages, addr.address.step)?.externalInputs ?? {};
    const input =
      name !== undefined
        ? inputs[name]
        : Object.keys(inputs).length === 1
          ? Object.values(inputs)[0]
          : undefined;
    const model = input?.model === undefined ? undefined : manifest.models?.[input.model];
    return model?.input ?? model?.output;
  } catch {
    return undefined;
  }
}

export const attemptCommands: Command[] = [
  {
    noun: 'attempts',
    summary: 'List the scheduled and in-progress attempts of every pipeline',
    options: pagingOptions('Attempts', 100),
    async run(ctx) {
      const { slice } = await readPaged(ctx.args, (page) =>
        call(attemptsList({ client: ctx.api, query: { status: 'active', ...page } })),
      );
      const attempts = slice.items;
      ctx.out.emit(slice, () => {
        if (attempts.length === 0) {
          ctx.out.line('Nothing is running.');
          return;
        }
        ctx.out.lines(
          table(
            ['ATTEMPT', 'STATUS', 'CREATED', 'STARTED'],
            attempts.map((a) => [
              formatAddress(a.pipelineName, a.run, a.step, a.attempt),
              a.status,
              time(a.createdAt),
              time(a.startedAt),
            ]),
          ),
        );
        const footer = pageFooter(slice, 'attempt(s)');
        if (footer) ctx.out.line(footer);
      });
    },
  },
  {
    noun: 'input',
    verb: 'list',
    summary: 'List the steps waiting for external input, across all pipelines',
    options: pagingOptions('Steps', 100),
    async run(ctx) {
      const { slice } = await readPaged(ctx.args, (page) =>
        call(attemptsList({ client: ctx.api, query: { status: 'waiting', ...page } })),
      );
      const waiting = slice.items;
      ctx.out.emit(slice, () => {
        if (waiting.length === 0) {
          ctx.out.line('Nothing waits for input.');
          return;
        }
        ctx.out.lines(
          table(
            ['STEP', 'WAITING SINCE'],
            waiting.map((a) => [
              formatAddress(a.pipelineName, a.run, a.step),
              time(a.createdAt),
            ]),
          ),
        );
        const footer = pageFooter(slice, 'step(s)');
        if (footer) ctx.out.line(footer);
      });
    },
  },
  {
    noun: 'input',
    verb: 'answer',
    operands: 1,
    summary: "Answer a step's external input; the step runs once all are answered",
    args: '<pipeline>#<run>/<step>',
    options: {
      name: { value: 'input', help: 'The input to answer, when the step has several' },
      value: {
        value: 'json|@file|@-',
        help: 'The whole value as a JSON object, a file or stdin',
      },
      field: {
        value: 'k=v',
        help: "Set one field, typed by the input's model",
        repeatable: true,
      },
    },
    examples: [
      'pl input answer myapp#12/approve --field approved=true --field comment="looks good"',
    ],
    async run(ctx) {
      const addr = await resolveStep(ctx.api, ctx.args.operand(0)!);
      if (addr.address.attempt !== undefined)
        throw new CliError(
          `Answer targets the step's waiting attempt; drop the @${addr.address.attempt} from the address.`,
        );
      const name = ctx.args.option('name');
      const fields = ctx.args.options('field');
      const schema = fields.length ? await modelSchema(ctx, addr, name) : undefined;
      const value = await buildInput(
        ctx.args.option('value'),
        fields,
        schema,
        ctx.stdin,
        '--value',
      );
      const attempt = await call(
        runStepsAnswer({
          client: ctx.api,
          path: {
            pipelineId: addr.id,
            number: addr.address.run,
            step: addr.address.step,
          },
          body: { name: name ?? null, value },
        }),
      );
      ctx.out.emit(attempt, () => ctx.out.line(attemptLine(addr.label, attempt)));
    },
  },
  {
    noun: 'input',
    verb: 'decline',
    operands: 1,
    summary: 'Decline a step that waits for input: it fails without running',
    args: '<pipeline>#<run>/<step>',
    options: {
      comment: { value: 'text', help: 'Why; the failure names you and this comment' },
    },
    async run(ctx) {
      const addr = await resolveStep(ctx.api, ctx.args.operand(0)!);
      if (addr.address.attempt !== undefined)
        throw new CliError(
          `Decline targets the step's waiting attempt; drop the @${addr.address.attempt} from the address.`,
        );
      const attempt = await call(
        runStepsDecline({
          client: ctx.api,
          path: {
            pipelineId: addr.id,
            number: addr.address.run,
            step: addr.address.step,
          },
          body: { comment: ctx.args.option('comment') ?? null },
        }),
      );
      ctx.out.emit(attempt, () => ctx.out.line(attemptLine(addr.label, attempt)));
    },
  },
];
