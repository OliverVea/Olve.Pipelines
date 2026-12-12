// Helm deploys to a target from config (`helmTarget()`): steps.helmDeployInCluster runs helm in the step
// pod against its own cluster; steps.helmDeployOverSsh({ target, … }) runs it on a k3s host. Pick one
// per target kind with `select`. Images come from a registry, pinned by digest.
import { existsSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { z } from 'zod';
import type { Ctx } from '../ctx/types.ts';
import type { Configurable } from '../core/config.ts';
import { resolveConfigRefs } from '../core/config-refs.ts';
import { implement, type Implementation } from '../core/handlers.ts';
import type { FileRef } from '../core/models.ts';
import { optional } from '../core/models.ts';
import type { Secret } from '../core/secrets.ts';
import { secretRef } from '../core/config.ts';
import { step, type AnyStep, type LiteralName, type Step } from '../core/steps.ts';
import type { Simplify } from '../core/types.ts';
import { serviceUrl } from './checks.ts';
import {
  chartDirectory,
  deployOverSsh,
  DEFAULT_ROLLOUT_TIMEOUT_SECONDS,
  HELM_DEPLOY_IMAGE,
  helmFlags,
  type HelmImageFlags,
  type HelmImageRefFlags,
} from './helm-deploy-ssh.ts';
import { httpHealthCheck } from './http-health.ts';
import type { HostKey } from './ssh.ts';
import { HelmRelease, PushedImage, Source } from './models.ts';

/** helm 4 on Alpine, for in-cluster deploys (the health check runs in the harness). */
export const HELM_IMAGE = 'alpine/helm:4.3.2';

/** Where the step pod finds its ServiceAccount token (mounted only with the instance's step ServiceAccount). */
export const SERVICE_ACCOUNT_TOKEN =
  '/var/run/secrets/kubernetes.io/serviceaccount/token';

function targetVariants<const E extends z.ZodRawShape, const K extends string>(
  o: Omit<DeployTargetOptions<E, K>, 'composeToken'> & { composeToken?: Secret<K> },
) {
  const name = (d: string | undefined) =>
    d === undefined ? z.string() : z.string().default(d);
  const common = {
    namespace: name(o.namespace).describe('Namespace the release is installed into.'),
    release: name(o.release).describe('Helm release name.'),
    values: z
      .array(z.string())
      .default([])
      .describe('Values files, relative to the chart directory (-f, in order).'),
    set: z.record(z.string(), z.string()).default({}).describe('Extra --set flags.'),
    url: z
      .string()
      .optional()
      .describe(
        'Base URL step pods reach the release at (health checks, smoke tests); default http://<release>.<namespace>.svc.cluster.local.',
      ),
    link: z
      .string()
      .optional()
      .describe(
        'Public URL of what the target serves (a site, an API); the deploy step links to it.',
      ),
    ...(o.extend ?? ({} as E)),
  };
  const inCluster = z.object({
    kind: z
      .literal('inCluster')
      .describe(
        "helm runs in the step pod against its own cluster (needs the instance's step ServiceAccount).",
      ),
    ...common,
  });
  const ssh = z.object({
    kind: z.literal('ssh').describe('helm runs on a k3s host over SSH.'),
    host: z.string().describe('user@host'),
    hostKey: z
      .union([z.string().min(1), z.literal(false)])
      .describe(
        "The host's public key, as `ssh-keyscan <host>` prints it (one line per key type; the host name column may be left out). false connects without verifying the host.",
      ),
    ...common,
  });
  const compose = z.object({
    kind: z
      .literal('compose')
      .describe('A Docker Compose deployer recreates a service with the image.'),
    deployerUrl: z
      .string()
      .describe("The deployer's base URL (POST <deployerUrl>/v1/deploy)."),
    service: z.string().describe('The compose service to recreate.'),
    token: secretRef(
      o.composeToken ??
        ({ kind: 'secret', name: 'DEPLOYER_TOKEN', description: '' } as Secret<K>),
    ).describe("The deployer's bearer token."),
    healthUrl: z
      .string()
      .optional()
      .describe(
        "Checked by the step after the deployer's own health check, when the step can reach it.",
      ),
    link: z
      .string()
      .optional()
      .describe(
        'Public URL of what the target serves (a site, an API); the deploy step links to it.',
      ),
    ...(o.extend ?? ({} as E)),
  });
  const none = z.object({
    kind: z.literal('none').describe("Not deployed: the target's steps are left out."),
  });
  return { inCluster, ssh, compose, none };
}

export interface DeployTargetOptions<E extends z.ZodRawShape, K extends string> {
  /** Default namespace (helm targets). */
  namespace?: string;
  /** Default release name (helm targets). */
  release?: string;
  /** Fields added to every kind but `none` (e.g. per-target auth overrides). */
  extend?: E;
  /** The secret holding the compose deployer's token (`kind: compose`'s `token: { secret: … }`). */
  composeToken: Secret<K>;
  /** Adds `kind: none`, a target that isn't deployed (e.g. an optional beta). */
  optional?: boolean;
}

/**
 * The config schema of a deploy target, a union on `kind` to `select` on: `inCluster` and `ssh` (helm),
 * `compose` (a Docker Compose deployer), and with `optional: true` also `none` (not deployed).
 * `config("target", "…", z.object({ beta: deployTarget({ optional: true, composeToken: T }), prod: deployTarget({ composeToken: T }) }))`
 */
export function deployTarget<const K extends string, const E extends z.ZodRawShape = {}>(
  o: DeployTargetOptions<E, K> & { optional: true },
): z.ZodDiscriminatedUnion<
  [
    ReturnType<typeof targetVariants<E, K>>['inCluster'],
    ReturnType<typeof targetVariants<E, K>>['ssh'],
    ReturnType<typeof targetVariants<E, K>>['compose'],
    ReturnType<typeof targetVariants<E, K>>['none'],
  ]
>;
export function deployTarget<const K extends string, const E extends z.ZodRawShape = {}>(
  o: DeployTargetOptions<E, K>,
): z.ZodDiscriminatedUnion<
  [
    ReturnType<typeof targetVariants<E, K>>['inCluster'],
    ReturnType<typeof targetVariants<E, K>>['ssh'],
    ReturnType<typeof targetVariants<E, K>>['compose'],
  ]
>;
export function deployTarget(o: DeployTargetOptions<z.ZodRawShape, string>): unknown {
  const v = targetVariants(o);
  return z.discriminatedUnion(
    'kind',
    o.optional
      ? [v.inCluster, v.ssh, v.compose, v.none]
      : [v.inCluster, v.ssh, v.compose],
  );
}

/** A helm-only deploy target (`inCluster | ssh`). */
export function helmTarget<const E extends z.ZodRawShape = {}>(
  defaults: { namespace?: string; release?: string } = {},
  extend?: E,
) {
  const v = targetVariants({ ...defaults, extend });
  return z.discriminatedUnion('kind', [v.inCluster, v.ssh]);
}

interface TargetCommon {
  namespace: string;
  release: string;
  values: readonly string[];
  set: Readonly<Record<string, string>>;
  url?: string | undefined;
  link?: string | undefined;
}
/** A resolved `kind: inCluster` target. */
export type InClusterTargetValue = TargetCommon & { kind: 'inCluster' };
/** A resolved `kind: ssh` target. */
export type SshTargetValue = TargetCommon & {
  kind: 'ssh';
  host: string;
  hostKey: HostKey;
};
/** A resolved deploy target (the output of `helmTarget()`). */
export type HelmTargetValue = InClusterTargetValue | SshTargetValue;

type DefaultImages = { readonly image: 'image' };
export type HelmTargetDeployInput<
  Im extends Record<string, string> = DefaultImages,
  Rf extends Record<string, string> = {},
> = Simplify<
  { readonly source: typeof Source } & {
    readonly [K in keyof Im]: typeof PushedImage;
  } & { readonly [K in keyof Rf]: ReturnType<typeof optional<typeof PushedImage>> }
>;

/** What both target deploys take (besides `target`). */
export interface HelmTargetDeployDef<
  N extends string,
  Im extends Record<string, string> = DefaultImages,
  Rf extends Record<string, string> = {},
> {
  name: LiteralName<N>;
  /** What the step does, shown in the UI. Required; may be empty. */
  description: string;
  /** Chart directory inside the source tree, e.g. `helm`. */
  chart: string;
  /**
   * Values written as files and passed after the target's values files (`-f`, in order). Config
   * references are resolved first; undefined members are dropped, so `{ auth: target.auth }`
   * overrides only when set.
   */
  inlineValues?: readonly Readonly<Record<string, unknown>>[];
  /**
   * Secrets the `secretRef`s in `inlineValues` may name; the step declares them. Each `{ secret: NAME }`
   * in the resolved values becomes the secret's value, so a chart can render its own Secret from a
   * pipeline secret. The values files holding one are deleted after the upgrade (helm's release record
   * keeps the values, as for any Helm value).
   */
  secrets?: readonly Secret[];
  /**
   * The images to deploy: step input key → the chart's values prefix. Each input is a `PushedImage`;
   * the step sets `<prefix>.repository`, `.tag`, `.digest` and `.pullPolicy=IfNotPresent`. `{}` deploys
   * the chart alone.
   */
  images?: Im & { readonly source?: never };
  /**
   * Registry images the chart only references: input key → values prefix. Each input is an
   * `optional(PushedImage)`; when its producer was skipped the values are left alone.
   */
  imageRefs?: Rf & { readonly source?: never };
  /** Rollout wait: per rollout over SSH, `helm --wait --timeout` in-cluster. Default 120. */
  rolloutTimeoutSeconds?: number;
  /**
   * Roll back when the upgrade fails: helm waits up to `rolloutTimeoutSeconds` for the release to be
   * ready and otherwise restores the previous revision (`--rollback-on-failure` in-cluster, `--atomic`
   * over SSH, which helm 3 and 4 both accept). A failed first install is uninstalled. Default false.
   */
  atomic?: boolean;
  /** After the rollout, GET `http://<release>.<namespace>.svc.cluster.local<healthPath>` until it returns 2xx. */
  healthPath?: string;
  timeoutSeconds?: number;
  /** The environment this step deploys to (`beta`, `prod`): each success is recorded as its deployment. */
  env?: string;
  /** `false` for a deploy a rollback must not go back past (it moves data the older build can't read). */
  rollbackSafe?: false;
}

export interface HelmDeployInClusterDef<
  N extends string,
  Im extends Record<string, string> = DefaultImages,
  Rf extends Record<string, string> = {},
> extends HelmTargetDeployDef<N, Im, Rf> {
  /** An in-cluster target, usually a `select` case's reference (`(p, prod) => … target: prod`). */
  target: Configurable<InClusterTargetValue>;
}

export interface HelmDeploySshTargetDef<
  N extends string,
  K extends string,
  Im extends Record<string, string> = DefaultImages,
  Rf extends Record<string, string> = {},
> extends HelmTargetDeployDef<N, Im, Rf> {
  /** An ssh target, usually a `select` case's reference. */
  target: Configurable<SshTargetValue>;
  /** Private key for the target's host. */
  sshKey: Secret<K>;
  /** Rollouts to wait for (`deploy/<name>` for a bare name). Default: the release name, or none without images. */
  deployments?: readonly string[];
}

/**
 * Deploys registry images, pinned by digest, with the Helm chart at `<source>/<chart>` into the
 * cluster the step runs in: `helm upgrade --install --wait` in the step pod, with the instance's step
 * ServiceAccount token (`clusterAccess`). Then (with `healthPath`) polls the release's Service.
 */
export function helmDeployInCluster<
  const N extends string,
  const Im extends Record<string, string> = DefaultImages,
  const Rf extends Record<string, string> = {},
>(
  def: HelmDeployInClusterDef<N, Im, Rf>,
): Implementation<Step<N, HelmTargetDeployInput<Im, Rf>, typeof HelmRelease, never>> {
  return targetDeploy(
    'helmDeployInCluster',
    def as unknown as AnyTargetDef,
    undefined,
  ) as never;
}

/** The `target` form of `steps.helmDeployOverSsh`: an ssh target from config, registry images by digest. */
export function helmDeployOverSshTarget(
  def: HelmDeploySshTargetDef<
    string,
    string,
    Record<string, string>,
    Record<string, string>
  >,
): Implementation {
  return targetDeploy(
    'helmDeployOverSsh',
    def as unknown as AnyTargetDef,
    def.sshKey,
    def.deployments,
  ) as never;
}

export interface AnyTargetDef {
  name: string;
  description: string;
  chart: string;
  target: unknown;
  inlineValues?: readonly Readonly<Record<string, unknown>>[];
  secrets?: readonly Secret[];
  images?: Readonly<Record<string, string>>;
  imageRefs?: Readonly<Record<string, string>>;
  rolloutTimeoutSeconds?: number;
  atomic?: boolean;
  healthPath?: string;
  timeoutSeconds?: number;
  env?: string;
  /** `false` for a deploy a rollback must not go back past (it moves data the older build can't read). */
  rollbackSafe?: false;
}

/** A chart the step brings itself instead of reading it from `source`: written into a directory at run time. */
export interface BundledChart {
  /** Recorded in the step's settings as `chart`. */
  name: string;
  /** Writes the chart under `dir` and returns its directory. */
  write(dir: string): string;
}

export function targetDeploy(
  kind: 'helmDeployInCluster' | 'helmDeployOverSsh',
  def: AnyTargetDef,
  sshKey: Secret | undefined,
  deployments?: readonly string[],
  bundled?: BundledChart,
): Implementation {
  const images: Record<string, string> = { ...(def.images ?? { image: 'image' }) };
  const imageEntries = Object.entries(images);
  const imageRefs: Record<string, string> = { ...(def.imageRefs ?? {}) };
  const refEntries = Object.entries(imageRefs);
  const rolloutTimeout = def.rolloutTimeoutSeconds ?? DEFAULT_ROLLOUT_TIMEOUT_SECONDS;
  if ('source' in images || 'source' in imageRefs)
    throw new Error(`${kind} '${def.name}': 'source' can't be an image input`);
  for (const [key] of refEntries)
    if (key in images)
      throw new Error(`${kind} '${def.name}': '${key}' is both in images and imageRefs`);
  if (deployments?.length === 0)
    throw new Error(`${kind} '${def.name}': deployments must not be empty`);
  if (def.healthPath !== undefined && !def.healthPath.startsWith('/'))
    throw new Error(`${kind} '${def.name}': healthPath must start with '/'`);
  const inCluster = kind === 'helmDeployInCluster';
  const input = {
    ...(bundled ? {} : { source: Source }),
    ...Object.fromEntries(imageEntries.map(([key]) => [key, PushedImage])),
    ...Object.fromEntries(refEntries.map(([key]) => [key, optional(PushedImage)])),
  };
  const configurable = { target: def.target, inlineValues: def.inlineValues ?? [] };
  const declaredSecrets = [
    ...(sshKey ? [sshKey] : []),
    ...(def.secrets ?? []).filter((s) => s.name !== sshKey?.name),
  ];
  const valueSecrets = new Set((def.secrets ?? []).map((s) => s.name));

  const contract = step({
    name: def.name,
    description: def.description,
    kind,
    image: inCluster ? HELM_IMAGE : HELM_DEPLOY_IMAGE,
    input,
    output: HelmRelease,
    secrets: declaredSecrets,
    timeoutSeconds: def.timeoutSeconds,
    ...(def.env !== undefined ? { env: def.env } : {}),
    ...(def.rollbackSafe !== undefined ? { rollbackSafe: def.rollbackSafe } : {}),
    ...(inCluster ? { clusterAccess: true } : {}),
    settings: {
      target: def.target,
      ...(sshKey ? { sshKey: sshKey.name } : {}),
      chart: bundled ? bundled.name : def.chart,
      ...(def.inlineValues?.length ? { inlineValues: def.inlineValues } : {}),
      images: { ...images },
      ...(refEntries.length > 0 ? { imageRefs: { ...imageRefs } } : {}),
      ...(deployments ? { deployments: [...deployments] } : {}),
      ...(def.rolloutTimeoutSeconds !== undefined
        ? { rolloutTimeoutSeconds: def.rolloutTimeoutSeconds }
        : {}),
      ...(def.atomic ? { atomic: true } : {}),
      ...(def.healthPath !== undefined ? { healthPath: def.healthPath } : {}),
    },
  } as never) as AnyStep;
  return implement(contract, async (stepInput, ctx: Ctx) => {
    const input = stepInput as unknown as Record<
      string,
      { repository: string; tag: string; digest: string } | undefined
    > & { source: { tree: FileRef } };
    const { target, inlineValues } = resolveConfigRefs(
      configurable,
      ctx.config ?? {},
    ) as { target: HelmTargetValue; inlineValues: Record<string, unknown>[] };
    const want = inCluster ? 'inCluster' : 'ssh';
    if (target?.kind !== want)
      throw new Error(
        `${kind} '${def.name}': the target is kind '${String(target?.kind)}', not '${want}'`,
      );
    if (bundled && target.values.length > 0)
      throw new Error(
        `${kind} '${def.name}': the target's values files can't apply to the bundled chart (${target.values.join(', ')}); use set`,
      );
    if (bundled) mkdirSync(ctx.tmpDir, { recursive: true });
    const chartDir = bundled
      ? bundled.write(mkdtempSync(join(ctx.tmpDir, 'chart-')))
      : chartDirectory(await ctx.files.fetch(input.source.tree), def.chart);

    const secretFiles: string[] = [];
    const generated = inlineValues.map((values, i) => {
      const file = `olve-values-${i}.json`;
      const resolved = resolveSecretRefs(values, (name) => {
        if (!valueSecrets.has(name))
          throw new Error(
            `${kind} '${def.name}': inlineValues names secret ${name}, which the step does not declare (add it to secrets)`,
          );
        const value = (ctx.secrets as Record<string, string | undefined>)[name];
        if (!value) throw new Error(`secret ${name} (inlineValues) is not set`);
        return value;
      });
      if (resolved.secret) secretFiles.push(file);
      writeFileSync(join(chartDir, file), JSON.stringify(resolved.value), {
        mode: resolved.secret ? 0o600 : 0o644,
      });
      return file;
    });
    const removeSecretFiles = () => {
      for (const file of secretFiles) rmSync(join(chartDir, file), { force: true });
    };
    const flags: HelmImageFlags[] = imageEntries.map(([key, prefix]) => {
      const image = input[key]!;
      return {
        prefix,
        repository: image.repository,
        tag: image.tag,
        digest: image.digest,
        pullPolicy: 'IfNotPresent',
      };
    });
    const refs: HelmImageRefFlags[] = refEntries.flatMap(([key, prefix]) => {
      const image = input[key];
      return image
        ? [{ prefix, repository: image.repository, tag: image.tag, digest: image.digest }]
        : [];
    });
    const helm = {
      values: [...target.values, ...generated],
      set: target.set,
      images: flags,
      imageRefs: refs,
    };
    const { release, namespace } = target;

    if (target.kind === 'ssh') {
      const key = ctx.secrets[sshKey!.name];
      if (!key) throw new Error(`secret ${sshKey!.name} (sshKey) is not set`);
      await deployOverSsh(ctx, {
        host: target.host,
        key,
        hostKey: target.hostKey,
        chartDir,
        release,
        namespace,
        hostImages: flags.map((f) => ({
          repository: f.repository,
          tag: f.tag,
          digest: f.digest,
        })),
        flags: helm,
        deployments: deployments ?? (imageEntries.length ? [release] : []),
        rolloutTimeoutSeconds: rolloutTimeout,
        ...(def.atomic ? { wait: { atomic: true, timeoutSeconds: rolloutTimeout } } : {}),
        secretFiles,
      }).finally(removeSecretFiles);
    } else {
      if (!existsSync(SERVICE_ACCOUNT_TOKEN))
        throw new Error(
          `no ServiceAccount token in the step pod: the instance grants no step ServiceAccount (Kubernetes:StepServiceAccount), so an inCluster target can't be deployed`,
        );
      const home = join(ctx.tmpDir, 'helm-home');
      ctx.log('helm upgrade', {
        release,
        namespace,
        images: flags.map((f) => `${f.repository}@${f.digest}`).join(' '),
      });
      try {
        await ctx.exec(
          [
            'helm',
            'upgrade',
            '--install',
            release,
            '.',
            '-n',
            namespace,
            ...helmFlags(helm),
            ...(def.atomic ? ['--rollback-on-failure'] : []),
            '--wait',
            `--timeout=${rolloutTimeout}s`,
          ],
          {
            cwd: chartDir,
            env: {
              HOME: home,
              HELM_CACHE_HOME: join(home, 'cache'),
              HELM_CONFIG_HOME: join(home, 'config'),
              HELM_DATA_HOME: join(home, 'data'),
            },
          },
        );
      } finally {
        removeSecretFiles();
      }
    }

    const url = (target.url ?? serviceUrl({ release, namespace })).replace(/\/+$/, '');
    if (def.healthPath !== undefined)
      await httpHealthCheck(ctx, `${url}${def.healthPath}`, {
        attempts: 12,
        delaySeconds: 5,
      });
    if (target.link) ctx.link(target.link);
    const main = flags[0];
    return {
      release,
      namespace,
      ...(main ? { image: `${main.repository}:${main.tag}@${main.digest}` } : {}),
      ...(target.url ? { url } : {}),
    } as never;
  }) as never;
}

/**
 * `v` with every `{ secret: NAME }` (a resolved `secretRef`) replaced by `lookup(NAME)`; `secret` says
 * whether there was one.
 */
export function resolveSecretRefs(
  v: unknown,
  lookup: (name: string) => string,
): { value: unknown; secret: boolean } {
  let secret = false;
  const walk = (x: unknown): unknown => {
    if (Array.isArray(x)) return x.map(walk);
    if (
      x !== null &&
      typeof x === 'object' &&
      Object.getPrototypeOf(x) === Object.prototype
    ) {
      const entries = Object.entries(x as Record<string, unknown>);
      if (
        entries.length === 1 &&
        entries[0]![0] === 'secret' &&
        typeof entries[0]![1] === 'string'
      ) {
        secret = true;
        return lookup(entries[0]![1]);
      }
      return Object.fromEntries(entries.map(([k, y]) => [k, walk(y)]));
    }
    return x;
  };
  return { value: walk(v), secret };
}
