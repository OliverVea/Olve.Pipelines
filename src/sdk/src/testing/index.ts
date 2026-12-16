// @olivervea/pipelines/testing — run a handler under `bun test` through the real harness path
// (validate input → handler → strict output validation), with a real ctx you can override.
import { mkdtempSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import {
  isImplementation,
  type Implementation,
  type RollbackContext,
} from '../core/handlers.ts';
import { cellName, parseCell } from '../core/matrix.ts';
import type { FileRef } from '../core/models.ts';
import type {
  AnyStep,
  CellOf,
  ConfigOf,
  OutputValue,
  SecretsOf,
  StepInput,
} from '../core/steps.ts';
import { createCtx } from '../ctx/index.ts';
import type { Ctx, RunInfo } from '../ctx/types.ts';
import type { StepLink } from '../ctx/links.ts';
import { EXIT } from '../harness/exit.ts';
import { executeStep, type FailureKind, type StepFunction } from '../harness/execute.ts';
import { sha256Hex } from '../util/hash.ts';

export interface TestHandlerOptions<S extends AnyStep> {
  /** Replace parts of ctx (e.g. `sh`, `http`, `files`). The rest is the real implementation. */
  ctx?: Partial<Ctx<SecretsOf<S>, ConfigOf<S>>>;
  /** The step's config entries (z.input view: defaults are applied), like `$config` in input.json. */
  config?: Record<string, unknown>;
  /** Secret values (instead of reading the environment). */
  secrets?: Partial<Record<SecretsOf<S>, string>>;
  run?: Partial<Omit<RunInfo, 'step'>>;
  /** Directory used as $OLVE_DIR (default: a fresh temp dir). */
  dir?: string;
  /** Abort signal handed to ctx.signal. */
  signal?: AbortSignal;
  /** `<step>/<input>` → URL returned by `ctx.inputUrl`. */
  callbackUrls?: Record<string, string>;
  /** The cell to run a matrix step in (`ctx.cell`), like `OLVE_CELL`. */
  cell?: CellOf<S>;
  /**
   * Run the step's rollback action instead of its handler, with this context (like `$rollback` in a rollback run's
   * input.json); `input` is then the target build's recorded input. Throws when the step has no rollback action.
   */
  rollback?: RollbackContext<S>;
}

export type TestResult<S extends AnyStep> = {
  /** $OLVE_DIR used for the run; output files are under `<dir>/work/files`. */
  dir: string;
  filesDir: string;
  logs: string[];
  exitCode: number;
  /** What the handler passed to `ctx.link`; absent when nothing. */
  links?: StepLink[];
} & (
  | { status: 'succeeded'; output: OutputValue<S> }
  | { status: 'skipped'; reason: string }
  | { status: 'failed'; error: { kind: FailureKind; message: string } }
);

/**
 * Runs a step that carries its implementation with `input`.
 * Input is validated like `input.json`, the result like a real run: an invalid output gives
 * `{ status: "failed", error: { kind: "output" } }`, a throwing handler `kind: "handler"`.
 */
export async function testHandler<S extends AnyStep>(
  target: Implementation<S>,
  input: StepInput<S['input']>,
  opts: TestHandlerOptions<S> = {},
): Promise<TestResult<S>> {
  if (!isImplementation(target))
    throw new TypeError(
      'testHandler expects implement(…): a step that carries its implementation',
    );
  const step: AnyStep = target.step;
  let fn = target.handler as unknown as StepFunction;
  if (opts.rollback !== undefined) {
    const action = target.rollback;
    if (!action)
      throw new TypeError(
        `step '${step.name}' has no rollback action (implement(step, fn, { rollback }))`,
      );
    const context = opts.rollback;
    // As the harness does: returning nothing records the target's output.
    fn = async (i, c) => {
      const value = await action(i as never, context, c as never);
      return value === undefined && step.output ? context.target.output : value;
    };
  }

  const cell = step.matrix
    ? parseCell(
        step.name,
        step.matrix,
        opts.cell === undefined ? undefined : JSON.stringify(opts.cell),
      )
    : undefined;
  const dir = opts.dir ?? mkdtempSync(join(tmpdir(), `olve-test-${step.name}-`));
  const filesDir = join(dir, 'work', 'files');
  const logs: string[] = [];
  if (cell && !cell.ok) {
    logs.push(cell.message);
    return {
      dir,
      filesDir,
      logs,
      exitCode: EXIT.inputInvalid,
      status: 'failed',
      error: { kind: 'input', message: cell.message },
    };
  }
  const run: RunInfo = {
    pipeline: 'test',
    id: 'test',
    number: 1,
    attempt: 1,
    version: '0.0.0-test',
    ...opts.run,
    step: cell?.ok ? cellName(step.name, cell.cell) : step.name,
  };
  const real = createCtx({
    run,
    secrets: step.secrets,
    secretValues: opts.secrets as Record<string, string> | undefined,
    paths: { root: dir, workFiles: filesDir, tmp: join(dir, 'tmp') },
    signal: opts.signal ?? new AbortController().signal,
    logSink: (l) => logs.push(l),
    callbackUrls: opts.callbackUrls,
    ...(cell?.ok ? { cell: cell.cell } : {}),
  });
  const ctx = { ...real, ...opts.ctx } as Ctx;
  // Round-trip through JSON like input.json does (drops undefined, rejects non-JSON values early).
  const raw = JSON.parse(
    JSON.stringify({ ...input, ...(opts.config ? { $config: opts.config } : {}) }),
  );
  const exec = await executeStep({
    step,
    fn,
    rawInput: raw,
    ctx,
    workFiles: filesDir,
    log: (l) => logs.push(l),
  });
  return {
    dir,
    filesDir,
    logs,
    exitCode: exec.exitCode,
    ...exec.envelope,
  } as TestResult<S>;
}

/** A file reference for test inputs (`sha256` defaults to the hash of `content`). */
export function testFileRef(ref: {
  step: string;
  path: string;
  run?: number;
  attempt?: number;
  sha256?: string;
  content?: string | Uint8Array;
}): FileRef {
  return {
    run: ref.run ?? 1,
    step: ref.step,
    attempt: ref.attempt ?? 1,
    path: ref.path,
    sha256: ref.sha256 ?? sha256Hex(ref.content ?? ''),
  } as FileRef;
}
