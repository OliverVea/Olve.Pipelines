import {
  IMPLEMENTATION,
  SKIPPED,
  type ImplementationBrand,
  type SkippedBrand,
} from './brands.ts';
import type { StepCtx } from '../ctx/types.ts';
import { isExternal, type External } from './external.ts';
import type {
  AnyStep,
  CellOf,
  ConfigOf,
  OutputValue,
  RegularInputKey,
  SecretsOf,
  StepInput,
} from './steps.ts';
import type { Awaitable } from './types.ts';

/** Returned by `ctx.skip(reason)`: the step produced no output on purpose. */
export interface Skipped {
  readonly [SkippedBrand]: true;
  readonly reason: string;
}
export function skipped(reason: string): Skipped {
  return Object.freeze({ [SKIPPED]: true, reason }) as unknown as Skipped;
}
export function isSkipped(v: unknown): v is Skipped {
  return (
    typeof v === 'object' &&
    v !== null &&
    (v as Record<symbol, unknown>)[SKIPPED] === true
  );
}

export type HandlerResult<S extends AnyStep> = OutputValue<S> | Skipped;
/** The ctx a handler of `S` gets. */
export type CtxOf<S extends AnyStep> = StepCtx<SecretsOf<S>, ConfigOf<S>, CellOf<S>>;
export type Handler<S extends AnyStep> = (
  input: StepInput<S['input']>,
  ctx: CtxOf<S>,
) => Awaitable<HandlerResult<S>>;

/** What a preflight receives: the step's non-external inputs (the external values don't exist yet). */
export type PreflightInput<S extends AnyStep> = StepInput<
  Pick<S['input'], RegularInputKey<S['input']>>
>;
/** The ctx a preflight of `S` gets: the handler's, without output files and `skip` (the step still waits). */
export type PreflightCtxOf<S extends AnyStep> = Omit<CtxOf<S>, 'output' | 'skip'>;
export type Preflight<S extends AnyStep> = (
  input: PreflightInput<S>,
  ctx: PreflightCtxOf<S>,
) => Awaitable<void>;

/** True when some input of the step is `external(...)`. */
type HasExternalInput<I> = true extends {
  [K in keyof I]-?: I[K] extends External ? true : false;
}[keyof I]
  ? true
  : false;

/** A build as a rollback action sees it: its run number, version stamp and the step's recorded output there. */
export interface RollbackBuild<S extends AnyStep> {
  readonly run: number;
  /** The run's version stamp (`yyyy.MM.dd.<run>`). */
  readonly version: string;
  /** The step's output in that build; undefined when it had none or none was recorded. */
  readonly output: OutputValue<S> | undefined;
}

/** What a rollback action gets besides the target's recorded input. */
export interface RollbackContext<S extends AnyStep> {
  /** The build the rollback goes back to. Its recorded input is the action's `input`. */
  readonly target: RollbackBuild<S>;
  /**
   * The build the step last succeeded with, which is not always the newest it tried: a newer attempt that failed or was
   * cancelled partway left no output and isn't it. Undefined when the step never succeeded.
   */
  readonly current: RollbackBuild<S> | undefined;
}

/**
 * A step's own rollback action: what a rollback past the step runs instead of rerunning the step with the target
 * build's recorded input. It gets that input, the target's and the current build's recorded outputs and the handler's
 * ctx (the step's image, secrets and config of the target build). It returns the step's output for the rollback run, or
 * nothing to record the target's output. Throwing fails the rollback there (the cut stays blocked): that is how an
 * action refuses, e.g. a migration that can't run down.
 */
export type RollbackAction<S extends AnyStep> = (
  input: StepInput<S['input']>,
  rollback: RollbackContext<S>,
  ctx: CtxOf<S>,
) => Awaitable<HandlerResult<S> | void>;

export interface ImplementOptions<S extends AnyStep> {
  /**
   * Runs before the step starts waiting for its external inputs, e.g. to hand work and
   * `ctx.inputUrl(...)` to the system that will answer. Throwing fails the attempt without waiting.
   */
  preflight?: Preflight<S>;
  /**
   * The step's own rollback action. Without one, a rollback past the step reruns it with the input the target build
   * ran it with. Define one when a rerun would not put things back, e.g. a publish step that would publish a new
   * version: move the channel (an npm dist-tag, a `latest` tag) back to the target's version instead.
   */
  rollback?: RollbackAction<S>;
}

/** The options `implement` takes for `S`: a preflight only for a step with an external input. */
export type ImplementOptionsFor<S extends AnyStep> =
  HasExternalInput<S['input']> extends true
    ? ImplementOptions<S>
    : Omit<ImplementOptions<S>, 'preflight'> & {
        preflight?: '❌ a preflight needs a step with an external(...) input';
      };

/** A step with its handler. It is itself a step: stage it like any value. */
export type Implementation<S extends AnyStep = AnyStep> = S & {
  readonly [ImplementationBrand]: true;
  /** The step as defined. */
  readonly step: S;
  readonly handler: Handler<S>;
  /** Runs before the step waits for its external inputs; absent when none. */
  readonly preflight?: Preflight<S>;
  /** The step's own rollback action; absent = a rollback reruns the step. */
  readonly rollback?: RollbackAction<S>;
};

/** Block-bodied/async returns get no excess-property check; this restores it for handler outputs. */
type NoExtraFields<R, T> = R extends Skipped | void
  ? unknown
  : {
      [
        K in Exclude<keyof R, keyof T>
      ]: `❌ '${K & string}' is not a field of the output model`;
    };

/**
 * Implement a step. Input, ctx and return types come from the step definition alone. Stage the
 * result directly; a reusable step gives itself a `kind`.
 */
export function implement<S extends AnyStep, R extends HandlerResult<S>>(
  step: S &
    (S extends { readonly [ImplementationBrand]: true }
      ? '❌ this step already carries its implementation'
      : unknown),
  handler: (
    input: StepInput<S['input']>,
    ctx: CtxOf<S>,
  ) => Awaitable<R & NoExtraFields<R, OutputValue<S>>>,
  options?: ImplementOptionsFor<S>,
): Implementation<S> {
  if (isImplementation(step))
    throw new TypeError(
      `step '${(step as AnyStep).name}' already carries its implementation`,
    );
  const opts =
    typeof options === 'object' && options !== null
      ? (options as ImplementOptions<S>)
      : {};
  const preflight = opts.preflight;
  const rollback = opts.rollback;
  if (rollback !== undefined && typeof rollback !== 'function')
    throw new TypeError(`step '${(step as AnyStep).name}': rollback must be a function`);
  if (
    preflight !== undefined &&
    !Object.values((step as AnyStep).input as Record<string, unknown>).some(isExternal)
  )
    throw new TypeError(
      `step '${(step as AnyStep).name}': a preflight needs a step with an external(...) input`,
    );
  return Object.freeze({
    ...step,
    [IMPLEMENTATION]: true,
    step,
    handler: handler as unknown as Handler<S>,
    ...(preflight !== undefined ? { preflight } : {}),
    ...(rollback !== undefined ? { rollback } : {}),
  }) as unknown as Implementation<S>;
}

export function isImplementation(v: unknown): v is Implementation {
  return (
    typeof v === 'object' &&
    v !== null &&
    (v as Record<symbol, unknown>)[IMPLEMENTATION] === true
  );
}
