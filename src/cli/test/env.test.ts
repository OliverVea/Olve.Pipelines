import { describe, expect, test } from 'bun:test';
import type { Deployment, DeploymentSlice, Pipeline } from '@olve/api';
import { imagesOf } from '../src/commands/env';
import { ID, fakeFetch, health, pl, slice, onPath } from './helpers';

const alpha = {
  id: ID,
  name: 'alpha',
  description: null,
  repo: null,
  health: health(),
  stages: [],
} satisfies Pipeline;

const deployment = (
  env: string,
  runNumber: number,
  extra: Partial<Deployment> = {},
): Deployment => ({
  pipelineId: ID,
  pipeline: 'alpha',
  env,
  step: `deploy-${env}`,
  runNumber,
  versionStamp: `2026.12.12.${runNumber}`,
  attemptNumber: 1,
  versionNumber: 4,
  configSnapshot: 2,
  commit: '0123456789abcdef',
  input: {
    source: { repo: 'o/r', sha: '0123456789abcdef', tree: {} },
    image: {
      repository: 'registry/app',
      tag: `2026.12.12.${runNumber}`,
      digest: 'sha256:1',
    },
    $config: { target: {} },
  },
  output: { release: 'app', namespace: env },
  deployedAt: '2026-12-12T10:00:00Z',
  ...extra,
});

const envSlice = (
  items: Deployment[],
  offset = 0,
  totalCount = items.length,
): DeploymentSlice => ({
  items,
  offset,
  limit: 20,
  totalCount,
});

