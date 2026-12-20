// The manifest format, defined once in zod. `manifest.schema.json` is generated from this
// (bun scripts/gen-manifest-schema.ts) and describe validates every manifest against it.
import { z } from 'zod';

export const API_VERSION = '2.0';

const stepName = z
  .string()
  .regex(/^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/)
  .describe("Step name: lower-case kebab, 1-63 chars. The step's identity.");
const modelName = z
  .string()
  .regex(/^[A-Za-z][A-Za-z0-9_]*$/)
  .describe('Model name (key of `models`).');
const secretName = z
  .string()
  .regex(/^[A-Z_][A-Z0-9_]*$/)
  .describe('Secret name; also the env var name in the step container.');
const configName = z
  .string()
  .regex(/^[a-z][a-zA-Z0-9]*$/)
  .describe("Config entry name; a key of the pipeline's config document.");
const hash = z.string().regex(/^sha256:[0-9a-f]{64}$/);
const Json = z.json().meta({ id: 'Json', description: 'Any JSON value.' });
const jsonSchema = z
  .record(z.string(), z.unknown())
  .describe('A JSON Schema (draft 2020-12) object, canonical (sorted keys, no $schema).');

export const RefMapping = z
  .strictObject({
    ref: z
      .string()
      .regex(/^(?:input|failure|[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)(?:\.[^.]+)*$/)
      .describe(
        "'<root>' or '<root>.<field>.<field>…'. Root: 'input' (pipeline input), a step name (that step's output) or 'failure' (FailureContext, failure handlers only).",
      ),
  })
  .describe(
    'Value taken from the run pool. A ref whose root step was skipped yields no value (only allowed for optional inputs).',
  );
export const ConstMapping = z.strictObject({ const: Json }).describe('A JSON constant.');

export type Mapping = { ref: string } | { const: unknown } | { [field: string]: Mapping };
export const Mapping: z.ZodType<Mapping> = z
  .union([
    RefMapping,
    ConstMapping,
    z
      .record(
        z.string(),
        z.lazy(() => Mapping),
      )
      .describe(
        "An object built field by field. Discrimination: an object whose only key is 'ref' (string value) is a ref, whose only key is 'const' is a constant, anything else is a nested object (describe never emits a nested object whose only key is 'ref' or 'const').",
      ),
  ])
  .meta({ id: 'Mapping' });

export const ModelSchemas = z
  .strictObject({
    output: jsonSchema.describe(
      'z.output view: validates step outputs, trigger results and the pool. Every object has additionalProperties: false.',
    ),
    input: jsonSchema
      .optional()
      .describe(
        'z.input view (defaults make fields optional; `default` values are listed). Present only when it differs from `output`.',
      ),
  })
  .meta({ id: 'ModelSchemas' });

export const InputType = z
  .union([
    z.strictObject({
      model: modelName,
      optional: z
        .boolean()
        .describe('optional(Model): may be absent because its producer was skipped.'),
      cells: z
        .literal(true)
        .optional()
        .describe(
          'cells(Model): every cell of a matrix step whose output is the model, mapped with a whole-step ref; the value is [{cell, output}, …] in cell order. Omitted otherwise.',
        ),
    }),
    z.strictObject({
      schema: ModelSchemas.describe(
        'A plain (unnamed) zod schema. Such inputs always have an explicit mapping.',
      ),
    }),
  ])
  .meta({ id: 'InputType' });

const axisName = z.string().regex(/^[a-z][a-zA-Z0-9]{0,30}$/);
const axisValue = z.string().regex(/^[A-Za-z0-9][A-Za-z0-9._-]{0,62}$/);

export const Matrix = z
  .strictObject({
    axes: z
      .array(
        z.strictObject({
          name: axisName,
          values: z.array(axisValue).min(1).describe('Unique per axis.'),
        }),
      )
      .min(1)
      .max(4)
      .describe(
        'In order: the cells are the cross product, first axis outermost, minus the excludes (1 to 64 cells).',
      ),
    exclude: z
      .array(z.record(axisName, axisValue))
      .optional()
      .describe(
        'Each entry names one or more axes with one of their values; a cell matching every named axis is left out (omitted when none).',
      ),
    failure: z
      .strictObject({ kind: z.enum(['keepRunning', 'cascadeFailure']) })
      .describe(
        "keepRunning: every cell runs to the end. cascadeFailure: a cell whose last allowed attempt failed cancels the step's other scheduled or running cells.",
      ),
    maxParallel: z
      .int()
      .min(1)
      .optional()
      .describe("At most this many of the step's cells running at once in a run."),
  })
  .describe(
    "A matrix step runs once per cell, named '<step>[<axis>=<value>,…]' in axis order; OLVE_CELL holds the cell as compact JSON.",
  )
  .meta({ id: 'Matrix' });

export const StepDescriptor = z
  .strictObject({
    name: stepName,
    description: z
      .string()
      .describe('What the step does, shown in the UI (may be empty).'),
    kind: z
      .string()
      .min(1)
      .describe("A label for the step's kind: 'custom' unless the step names one."),
    image: z
      .string()
      .min(1)
      .optional()
      .describe('Container image the step runs in. Exactly one of image and imageFrom.'),
    imageFrom: z
      .string()
      .min(1)
      .optional()
      .describe(
        'The input whose PushedImage the step runs in (repository:tag@digest). Exactly one of image and imageFrom.',
      ),
    inputTypes: z
      .record(z.string(), InputType)
      .describe('Declared input entries, keyed like input.json.'),
    input: z
      .record(z.string(), Mapping)
      .describe(
        'How the service assembles input.json: one mapping per input key (same keys as inputTypes).',
      ),
    output: modelName
      .nullable()
      .describe('Output model, or null if the step produces no output.'),
    secrets: z
      .array(secretName)
      .describe(
        'Declared secrets (sorted). Mount exactly these, as env vars of the same name.',
      ),
    timeoutSeconds: z.number().int().positive().optional(),
    retries: z.number().int().nonnegative().optional(),
    matrix: Matrix.optional().describe(
      'Set on a matrix step (never on a failure handler); omitted otherwise.',
    ),
    config: z
      .record(z.string(), Json)
      .optional()
      .describe(
        'The step\'s settings (display only). A config reference is recorded as {"$config": "<entry>.<field>…"}; the entry is in configEntries.',
      ),
    configEntries: z
      .array(configName)
      .optional()
      .describe(
        "Config entries the step receives (sorted; omitted when none). The service delivers them in input.json under '$config'.",
      ),
    clusterAccess: z
      .literal(true)
      .optional()
      .describe(
        "The step pod gets the instance's step ServiceAccount token (Kubernetes:StepServiceAccount), if the instance grants one. Omitted = no token.",
      ),
    reuse: z
      .literal(false)
      .optional()
      .describe(
        'CI always runs the step, even on a tree that already passed. Omitted = a CI step that succeeded on the same tree with the same code is reused. CD ignores it.',
      ),
    preflight: z
      .literal(true)
      .optional()
      .describe(
        "The step runs its preflight (the harness's 'preflight <step>' mode, on the step's non-external inputs) before it waits for its external inputs; only a step with external inputs has one. Omitted = none.",
      ),
    rollback: z
      .literal(true)
      .optional()
      .describe(
        "The step defines its own rollback action (the harness's 'rollback <step>' mode): a rollback past the step runs it, with the target build's recorded input plus '$rollback' (the target's and the current build's recorded outputs), instead of rerunning the step. Never on a failure handler. Omitted = a rollback reruns the step with the target's recorded input. An instance older than this field rejects it at reconcile.",
      ),
    externalInputs: z
      .record(
        z.string(),
        z.strictObject({
          model: modelName.describe(
            "The value is validated against this model's input view.",
          ),
          title: z.string().min(1).describe('What is asked, shown to whoever answers.'),
          description: z.string(),
          from: z
            .array(
              z.discriminatedUnion('kind', [
                z.strictObject({ kind: z.literal('person') }),
                z.strictObject({ kind: z.literal('callback') }),
                z.strictObject({
                  kind: z.literal('poll'),
                  url: z
                    .string()
                    .describe(
                      'GET while waiting; {run.id} and {run.number} are filled in.',
                    ),
                  valuePath: z
                    .string()
                    .min(1)
                    .describe("Dot path to the value; '.' is the whole body."),
                  intervalSeconds: z.int().min(10),
                }),
              ]),
            )
            .min(1)
            .describe('Who or what may answer.'),
          link: z
            .strictObject({
              input: z
                .string()
                .min(1)
                .describe("One of the same step's inputs (not an external one)."),
              path: z
                .string()
                .min(1)
                .optional()
                .describe(
                  "Dot path inside that input's value; omitted = the value itself is the URL.",
                ),
              label: z
                .string()
                .min(1)
                .max(100)
                .optional()
                .describe("Default: the input's title."),
            })
            .optional()
            .describe(
              "The link shown while the step waits: the absolute http(s) URL at 'path' inside the value of the step's input 'input'. Omitted when none.",
            ),
        }),
      )
      .optional()
      .describe(
        'Inputs answered from outside the run (omitted when none): the step waits until every one has a value, which the service writes into input.json under its key.',
      ),
  })
  .meta({ id: 'Step' });

export type Stage =
  | {
      steps: z.infer<typeof StepDescriptor>[];
      systemName?: string;
      displayName?: string;
    }
  | { when: Record<string, (string | number | boolean)[]>; stages: Stage[] }
  | { select: string; discriminator: string; cases: Record<string, Stage[]> };
export const Stage: z.ZodType<Stage> = z
  .union([
    z.strictObject({
      steps: z
        .array(StepDescriptor)
        .min(1)
        .describe('Steps run in parallel; the stage is a barrier.'),
      systemName: z
        .string()
        .regex(/^[a-z][a-z0-9-]{0,62}$/)
        .optional()
        .describe(
          "The stage's name in commands (`pl rollback --until-stage beta`), an alias of its id. Unique in the pipeline, except across cases of one select. Omitted = none.",
        ),
      displayName: z
        .string()
        .min(1)
        .max(100)
        .optional()
        .describe("The stage's name in the UI. Omitted = its systemName, if any."),
    }),
    z.strictObject({
      when: z
        .record(
          z.string(),
          z.array(z.union([z.string(), z.number(), z.boolean()])).min(1),
        )
        .describe(
          'Pipeline-input field → accepted values (all fields must match). Empty object = always.',
        ),
      stages: z.array(z.lazy(() => Stage)),
    }),
    z.strictObject({
      select: z
        .string()
        .min(1)
        .describe(
          "Config reference (`<entry>.<field>…`) to a discriminated union; the run's config snapshot picks the case.",
        ),
      discriminator: z
        .string()
        .min(1)
        .describe("The union's literal field whose value names the case."),
      cases: z
        .record(z.string(), z.array(z.lazy(() => Stage)))
        .describe(
          'Discriminator value → stages. Exactly one case runs; a step name may repeat across cases, nowhere else.',
        ),
    }),
  ])
  .meta({ id: 'Stage' });

export const Trigger = z
  .discriminatedUnion('kind', [
    z
      .strictObject({ kind: z.literal('push'), name: z.literal('push') })
      .describe('GitHub push. Event = the webhook payload.'),
    z
      .strictObject({
        kind: z.literal('poll'),
        name: z.string().regex(/^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/),
        url: z.string(),
        headers: z
          .record(z.string(), z.string())
          .describe("Values may contain '$SECRET:NAME' (NAME ∈ secrets)."),
        secrets: z.array(secretName),
        valuePath: z
          .string()
          .describe(
            'Dot path into the JSON response; a change triggers map-trigger with {"value": <string>}.',
          ),
        intervalSeconds: z.number().int().positive(),
      })
      .describe('Background poller.'),
    z
      .strictObject({
        kind: z.literal('webhook'),
        name: z.string().regex(/^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/),
        verify: z.discriminatedUnion('scheme', [
          z.strictObject({
            scheme: z.literal('hmac-sha256'),
            secret: secretName,
            header: z.string().min(1),
            prefix: z
              .string()
              .describe("Text before the hex digest in the header, e.g. 'sha256='."),
          }),
          z.strictObject({ scheme: z.literal('bearer'), secret: secretName }),
        ]),
      })
      .describe(
        'Inbound HTTP delivery to /api/hooks/<pipeline id>/<name>. Event = {headers, body}; a null mapping ignores it.',
      ),
  ])
  .meta({ id: 'Trigger' });

export const Manifest = z
  .strictObject({
    apiVersion: z.literal(API_VERSION),
    name: z.string().min(1),
    description: z.string().optional(),
    input: modelName.describe('Pipeline input model.'),
    harness: z
      .strictObject({
        bun: z.string().describe('Bun runtime version compiled into the binary.'),
        sdk: z.string().describe('@olivervea/pipelines package version.'),
        sdkHash: hash.describe('Hash of the SDK runtime sources + zod version.'),
      })
      .describe('Harness identity. Already folded into codeHash.'),
    codeHash: hash.describe(
      'Hash of the whole build: the pipeline and its code bundled, plus the harness. Any code change makes a new pipeline version.',
    ),
    models: z
      .record(modelName, ModelSchemas)
      .describe('Every model referenced by the pipeline (input, step inputs/outputs).'),
    secrets: z
      .array(z.strictObject({ name: secretName, description: z.string() }))
      .describe('All declared secrets (steps, triggers and imagePull), sorted by name.'),
    imagePull: z
      .record(
        z.string(),
        z.strictObject({
          username: z.union([z.string(), z.strictObject({ secret: secretName })]),
          password: z.strictObject({ secret: secretName }),
        }),
      )
      .optional()
      .describe(
        'Pull credentials by registry host (host or host:port), from the pipeline secrets; omitted when none.',
      ),
    config: z
      .array(
        z.strictObject({
          name: configName,
          description: z.string(),
          required: z
            .boolean()
            .describe(
              'False when the schema accepts a missing value (optional, or a default).',
            ),
          schema: jsonSchema.describe(
            "z.input view: validates the config document's value for this entry (defaults listed).",
          ),
        }),
      )
      .optional()
      .describe(
        'Config entries used by steps, sorted by name (omitted when none). Fields of kind secretRef ({secret: NAME}) name a secret.',
      ),
    retention: z
      .strictObject({
        keepLatestRuns: z.int().min(0).optional(),
        minRunAgeDays: z.int().min(0).optional(),
        buildGraceDays: z.int().min(0).optional(),
      })
      .optional()
      .describe(
        'Retention overrides for this pipeline (omitted when none). Each field replaces the instance setting of the same meaning.',
      ),
    triggers: z.array(Trigger),
    stages: z.array(Stage),
    ci: z
      .strictObject({
        description: z.string().optional(),
        input: modelName.describe('CI input model.'),
        secrets: z
          .array(secretName)
          .describe('The pipeline secrets CI steps may declare, sorted by name.'),
        stages: z.array(Stage),
        onClose: z
          .strictObject({ steps: z.array(StepDescriptor).min(1) })
          .optional()
          .describe(
            'The stage a close run runs once a pull request closes or merges, to remove its preview, with the definition of the run that deployed it. It sees only the CI input; its steps are never reused.',
          ),
      })
      .optional()
      .describe(
        'Checks run on pull requests (omitted when none). Steps are matched by name: a step in both the pipeline and CI is the same step.',
      ),
    failureHandlers: z.array(
      z.strictObject({
        step: StepDescriptor.describe(
          "The handler step. Not part of any stage; its inputs are all FailureContext ({ref: 'failure'}).",
        ),
        steps: z
          .array(stepName)
          .nullable()
          .describe('Steps whose failure triggers the handler (null = any step).'),
      }),
    ),
  })
  .meta({ id: 'Manifest', title: 'Olve.Pipelines v2 manifest' });

export type ManifestT = z.infer<typeof Manifest>;
export type StepDescriptorT = z.infer<typeof StepDescriptor>;
export type TriggerT = z.infer<typeof Trigger>;
export type ModelSchemasT = z.infer<typeof ModelSchemas>;

/** The JSON Schema document written to manifest.schema.json. */
export function manifestJsonSchema(): Record<string, unknown> {
  const js = z.toJSONSchema(Manifest, { target: 'draft-2020-12' }) as Record<
    string,
    unknown
  >;
  return { ...js, $id: 'https://olve.dev/schemas/pipelines/manifest-2.0.json' };
}
