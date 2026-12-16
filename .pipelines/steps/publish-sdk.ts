import { existsSync, mkdirSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join, relative } from 'node:path';
import { implement, type Ctx, step } from '@olivervea/pipelines';
import { NPM_TOKEN, PUBLISH, REGISTRY_SECRETS } from '../config';
import * as M from '../models';
import { npmDistTag, npmVersions, prereleaseLine } from '../npm';

/**
 * The SDK's version is worked out here, so a change to src/sdk needs no bump by hand:
 * - `src/sdk/package.json` above everything on npm (a bump by hand): published as it is.
 * - Otherwise the packed SDK is compared with the highest version of its line on npm (`2.0.0-beta.N`),
 *   ignoring the version field. The same content publishes nothing and outputs that version; other
 *   content is repacked and published as the next free N.
 */
export const publishSdk = implement(
  step({
    name: 'publish-sdk',
    description:
      'Publishes the packed SDK to npm under the prerelease dist-tag, when npm publishing is on: as the next free 2.0.0-beta.N when its content differs from the newest one on npm, nothing when it is the same.',
    image: 'oven/bun:1.4.5-slim',
    input: { pkg: M.SdkPackage },
    output: M.SdkRelease,
    config: [PUBLISH],
    secrets: [NPM_TOKEN, ...REGISTRY_SECRETS],
    timeoutSeconds: 600,
  }),
  async ({ pkg }, ctx) => {
    const npm = ctx.config.publish.npm;
    if (!npm.enabled)
      return ctx.skip(
        `npm publishing is turned off (publish.npm.enabled): ${pkg.name}@${pkg.version} not published`,
      );

    const packed = await ctx.files.fetch(pkg.tarball);
    const published = await npmVersions(ctx, pkg.name);
    const line = prereleaseLine(pkg.version, published);
    let version = pkg.version;
    let tarball = packed;
    if (line === null) {
      // Not a numbered prerelease: the version is the repo's, and npm must not hold other content under it.
      if (published.includes(pkg.version)) {
        const differences = await differsFromNpm(ctx, pkg.name, pkg.version, packed);
        if (differences.length > 0)
          throw new Error(
            `${pkg.name}@${pkg.version} is already on npm with different content (${list(differences)}): bump the SDK version`,
          );
        ctx.log('already on npm with the same content', {
          package: `${pkg.name}@${pkg.version}`,
        });
        return { name: pkg.name, version: pkg.version };
      }
    } else if (line.highest !== null && line.ours <= line.highest) {
      const newest = `${line.prefix}${line.highest}`;
      const differences = await differsFromNpm(ctx, pkg.name, newest, packed, {
        ignoreVersion: true,
      });
      if (differences.length === 0) {
        ctx.log('the newest SDK on npm has the same content: nothing to publish', {
          package: `${pkg.name}@${newest}`,
          repoVersion: pkg.version,
        });
        return { name: pkg.name, version: newest };
      }
      version = `${line.prefix}${line.highest + 1}`;
      ctx.log('the SDK changed since the newest on npm: publishing the next version', {
        newest,
        version,
        repoVersion: pkg.version,
        changed: list(differences),
      });
      tarball = await repack(ctx, packed, version);
    }

    const id = `${pkg.name}@${version}`;
    const token = process.env.NPM_TOKEN?.trim();
    if (!token) throw new Error(`${id} is not on npm, but NPM_TOKEN is not set`);

    const home = join(ctx.tmpDir, 'home');
    mkdirSync(home, { recursive: true });
    // The token goes in the env, never argv (ctx.exec errors quote argv). The output goes to a file so a
    // failure can be told apart; it is replayed into the log either way.
    const out = join(ctx.tmpDir, 'publish.log');
    // bun publish wants a package.json in its cwd even for a tarball; it uploads the tarball unchanged.
    const cwd = join(ctx.tmpDir, 'publish');
    mkdirSync(cwd, { recursive: true });
    writeFileSync(join(cwd, 'package.json'), '{}');
    try {
      await ctx.sh(
        `bun publish ${tarball} --tag ${npm.prereleaseTag} --access public > ${out} 2>&1`,
        { cwd, env: { HOME: home, NPM_CONFIG_TOKEN: token } },
      );
    } catch (e) {
      const output = existsSync(out) ? readFileSync(out, 'utf8') : '';
      process.stderr.write(output);
      // Another run published this version after our lookup: npm's view of new versions lags a minute or more.
      // A later run compares against it and publishes this run's content if it still differs.
      if (output.includes('cannot publish over the previously published versions'))
        return ctx.skip(`${id} was published by another run`);
      throw e;
    }
    process.stderr.write(readFileSync(out, 'utf8'));
    ctx.log('published the SDK', { package: id, tag: npm.prereleaseTag });
    return { name: pkg.name, version };
  },
  {
    // A rerun would publish the old content as a new version: move the prerelease dist-tag back to the target's instead.
    rollback: async (_input, { target }, ctx) => {
      const npm = ctx.config.publish.npm;
      if (!npm.enabled)
        return ctx.skip(
          'npm publishing is turned off (publish.npm.enabled): no dist-tag moved',
        );
      if (!target.output)
        return ctx.skip(`build #${target.run} published no SDK: no dist-tag moved`);
      const token = process.env.NPM_TOKEN?.trim();
      if (!token) throw new Error('NPM_TOKEN is not set');
      await npmDistTag(ctx, {
        name: target.output.name,
        version: target.output.version,
        tag: npm.prereleaseTag,
        token,
      });
    },
  },
);

