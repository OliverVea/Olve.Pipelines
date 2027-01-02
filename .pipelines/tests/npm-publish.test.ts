// The npm-publish workflow's checks: what a stolen dispatch token can and can't make it do.
import { afterAll, describe, expect, test } from 'bun:test';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import type { Ctx } from '@olivervea/pipelines';
import { checkCommit, decide, parseInputs, type Git, type Inputs } from '../npm-publish';
import { repack } from '../npm';
import { http, registryFake, sh, tgz, workDir } from './fakes';

const SHA = 'a'.repeat(40);
const FILES = 'f'.repeat(64);
const env = (inputs: Record<string, string>, ref = 'refs/heads/main') => ({
  GITHUB_REF: ref,
  ...Object.fromEntries(
    Object.entries(inputs).map(([k, v]) => [`INPUT_${k.toUpperCase()}`, v]),
  ),
});
const publish = {
  action: 'publish',
  version: '2.0.0-beta.12',
  tag: 'next',
  sha: SHA,
  files: FILES,
  request: 'olve-1-1-abc',
};

describe('parseInputs', () => {
  test('a publish', () => {
    expect(parseInputs(env(publish))).toEqual({
      action: 'publish',
      version: '2.0.0-beta.12',
      tags: ['next'],
      sha: SHA,
      files: FILES,
      request: 'olve-1-1-abc',
    });
  });
  test('a dist-tag by hand, several tags and no sha', () => {
    expect(
      parseInputs(
        env({
          action: 'dist-tag',
          version: '2.0.0-beta.7',
          tag: 'beta,latest',
          request: 'manual-2027-01-05',
        }),
      ),
    ).toMatchObject({ action: 'dist-tag', tags: ['beta', 'latest'] });
  });

  const refused: [string, Record<string, string>, string][] = [
    [
      'an unknown action',
      { ...publish, action: 'unpublish' },
      "action must be publish, dist-tag or verify, not 'unpublish'",
    ],
    [
      'a tag outside the configured ones',
      { ...publish, tag: 'foo' },
      "tag 'foo' is not one of next, beta, latest",
    ],
    [
      'a publish under two tags',
      { ...publish, tag: 'next,beta' },
      'a publish takes exactly one tag',
    ],
    [
      'a version that is not one',
      { ...publish, version: '1.0; rm -rf /' },
      "version '1.0; rm -rf /' is not a version",
    ],
    ['a short sha', { ...publish, sha: 'abc' }, "sha 'abc' is not a full commit sha"],
    ['a publish without a sha', { ...publish, sha: '' }, 'a publish takes a sha'],
    ['a publish without files', { ...publish, files: '' }, 'a publish takes files'],
    [
      'a request with a space',
      { ...publish, request: 'a b' },
      "request 'a b' must be 1 to 100 of A-Z a-z 0-9 . _ -",
    ],
  ];
  test.each(refused)('refuses %s', (_, inputs, message) => {
    expect(() => parseInputs(env(inputs))).toThrow(message);
  });
  test('refuses a run on another branch', () => {
    expect(() => parseInputs(env(publish, 'refs/heads/x'))).toThrow(
      'the workflow runs only on main, not refs/heads/x',
    );
  });
  test('refuses a re-run, which replays an old commit and inputs', () => {
    expect(() => parseInputs({ ...env(publish), GITHUB_RUN_ATTEMPT: '2' })).toThrow(
      'a re-run (attempt 2) is refused: dispatch the workflow again',
    );
    expect(parseInputs({ ...env(publish), GITHUB_RUN_ATTEMPT: '1' }).action).toBe(
      'publish',
    );
  });
});

