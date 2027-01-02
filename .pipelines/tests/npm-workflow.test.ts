import { afterEach, beforeEach, describe, expect, test } from 'bun:test';
import type { Ctx } from '@olivervea/pipelines';
import {
  moveDistTags,
  moveDistTagsBestEffort,
  runNpmWorkflow,
  type NpmWorkflowInputs,
} from '../npm-workflow';
import {
  fakeClock,
  githubFake,
  http,
  registryFake,
  RUN_URL,
  type GitHubFake,
} from './fakes';

const START = 1_000_000;
let restore: () => void;
beforeEach(() => (restore = fakeClock(START)));
afterEach(() => restore());

function ctxWith(
  gh: ReturnType<typeof githubFake>,
  distTags: Record<string, string> = {},
) {
  const links: { url: string; label?: string }[] = [];
  const logs: string[] = [];
  const ctx = {
    http: http(gh.handle, registryFake({ '2.0.0-beta.7': 'x' }, distTags)),
    log: (m: string) => logs.push(m),
    link: (url: string, label?: string) => links.push({ url, label }),
    signal: new AbortController().signal,
    run: { number: 12, attempt: 1 } as Ctx['run'],
  };
  return { ctx, links, logs };
}

const target = {
  apiUrl: 'https://api.github.test',
  repo: 'o/r',
  token: 't',
  deadline: START + 600_000,
};
const publish: NpmWorkflowInputs = {
  action: 'publish',
  sha: 'a'.repeat(40),
  version: '2.0.0-beta.12',
  tag: 'next',
  files: 'f'.repeat(64),
};

const API = 'https://api.github.test/repos/o/r/actions';

describe('runNpmWorkflow', () => {
  test('dispatches on main, links the run and answers its outcome', async () => {
    const gh = githubFake({ outcome: 'published', pollsUntilDone: 3 });
    const { ctx, links } = ctxWith(gh);
    await expect(runNpmWorkflow(ctx, target, publish)).resolves.toEqual({
      outcome: 'published',
      url: RUN_URL,
    });
    const [dispatch] = gh.dispatches();
    expect(dispatch).toMatchObject({
      method: 'POST',
      url: 'https://api.github.test/repos/o/r/actions/workflows/npm-publish.yml/dispatches',
      body: { ref: 'main', return_run_details: true, inputs: publish },
    });
    expect((dispatch!.body as { inputs: { request: string } }).inputs.request).toMatch(
      /^olve-12-1-[0-9a-f]{8}$/,
    );
    expect(links).toEqual([{ url: RUN_URL, label: 'npm publish 2.0.0-beta.12 next' }]);
  });

  test.each([
    ['without run details', 204],
    ['with an error from GitHub', 502],
    ['whose answer was lost', 'lost'],
  ] as const)(
    'a dispatch %s finds its run by the request id in the run name, of this workflow only',
    async (_, dispatch) => {
      const gh = githubFake({
        dispatch,
        outcome: 'published',
        impostor: 'other workflow',
      });
      const { ctx, links } = ctxWith(gh);
      await expect(runNpmWorkflow(ctx, target, publish)).resolves.toMatchObject({
        url: RUN_URL,
      });
      expect(links.map((l) => l.url)).toEqual([RUN_URL]);
    },
  );

  test('two runs of this workflow with the request id: neither is trusted', async () => {
    const gh = githubFake({
      dispatch: 204,
      outcome: 'published',
      impostor: 'same workflow',
    });
    await expect(runNpmWorkflow(ctxWith(gh).ctx, target, publish)).rejects.toThrow(
      /^several npm workflow runs carry this dispatch's request id \(olve-12-1-[0-9a-f]{8}\); none is trusted: https:\/\/github.com\/o\/r\/actions\/runs\/8 https:\/\/github.com\/o\/r\/actions\/runs\/7$/,
    );
  });

  test('an orphaned dispatch whose run shows only at the deadline is cancelled', async () => {
    const gh = githubFake({ dispatch: 'lost', listedFrom: target.deadline });
    await expect(runNpmWorkflow(ctxWith(gh).ctx, target, publish)).rejects.toThrow(
      `the npm workflow (npm publish 2.0.0-beta.12 next) didn't finish in time and was cancelled: ${RUN_URL}`,
    );
    expect(gh.calls.at(-1)).toMatchObject({
      method: 'POST',
      url: `${API}/runs/7/cancel`,
    });
  });

  test.each([
    ['the run', { failingPolls: 2 }],
    ['its jobs', { failingJobReads: 2 }],
  ])('reading %s again after a failed read', async (_, o) => {
    const gh = githubFake({ outcome: 'published', ...o });
    await expect(runNpmWorkflow(ctxWith(gh).ctx, target, publish)).resolves.toMatchObject(
      {
        outcome: 'published',
      },
    );
  });

  const failures: [string, GitHubFake, string][] = [
    [
      'a failed run',
      { conclusion: 'failure' },
      `the npm workflow (npm publish 2.0.0-beta.12 next) ended failure: ${RUN_URL}`,
    ],
    [
      'a run that succeeded without an outcome (its publish job skipped) is not a publish',
      { outcome: undefined },
      `the npm workflow (npm publish 2.0.0-beta.12 next) succeeded but reported no outcome: ${RUN_URL}`,
    ],
    [
      'a refused dispatch',
      { dispatch: 401 },
      'dispatching npm-publish.yml (npm publish 2.0.0-beta.12 next) failed: HTTP 401 {"message":"Bad credentials"',
    ],
  ];
  test.each(failures)('%s fails the call', async (_, o, message) => {
    const gh = githubFake(o);
    await expect(runNpmWorkflow(ctxWith(gh).ctx, target, publish)).rejects.toThrow(
      message,
    );
  });

  test('a run still going at the deadline is cancelled and fails the call', async () => {
    const gh = githubFake({ pollsUntilDone: Infinity });
    await expect(runNpmWorkflow(ctxWith(gh).ctx, target, publish)).rejects.toThrow(
      `the npm workflow (npm publish 2.0.0-beta.12 next) didn't finish in time and was cancelled: ${RUN_URL}`,
    );
    expect(gh.calls.at(-1)).toMatchObject({
      method: 'POST',
      url: 'https://api.github.test/repos/o/r/actions/runs/7/cancel',
    });
  });
});

