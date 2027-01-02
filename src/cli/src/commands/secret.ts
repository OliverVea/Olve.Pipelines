import { secretsCopy, secretsDelete, secretsList, secretsSet } from '@olve/api';
import { resolvePipeline } from '../address';
import { call } from '../api';
import { CliError } from '../errors';
import { table } from '../output';
import { pagingOptions, pageFooter, readPaged } from '../paging';
import type { Command, CommandContext } from '../registry';

export const trailingNewlineWarning = (value: string): string | undefined =>
  value.endsWith('\n') && !value.replace(/[\r\n]+$/, '').includes('\n')
    ? 'warning: the value ends with a newline, which is kept and becomes part of the secret; pass --trim to drop it (or pipe with `echo -n`).'
    : undefined;

/** The value: `--from-env`, `--from-file`, piped stdin, or a hidden prompt on a terminal. */
async function readValue(ctx: CommandContext, name: string): Promise<string> {
  const fromEnv = ctx.args.option('from-env');
  const fromFile = ctx.args.option('from-file');
  if (fromEnv !== undefined && fromFile !== undefined)
    throw new CliError('Specify only one of --from-env or --from-file.');
  if (fromEnv !== undefined) {
    const value = ctx.env[fromEnv];
    if (value === undefined)
      throw new CliError(`Environment variable '${fromEnv}' is not set.`);
    return value;
  }
  if (fromFile !== undefined) {
    const file = Bun.file(fromFile);
    if (!(await file.exists())) throw new CliError(`File '${fromFile}' not found.`);
    return file.text();
  }
  if (ctx.stdinIsTerminal) {
    const typed = await ctx.prompt(`Value for '${name}': `, { hidden: true });
    if (!typed) throw new CliError('No secret value entered.');
    return typed;
  }
  const piped = await ctx.stdin();
  if (!piped)
    throw new CliError(
      'No secret value received on stdin (use --from-env/--from-file, or pipe a value).',
    );
  return piped;
}

const DAY_MS = 24 * 60 * 60 * 1000;

/** `--expires`: a date (`2027-01-25`, midnight UTC), a timestamp, or days from now (`90d`). */
export function parseExpiry(text: string, now: Date): Date {
  const days = /^(\d+)d$/.exec(text);
  const at = days
    ? new Date(now.getTime() + Number(days[1]) * DAY_MS)
    : new Date(/^\d{4}-\d{2}-\d{2}$/.test(text) ? `${text}T00:00:00Z` : text);
  if (Number.isNaN(at.getTime()))
    throw new CliError(
      `--expires must be a date (2027-01-25), a timestamp or a number of days (90d), not '${text}'.`,
    );
  if (at.getTime() <= now.getTime())
    throw new CliError(`--expires ${text} is not in the future.`);
  return at;
}

const day = (iso: string) => iso.slice(0, 10);

/** `<source-pipeline>[/<name>]`. */
export function splitSource(text: string): { pipeline: string; name?: string } {
  const slash = text.lastIndexOf('/');
  return slash <= 0 || slash === text.length - 1
    ? { pipeline: text.replace(/\/+$/, '') }
    : { pipeline: text.slice(0, slash), name: text.slice(slash + 1) };
}