describe('checkCommit', () => {
  const HEAD = 'b'.repeat(40);
  const TIP = 'c'.repeat(40);
  /**
   * A repo where `ancestors` lists "x<y" pairs (x is an ancestor of y, and of itself), main is now
   * at `tip`, and src/sdk differs between the commit pairs in `sdkChanged` ("x>y").
   */
  function repo(o: { ancestors: string[]; tip?: string; sdkChanged?: string[] }) {
    const calls: string[] = [];
    const git: Git = async (args) => {
      calls.push(args.join(' '));
      const [cmd, ...rest] = args;
      if (cmd === 'cat-file') return { code: rest[1]!.startsWith('0') ? 1 : 0, out: '' };
      if (cmd === 'fetch') return { code: 0, out: '' };
      if (cmd === 'rev-parse') return { code: 0, out: o.tip ?? HEAD };
      if (cmd === 'merge-base') {
        const [, x, y] = rest;
        return { code: x === y || o.ancestors.includes(`${x}<${y}`) ? 0 : 1, out: '' };
      }
      if (cmd === 'diff') {
        const [, x, y] = rest;
        return { code: o.sdkChanged?.includes(`${x}>${y}`) ? 1 : 0, out: '' };
      }
      throw new Error(`unexpected git ${args.join(' ')}`);
    };
    return { git, calls };
  }
  const inputs = (o: Partial<Inputs> = {}) =>
    ({ ...parseInputs(env(publish)), ...o }) as Inputs;

  test('the commit on main, unchanged since: publish, after fetching main', async () => {
    const r = repo({ ancestors: [`${SHA}<${HEAD}`] });
    await expect(checkCommit(r.git, inputs(), HEAD)).resolves.toEqual({ newer: false });
    expect(r.calls).toContain('fetch --quiet origin main');
  });

  test.each([
    [
      'src/sdk changed between the commit and the run',
      { sdkChanged: [`${SHA}>${HEAD}`] },
    ],
    [
      'main moved on with another src/sdk since the run was created (a queued or re-run run)',
      {
        tip: TIP,
        ancestors: [`${SHA}<${HEAD}`, `${HEAD}<${TIP}`],
        sdkChanged: [`${HEAD}>${TIP}`],
      },
    ],
  ])('newer when %s', async (_, o) => {
    const r = repo({ ancestors: [`${SHA}<${HEAD}`], ...o });
    await expect(checkCommit(r.git, inputs(), HEAD)).resolves.toEqual({ newer: true });
  });

  test('main moved on without touching src/sdk: still publishes', async () => {
    const r = repo({ tip: TIP, ancestors: [`${SHA}<${HEAD}`, `${HEAD}<${TIP}`] });
    await expect(checkCommit(r.git, inputs(), HEAD)).resolves.toEqual({ newer: false });
  });

  test.each([
    ['a commit not on main', { ancestors: [] }, `${SHA} is not on main`],
    [
      'a run whose commit main no longer contains (force-pushed)',
      { tip: TIP, ancestors: [`${SHA}<${HEAD}`] },
      `main (${TIP}) no longer contains ${HEAD}`,
    ],
  ])('refuses %s', async (_, o, message) => {
    await expect(checkCommit(repo(o).git, inputs(), HEAD)).rejects.toThrow(message);
  });

  test('a dist-tag has no commit to check', async () => {
    const r = repo({ ancestors: [] });
    const tag = parseInputs(
      env({ action: 'dist-tag', version: '2.0.0-beta.7', tag: 'beta', request: 'r' }),
    );
    await expect(checkCommit(r.git, tag, HEAD)).resolves.toEqual({ newer: false });
    expect(r.calls).toEqual([]);
  });
});

