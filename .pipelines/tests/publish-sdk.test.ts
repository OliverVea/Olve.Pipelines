import { afterAll, afterEach, beforeEach, describe, expect, test } from 'bun:test';
import { mkdtempSync, rmSync } from 'node:fs';
import { join } from 'node:path';
import { testFileRef, testHandler } from '@olivervea/pipelines/testing';
import { repack } from '../npm';
import { publishSdk } from '../steps/publish-sdk';
import {
  fakeClock,
  githubFake,
  http,
  registryFake,
  RUN_URL,
  sh,
  tgz,
  workDir,
  type GitHubFake,
} from './fakes';

const work = workDir();
afterAll(() => rmSync(work, { recursive: true, force: true }));
let restore: () => void;
beforeEach(() => {
  restore = fakeClock();
  process.env.NPM_DISPATCH_TOKEN = 'token';
});
afterEach(() => restore());

const SHA = 'c'.repeat(40);
const pkg = {
  name: '@olivervea/pipelines',
  version: '2.0.0-beta.9',
  tarball: testFileRef({ step: 'build-sdk', path: 'package.tgz' }),
};
const source = {
  repo: 'o/r',
  sha: SHA,
  tree: testFileRef({ step: 'source', path: 'tree' }),
};
const config = (enabled = true) => ({
  publish: {
    server: { repository: 'r/s' },
    harness: { repository: 'r/h' },
    npm: { enabled },
  },
  source: { apiUrl: 'https://api.github.test' },
});

/** npm holds `published`, our pack is `ours`, and GitHub runs the workflow as `gh` says. */
function fakes(published: Record<string, string>, ours: string, gh: GitHubFake = {}) {
  const github = githubFake(gh);
  const ctx = {
    files: { fetch: async () => ours },
    http: http(github.handle, registryFake(published, { next: '2.0.0-beta.9' })),
    sh: Object.assign(async (cmd: string | { script: string }) => sh(String(cmd)), {
      text: async () => '',
    }),
  };
  return { ctx, github };
}
const inputsOf = (github: ReturnType<typeof githubFake>) =>
  github.dispatches().map((c) => (c.body as { inputs: Record<string, string> }).inputs);

/** The files digest the workflow checks, of `tarball` as `version`. */
const digestOf = async (tarball: string, version: string) =>
  (
    await repack(
      { sh: async (c: string) => sh(c), tmpDir: mkdtempSync(join(work, 'd-')) } as never,
      tarball,
      version,
    )
  ).files;

