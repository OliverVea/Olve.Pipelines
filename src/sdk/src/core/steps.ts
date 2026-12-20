import type { z } from 'zod';
import { STEP, type StepBrand } from './brands.ts';
import type { AnyModel, Infer, Optional, Plain } from './models.ts';
import type { External, ExternalLink } from './external.ts';
import type { AnyConfigEntry } from './config.ts';
import { configRefsIn } from './config-refs.ts';
import type { Secret } from './secrets.ts';
import type { Simplify } from './types.ts';
import {
  makeMatrix,
  type Axes,
  type CellOfAxes,
  type CellOutput,
  type Cells,
  type Matrix,
  type MatrixDef,
} from './matrix.ts';

/**
 * A step input entry: a model (matchable by model), `optional(model)`, `cells(model)` (every cell of a
 * matrix step), a plain zod schema (mapper required), or `external(model, …)`, answered from outside the run.
 */
export type InputEntry = AnyModel | Optional | Cells | External | z.ZodType;
export type InputSpec = { readonly [key: string]: InputEntry };

export type InferEntry<E> =
  E extends Optional<infer M>
    ? Infer<M> | undefined
    : E extends Cells<infer M>
      ? CellOutput<M>[]
      : E extends External<infer M>
        ? Infer<M>
        : E extends AnyModel
          ? Infer<E>
          : E extends z.ZodType
            ? z.output<E>
            : never;
/** The keys of a step's inputs that are not external. */
export type RegularInputKey<I> = {
  [K in keyof I]: I[K] extends External ? never : K;
}[keyof I] &
  string;

/** An external input's `link.input` must name one of the same step's non-external inputs. */
export type ExternalLinksCheck<I> = {
  [K in keyof I]: I[K] extends External<AnyModel, infer L>
    ? [L] extends [never]
      ? unknown
      : [L] extends [RegularInputKey<I>]
        ? unknown
        : { readonly link?: ExternalLink<RegularInputKey<I>> }
    : unknown;
};

/** A step image taken from one of the step's inputs: a pushed image, pulled by its digest. */
export interface ImageFrom<K extends string = string> {
  readonly kind: 'imageFrom';
  readonly input: K;
}

/**
 * Run the step in the image its input `key` names (`repository:tag@digest`), e.g. one an
 * `imageBuild` with `push: true` built earlier in the run. The input must be a required `PushedImage`.
 */
export function fromInput<const K extends string>(key: K): ImageFrom<K> {
  return Object.freeze({ kind: 'imageFrom' as const, input: key });
}

export function isImageFrom(v: unknown): v is ImageFrom {
  return (
    typeof v === 'object' &&
    v !== null &&
    (v as { kind?: unknown }).kind === 'imageFrom' &&
    typeof (v as { input?: unknown }).input === 'string'
  );
}

type PushedImageShape = { repository: string; tag: string; digest: string };
/** A required model input with a registry image's fields; a tarball (`BuiltImage`) has no pullable digest. */
type IsPushedImage<E> = E extends AnyModel & { readonly kind: 'model' }
  ? Plain<E> extends PushedImageShape
    ? 'tar' extends keyof Plain<E>
      ? false
      : true
    : false
  : false;

/** What `image` accepts: a fixed image, or `fromInput(key)` naming a required `PushedImage` input. */
export type ImageSpec<I> =
  | string
  | {
      [K in keyof I & string]: ImageFrom<K> &
        (IsPushedImage<I[K]> extends true
          ? unknown
          : { readonly '❌': 'fromInput needs a required PushedImage input' });
    }[keyof I & string];

/** What a handler receives: the output view of every input entry. */
export type StepInput<I> = Simplify<{ -readonly [K in keyof I]: InferEntry<I[K]> }>;

/**
 * A label for what a step is, shown in the UI. `custom` is the default; a reusable step names its
 * kind, e.g. `gitHubSource`. Packages prefix theirs (`acme/deploy`).
 */
export type StepKind = string;

export interface Step<
  N extends string = string,
  I extends InputSpec = InputSpec,
  O extends AnyModel | null = AnyModel | null,
  Sec extends string = string,
  Cfg extends AnyConfigEntry = never,
> {
  readonly [StepBrand]: true;
  readonly kind: StepKind;
  readonly name: N;
  readonly description: string;
  readonly image: string | ImageFrom;
  readonly input: I;
  readonly output: O;
  readonly secrets: readonly Secret<Sec>[];
  /** Config entries the step receives as `ctx.config`. */
  readonly config: readonly Cfg[];
  readonly timeoutSeconds?: number;
  readonly retries?: number;
  /** The step pod gets the instance's step ServiceAccount token (`Kubernetes:StepServiceAccount`). */
  readonly clusterAccess?: boolean;
  /** `false`: CI runs the step on every run, even on a tree that already passed. */
  readonly reuse?: false;
  /** How the step is set up, as written in the definition (may hold config references). */
  readonly settings?: Readonly<Record<string, unknown>>;
  /** Set on a matrix step: it runs once per cell. */
  readonly matrix?: Matrix;
}
// eslint-disable-next-line @typescript-eslint/no-explicit-any
export type AnyStep = Step<string, any, AnyModel | null, any, any>;