describe('moveDistTags', () => {
  const sdk = { name: '@olivervea/pipelines', version: '2.0.0-beta.7' };

  test('tags already on the version dispatch nothing', async () => {
    const gh = githubFake({ outcome: 'tags moved' });
    const { ctx } = ctxWith(gh, { beta: '2.0.0-beta.7', latest: '2.0.0-beta.7' });
    await moveDistTags(ctx, target, { ...sdk, tags: ['beta', 'latest'] });
    expect(gh.calls).toEqual([]);
  });

  test('a run that answers another outcome than tags moved fails the move', async () => {
    const gh = githubFake({ outcome: 'verified' });
    const { ctx } = ctxWith(gh, {});
    await expect(moveDistTags(ctx, target, { ...sdk, tags: ['beta'] })).rejects.toThrow(
      `the npm workflow answered 'verified' to moving beta: ${RUN_URL}`,
    );
  });

  test('moves only the tags elsewhere, in one run', async () => {
    const gh = githubFake({ outcome: 'tags moved' });
    const { ctx } = ctxWith(gh, { beta: '2.0.0-beta.7', latest: '2.0.0-beta.6' });
    await moveDistTags(ctx, target, { ...sdk, tags: ['beta', 'latest'] });
    expect(gh.dispatches().map((c) => (c.body as { inputs: object }).inputs)).toEqual([
      expect.objectContaining({
        action: 'dist-tag',
        version: '2.0.0-beta.7',
        tag: 'latest',
      }),
    ]);
  });

  const broken: [string, GitHubFake, string | undefined, string][] = [
    [
      'GitHub refusing the token',
      { dispatch: 401 },
      't',
      'https://github.com/o/r/actions',
    ],
    ['a failed run', { conclusion: 'failure' }, 't', RUN_URL],
    ['no token', {}, undefined, 'https://github.com/o/r/actions'],
  ];
  test.each(broken)(
    'in a rollback, %s leaves the tags, says so on the attempt and goes on',
    async (_, o, token, link) => {
      const gh = githubFake(o);
      const { ctx, links, logs } = ctxWith(gh, { next: '2.0.0-beta.9' });
      await moveDistTagsBestEffort(ctx, {
        apiUrl: target.apiUrl,
        repo: 'o/r',
        token,
        ...sdk,
        tags: ['next'],
      });
      expect(links.at(-1)).toEqual({ url: link, label: 'npm dist-tag NOT moved' });
      expect(logs).toContain(
        'npm dist-tags NOT moved: the rollback goes on without them',
      );
    },
  );

  test('in a rollback, a registry that never answers is given up at the deadline', async () => {
    const gh = githubFake({ outcome: 'tags moved' });
    const { ctx, links } = ctxWith(gh);
    ctx.http = {
      fetch: (_: string, init?: RequestInit) =>
        new Promise<Response>((_, reject) =>
          init?.signal?.addEventListener('abort', () => reject(init.signal!.reason)),
        ),
    } as unknown as Ctx['http'];
    await moveDistTagsBestEffort(ctx, {
      apiUrl: target.apiUrl,
      repo: 'o/r',
      token: 't',
      ...sdk,
      tags: ['next'],
    });
    expect(links).toEqual([
      { url: 'https://github.com/o/r/actions', label: 'npm dist-tag NOT moved' },
    ]);
    expect(gh.calls).toEqual([]);
  });
});
