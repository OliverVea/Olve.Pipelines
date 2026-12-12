import { describe, expect, test } from 'bun:test';
import type { Deployment, Pipeline } from '@olve/api';
import { imagesOf } from '../src/commands/env';
import { ID, fakeFetch, health, pl } from './helpers';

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

describe('env', () => {
  test('list shows what each environment runs, for one pipeline with --pipeline', async () => {
    const { fetch, requests } = fakeFetch((req) =>
      req.path === '/api/pipelines'
        ? { body: [alpha] }
        : {
            body: [
              deployment('beta', 12, { stageName: 'beta', stageDisplayName: 'Beta' }),
              deployment('prod', 11),
            ],
          },
    );
    const result = await pl(['env', 'list', '--pipeline', 'alpha'], { fetch });
    expect(result.code).toBe(0);
    expect(requests.at(-1)!.path).toBe(`/api/environments?pipelineId=${ID}`);
    expect(result.stdout).toContain('PIPELINE');
    expect(result.stdout).toMatch(
      /alpha\s+beta\s+Beta \(beta\)\s+deploy-beta\s+ok\s+#12@1\s+2026\.12\.12\.12\s+0123456\s+2026\.12\.12\.12/,
    );
    expect(result.stdout).toMatch(/alpha\s+prod\s+-\s+deploy-prod\s+ok\s+#11@1/);
  });

  test('list shows the state and a newer attempt that did not succeed', async () => {
    const { fetch } = fakeFetch(() => ({
      body: [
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
      ],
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
      req.path === '/api/pipelines'
        ? { body: [alpha] }
        : {
            body: [
              deployment('prod', 13, { outcome: 'lost' }),
              deployment('prod', 12, { outcome: 'cancelled' }),
              deployment('prod', 9),
            ],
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

  test('list says when nothing is deployed', async () => {
    const { fetch } = fakeFetch(() => ({ body: [] }));
    const result = await pl(['env', 'list'], { fetch });
    expect(result.stdout).toContain('(no deployments');
  });

  test('history asks for the environment of the pipeline, newest first as the server answers', async () => {
    const { fetch, requests } = fakeFetch((req) =>
      req.path === '/api/pipelines'
        ? { body: [alpha] }
        : { body: [deployment('prod', 12), deployment('prod', 9)] },
    );
    const result = await pl(['env', 'history', 'alpha', 'prod', '--limit', '5'], {
      fetch,
    });
    expect(result.code).toBe(0);
    expect(requests.at(-1)!.path).toBe(
      `/api/pipelines/${ID}/environments/prod/deployments?limit=5`,
    );
    expect(result.stdout.indexOf('#12@1')).toBeLessThan(result.stdout.indexOf('#9@1'));
  });

  test('history refuses a bad --limit', async () => {
    const { fetch } = fakeFetch(() => ({ body: [alpha] }));
    const result = await pl(['env', 'history', 'alpha', 'prod', '--limit', '0'], {
      fetch,
    });
    expect(result.code).not.toBe(0);
    expect(result.stderr).toContain('--limit must be a positive integer.');
  });

  test('history refuses an env name no step can declare, before calling the server', async () => {
    for (const env of ['..', '.', '', 'Prod', 'a/b']) {
      const { fetch, requests } = fakeFetch(() => ({ body: [alpha] }));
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