// eslint-disable-next-line @typescript-eslint/no-explicit-any
export type SecretsOf<S> = S extends Step<any, any, any, infer Sec, any> ? Sec : never;
// eslint-disable-next-line @typescript-eslint/no-explicit-any
export type ConfigOf<S> = S extends Step<any, any, any, any, infer C> ? C : never;
/** The cell type of a matrix step (`never` for any other step). */
export type CellOf<S> = S extends { readonly matrix: Matrix<infer Ax> }
  ? CellOfAxes<Ax>
  : never;
export type OutputValue<S extends AnyStep> = S['output'] extends AnyModel
  ? Infer<S['output']>
  : void;

/** Step names must be literals (identity, duplicate detection and mapper keys depend on it). */
export type LiteralName<N extends string> = N &
  (string extends N ? '❌ step name must be a string literal' : unknown);

export { STEP_NAME } from './models.ts';
/** Names that cannot be steps: `input` is the pipeline input's root in mappings. */
export const RESERVED_STEP_NAMES: readonly string[] = ['input'];

export interface StepDef<
  N extends string,
  I extends InputSpec,
  O extends AnyModel | null,
  Sec extends readonly Secret[],
  Cfg extends readonly AnyConfigEntry[] = [],
  Ax extends Axes = never,
> {
  name: LiteralName<N>;
  /** What the step does, shown in the UI. Required; may be empty. */
  description: string;
  /** Any image (the harness brings its own runtime), or `fromInput(key)`: the image an input names. */
  image: NoInfer<ImageSpec<I>>;
  input?: I & ExternalLinksCheck<I>;
  output?: O;
  secrets?: Sec;
  /** Config entries delivered as `ctx.config` (typed to exactly these). */
  config?: Cfg;
  timeoutSeconds?: number;
  /** Automatic retries (an idempotency claim). Default 0. */
  retries?: number;
  /**
   * Ask for a Kubernetes API token in the step pod: the instance's step ServiceAccount
   * (`Kubernetes:StepServiceAccount`), if it grants one. Default false (no token).
   */
  clusterAccess?: boolean;
  /**
   * `false`: CI always runs the step, even on a tree that already passed (a preview deploy, or a step reading
   * `input.pull`). CD ignores it. Default: a CI step that succeeded on the same tree with the same code is reused.
   */
  reuse?: false;
  /** A label for the step's kind (default `custom`). */
  kind?: StepKind;
  /**
   * How the step is set up, shown in the manifest and part of the step's identity: the parameters of
   * a reusable step. JSON values and config references (`target.prod.host`); every config entry it
   * references is delivered to the step, and `resolveConfigRefs(value, ctx.config)` resolves them.
   */
  settings?: Readonly<Record<string, unknown>>;
  /** Run the step once per cell of these axes; the handler reads its cell from `ctx.cell`. */
  matrix?: MatrixDef<Ax>;
}

function makeStep(def: Record<string, unknown>): AnyStep {
  const config = new Map<string, AnyConfigEntry>();
  for (const e of (def.config as readonly AnyConfigEntry[] | undefined) ?? [])
    if (!config.has(e.name)) config.set(e.name, e);
  configRefsIn(def.settings, config);
  const s = {
    [STEP]: true,
    kind: def.kind ?? 'custom',
    name: def.name,
    description: def.description,
    image: def.image,
    input: Object.freeze({ ...((def.input as object | undefined) ?? {}) }),
    output: def.output ?? null,
    secrets: Object.freeze([...((def.secrets as readonly Secret[] | undefined) ?? [])]),
    config: Object.freeze([...config.values()]),
    ...(def.timeoutSeconds !== undefined ? { timeoutSeconds: def.timeoutSeconds } : {}),
    ...(def.retries !== undefined ? { retries: def.retries } : {}),
    ...(def.clusterAccess === true ? { clusterAccess: true } : {}),
    ...(def.reuse === false ? { reuse: false } : {}),
    ...(def.settings !== undefined ? { settings: def.settings } : {}),
    ...(def.matrix !== undefined
      ? { matrix: makeMatrix(def.matrix as MatrixDef<Axes>) }
      : {}),
  };
  return Object.freeze(s) as unknown as AnyStep;
}

export function isStep(v: unknown): v is AnyStep {
  return (
    typeof v === 'object' && v !== null && (v as Record<symbol, unknown>)[STEP] === true
  );
}

/**
 * Define a step: a contract (name, image, inputs, output, secrets). `implement(step, fn)` gives it
 * its handler; that is what a pipeline stages.
 */
export function step<
  const N extends string,
  const I extends InputSpec = {},
  O extends AnyModel | null = null,
  const Sec extends readonly Secret[] = [],
  const Cfg extends readonly AnyConfigEntry[] = [],
  const Ax extends Axes = never,
>(
  def: StepDef<N, I, O, Sec, Cfg, Ax>,
): Step<N, I, O, Sec[number]['name'], Cfg[number]> &
  ([Ax] extends [never] ? unknown : { readonly matrix: Matrix<Ax> }) {
  return makeStep(def as never) as never;
}