describe('env', () => {
  test('list shows what each environment runs, for one pipeline with --pipeline', async () => {
    const { fetch, requests } = fakeFetch((req) =>
      onPath(req, '/api/pipelines')
        ? { body: slice([alpha]) }
        : onPath(req, '/api/rollback-blocks')
          ? { body: slice([]) }
          : {
              body: envSlice([
                deployment('beta', 12, { stageName: 'beta', stageDisplayName: 'Beta' }),
                deployment('prod', 11),
              ]),
            },
    );
    const result = await pl(['env', 'list', '--pipeline', 'alpha'], { fetch });
    expect(result.code).toBe(0);
    expect(requests.map((r) => r.path)).toContain(
      `/api/environments?pipelineId=${ID}&view=summary`,
    );
    expect(requests.map((r) => r.path)).toContain(
      `/api/rollback-blocks?pipelineId=${ID}&offset=0&limit=500`,
    );
    expect(result.stdout).not.toContain('Blocked');
    expect(result.stdout).toContain('PIPELINE');
    expect(result.stdout).toMatch(
      /alpha\s+beta\s+Beta \(beta\)\s+deploy-beta\s+ok\s+#12@1\s+2026\.12\.12\.12\s+0123456\s+2026\.12\.12\.12/,
    );
    expect(result.stdout).toMatch(/alpha\s+prod\s+-\s+deploy-prod\s+ok\s+#11@1/);
  });

  test('list shows the state and a newer attempt that did not succeed', async () => {
    const { fetch } = fakeFetch(() => ({
      body: envSlice([
        deployment('beta', 12, {
          outcome: 'succeeded',
          state: 'unknown',
          attempted: deployment('beta', 13, { outcome: 'failed' }),
        }),
        deployment('dev', 4, { outcome: 'cancelled', state: 'unknown' }),
        deployment('prod', 11, {
          outcome: 'succeeded',
          state: 'deploying',
          attempted: deployment('prod', 12, { outcome: 'in-progress' }),
        }),
      ]),
    }));
    const result = await pl(['env', 'list'], { fetch });
    expect(result.code).toBe(0);
    expect(result.stdout).toContain('ATTEMPTED');
    expect(result.stdout).toMatch(/deploy-beta\s+unknown\s+#12@1\s.*#13@1 failed/);
    // Never deployed successfully: no last good build, only the attempt.
    expect(result.stdout).toMatch(
      /deploy-dev\s+unknown\s+-\s+-\s+-\s+-\s+-\s+#4@1 cancelled/,
    );
    expect(result.stdout).toMatch(/deploy-prod\s+deploying\s+#11@1\s.*#12@1 in-progress/);
  });

  test('history marks each attempt with its outcome', async () => {
    const { fetch } = fakeFetch((req) =>
      onPath(req, '/api/pipelines')
        ? { body: slice([alpha]) }
        : {
            body: envSlice([
              deployment('prod', 13, { outcome: 'lost' }),
              deployment('prod', 12, { outcome: 'cancelled' }),
              deployment('prod', 9),
            ]),
          },
    );
    const result = await pl(['env', 'history', 'alpha', 'prod'], { fetch });
    expect(result.code).toBe(0);
    expect(result.stdout).toContain('OUTCOME');
    expect(result.stdout).toMatch(/#13@1.*lost/);
    expect(result.stdout).toMatch(/#12@1.*cancelled/);
    // A record from before attempts were recorded succeeded.
    expect(result.stdout).toMatch(/#9@1.*succeeded/);
  });

  test('list shows the cuts a rollback blocked, below the table', async () => {
    const { fetch } = fakeFetch((req) =>
      onPath(req, '/api/rollback-blocks')
        ? {
            body: slice([
              {
                id: ID,
                pipelineId: ID,
                pipeline: 'alpha',
                cut: {
                  id: '22222222-2222-2222-2222-222222222222',
                  systemName: 'beta',
                  displayName: 'Beta',
                  versionNumber: 4,
                  steps: ['deploy-beta'],
                },
                by: 'oliver',
                since: '2026-12-12T11:00:00Z',
                refusal: null,
                run: 14,
              },
            ]),
          }
        : { body: envSlice([deployment('beta', 12)]) },
    );
    const result = await pl(['env', 'list'], { fetch });
    expect(result.code).toBe(0);
    expect(result.stdout).toContain('Blocked');
    expect(result.stdout).toMatch(/alpha\s+Beta \(beta\)\s+\S+\s+\S+\s+oliver\s+#14/);
  });

  test('list says when nothing is deployed', async () => {
    const { fetch } = fakeFetch(() => ({ body: envSlice([]) }));
    const result = await pl(['env', 'list'], { fetch });
    expect(result.stdout).toContain('(no deployments');
  });

  test('history asks for the environment of the pipeline, newest first as the server answers', async () => {
    const { fetch, requests } = fakeFetch((req) =>
      onPath(req, '/api/pipelines')
        ? { body: slice([alpha]) }
        : { body: envSlice([deployment('prod', 12), deployment('prod', 9)]) },
    );
    const result = await pl(['env', 'history', 'alpha', 'prod', '--limit', '5'], {
      fetch,
    });
    expect(result.code).toBe(0);
    expect(requests.at(-1)!.path).toBe(
      `/api/pipelines/${ID}/environments/prod/deployments?limit=5&view=summary`,
    );
    expect(result.stdout.indexOf('#12@1')).toBeLessThan(result.stdout.indexOf('#9@1'));
  });

  test('history refuses a bad --limit', async () => {
    const { fetch } = fakeFetch(() => ({ body: slice([alpha]) }));
    const result = await pl(['env', 'history', 'alpha', 'prod', '--limit', '0'], {
      fetch,
    });
    expect(result.code).not.toBe(0);
    expect(result.stderr).toContain('--limit must be an integer from 1 to 500.');
  });

  test('history refuses a --limit over the server maximum and a negative --offset', async () => {
    for (const [args, message] of [
      [['--limit', '501'], '--limit must be an integer from 1 to 500.'],
      [['--limit', '99999999999'], '--limit must be an integer from 1 to 500.'],
      [['--offset', '-1'], '--offset must be an integer from 0 up.'],
    ] as const) {
      const { fetch, requests } = fakeFetch(() => ({ body: slice([alpha]) }));
      const result = await pl(['env', 'history', 'alpha', 'prod', ...args], { fetch });
      expect(result.code).not.toBe(0);
      expect(result.stderr).toContain(message);
      expect(requests.some((r) => r.path.includes('/environments'))).toBe(false);
    }
  });

  test('history pages with --offset and names the next page', async () => {
    const { fetch, requests } = fakeFetch((req) =>
      onPath(req, '/api/pipelines')
        ? { body: slice([alpha]) }
        : { body: { ...envSlice([deployment('prod', 11)], 1, 3), limit: 1 } },
    );
    const result = await pl(
      ['env', 'history', 'alpha', 'prod', '--limit', '1', '--offset', '1'],
      {
        fetch,
      },
    );
    expect(result.code).toBe(0);
    expect(requests.at(-1)!.path).toBe(
      `/api/pipelines/${ID}/environments/prod/deployments?offset=1&limit=1&view=summary`,
    );
    expect(result.stdout).toContain('2-2 of 3 deployment(s) · next: --offset 2');
  });

  test('history --all reads every page and keeps an attempt that comes twice once', async () => {
    // A newer attempt arrived between the pages: #10 shifted into the second page.
    const pages: Record<string, DeploymentSlice> = {
      '0': {
        items: [
          deployment('prod', 12, { id: 'a12' }),
          deployment('prod', 10, { id: 'a10' }),
        ],
        offset: 0,
        limit: 2,
        totalCount: 3,
      },
      '2': {
        items: [
          deployment('prod', 10, { id: 'a10' }),
          deployment('prod', 9, { id: 'a9' }),
        ],
        offset: 2,
        limit: 2,
        totalCount: 4,
      },
    };
    const { fetch, requests } = fakeFetch((req) => {
      if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
      const offset = new URL(`http://x${req.path}`).searchParams.get('offset')!;
      return {
        body: pages[offset] ?? {
          items: [],
          offset: Number(offset),
          limit: 2,
          totalCount: 4,
        },
      };
    });
    const result = await pl(
      ['env', 'history', 'alpha', 'prod', '--all', '--limit', '2', '--json'],
      {
        fetch,
      },
    );
    expect(result.code).toBe(0);
    const out = JSON.parse(result.stdout) as DeploymentSlice;
    expect(out.items.map((d) => d.runNumber)).toEqual([12, 10, 9]);
    expect(out.totalCount).toBe(3);
    expect(requests.filter((r) => r.path.includes('/deployments')).length).toBe(2);
  });

  test('history asks for the summary unless --full, and --full prints input and output', async () => {
    const { fetch, requests } = fakeFetch((req) =>
      onPath(req, '/api/pipelines')
        ? { body: slice([alpha]) }
        : { body: envSlice([deployment('prod', 12)]) },
    );
    const result = await pl(['env', 'history', 'alpha', 'prod', '--full'], { fetch });
    expect(result.code).toBe(0);
    expect(requests.at(-1)!.path).toBe(
      `/api/pipelines/${ID}/environments/prod/deployments?view=full`,
    );
    expect(result.stdout).toContain('#12@1 deploy-prod input:');
    expect(result.stdout).toContain('"namespace": "prod"');
  });

  test("the IMAGE column comes from the server's images in the summary", async () => {
    const { fetch } = fakeFetch((req) =>
      onPath(req, '/api/pipelines')
        ? { body: slice([alpha]) }
        : {
            body: envSlice([
              deployment('prod', 12, { input: null, images: ['t1', 't2'] }),
            ]),
          },
    );
    const result = await pl(['env', 'history', 'alpha', 'prod'], { fetch });
    expect(result.stdout).toMatch(/#12@1.*t1, t2/);
  });

  test('history refuses an env name no step can declare, before calling the server', async () => {
    for (const env of ['..', '.', '', 'Prod', 'a/b']) {
      const { fetch, requests } = fakeFetch(() => ({ body: slice([alpha]) }));
      const result = await pl(['env', 'history', 'alpha', env], { fetch });
      expect(result.code).not.toBe(0);
      expect(result.stderr).toContain('is not an environment name');
      expect(requests.some((r) => r.path.includes('/environments'))).toBe(false);
    }
  });

  test('imagesOf lists the tags of the pushed images, not the source or config', () => {
    expect(imagesOf(deployment('prod', 3).input)).toBe('2026.12.12.3');
    expect(imagesOf({ source: { sha: 'x' } })).toBe('-');
    expect(imagesOf(null)).toBe('-');
  });
});
