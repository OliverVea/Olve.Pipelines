import { describe, expect, test } from 'bun:test';
import type { Pipeline } from '@olve/api';
import { ID, fakeFetch, health, pl, slice, onPath } from './helpers';

const alpha = {
  id: ID,
  name: 'alpha',
  description: null,
  repo: null,
  health: health(),
  stages: [],
} satisfies Pipeline;

const attempt = (number: number, type: string, extra: Record<string, unknown> = {}) => ({
  id: ID,
  pipelineId: ID,
  runId: ID,
  runNumber: 15,
  stepName: 'build',
  number,
  status: { type, ...extra },
  createdAt: '2026-10-28T10:00:00Z',
});

describe('step', () => {
  test('logs --follow prints the log as it grows, without the result envelope, and stops when the log is complete', async () => {
    let polls = 0;
    const { fetch, requests } = fakeFetch((req) => {
      if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
      if (req.path.split('?')[0]!.endsWith('/attempts'))
        return { body: slice([attempt(1, 'in-progress', { startedAt: '' })]) };
      if (req.path.includes('/logs')) {
        polls++;
        return {
          body: {
            run: 15,
            step: 'build',
            attempt: 1,
            status: polls < 3 ? 'in-progress' : 'succeeded',
            complete: polls >= 3,
            text:
              polls < 2
                ? 'a\n'
                : polls < 3
                  ? 'a\nb\n---OLVE-RESULT-BEGIN---\n{"out'
                  : 'a\nb\n---OLVE-RESULT-BEGIN---\n{"output":{}}\n---OLVE-RESULT-END---\n',
          },
        };
      }
      return { status: 404 };
    });
    const result = await pl(['step', 'logs', 'alpha#15/build', '--follow'], { fetch });
    expect(result.code).toBe(0);
    expect(result.stdout).toBe('a\nb\n');
    expect(
      requests.filter((r) => r.path.split('?')[0]!.endsWith('/attempts')),
    ).toHaveLength(1);
  });

  test('attempts lists each attempt with the image its Job ran, - before its Job exists', async () => {
    const digest = `sha256:${'a'.repeat(64)}`;
    const { fetch } = fakeFetch((req) => {
      if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
      if (req.path.split('?')[0]!.endsWith('/steps/build/attempts'))
        return {
          body: slice([
            {
              ...attempt(1, 'failed', { reason: 'x' }),
              image: `ghcr.io/o/app:v1@${digest}`,
            },
            { ...attempt(2, 'scheduled'), image: null },
          ]),
        };
      return { status: 404 };
    });
    const result = await pl(['step', 'attempts', 'alpha#15/build'], { fetch });
    expect(result.code).toBe(0);
    const lines = result.stdout.trimEnd().split('\n');
    expect(lines[0]).toMatch(/^ATTEMPT\s+STATUS\s+CREATED\s+TOOK\s+IMAGE$/);
    expect(lines[1]).toMatch(
      new RegExp(`^alpha#15/build@1\\s+failed .*ghcr\\.io/o/app:v1@${digest}$`),
    );
    expect(lines[2]).toMatch(/^alpha#15\/build@2\s+scheduled .* -$/);
  });

  test('logs prints the text of the latest attempt without the result envelope', async () => {
    const { fetch } = fakeFetch((req) =>
      onPath(req, '/api/pipelines')
        ? { body: slice([alpha]) }
        : {
            body: {
              run: 15,
              step: 'build',
              attempt: 2,
              status: 'failed',
              complete: true,
              text: 'boom\n---OLVE-RESULT-BEGIN---\n{"error":{}}\n---OLVE-RESULT-END---',
            },
          },
    );
    const result = await pl(['step', 'logs', 'alpha#15/build'], { fetch });
    expect(result.code).toBe(0);
    expect(result.stdout).toBe('boom\n');
    const json = await pl(['step', 'logs', 'alpha#15/build', '--json'], { fetch });
    expect(JSON.parse(json.stdout)).toMatchObject({ attempt: 2, status: 'failed' });
    const follow = await pl(['step', 'logs', 'alpha#15/build', '--json', '-f'], {
      fetch,
    });
    expect(follow.code).toBe(2);
    expect(follow.stderr).toContain('--json does not apply to --follow.');
  });

  test.each([
    ['Failed', true, ' (run continues downstream)'],
    ['Cancelled', true, ' (run continues downstream)'],
    ['Succeeded', false, ''],
  ])('rerun in a %s run: continue %p', async (status, cont, suffix) => {
    const { fetch, requests } = fakeFetch((req) =>
      onPath(req, '/api/pipelines')
        ? { body: slice([alpha]) }
        : req.method === 'GET'
          ? { body: { status } }
          : { body: attempt(2, 'scheduled', { submissionAttempts: 0 }) },
    );
    const result = await pl(['step', 'rerun', 'alpha#15/build'], { fetch });
    expect(result.code).toBe(0);
    expect(requests.at(-1)!.body).toEqual({ continue: cont });
    expect(result.stdout).toBe(`alpha#15/build@2  scheduled${suffix}\n`);
  });

  test('rerun rejects an attempt in the address', async () => {
    const { fetch } = fakeFetch((req) =>
      onPath(req, '/api/pipelines') ? { body: slice([alpha]) } : { body: {} },
    );
    const bad = await pl(['step', 'rerun', 'alpha#15/build@1'], { fetch });
    expect(bad.code).toBe(1);
    expect(bad.stderr).toContain('drop the @1');
  });

  test('a cell address goes to the API URL-encoded', async () => {
    const { fetch, requests } = fakeFetch((req) =>
      onPath(req, '/api/pipelines')
        ? { body: slice([alpha]) }
        : {
            body: {
              ...attempt(3, 'scheduled', { submissionAttempts: 0 }),
              stepName: 'build[os=linux,arch=x64]',
            },
          },
    );
    const result = await pl(['step', 'rerun', 'alpha#15/build[os=linux,arch=x64]'], {
      fetch,
    });
    expect(result.code).toBe(0);
    expect(requests.at(-1)!.path).toBe(
      `/api/pipelines/${ID}/runs/15/steps/build%5Bos%3Dlinux%2Carch%3Dx64%5D/rerun`,
    );
    expect(result.stdout).toContain('alpha#15/build[os=linux,arch=x64]@3  scheduled');
  });

  test('block and unblock print the blocked list', async () => {
    const { fetch, requests } = fakeFetch((req) =>
      onPath(req, '/api/pipelines')
        ? { body: slice([alpha]) }
        : req.method === 'POST'
          ? { body: { step: 'deploy-prod', blocked: true } }
          : { body: slice([{ id: 'deploy-prod', step: 'deploy-prod' }]) },
    );
    const result = await pl(['step', 'block', 'alpha/deploy-prod'], { fetch });
    expect(result.code).toBe(0);
    expect(requests.at(-2)!.path).toBe(`/api/pipelines/${ID}/steps/deploy-prod/block`);
    expect(requests.at(-1)!.path).toBe(
      `/api/pipelines/${ID}/blocked-steps?offset=0&limit=500`,
    );
    expect(result.stdout).toBe('blocked alpha/deploy-prod\nblocked: deploy-prod\n');
  });

  test('file downloads to stdout or to a file, and needs a path once', async () => {
    const { fetch, requests } = fakeFetch((req) =>
      onPath(req, '/api/pipelines') ? { body: slice([alpha]) } : { body: 'bytes!' },
    );
    const stdout = await pl(['step', 'file', 'alpha#15/build@1', 'dist/a.txt'], {
      fetch,
    });
    expect(stdout.code).toBe(0);
    expect(stdout.stdout).toBe('bytes!');
    expect(requests.at(-1)!.path).toBe(
      `/api/pipelines/${ID}/runs/15/steps/build/files/dist%2Fa.txt?attempt=1`,
    );
    const twice = await pl(['step', 'file', 'alpha#15/build/dist/a.txt', 'b.txt'], {
      fetch,
    });
    expect(twice.code).toBe(1);
    expect(twice.stderr).toContain('Give the file path once');
  });

  test('attempts and input list render addresses', async () => {
    const { fetch } = fakeFetch(() => ({
      body: slice([
        {
          pipelineId: ID,
          pipelineName: 'alpha',
          run: 15,
          step: 'build',
          attempt: 2,
          status: 'in-progress',
          createdAt: '2026-10-28T10:00:00Z',
          startedAt: null,
        },
      ]),
    }));
    const result = await pl(['attempts'], { fetch });
    expect(result.code).toBe(0);
    expect(result.stdout).toContain('alpha#15/build@2  in-progress');
    const waiting = await pl(['input', 'list'], { fetch });
    expect(waiting.stdout).toContain('alpha#15/build');
  });
});