export const secretCommands: Command[] = [
  {
    noun: 'secret',
    verb: 'list',
    operands: 1,
    summary: "List a pipeline's secrets: who uses each, whether it is set, its expiry",
    args: '<pipeline>',
    options: pagingOptions('Secrets', 100),
    async run(ctx) {
      const { id } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      const { slice } = await readPaged(ctx.args, (page) =>
        call(secretsList({ client: ctx.api, path: { pipelineId: id }, query: page })),
      );
      const secrets = slice.items;
      ctx.out.emit(slice, () => {
        if (secrets.length === 0) {
          ctx.out.line('(no secrets)');
          return;
        }
        const now = ctx.now().getTime();
        ctx.out.lines(
          table(
            ['NAME', 'SET', 'EXPIRES', 'USED BY', 'DESCRIPTION'],
            secrets.map((s) => [
              s.name,
              s.isSet === true
                ? 'set'
                : s.isSet === false
                  ? s.needed === false
                    ? 'not needed'
                    : 'unset'
                  : 'unknown',
              s.expiresAt
                ? `${day(s.expiresAt)}${Date.parse(s.expiresAt) <= now ? ' (expired)' : ''}`
                : '',
              s.declaredBy.length === 0 ? '(unused)' : s.declaredBy.join(', '),
              s.description ?? '',
            ]),
          ),
        );
        const footer = pageFooter(slice, 'secret(s)');
        if (footer) ctx.out.line(footer);
      });
    },
  },
  {
    noun: 'secret',
    verb: 'set',
    operands: 2,
    summary: 'Set a secret value, read from stdin unless --from-env or --from-file',
    args: '<pipeline> <name>',
    usage:
      '<pipeline> <name> [--from-env <var> | --from-file <path>] [--trim] [--expires <when>]',
    options: {
      'from-env': { value: 'var', help: 'Read the value from this environment variable' },
      'from-file': { value: 'path', help: 'Read the value from this file, verbatim' },
      trim: { help: 'Drop trailing newlines from the value' },
      expires: {
        value: 'when',
        help: 'When it expires: 2027-01-25, a timestamp or 90d',
        default: 'never',
      },
    },
    examples: ['pl secret set my-app NPM_TOKEN --from-env NPM_TOKEN --expires 90d'],
    async run(ctx) {
      const { id, label } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      const name = ctx.args.operand(1)!;
      const expires = ctx.args.option('expires');
      const expiresAt =
        expires === undefined ? undefined : parseExpiry(expires, ctx.now());
      let value = await readValue(ctx, name);
      if (ctx.args.flag('trim')) value = value.replace(/[\r\n]+$/, '');
      else {
        const warning = trailingNewlineWarning(value);
        if (warning) ctx.stderr(warning);
      }
      await call(
        secretsSet({
          client: ctx.api,
          path: { pipelineId: id, name },
          body: { value, ...(expiresAt ? { expiresAt: expiresAt.toISOString() } : {}) },
        }),
      );
      if (!ctx.json)
        ctx.out.line(
          `Set secret '${name}' for pipeline ${label}${expiresAt ? ` (expires ${day(expiresAt.toISOString())})` : ''}.`,
        );
    },
  },
  {
    noun: 'secret',
    verb: 'delete',
    operands: 2,
    summary: 'Delete a secret',
    args: '<pipeline> <name>',
    options: {
      force: { help: 'Delete it even though the current config references it' },
    },
    async run(ctx) {
      const { id, label } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      const name = ctx.args.operand(1)!;
      await call(
        secretsDelete({
          client: ctx.api,
          path: { pipelineId: id, name },
          query: { force: ctx.args.flag('force') || undefined },
        }),
      );
      if (!ctx.json) ctx.out.line(`Deleted secret '${name}' from pipeline ${label}.`);
    },
  },
  {
    noun: 'secret',
    verb: 'copy',
    operands: 2,
    summary: 'Copy a secret, or all of them, from another pipeline on the server',
    args: '<source-pipeline>[/<name>] <target-pipeline>',
    options: {
      name: {
        value: 'target-name',
        help: 'Store the copy under this name (one secret only)',
      },
      overwrite: { help: 'Replace secrets the target already has (default: refuse)' },
    },
    examples: ['pl secret copy "Olve.Pipelines v2"/GITHUB_TOKEN my-app'],
    async run(ctx) {
      const source = splitSource(ctx.args.operand(0)!);
      const targetName = ctx.args.option('name');
      if (targetName !== undefined && source.name === undefined)
        throw new CliError(
          '--name needs a single source secret (<source-pipeline>/<name>).',
        );
      const from = await resolvePipeline(ctx.api, source.pipeline);
      const to = await resolvePipeline(ctx.api, ctx.args.operand(1)!);
      const response = await call(
        secretsCopy({
          client: ctx.api,
          path: { pipelineId: to.id },
          body: {
            sourcePipelineId: from.id,
            names: source.name === undefined ? null : [source.name],
            targetName: targetName ?? null,
            overwrite: ctx.args.flag('overwrite'),
          },
        }),
      );
      ctx.out.emit(response, () =>
        ctx.out.line(
          response.copied.length === 0
            ? `Nothing to copy from ${from.label}.`
            : `Copied ${response.copied.join(', ')} from ${from.label} to ${to.label}.`,
        ),
      );
    },
  },
];