const list = (files: string[]) =>
  `${files.slice(0, 5).join(', ')}${files.length > 5 ? ', …' : ''}`;

const unpack = async (ctx: Pick<Ctx, 'sh'>, from: string, dir: string) => {
  mkdirSync(dir, { recursive: true });
  await ctx.sh(`tar -xzf ${from} -C ${dir}`);
  return dir;
};

/** The packed tarball with `package/package.json`'s version set to `version`. */
async function repack(
  ctx: Pick<Ctx, 'sh' | 'tmpDir'>,
  tarball: string,
  version: string,
): Promise<string> {
  const dir = await unpack(ctx, tarball, join(ctx.tmpDir, 'repack'));
  const manifest = join(dir, 'package', 'package.json');
  const source = readFileSync(manifest, 'utf8');
  const updated = source.replace(/("version"\s*:\s*)"[^"]*"/, `$1"${version}"`);
  if (updated === source)
    throw new Error('the packed package.json has no version to set');
  writeFileSync(manifest, updated);
  const out = join(ctx.tmpDir, `package-${version}.tgz`);
  await ctx.sh(`tar -czf ${out} -C ${dir} package`);
  return out;
}

/** `package.json` without its version, so two packs of one content compare equal across versions. */
const withoutVersion = (bytes: Buffer) => {
  const { version: _, ...rest } = JSON.parse(bytes.toString('utf8')) as Record<
    string,
    unknown
  >;
  return Buffer.from(JSON.stringify(rest));
};

/** The files that differ between a packed tarball and the one npm has for `name@version`. */
async function differsFromNpm(
  ctx: Pick<Ctx, 'http' | 'sh' | 'tmpDir'>,
  name: string,
  version: string,
  tarball: string,
  o: { ignoreVersion?: boolean } = {},
): Promise<string[]> {
  const meta = (await (
    await ctx.http.fetch(
      `https://registry.npmjs.org/${name.replace('/', '%2F')}/${encodeURIComponent(version)}`,
    )
  ).json()) as { dist?: { tarball?: string } };
  if (!meta.dist?.tarball) throw new Error(`npm has no tarball for ${name}@${version}`);
  const published = join(ctx.tmpDir, 'published.tgz');
  await Bun.write(published, await ctx.http.fetch(meta.dist.tarball));
  const ours = await unpack(ctx, tarball, join(ctx.tmpDir, 'ours'));
  const theirs = await unpack(ctx, published, join(ctx.tmpDir, 'theirs'));
  const files = (root: string) =>
    new Map(
      (
        readdirSync(root, {
          recursive: true,
          withFileTypes: true,
        }) as import('node:fs').Dirent[]
      )
        .filter((e) => e.isFile())
        .map((e) => {
          const path = relative(root, join(e.parentPath, e.name)).replaceAll('\\', '/');
          const bytes = readFileSync(join(e.parentPath, e.name));
          return [
            path,
            o.ignoreVersion && path === 'package/package.json'
              ? withoutVersion(bytes)
              : bytes,
          ] as const;
        }),
    );
  const a = files(ours);
  const b = files(theirs);
  return [...new Set([...a.keys(), ...b.keys()])]
    .filter((f) => !a.get(f) || !b.get(f) || !a.get(f)!.equals(b.get(f)!))
    .sort();
}
