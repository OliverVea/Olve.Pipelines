import { afterEach, beforeEach, describe, expect, test } from 'bun:test';
import { testFileRef, testHandler } from '@olivervea/pipelines/testing';
import { promote } from '../steps/promote';
import {
  fakeClock,
  githubFake,
  http,
  RUN_URL,
  registryFake,
  type GitHubFake,
} from './fakes';

let restore: () => void;
beforeEach(() => {
  restore = fakeClock();
  process.env.NPM_DISPATCH_TOKEN = 'token';
  process.env.GHCR_TOKEN = 'ghcr';
});
afterEach(() => restore());

const input = {
  source: {
    repo: 'o/r',
    sha: 'c'.repeat(40),
    tree: testFileRef({ step: 'source', path: 'tree' }),
  },
  server: {
    repository: 'registry.test/olve-pipelines',
    tag: '2027.01.05.12',
    digest: 'sha256:1',
  },
  harness: undefined,
  sdk: { name: '@olivervea/pipelines', version: '2.0.0-beta.79' },
  cli: {
    version: '2027.01.05.12',
    linuxX64: testFileRef({ step: 'publish-cli', path: 'pl-linux-x64' }),
    winX64: testFileRef({ step: 'publish-cli', path: 'pl-win-x64.exe' }),
  },
};
const config = {
  publish: {
    server: { repository: 'registry.test/olve-pipelines' },
    harness: { repository: 'registry.test/harness' },
    npm: { enabled: true, releaseTag: ['beta', 'latest'] },
    cli: { github: { enabled: true } },
  },
  source: { apiUrl: 'https://api.github.test' },
};

function fakes(gh: GitHubFake) {
  const github = githubFake(gh);
  const crane: string[] = [];
  const releases: string[] = [];
  const ctx = {
    exec: async (argv: readonly string[]) => {
      crane.push(argv.join(' '));
    },
    http: http(
      (url, init) => {
        if (!url.startsWith('https://api.github.test/repos/o/r/releases'))
          return undefined;
        releases.push(`${init?.method ?? 'GET'} ${url}`);
        return Response.json({ id: 3, html_url: 'https://github.com/o/r/releases/3' });
      },
      github.handle,
      registryFake({}, { beta: '2.0.0-beta.78', latest: '2.0.0-beta.78' }),
    ),
  };
  return { ctx, github, crane, releases };
}

describe('promote', () => {
  test('a failed npm workflow fails the release', async () => {
    const f = fakes({ conclusion: 'failure' });
    const r = await testHandler(promote, input, { ctx: f.ctx, config });
    expect(r).toMatchObject({
      status: 'failed',
      error: {
        message: `step 'promote' failed: the npm workflow (npm dist-tag 2.0.0-beta.79 beta,latest) ended failure: ${RUN_URL}`,
      },
    });
  });

  test('in a rollback, GitHub refusing the npm workflow still moves the images and the latest release', async () => {
    const f = fakes({ dispatch: 401 });
    const r = await testHandler(promote, input, {
      ctx: f.ctx,
      config,
      rollback: {
        target: { run: 12, version: '2027.01.05.12', output: undefined },
        current: { run: 14, version: '2027.01.05.14', output: undefined },
      },
    });
    expect(r).toMatchObject({
      status: 'succeeded',
      links: [{ url: 'https://github.com/o/r/actions', label: 'npm dist-tag NOT moved' }],
    });
    expect(f.crane).toContain('crane tag registry.test/olve-pipelines@sha256:1 latest');
    expect(f.releases).toEqual([
      'GET https://api.github.test/repos/o/r/releases/tags/v2027.01.05.12',
      'PATCH https://api.github.test/repos/o/r/releases/3',
    ]);
  });
});
