import { implement, step, Source } from '@olivervea/pipelines';
import { NPM_DISPATCH_TOKEN, PUBLISH, REGISTRY_SECRETS, SOURCE } from '../config';
import * as M from '../models';
import { differsFromNpm, npmVersions, prereleaseLine, repack } from '../npm';
import { clock, moveDistTagsBestEffort, runNpmWorkflow } from '../npm-workflow';

const TIMEOUT_SECONDS = 1200;

/**
 * The SDK's version is worked out here, so a change to src/sdk needs no bump by hand:
 * - `src/sdk/package.json` above everything on npm (a bump by hand): published as it is.
 * - Otherwise the packed SDK is compared with the highest version of its line on npm (`2.0.0-beta.N`),
 *   ignoring the version field. The same content publishes nothing and outputs that version; other
 *   content is repacked and published as the next free N.
 * Publishing goes through the npm-publish workflow (npm trusts only it), which packs the commit itself
 * and publishes only a pack with this step's content digest.
 */
export const publishSdk = implement(
  step({
    name: 'publish-sdk',
    description:
      'Publishes the packed SDK to npm under the prerelease dist-tag, when npm publishing is on: as the next free 2.0.0-beta.N when its content differs from the newest one on npm, nothing when it is the same.',
    image: 'oven/bun:1.5.0-slim',
    input: { pkg: M.SdkPackage, source: Source },
    output: M.SdkRelease,
    config: [PUBLISH, SOURCE],
    secrets: [NPM_DISPATCH_TOKEN, ...REGISTRY_SECRETS],
    timeoutSeconds: TIMEOUT_SECONDS,
  }),
  async ({ pkg, source }, ctx) => {
    const deadline = clock.now() + (TIMEOUT_SECONDS - 60) * 1000;
    const npm = ctx.config.publish.npm;
    if (!npm.enabled)
      return ctx.skip(
        `npm publishing is turned off (publish.npm.enabled): ${pkg.name}@${pkg.version} not published`,
      );

    const packed = await ctx.files.fetch(pkg.tarball);
    const published = await npmVersions(ctx, pkg.name);
    const line = prereleaseLine(pkg.version, published);
    let version = pkg.version;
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
    }

    const id = `${pkg.name}@${version}`;
    const token = process.env.NPM_DISPATCH_TOKEN?.trim();
    if (!token) throw new Error(`${id} is not on npm, but NPM_DISPATCH_TOKEN is not set`);
    const { files } = await repack(ctx, packed, version);
    const { outcome } = await runNpmWorkflow(
      ctx,
      { apiUrl: ctx.config.source.apiUrl, repo: source.repo, token, deadline },
      { action: 'publish', sha: source.sha, version, tag: npm.prereleaseTag, files },
    );
    if (outcome === 'newer SDK on main')
      return ctx.skip(
        `src/sdk changed on main since ${source.sha.slice(0, 12)}: ${id} not published, the newer run publishes it`,
      );
    if (outcome !== 'published' && outcome !== 'already on npm')
      throw new Error(`the npm workflow answered '${outcome}' to a publish of ${id}`);
    ctx.log(
      outcome === 'published' ? 'published the SDK' : 'already on npm with this content',
      {
        package: id,
        tag: npm.prereleaseTag,
      },
    );
    return { name: pkg.name, version };
  },
  {
    // A rerun would publish the old content as a new version: move the prerelease dist-tag back to the target's instead.
    // Best-effort: a rollback never waits on GitHub.
    rollback: async ({ source }, { target }, ctx) => {
      const npm = ctx.config.publish.npm;
      if (!npm.enabled)
        return ctx.skip(
          'npm publishing is turned off (publish.npm.enabled): no dist-tag moved',
        );
      if (!target.output)
        return ctx.skip(`build #${target.run} published no SDK: no dist-tag moved`);
      await moveDistTagsBestEffort(ctx, {
        apiUrl: ctx.config.source.apiUrl,
        repo: source.repo,
        token: process.env.NPM_DISPATCH_TOKEN?.trim(),
        name: target.output.name,
        version: target.output.version,
        tags: [npm.prereleaseTag],
      });
    },
  },
);

const list = (files: string[]) =>
  `${files.slice(0, 5).join(', ')}${files.length > 5 ? ', …' : ''}`;
