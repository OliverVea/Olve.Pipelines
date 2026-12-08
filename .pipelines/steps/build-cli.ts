import { cpSync, mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { type Ctx, type Infer, implement, step, Source } from '@olivervea/pipelines';
import * as M from '../models';

/** The released file name of each platform's pl. */
export const CLI_FILES = {
  'linux-x64': 'pl-linux-x64',
  'windows-x64': 'pl-win-x64.exe',
} as const;

/** The released file name of each platform's olve, the shared sign-in (src/olve/). */
export const OLVE_FILES = {
  'linux-x64': 'olve-linux-x64',
  'windows-x64': 'olve-win-x64.exe',
} as const;

/** src/cli/ and src/olve/ with their dependencies installed, and the options for running commands in each. */
async function cliTree(
  ctx: Ctx,
  source: Infer<typeof Source>,
  spec: Infer<typeof M.SpecBuild>,
) {
  const tree = await ctx.files.fetch(source.tree);
  cpSync(await ctx.files.fetch(spec.artifacts), join(tree, 'artifacts'), {
    recursive: true,
  });
  const dir = join(tree, 'src/cli');
  // Its own HOME, for bun's cache.
  const home = join(ctx.tmpDir, 'home');
  mkdirSync(home, { recursive: true });
  const opts = { cwd: dir, env: { HOME: home } };
  const olve = { cwd: join(tree, 'src/olve'), env: { HOME: home } };
  await ctx.exec(['bun', 'install', '--frozen-lockfile'], opts);
  await ctx.exec(['bun', 'install', '--frozen-lockfile'], olve);
  return { opts, olve };
}

export const checkCli = implement(
  step({
    name: 'check-cli',
    description: 'Checks src/cli/ and src/olve/: prettier, tsc and bun test.',
    image: 'oven/bun:1.4.3-slim',
    input: { source: Source, spec: M.SpecBuild },
    timeoutSeconds: 900,
  }),
  async ({ source, spec }, ctx) => {
    const { opts, olve } = await cliTree(ctx, source, spec);
    for (const dir of [opts, olve]) {
      await ctx.exec(['bun', 'run', 'format:check'], dir);
      await ctx.exec(['bun', 'run', 'typecheck'], dir);
      await ctx.exec(['bun', 'test'], dir);
    }
  },
);

export const buildCli = implement(
  step({
    name: 'build-cli',
    description: 'Compiles pl and olve for one platform.',
    image: 'oven/bun:1.4.3-slim',
    input: { source: Source, spec: M.SpecBuild },
    output: M.CliBinary,
    timeoutSeconds: 900,
    matrix: { axes: { os: ['linux', 'windows'], arch: ['x64'] } },
  }),
  async ({ source, spec }, ctx) => {
    const { opts, olve } = await cliTree(ctx, source, spec);
    const { os, arch } = ctx.cell;
    const version = ctx.run.version;
    const compile = async (
      dir: typeof opts,
      name: string,
      versionVar: string,
    ): Promise<string> => {
      const path = join(ctx.tmpDir, 'cli', name);
      await ctx.exec(
        [
          'bun',
          'build',
          'src/main.ts',
          '--compile',
          '--minify',
          `--target=bun-${os}-${arch}`,
          '--define',
          `process.env.${versionVar}=${JSON.stringify(version)}`,
          '--outfile',
          path,
        ],
        dir,
      );
      if (os === 'linux') await ctx.exec([path, '--version']);
      return path;
    };
    const name = CLI_FILES[`${os}-${arch}`];
    const olveName = OLVE_FILES[`${os}-${arch}`];
    const path = await compile(opts, name, 'PL_VERSION');
    const olvePath = await compile(olve, olveName, 'OLVE_VERSION');
    ctx.log('built pl and olve', { version, name, olve: olveName });
    return {
      version,
      binary: await ctx.output.file(path, { name }),
      olve: await ctx.output.file(olvePath, { name: olveName }),
    };
  },
);
