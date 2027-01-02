// npm registry reads and SDK packing, shared by the release steps and the npm-publish workflow (npm-publish.ts).
// Only `import type` from the SDK: the workflow runs this file without installing .pipelines.
import { createHash } from 'node:crypto';
import {
  mkdirSync,
  readdirSync,
  readFileSync,
  writeFileSync,
  type Dirent,
} from 'node:fs';
import { join, relative } from 'node:path';
import type { Ctx } from '@olivervea/pipelines';

export const NPM_REGISTRY = 'https://registry.npmjs.org';

/** The dist-tags the npm-publish workflow accepts; `publish.npm` in config must use these. */
export const NPM_TAGS = ['next', 'beta', 'latest'] as const;

const packagePath = (name: string) => name.replace('/', '%2f');

/** The versions of `name` on the registry; none when the package isn't there. */
export async function npmVersions(
  ctx: Pick<Ctx, 'http'>,
  name: string,
  registry = NPM_REGISTRY,
): Promise<string[]> {
  return Object.keys((await packument(ctx, name, registry))?.versions ?? {});
}

/** The dist-tags of `name` on the registry (tag → version); none when the package isn't there. */
export async function npmDistTags(
  ctx: Pick<Ctx, 'http'>,
  name: string,
  registry = NPM_REGISTRY,
): Promise<Record<string, string>> {
  return (await packument(ctx, name, registry))?.['dist-tags'] ?? {};
}

async function packument(ctx: Pick<Ctx, 'http'>, name: string, registry: string) {
  const res = await ctx.http.fetch(`${registry}/${packagePath(name)}`, {
    headers: { 'cache-control': 'no-cache' },
  });
  if (res.status === 404) {
    await res.body?.cancel().catch(() => {});
    return undefined;
  }
  if (!res.ok)
    throw new Error(`npm registry lookup of ${name} failed: HTTP ${res.status}`);
  return (await res.json()) as {
    versions?: Record<string, unknown>;
    'dist-tags'?: Record<string, string>;
  };
}

/**
 * The version to publish a package as, from its prerelease line (`<base>-<pre>.N`, e.g.
 * `2.0.0-beta.59`): the highest N of that line on the registry, and the next free one above it.
 * `null` when `version` isn't a numbered prerelease.
 */
export function prereleaseLine(
  version: string,
  published: readonly string[],
): { prefix: string; ours: number; highest: number | null } | null {
  const m = /^(\d+\.\d+\.\d+-[0-9A-Za-z-]+\.)(\d+)$/.exec(version);
  if (!m) return null;
  const prefix = m[1]!;
  const numbers = published
    .filter((v) => v.startsWith(prefix) && /^\d+$/.test(v.slice(prefix.length)))
    .map((v) => Number(v.slice(prefix.length)));
  return {
    prefix,
    ours: Number(m[2]),
    highest: numbers.length ? Math.max(...numbers) : null,
  };
}

/**
 * The one version a package whose `package.json` says `repoVersion` may be published as, given what
 * is on npm: `repoVersion` itself when it is above its prerelease line on npm (a bump by hand) or
 * not a numbered prerelease, else the next free N of its line. `null` when that version is taken.
 */
export function nextVersion(repoVersion: string, published: readonly string[]) {
  const line = prereleaseLine(repoVersion, published);
  if (line && line.highest !== null && line.ours <= line.highest)
    return `${line.prefix}${line.highest + 1}`;
  return published.includes(repoVersion) ? null : repoVersion;
}

type Shell = Pick<Ctx, 'sh'>;

export async function unpack(ctx: Shell, tarball: string, dir: string) {
  mkdirSync(dir, { recursive: true });
  await ctx.sh(`tar -xzf ${tarball} -C ${dir}`);
  return dir;
}

/** The files under `root`, by path relative to it (`/`-separated). */
export function packedFiles(root: string): Map<string, Buffer> {
  return new Map(
    (readdirSync(root, { recursive: true, withFileTypes: true }) as Dirent[])
      .filter((e) => e.isFile())
      .map((e) => [
        relative(root, join(e.parentPath, e.name)).replaceAll('\\', '/'),
        readFileSync(join(e.parentPath, e.name)),
      ]),
  );
}