describe('decide', () => {
  const work = workDir();
  afterAll(() => rmSync(work, { recursive: true, force: true }));

  /** src/sdk with `repoVersion`, packing to `ours`; npm holds `published`. */
  function setup(repoVersion: string, ours: string, published: Record<string, string>) {
    const sdk = mkdtempSync(join(work, 'sdk-'));
    writeFileSync(
      join(sdk, 'package.json'),
      JSON.stringify({ name: '@olivervea/pipelines', version: repoVersion }),
    );
    const ctx = {
      http: http(registryFake(published)),
      sh: async (c: string) => sh(c),
      tmpDir: mkdtempSync(join(work, 'tmp-')),
    } as unknown as Pick<Ctx, 'http' | 'sh' | 'tmpDir'>;
    const run = (inputs: Partial<Inputs>) =>
      decide(
        ctx,
        { ...parseInputs(env(publish)), ...inputs } as Inputs,
        sdk,
        async () => ours,
      );
    return { run, ctx };
  }
  const digest = async (
    ctx: Pick<Ctx, 'sh' | 'tmpDir'>,
    tarball: string,
    version: string,
  ) => (await repack(ctx, tarball, version)).files;

  test('publishes the next version when the pack has the pipeline digest', async () => {
    const ours = tgz(work, '2.0.0-beta.9', 'c');
    const { run, ctx } = setup('2.0.0-beta.9', ours, {
      '2.0.0-beta.11': tgz(work, '2.0.0-beta.11', 'b'),
    });
    await expect(
      run({ files: await digest(ctx, ours, '2.0.0-beta.12') }),
    ).resolves.toMatchObject({
      next: 'publish',
    });
  });

  test('refuses to publish the content of the newest version on npm again', async () => {
    const ours = tgz(work, '2.0.0-beta.9', 'b');
    const { run, ctx } = setup('2.0.0-beta.9', ours, {
      '2.0.0-beta.11': tgz(work, '2.0.0-beta.11', 'b'),
    });
    await expect(
      run({ files: await digest(ctx, ours, '2.0.0-beta.12') }),
    ).rejects.toThrow(
      '@olivervea/pipelines@2.0.0-beta.12 would repeat 2.0.0-beta.11: the same content is on npm',
    );
  });

  test('refuses another version than the next', async () => {
    const ours = tgz(work, '2.0.0-beta.9', 'c');
    const { run, ctx } = setup('2.0.0-beta.9', ours, {
      '2.0.0-beta.11': tgz(work, '2.0.0-beta.11', 'b'),
    });
    await expect(
      run({ version: '9.9.9', files: await digest(ctx, ours, '9.9.9') }),
    ).rejects.toThrow(
      '@olivervea/pipelines@9.9.9 is not the next version: 2.0.0-beta.12 is (package.json 2.0.0-beta.9)',
    );
  });

  test('refuses a pack without the pipeline digest', async () => {
    const ours = tgz(work, '2.0.0-beta.9', 'c');
    const { run, ctx } = setup('2.0.0-beta.9', ours, {
      '2.0.0-beta.11': tgz(work, '2.0.0-beta.11', 'b'),
    });
    const actual = await digest(ctx, ours, '2.0.0-beta.12');
    await expect(run({})).rejects.toThrow(
      `the pack of main has files digest ${actual}, not the pipeline's ${FILES}`,
    );
  });

  test('a version on npm with the same content already is done; with other content refused', async () => {
    const ours = tgz(work, '2.0.0-beta.9', 'c');
    const same = setup('2.0.0-beta.9', ours, {
      '2.0.0-beta.12': tgz(work, '2.0.0-beta.12', 'c'),
    });
    const files = await digest(same.ctx, ours, '2.0.0-beta.12');
    await expect(same.run({ files })).resolves.toEqual({
      next: 'none',
      outcome: 'already on npm',
    });
    const other = setup('2.0.0-beta.9', ours, {
      '2.0.0-beta.12': tgz(work, '2.0.0-beta.12', 'd'),
    });
    await expect(other.run({ files })).rejects.toThrow(
      '@olivervea/pipelines@2.0.0-beta.12 is already on npm with other content',
    );
  });

  test('a dist-tag points at a version on npm of the prerelease line only', async () => {
    const { run } = setup('2.0.0-beta.9', '/unused', {
      '2.0.0-beta.7': 'x',
      '1.0.0': 'y',
    });
    const tag = (version: string) => run({ action: 'dist-tag', version, tags: ['next'] });
    await expect(tag('2.0.0-beta.7')).resolves.toEqual({
      next: 'dist-tag',
      name: '@olivervea/pipelines',
    });
    await expect(tag('2.0.0-beta.99')).rejects.toThrow(
      '@olivervea/pipelines@2.0.0-beta.99 is not on npm',
    );
    await expect(tag('1.0.0')).rejects.toThrow(
      "@olivervea/pipelines@1.0.0 is not on the SDK's prerelease line (2.0.0-beta.9)",
    );
  });

  test('verify compares the pack with npm, file by file', async () => {
    const ours = tgz(work, '2.0.0-beta.7', 'c');
    const equal = setup('2.0.0-beta.7', ours, {
      '2.0.0-beta.7': tgz(work, '2.0.0-beta.7', 'c'),
    });
    await expect(
      equal.run({ action: 'verify', version: '2.0.0-beta.7', files: undefined }),
    ).resolves.toEqual({
      next: 'none',
      outcome: 'verified',
    });
    const differ = setup('2.0.0-beta.7', ours, {
      '2.0.0-beta.7': tgz(work, '2.0.0-beta.7', 'd'),
    });
    await expect(
      differ.run({ action: 'verify', version: '2.0.0-beta.7', files: undefined }),
    ).rejects.toThrow(
      "the pack differs from npm's @olivervea/pipelines@2.0.0-beta.7: package/index.ts",
    );
  });
});
