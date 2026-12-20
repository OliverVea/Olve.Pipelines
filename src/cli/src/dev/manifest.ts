import { CliError, describe } from '../errors';

export type Json = null | boolean | number | string | Json[] | { [key: string]: Json };
export type JsonObject = { [key: string]: Json };

export type DevStep = {
  name: string;
  kind: string;
  /** The fixed image; empty for a step with `imageFrom`. */
  image: string;
  /** The input whose pushed image the step runs in. */
  imageFrom?: string;
  output: string | null;
  secrets: string[];
  /** The tagged mappings (`{ref}`, `{const}`, nested objects) the input is built from. */
  input: JsonObject;
  optionalInputs: Record<string, boolean>;
  isFailureHandler: boolean;
  /** External input name -> its model. */
  externalInputs: Record<string, string>;
  /** The step runs its preflight before it waits for its external inputs. */
  preflight: boolean;
  /** Inputs that read every cell of a matrix step (`cells(Model)`). */
  cellsInputs: Record<string, boolean>;
  matrix?: DevMatrix;
};

export type DevMatrix = {
  axes: { name: string; values: string[] }[];
  exclude: Record<string, string>[];
};

export type WhenCondition = { field: string; values: Json[] };

export type StageNode =
  | { kind: 'stage'; steps: DevStep[]; systemName?: string; displayName?: string }
  | { kind: 'when'; conditions: WhenCondition[]; nodes: StageNode[] }
  | {
      kind: 'select';
      select: string;
      discriminator: string;
      cases: Record<string, StageNode[]>;
    };

export type DevManifest = {
  text: string;
  name: string;
  description?: string;
  inputModel?: string;
  /** The pipeline input's `z.input` view (defaults optional). */
  inputSchema?: JsonObject;
  /** Its strict `z.output` view (what the pool holds). */
  inputOutputSchema?: JsonObject;
  secrets: { name: string; description: string }[];
  triggers: JsonObject[];
  stages: StageNode[];
  failureHandlers: { step: DevStep; scope?: string[] }[];
  /** The checks run on pull requests. */
  ci?: DevCi;
};

export type DevCi = {
  description?: string;
  inputModel?: string;
  inputSchema?: JsonObject;
  secrets: string[];
  stages: StageNode[];
  /** The steps of a close run. */
  onClose: DevStep[];
};

export const str = (v: Json | undefined): string | undefined =>
  typeof v === 'string' ? v : undefined;
const obj = (v: Json | undefined): JsonObject | undefined =>
  v && typeof v === 'object' && !Array.isArray(v) ? v : undefined;
const arr = (v: Json | undefined): Json[] => (Array.isArray(v) ? v : []);

export const conditionText = (c: WhenCondition) =>
  `${c.field} in [${c.values.map((v) => JSON.stringify(v)).join(', ')}]`;

export function parseManifest(text: string): DevManifest {
  let root: Json;
  try {
    root = JSON.parse(text) as Json;
  } catch (error) {
    throw new CliError(
      `The manifest printed by describe is not JSON: ${describe(error)}`,
    );
  }
  const m = obj(root);
  if (!m) throw new CliError('The manifest printed by describe is not a JSON object.');
  const inputModel = str(m.input);
  const model = inputModel ? obj(obj(m.models)?.[inputModel]) : undefined;
  const outputSchema = obj(model?.output);
  const ci = obj(m.ci);
  const ciInput = str(ci?.input);
  const ciModel = ciInput ? obj(obj(m.models)?.[ciInput]) : undefined;
  return {
    text,
    name: str(m.name) ?? 'pipeline',
    description: str(m.description),
    inputModel,
    inputSchema: obj(model?.input) ?? outputSchema,
    inputOutputSchema: outputSchema,
    secrets: arr(m.secrets).flatMap((s) =>
      obj(s)
        ? [{ name: str(obj(s)!.name) ?? '', description: str(obj(s)!.description) ?? '' }]
        : [],
    ),
    triggers: arr(m.triggers).flatMap((t) => (obj(t) ? [obj(t)!] : [])),
    stages: parseNodes(arr(m.stages)),
    failureHandlers: arr(m.failureHandlers).flatMap((h) => {
      const handler = obj(h);
      const step = obj(handler?.step);
      if (!handler || !step) return [];
      const scope = Array.isArray(handler.steps)
        ? handler.steps.flatMap((s) => (typeof s === 'string' ? [s] : []))
        : undefined;
      return [{ step: parseStep(step, true), scope }];
    }),
    ...(ci
      ? {
          ci: {
            description: str(ci.description),
            inputModel: ciInput,
            inputSchema: obj(ciModel?.input) ?? obj(ciModel?.output),
            secrets: arr(ci.secrets).flatMap((s) => (typeof s === 'string' ? [s] : [])),
            stages: parseNodes(arr(ci.stages)),
            onClose: arr(obj(ci.onClose)?.steps).flatMap((s) =>
              obj(s) ? [parseStep(obj(s)!, false)] : [],
            ),
          },
        }
      : {}),
  };
}