/**
 * The digest of a package's content, independent of how the tarball was compressed: sha256 over the
 * sorted lines `<sha256 of file>  <path>`. publish-sdk sends it, and the workflow publishes only a
 * pack with the same digest.
 */
export function filesDigest(files: ReadonlyMap<string, Buffer>): string {
  const lines = [...files.keys()]
    .sort()
    .map((p) => `${createHash('sha256').update(files.get(p)!).digest('hex')}  ${p}\n`);
  return createHash('sha256').update(lines.join('')).digest('hex');
}

/**
 * The packed tarball with `package/package.json`'s version set to `version`, re-tarred, and its
 * content digest (`filesDigest`).
 */
export async function repack(
  ctx: Shell & Pick<Ctx, 'tmpDir'>,
  tarball: string,
  version: string,
): Promise<{ tarball: string; files: string }> {
  const dir = await unpack(ctx, tarball, join(ctx.tmpDir, `repack-${version}`));
  const manifest = join(dir, 'package', 'package.json');
  const source = readFileSync(manifest, 'utf8');
  const field = /("version"\s*:\s*)"[^"]*"/;
  if (!field.test(source))
    throw new Error('the packed package.json has no version to set');
  writeFileSync(manifest, source.replace(field, `$1"${version}"`));
  const out = join(ctx.tmpDir, `package-${version}.tgz`);
  await ctx.sh(`tar -czf ${out} -C ${dir} package`);
  return { tarball: out, files: filesDigest(packedFiles(dir)) };
}

/** `package.json` without its version, so two packs of one content compare equal across versions. */
const withoutVersion = (bytes: Buffer) => {
  const { version: _, ...rest } = JSON.parse(bytes.toString('utf8')) as Record<
    string,
    unknown
  >;
  return Buffer.from(JSON.stringify(rest));
};

/** Downloads npm's tarball of `name@version` and unpacks it; the directory holds `package/…`. */
export async function npmTarball(
  ctx: Pick<Ctx, 'http' | 'sh' | 'tmpDir'>,
  name: string,
  version: string,
): Promise<string> {
  const res = await ctx.http.fetch(
    `${NPM_REGISTRY}/${packagePath(name)}/${encodeURIComponent(version)}`,
  );
  const meta = (res.ok ? await res.json() : {}) as { dist?: { tarball?: string } };
  if (!meta.dist?.tarball) throw new Error(`npm has no tarball for ${name}@${version}`);
  const file = join(ctx.tmpDir, `npm-${version}.tgz`);
  const download = await ctx.http.fetch(meta.dist.tarball);
  if (!download.ok)
    throw new Error(`download of ${name}@${version} failed: HTTP ${download.status}`);
  await Bun.write(file, download);
  return unpack(ctx, file, join(ctx.tmpDir, `npm-${version}`));
}

/** The files that differ between a packed tarball and the one npm has for `name@version`. */
export async function differsFromNpm(
  ctx: Pick<Ctx, 'http' | 'sh' | 'tmpDir'>,
  name: string,
  version: string,
  tarball: string,
  o: { ignoreVersion?: boolean } = {},
): Promise<string[]> {
  const theirs = await npmTarball(ctx, name, version);
  const ours = await unpack(ctx, tarball, join(ctx.tmpDir, `ours-${version}`));
  return differences(packedFiles(ours), packedFiles(theirs), o);
}

export function differences(
  a: ReadonlyMap<string, Buffer>,
  b: ReadonlyMap<string, Buffer>,
  o: { ignoreVersion?: boolean } = {},
): string[] {
  const read = (m: ReadonlyMap<string, Buffer>, f: string) => {
    const bytes = m.get(f);
    return bytes && o.ignoreVersion && f === 'package/package.json'
      ? withoutVersion(bytes)
      : bytes;
  };
  return [...new Set([...a.keys(), ...b.keys()])]
    .filter((f) => {
      const x = read(a, f);
      const y = read(b, f);
      return !x || !y || !x.equals(y);
    })
    .sort();
}
