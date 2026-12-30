// The harness: one executable, three modes.
//   describe [--sentinels]   → manifest (canonical JSON) on stdout
//   run <step>               → $OLVE_DIR/input.json → handler → $OLVE_DIR/work/output.json (+ result upload)
//   preflight <step>         → the step's non-external inputs → preflight → envelope (links only, no output)
//   rollback <step>          → input.json (the target build's recorded input + $rollback) → the step's rollback action → output
//   map-trigger <trigger>    → $OLVE_DIR/input.json (event) → pipeline input → $OLVE_DIR/work/output.json
import { mkdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import {
  isImplementation,
  type RollbackAction,
  type RollbackBuild,
  type RollbackContext,
} from '../core/handlers.ts';
import { configRefPath, isConfigRef, unionAt } from '../core/config.ts';
import type { AnyStep } from '../core/steps.ts';
import { cellName, parseCell } from '../core/matrix.ts';
import { maskEnvelope, maskPatterns } from './mask.ts';
import type { WebhookEvent } from '../core/webhooks.ts';
import { pipelineData, type PipelineData, type StageNode } from '../builder/pipeline.ts';
import { isChecks } from '../builder/checks.ts';
import { createCtx, formatLog } from '../ctx/index.ts';
import { DescribeError, describePipeline, manifestText } from '../describe/describe.ts';
import type { HarnessInfo } from '../util/code-hash.ts';
import { callbackUrlsFromEnv, ENV, paths, runInfoFromEnv } from './env.ts';
import { EXIT } from './exit.ts';
import {
  executePreflight,
  executeStep,
  type Envelope,
  type Execution,
  type StepFunction,
} from './execute.ts';
import {
  MANIFEST_BEGIN,
  MANIFEST_END,
  packResult,
  removeStale,
  sentinelBlock,
  uploadFile,
  writeEnvelope,
} from './result.ts';
import { formatIssues, parseStrict } from './validate.ts';

export interface HarnessConfig {
  /** Default export of the entry point. */
  pipeline: unknown;
  /** The entry point's `ci` export (checks({...})), if any. */
  ci?: unknown;
  /** Hash of the build (from the build; includes the harness identity). */
  codeHash?: string;
  harness: HarnessInfo;
}

export interface HarnessIO {
  stdout(text: string): Promise<void>;
  stderr(line: string): void;
}

export const defaultIO: HarnessIO = {
  stdout: async (text) => {
    await Bun.write(Bun.stdout, text);
  },
  stderr: (line) => {
    process.stderr.write(line.endsWith('\n') ? line : line + '\n');
  },
};

const USAGE =
  'usage: step describe [--sentinels] | step run <step> | step preflight <step> | step rollback <step> | step map-trigger <trigger>';

/** The key of a rollback action's context in its input.json, beside `$config`. */
export const ROLLBACK_KEY = '$rollback';

/** Every step with the `select` case conditions (`<ref>.<discriminator>=<value>`) it sits in. */
export function stepsWithCases(data: PipelineData): { step: AnyStep; cases: string[] }[] {
  const out: { step: AnyStep; cases: string[] }[] = [];
  const walk = (nodes: readonly StageNode[], cases: string[]) => {
    for (const n of nodes) {
      if (n.kind === 'stage') out.push(...n.steps.map((s) => ({ step: s.step, cases })));
      else if (n.kind === 'when') walk(n.nodes, cases);
      else {
        const union = isConfigRef(n.on) ? unionAt(n.on) : undefined;
        for (const [value, inner] of Object.entries(n.cases))
          walk(
            inner,
            union
              ? [...cases, `${configRefPath(n.on)}.${union.discriminator}=${value}`]
              : cases,
          );
      }
    }
  };
  walk(data.nodes, []);
  for (const fh of data.failureHandlers) out.push({ step: fh.step, cases: [] });
  for (const s of data.checks?.onClose ?? []) out.push({ step: s.step, cases: [] });
  return out;
}

/** The step `run <name>` executes: the only one so named, or the one in the cases the service selected (`OLVE_CASES`). */
export function findStep(
  data: PipelineData,
  name: string,
  selected: readonly string[],
): AnyStep | string {
  const candidates = stepsWithCases(data).filter((c) => c.step.name === name);
  const distinct = candidates.filter(
    (c, i) => candidates.findIndex((d) => d.step === c.step) === i,
  );
  if (distinct.length === 0) return `unknown step '${name}'`;
  if (distinct.length === 1) return distinct[0]!.step;
  const chosen = distinct.filter((c) => c.cases.every((k) => selected.includes(k)));
  if (chosen.length === 1) return chosen[0]!.step;
  return `step '${name}' is in several select cases; ${ENV_CASES} must name the selected one (got ${JSON.stringify(selected)})`;
}

/** The select case conditions of the step being run (JSON array), set by the service for steps inside a select. */
export const ENV_CASES = 'OLVE_CASES';

/** Installs SIGTERM/SIGINT handlers that abort the returned signal (PID 1 ignores signals without them). */
export function cancellation(): { signal: AbortSignal; dispose(): void } {
  const ac = new AbortController();
  const onTerm = () => ac.abort('SIGTERM');
  const onInt = () =>
    ac.signal.aborted ? process.exit(EXIT.sigint) : ac.abort('SIGINT');
  process.on('SIGTERM', onTerm);
  process.on('SIGINT', onInt);
  // Signal listeners don't keep bun alive: a handler awaiting only ctx.signal would exit 13 at once.
  const keepAlive = setInterval(() => {}, 1 << 30);
  return {
    signal: ac.signal,
    dispose() {
      clearInterval(keepAlive);
      process.off('SIGTERM', onTerm);
      process.off('SIGINT', onInt);
    },
  };
}

/** The function `step` carries, or what is wrong. */
export function resolveStepFunction(step: AnyStep): StepFunction | string {
  if (isImplementation(step)) return step.handler as unknown as StepFunction;
  return `step '${step.name}' has no implementation (stage implement(step({...}), fn))`;
}

/** The preflight `step` carries, or what is wrong. */
export function resolvePreflight(step: AnyStep): StepFunction | string {
  if (isImplementation(step) && step.preflight)
    return step.preflight as unknown as StepFunction;
  return `step '${step.name}' has no preflight (implement(step, fn, { preflight }))`;
}

/** The rollback action `step` carries, or what is wrong. */
export function resolveRollback(step: AnyStep): RollbackAction<AnyStep> | string {
  if (isImplementation(step) && step.rollback) return step.rollback;
  return `step '${step.name}' has no rollback action (implement(step, fn, { rollback }))`;
}

/**
 * Splits a rollback action's input.json into the recorded input and its `$rollback` context, or says what is wrong.
 * An output recorded as null is undefined to the action.
 */
export function splitRollbackInput(
  raw: unknown,
):
  | { ok: true; input: unknown; context: RollbackContext<AnyStep> }
  | { ok: false; message: string } {
  if (typeof raw !== 'object' || raw === null || Array.isArray(raw))
    return { ok: false, message: 'input.json must be an object' };
  const { [ROLLBACK_KEY]: context, ...input } = raw as Record<string, unknown>;
  const build = (v: unknown, what: string): RollbackBuild<AnyStep> | string => {
    if (typeof v !== 'object' || v === null) return `${ROLLBACK_KEY}.${what} is missing`;
    const b = v as { run?: unknown; version?: unknown; output?: unknown };
    if (typeof b.run !== 'number') return `${ROLLBACK_KEY}.${what}.run must be a number`;
    return Object.freeze({
      run: b.run,
      version: typeof b.version === 'string' ? b.version : '',
      output: (b.output ?? undefined) as RollbackBuild<AnyStep>['output'],
    });
  };
  if (typeof context !== 'object' || context === null)
    return {
      ok: false,
      message: `input.json has no ${ROLLBACK_KEY} (only a rollback run's attempt runs a rollback action)`,
    };
  const c = context as { target?: unknown; current?: unknown };
  const target = build(c.target, 'target');
  if (typeof target === 'string') return { ok: false, message: target };
  const current = c.current == null ? undefined : build(c.current, 'current');
  if (typeof current === 'string') return { ok: false, message: current };
  return { ok: true, input, context: Object.freeze({ target, current }) };
}

/** Writes output.json, prints the sentinel block and uploads result.tar.gz when OLVE_RESULT_URL is set. */
export async function finish(exec: Execution, io: HarnessIO): Promise<number> {
  const p = paths();
  writeEnvelope(p.work, exec.envelope);
  await io.stdout(sentinelBlock(exec.envelope));
  const url = process.env[ENV.resultUrl];
  if (!url) return exec.exitCode;
  try {
    mkdirSync(p.tmp, { recursive: true });
    const archive = join(p.tmp, 'result.tar.gz');
    await packResult(p.work, archive);
    await uploadFile(url, archive, io.stderr);
  } catch (e) {
    io.stderr(`result upload failed: ${(e as Error).message}`);
    return exec.exitCode === EXIT.ok ? EXIT.uploadFailed : exec.exitCode;
  }
  return exec.exitCode;
}

function readJson(
  path: string,
): { ok: true; value: unknown } | { ok: false; message: string } {
  try {
    return { ok: true, value: JSON.parse(readFileSync(path, 'utf8')) };
  } catch (e) {
    return { ok: false, message: `cannot read ${path}: ${(e as Error).message}` };
  }
}

async function describeMode(
  cfg: HarnessConfig,
  args: string[],
  io: HarnessIO,
): Promise<number> {
  const sentinels = args.includes('--sentinels');
  try {
    const text = manifestText(
      describePipeline(cfg.pipeline, {
        codeHash: cfg.codeHash,
        harness: cfg.harness,
        ...(cfg.ci === undefined ? {} : { ci: cfg.ci }),
      }),
    );
    await io.stdout(sentinels ? `${MANIFEST_BEGIN}\n${text}${MANIFEST_END}\n` : text);
    return EXIT.ok;
  } catch (e) {
    if (e instanceof DescribeError) {
      io.stderr(e.message);
      return EXIT.configInvalid;
    }
    throw e;
  }
}

async function runMode(
  cfg: HarnessConfig,
  name: string | undefined,
  io: HarnessIO,
  mode: 'run' | 'preflight' | 'rollback' = 'run',
): Promise<number> {
  if (!name) return (io.stderr(USAGE), EXIT.usage);
  const data = pipelineData(cfg.pipeline);
  let step = findStep(data, name, selectedCases());
  // A step in both is the same step (describe checks it), so CI is searched only for CI-only steps.
  if (typeof step === 'string' && isChecks(cfg.ci)) {
    const ciStep = findStep(pipelineData(cfg.ci), name, selectedCases());
    if (typeof ciStep !== 'string') step = ciStep;
  }
  if (typeof step === 'string') return (io.stderr(step), EXIT.usage);
  let fn: StepFunction | string;
  if (mode === 'rollback') {
    const action = resolveRollback(step);
    fn = typeof action === 'string' ? action : (undefined as unknown as StepFunction);
  } else fn = mode === 'run' ? resolveStepFunction(step) : resolvePreflight(step);
  if (typeof fn === 'string') return (io.stderr(fn), EXIT.configInvalid);

  const p = paths();
  removeStale(p.work);
  mkdirSync(p.files, { recursive: true });
  mkdirSync(p.tmp, { recursive: true });
  let raw = readJson(p.input);
  if (mode === 'rollback' && raw.ok) {
    const split = splitRollbackInput(raw.value);
    const action = resolveRollback(step) as RollbackAction<AnyStep>;
    if (!split.ok)
      raw = { ok: false, message: `step '${step.name}' rollback: ${split.message}` };
    else {
      raw = { ok: true, value: split.input };
      const { context } = split;
      // Returning nothing records the target's output (a step without an output model returns nothing anyway).
      fn = async (input, ctx) => {
        const value = await action(input as never, context, ctx as never);
        return value === undefined && step.output ? context.target.output : value;
      };
      io.stderr(
        `step '${step.name}': rollback action, back to #${context.target.run}${context.current ? ` from #${context.current.run}` : ''}`,
      );
    }
  }
  const cell = step.matrix
    ? parseCell(step.name, step.matrix, process.env[ENV.cell])
    : undefined;
  const cancel = cancellation();
  const masks = maskPatterns(step.secrets.map((s) => process.env[s.name]));
  // An error nothing caught (a rejected promise, a throw in a timer) fails the step.
  let uncaught: unknown;
  const onUncaught = (e: unknown) => void (uncaught ??= e);
  process.on('unhandledRejection', onUncaught);
  process.on('uncaughtException', onUncaught);
  try {
    let exec: Execution;
    if (!raw.ok || (cell && !cell.ok)) {
      const message = !raw.ok ? raw.message : cell && !cell.ok ? cell.message : '';
      io.stderr(message);
      exec = {
        envelope: { status: 'failed', error: { kind: 'input', message } },
        exitCode: EXIT.inputInvalid,
      };
    } else {
      const run = runInfoFromEnv(cell?.ok ? cellName(step.name, cell.cell) : step.name);
      const ctx = createCtx({
        run,
        secrets: step.secrets,
        paths: { root: p.root, workFiles: p.files, tmp: p.tmp },
        signal: cancel.signal,
        logSink: io.stderr,
        callbackUrls: callbackUrlsFromEnv(),
        ...(cell?.ok ? { cell: cell.cell } : {}),
      });
      const args = {
        step,
        fn,
        rawInput: raw.value,
        ctx,
        workFiles: p.files,
        log: io.stderr,
      };
      exec = await (mode === 'preflight' ? executePreflight(args) : executeStep(args));
    }
    if (uncaught !== undefined && exec.envelope.status !== 'failed') {
      const message = `step '${step.name}'${mode === 'preflight' ? ' preflight' : ''} failed: an error nothing caught: ${uncaught instanceof Error ? uncaught.message : String(uncaught)}`;
      io.stderr(message);
      exec = {
        envelope: { status: 'failed', error: { kind: 'handler', message } },
        exitCode: EXIT.handlerFailed,
      };
    }
    return await finish({ ...exec, envelope: maskEnvelope(exec.envelope, masks) }, io);
  } finally {
    process.off('unhandledRejection', onUncaught);
    process.off('uncaughtException', onUncaught);
    cancel.dispose();
  }
}

function isWebhookEvent(v: unknown): boolean {
  if (typeof v !== 'object' || v === null || Array.isArray(v) || !('body' in v))
    return false;
  const headers = (v as { headers?: unknown }).headers;
  return typeof headers === 'object' && headers !== null && !Array.isArray(headers);
}

async function mapTriggerMode(
  cfg: HarnessConfig,
  name: string | undefined,
  io: HarnessIO,
): Promise<number> {
  if (!name) return (io.stderr(USAGE), EXIT.usage);
  const data = pipelineData(cfg.pipeline);
  const trigger = data.triggers.find((t) => t.name === name);
  if (!trigger)
    return (
      io.stderr(
        `unknown trigger '${name}' (known: ${data.triggers.map((t) => t.name).join(', ') || 'none'})`,
      ),
      EXIT.usage
    );
  const p = paths();
  removeStale(p.work);
  mkdirSync(p.work, { recursive: true });
  const raw = readJson(p.input);
  const fail = (
    kind: 'input' | 'output' | 'handler',
    message: string,
    exitCode: number,
  ): Execution => {
    io.stderr(message);
    return { envelope: { status: 'failed', error: { kind, message } }, exitCode };
  };
  let exec: Execution;
  if (!raw.ok) exec = fail('input', raw.message, EXIT.inputInvalid);
  else if (
    trigger.kind === 'poll' &&
    (typeof raw.value !== 'object' ||
      raw.value === null ||
      typeof (raw.value as { value?: unknown }).value !== 'string')
  )
    exec = fail(
      'input',
      `poll trigger '${name}': the event must be {"value": "<string>"}`,
      EXIT.inputInvalid,
    );
  else if (
    trigger.kind === 'push' &&
    (typeof raw.value !== 'object' || raw.value === null || Array.isArray(raw.value))
  )
    exec = fail(
      'input',
      `push trigger: the event must be the webhook payload object`,
      EXIT.inputInvalid,
    );
  else if (trigger.kind === 'webhook' && !isWebhookEvent(raw.value))
    exec = fail(
      'input',
      `webhook trigger '${name}': the event must be {"headers": {...}, "body": ...}`,
      EXIT.inputInvalid,
    );
  else {
    let mapped: unknown;
    let threw: unknown = undefined;
    try {
      mapped =
        trigger.kind === 'poll'
          ? await trigger.map((raw.value as { value: string }).value)
          : trigger.kind === 'webhook'
            ? await trigger.map(raw.value as WebhookEvent)
            : await trigger.map(raw.value);
    } catch (e) {
      threw = e ?? new Error('undefined');
    }
    if (threw !== undefined)
      exec = fail(
        'handler',
        `trigger '${name}' mapper threw: ${(threw as Error)?.message ?? String(threw)}`,
        EXIT.handlerFailed,
      );
    else if (mapped === null && trigger.kind === 'webhook')
      exec = {
        envelope: { status: 'skipped', reason: `trigger '${name}' ignored the delivery` },
        exitCode: EXIT.ok,
      };
    else {
      const r = parseStrict(data.input.schema, mapped, 'input');
      exec = r.ok
        ? {
            envelope: { status: 'succeeded', output: r.value } satisfies Envelope,
            exitCode: EXIT.ok,
          }
        : fail(
            'output',
            `trigger '${name}': mapped input does not match ${data.input.name}:\n  ${r.issues.join('\n  ')}`,
            EXIT.outputInvalid,
          );
    }
  }
  return finish(exec, io);
}

/** Entry point of the compiled binary (and the dev runner). Returns the exit code. */
export async function runHarness(
  cfg: HarnessConfig,
  argv: readonly string[],
  io: HarnessIO = defaultIO,
): Promise<number> {
  const [mode, ...rest] = argv;
  switch (mode) {
    case 'describe':
      return describeMode(cfg, rest, io);
    case 'run':
      return runMode(cfg, rest[0], io);
    case 'preflight':
      return runMode(cfg, rest[0], io, 'preflight');
    case 'rollback':
      return runMode(cfg, rest[0], io, 'rollback');
    case 'map-trigger':
      return mapTriggerMode(cfg, rest[0], io);
    default:
      io.stderr(USAGE);
      return EXIT.usage;
  }
}

export { formatIssues, formatLog };

function selectedCases(): string[] {
  try {
    const v = JSON.parse(process.env[ENV_CASES] ?? '[]') as unknown;
    return Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string') : [];
  } catch {
    return [];
  }
}