describe('publish-sdk', () => {
  test('changed content is published through the workflow as the next free version, with its digest', async () => {
    const ours = tgz(work, '2.0.0-beta.9', 'c');
    const f = fakes(
      {
        '2.0.0-beta.9': tgz(work, '2.0.0-beta.9', 'a'),
        '2.0.0-beta.11': tgz(work, '2.0.0-beta.11', 'b'),
      },
      ours,
      { outcome: 'published' },
    );
    const r = await testHandler(
      publishSdk,
      { pkg, source },
      { ctx: f.ctx, config: config() },
    );
    expect(r).toMatchObject({
      status: 'succeeded',
      output: { name: '@olivervea/pipelines', version: '2.0.0-beta.12' },
      links: [{ url: RUN_URL, label: 'npm publish 2.0.0-beta.12 next' }],
    });
    expect(inputsOf(f.github)).toEqual([
      expect.objectContaining({
        action: 'publish',
        sha: SHA,
        version: '2.0.0-beta.12',
        tag: 'next',
        files: await digestOf(ours, '2.0.0-beta.12'),
      }),
    ]);
  });

  test('the same content as the newest on npm publishes nothing and outputs that version', async () => {
    const f = fakes(
      {
        '2.0.0-beta.9': tgz(work, '2.0.0-beta.9', 'a'),
        '2.0.0-beta.11': tgz(work, '2.0.0-beta.11', 'b'),
      },
      tgz(work, '2.0.0-beta.9', 'b'),
    );
    const r = await testHandler(
      publishSdk,
      { pkg, source },
      { ctx: f.ctx, config: config() },
    );
    expect(r).toMatchObject({
      status: 'succeeded',
      output: { version: '2.0.0-beta.11' },
    });
    expect(f.github.calls).toEqual([]);
  });

  test('a bump above everything on npm is published as it is', async () => {
    const f = fakes(
      { '2.0.0-beta.8': tgz(work, '2.0.0-beta.8', 'a') },
      tgz(work, '2.0.0-beta.9', 'c'),
      {
        outcome: 'published',
      },
    );
    const r = await testHandler(
      publishSdk,
      { pkg, source },
      { ctx: f.ctx, config: config() },
    );
    expect(r).toMatchObject({ status: 'succeeded', output: { version: '2.0.0-beta.9' } });
    expect(inputsOf(f.github)[0]).toMatchObject({ version: '2.0.0-beta.9' });
  });

  test('npm publishing turned off is a skip, without asking npm', async () => {
    const r = await testHandler(
      publishSdk,
      { pkg, source },
      { ctx: { http: undefined }, config: config(false) },
    );
    expect(r).toMatchObject({
      status: 'skipped',
      reason:
        'npm publishing is turned off (publish.npm.enabled): @olivervea/pipelines@2.0.0-beta.9 not published',
    });
  });

  const answers: [string, GitHubFake, object][] = [
    [
      'a newer SDK on main is a skip: the newer run publishes',
      { outcome: 'newer SDK on main' },
      {
        status: 'skipped',
        reason: `src/sdk changed on main since cccccccccccc: @olivervea/pipelines@2.0.0-beta.9 not published, the newer run publishes it`,
      },
    ],
    [
      'the version on npm already with this content (another run won the race) is the output',
      { outcome: 'already on npm' },
      { status: 'succeeded', output: { version: '2.0.0-beta.9' } },
    ],
    [
      'a failed workflow fails the step',
      { conclusion: 'failure' },
      {
        status: 'failed',
        error: {
          kind: 'handler',
          message: `step 'publish-sdk' failed: the npm workflow (npm publish 2.0.0-beta.9 next) ended failure: ${RUN_URL}`,
        },
      },
    ],
  ];
  test.each(answers)('%s', async (_, gh, expected) => {
    const f = fakes({}, tgz(work, '2.0.0-beta.9', 'c'), gh);
    const r = await testHandler(
      publishSdk,
      { pkg, source },
      { ctx: f.ctx, config: config() },
    );
    expect(r).toMatchObject(expected);
  });

  test('no dispatch token fails the step before GitHub', async () => {
    delete process.env.NPM_DISPATCH_TOKEN;
    const f = fakes({}, tgz(work, '2.0.0-beta.9', 'c'));
    const r = await testHandler(
      publishSdk,
      { pkg, source },
      { ctx: f.ctx, config: config() },
    );
    expect(r).toMatchObject({
      status: 'failed',
      error: {
        message:
          "step 'publish-sdk' failed: @olivervea/pipelines@2.0.0-beta.9 is not on npm, but NPM_DISPATCH_TOKEN is not set",
      },
    });
    expect(f.github.calls).toEqual([]);
  });

  test('a run that times out but still publishes converges: the rerun outputs that version, dispatching nothing', async () => {
    const ours = tgz(work, '2.0.0-beta.9', 'c');
    const before = { '2.0.0-beta.9': tgz(work, '2.0.0-beta.9', 'a') };
    const slow = fakes(before, ours, { pollsUntilDone: Infinity });
    const timedOut = await testHandler(
      publishSdk,
      { pkg, source },
      { ctx: slow.ctx, config: config() },
    );
    expect(timedOut).toMatchObject({
      status: 'failed',
      error: {
        message: `step 'publish-sdk' failed: the npm workflow (npm publish 2.0.0-beta.10 next) didn't finish in time and was cancelled: ${RUN_URL}`,
      },
    });
    expect(slow.github.calls.at(-1)?.url).toEndWith('/runs/7/cancel');

    // The cancel lost the race: npm now has beta.10 with this content.
    const rerun = fakes(
      { ...before, '2.0.0-beta.10': tgz(work, '2.0.0-beta.10', 'c') },
      ours,
    );
    const r = await testHandler(
      publishSdk,
      { pkg, source },
      { ctx: rerun.ctx, config: config() },
    );
    expect(r).toMatchObject({
      status: 'succeeded',
      output: { version: '2.0.0-beta.10' },
    });
    expect(rerun.github.calls).toEqual([]);
  });

  describe('rollback', () => {
    const target = { name: '@olivervea/pipelines', version: '2.0.0-beta.7' };
    const rollback = {
      target: { run: 7, version: '2026.12.16.7', output: target },
      current: {
        run: 9,
        version: '2026.12.16.9',
        output: { ...target, version: '2.0.0-beta.9' },
      },
    };

    test('moves the prerelease dist-tag back to the target through the workflow, publishing nothing', async () => {
      const f = fakes({}, '/unused', { outcome: 'tags moved' });
      const r = await testHandler(
        publishSdk,
        { pkg, source },
        { ctx: f.ctx, config: config(), rollback },
      );
      expect(r).toMatchObject({ status: 'succeeded', output: target });
      expect(inputsOf(f.github)).toEqual([
        expect.objectContaining({
          action: 'dist-tag',
          version: '2.0.0-beta.7',
          tag: 'next',
        }),
      ]);
    });

    test('GitHub down leaves the tag, warns on the attempt and the rollback goes on', async () => {
      const f = fakes({}, '/unused', { dispatch: 401 });
      const r = await testHandler(
        publishSdk,
        { pkg, source },
        { ctx: f.ctx, config: config(), rollback },
      );
      expect(r).toMatchObject({
        status: 'succeeded',
        output: target,
        links: [
          { url: 'https://github.com/o/r/actions', label: 'npm dist-tag NOT moved' },
        ],
      });
      expect(r.logs.join('\n')).toContain('npm dist-tags NOT moved');
    });
  });
});