function parseNodes(nodes: Json[]): StageNode[] {
  const result: StageNode[] = [];
  for (const raw of nodes) {
    const node = obj(raw);
    if (!node) continue;
    if (Array.isArray(node.steps))
      result.push({
        kind: 'stage',
        steps: node.steps.flatMap((s) => (obj(s) ? [parseStep(obj(s)!, false)] : [])),
        ...(str(node.systemName) !== undefined
          ? { systemName: str(node.systemName) }
          : {}),
        ...(str(node.displayName) !== undefined
          ? { displayName: str(node.displayName) }
          : {}),
      });
    else if (obj(node.when))
      result.push({
        kind: 'when',
        conditions: Object.entries(obj(node.when)!).map(([field, v]) => ({
          field,
          values: Array.isArray(v) ? v : [v],
        })),
        nodes: parseNodes(arr(node.stages)),
      });
    else if (typeof node.select === 'string' && obj(node.cases))
      result.push({
        kind: 'select',
        select: node.select,
        discriminator: str(node.discriminator) ?? '',
        cases: Object.fromEntries(
          Object.entries(obj(node.cases)!).map(([k, v]) => [k, parseNodes(arr(v))]),
        ),
      });
  }
  return result;
}

function parseStep(step: JsonObject, isFailureHandler: boolean): DevStep {
  const optionalInputs: Record<string, boolean> = {};
  const cellsInputs: Record<string, boolean> = {};
  for (const [key, type] of Object.entries(obj(step.inputTypes) ?? {})) {
    optionalInputs[key] = obj(type)?.optional === true;
    if (obj(type)?.cells === true) cellsInputs[key] = true;
  }
  const matrix = obj(step.matrix);
  return {
    name: str(step.name) ?? '',
    kind: str(step.kind) ?? 'custom',
    image: str(step.image) ?? '',
    ...(str(step.imageFrom) !== undefined ? { imageFrom: str(step.imageFrom) } : {}),
    output: str(step.output) ?? null,
    secrets: arr(step.secrets).flatMap((s) => (typeof s === 'string' ? [s] : [])),
    input: structuredClone(obj(step.input) ?? {}),
    optionalInputs,
    isFailureHandler,
    externalInputs: Object.fromEntries(
      Object.entries(obj(step.externalInputs) ?? {}).map(([k, v]) => [
        k,
        str(obj(v)?.model) ?? '?',
      ]),
    ),
    preflight: step.preflight === true,
    cellsInputs,
    ...(matrix
      ? {
          matrix: {
            axes: arr(matrix.axes).flatMap((a) =>
              obj(a)
                ? [
                    {
                      name: str(obj(a)!.name) ?? '',
                      values: arr(obj(a)!.values).flatMap((v) =>
                        typeof v === 'string' ? [v] : [],
                      ),
                    },
                  ]
                : [],
            ),
            exclude: arr(matrix.exclude).flatMap((x) =>
              obj(x)
                ? [
                    Object.fromEntries(
                      Object.entries(obj(x)!).flatMap(([k, v]) =>
                        typeof v === 'string' ? [[k, v]] : [],
                      ),
                    ),
                  ]
                : [],
            ),
          },
        }
      : {}),
  };
}

export function* stageSteps(nodes: StageNode[]): Generator<DevStep> {
  for (const node of nodes) {
    if (node.kind === 'stage') yield* node.steps;
    else if (node.kind === 'when') yield* stageSteps(node.nodes);
    else for (const c of Object.values(node.cases)) yield* stageSteps(c);
  }
}

export function allSteps(m: DevManifest): DevStep[] {
  return [...stageSteps(m.stages), ...m.failureHandlers.map((h) => h.step)];
}

export const findStep = (m: DevManifest, name: string) =>
  allSteps(m).find((s) => s.name === name);
