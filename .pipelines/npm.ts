// npm registry calls for release steps (no npm CLI needed in the image).
import type { Ctx } from '@olivervea/pipelines';

export const NPM_REGISTRY = 'https://registry.npmjs.org';

const packagePath = (name: string) => name.replace('/', '%2f');

/** The versions of `name` on the registry; none when the package isn't there. */
export async function npmVersions(
  ctx: Pick<Ctx, 'http'>,
  name: string,
  registry = NPM_REGISTRY,
): Promise<string[]> {
  const res = await ctx.http.fetch(`${registry}/${packagePath(name)}`, {
    headers: { 'cache-control': 'no-cache' },
  });
  if (res.status === 404) {
    await res.body?.cancel().catch(() => {});
    return [];
  }
  if (!res.ok)
    throw new Error(`npm registry lookup of ${name} failed: HTTP ${res.status}`);
  return Object.keys(
    ((await res.json()) as { versions?: Record<string, unknown> }).versions ?? {},
  );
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

/** `npm dist-tag add <name>@<version> <tag>`: points the tag at an already published version. */
export async function npmDistTag(
  ctx: Pick<Ctx, 'http' | 'log'>,
  o: { name: string; version: string; tag: string; token: string; registry?: string },
): Promise<void> {
  const url = `${o.registry ?? NPM_REGISTRY}/-/package/${packagePath(o.name)}/dist-tags/${encodeURIComponent(o.tag)}`;
  const res = await ctx.http.fetch(url, {
    method: 'PUT',
    headers: { authorization: `Bearer ${o.token}`, 'content-type': 'application/json' },
    body: JSON.stringify(o.version),
  });
  await res.body?.cancel().catch(() => {});
  if (!res.ok)
    throw new Error(
      `npm dist-tag ${o.name}@${o.version} ${o.tag} failed: HTTP ${res.status}`,
    );
  ctx.log('npm dist-tag', { package: `${o.name}@${o.version}`, tag: o.tag });
}
