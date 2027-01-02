import { describe, expect, test } from 'bun:test';
import type { Pipeline, Run } from '@olve/api';
import { coerce } from '../src/input';
import { ID, fakeFetch, health, pl, slice, onPath } from './helpers';

const alpha = {
  id: ID,
  name: 'alpha',
  description: null,
  repo: null,
  health: health(),
  stages: [],
} satisfies Pipeline;

const manifest = JSON.stringify({
  input: 'Input',
  models: {
    Input: {
      input: {
        type: 'object',
        properties: {
          sha: { type: 'string' },
          mode: { enum: ['normal', 'skip-last'] },
          count: { type: 'integer' },
          dry: { type: 'boolean' },
        },
        required: ['sha'],
      },
    },
  },
  stages: [
    { steps: [{ name: 'build' }] },
    { steps: [{ name: 'approve', externalInputs: { decision: { model: 'Approval' } } }] },
  ],
});

const run = (overrides: Partial<Run> = {}): Run => ({
  id: ID,
  number: 15,
  status: 'Running',
  triggerKind: 'Manual',
  versionNumber: 4,
  versionStamp: '2026.10.28.15',
  createdAt: '2026-10-28T10:00:00Z',
  finishedAt: null,
  heldAt: null,
  supersededByNumber: null,
  rerunOfNumber: null,
  configSnapshot: 13,
  versionId: ID,
  commitSha: 'dbdb4b02dc1f',
  input: { mode: 'normal', sha: '1234567' },
  continuable: true,
  stages: [
    {
      index: 0,
      when: [],
      steps: [
        {
          name: 'hello',
          stepVersion: 2,
          status: 'succeeded',
          reason: 'boom',
          attemptCount: 2,
          latestAttempt: 2,
          succeededAttempt: 1,
          startedAt: '2026-10-28T10:00:00Z',
          finishedAt: '2026-10-28T10:01:05Z',
          blocked: false,
        },
      ],
    },
    {
      index: 1,
      systemName: 'prod',
      displayName: 'Production',
      when: [{ field: 'mode', values: ['normal'] }],
      steps: [
        {
          name: 'last',
          stepVersion: null,
          status: 'held',
          reason: null,
          attemptCount: 0,
          latestAttempt: null,
          succeededAttempt: null,
          startedAt: null,
          finishedAt: null,
          blocked: true,
        },
      ],
    },
  ],
  config: null,
  origin: {
    trigger: null,
    startedBy: null,
    via: null,
    pushedAt: null,
    noticedAt: null,
    configReadyAt: null,
    mapStartedAt: null,
    mapFinishedAt: null,
    event: null,
  },
  ...overrides,
});

describe('trigger', () => {
  test('types --field values by the active version and prints the address', async () => {
    const { fetch, requests } = fakeFetch((req) => {
      if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
      if (req.path === `/api/pipelines/${ID}/versions`)
        return {
          body: {
            activation: { type: 'active', versionId: ID, versionNumber: 4, since: '' },
            versions: [],
          },
        };
      if (req.path === `/api/pipelines/${ID}/versions/4`)
        return {
          body: {
            id: ID,
            number: 4,
            manifest,
            manifestHash: '',
            commitSha: null,
            createdAt: '',
            stepVersions: {},
            modelVersions: {},
          },
        };
      if (req.method === 'POST') return { body: { outcome: 'started', run: run() } };
      return { status: 404 };
    });
    const result = await pl(
      [
        'trigger',
        'alpha',
        '--field',
        'sha=1234567',
        '--field',
        'count=3',
        '--field',
        'dry=true',
        '--field',
        'mode=skip-last',
      ],
      { fetch },
    );
    expect(result.code).toBe(0);
    expect(requests.at(-1)!.body).toEqual({
      sha: '1234567',
      count: 3,
      dry: true,
      mode: 'skip-last',
    });
    expect(result.stdout.split('\n')[0]).toBe('alpha#15');
    expect(result.stdout).toContain('started run #15 on v4 (2026.10.28.15)');
  });

  test('a queued start says so; a bad field is a problem before anything is sent', async () => {
    const { fetch, requests } = fakeFetch((req) =>
      onPath(req, '/api/pipelines')
        ? { body: slice([alpha]) }
        : { body: { outcome: 'queued' } },
    );
    const queued = await pl(['trigger', ID, '--input', '{"sha":"abc"}'], { fetch });
    expect(queued.code).toBe(0);
    expect(queued.stdout).toContain('queued');
    expect(requests.at(-1)!.body).toEqual({ sha: 'abc' });
    const bad = await pl(['trigger', ID, '--field', 'nonsense'], { fetch });
    expect(bad.code).toBe(1);
    expect(bad.stderr).toContain('--field expects key=value');
  });

  test('coercion follows the schema', () => {
    expect(coerce('n', '42', { type: 'integer' })).toBe(42);
    expect(() => coerce('n', 'x', { type: 'integer' })).toThrow('is an integer');
    expect(coerce('s', '0123', { type: 'string' })).toBe('0123');
    expect(coerce('s', '0123', undefined)).toBe('0123');
    expect(coerce('s', '123', undefined)).toBe(123);
    expect(coerce('s', 'abc', undefined)).toBe('abc');
    expect(coerce('o', '{"a":1}', { type: 'object' })).toEqual({ a: 1 });
    expect(() => coerce('b', 'yes', { type: 'boolean' })).toThrow('b=true or b=false');
  });
});

describe('run get and list', () => {
  test('get renders the run and its stages', async () => {
    const { fetch } = fakeFetch((req) =>
      onPath(req, '/api/pipelines') ? { body: slice([alpha]) } : { body: run() },
    );
    const result = await pl(['run', 'get', 'alpha#15'], { fetch });
    expect(result.code).toBe(0);
    expect(result.stdout).toContain('alpha#15  Running');
    expect(result.stdout).toContain(
      'version:   v4, config #13 · 2026.10.28.15 · commit dbdb4b0',
    );
    expect(result.stdout).toContain('input:     {"mode":"normal","sha":"1234567"}');
    expect(result.stdout).toContain('stage 1\n');
    expect(result.stdout).toContain(
      'stage 2 · Production (prod)  when mode in ["normal"]',
    );
    expect(result.stdout).toContain('@2/2');
    expect(result.stdout).toContain('uses @1; boom');
    expect(result.stdout).toContain('blocked');
  });

  test('get shows what the run changes since the newest older run that succeeded', async () => {
    const changes = {
      number: 15,
      sinceNumber: 12,
      sinceVersionNumber: 3,
      sinceConfigSnapshot: 13,
      commits: [
        {
          sha: 'a6d2fbc4e1',
          title: 'feat(ui): centre the graph',
          author: 'OliverVea',
          committedAt: '2026-10-28T09:00:00Z',
          url: '',
        },
        {
          sha: 'c6fc7a3b2d',
          title: 'feat(runs): time the preflight',
          author: 'OliverVea',
          committedAt: '2026-10-28T08:00:00Z',
          url: '',
        },
      ],
      totalCommits: 2,
      compareUrl: null,
      commitsError: null,
    };
    const { fetch } = fakeFetch((req) =>
      onPath(req, '/api/pipelines')
        ? { body: slice([alpha]) }
        : req.path.includes('/runs/changes?')
          ? { body: { items: [changes] } }
          : { body: run({ origin: { ...run().origin, startedBy: 'oliver' } }) },
    );
    const result = await pl(['run', 'get', 'alpha#15'], { fetch });
    expect(result.stdout).toContain('trigger:   Manual (by oliver)');
    expect(result.stdout).toContain('changes:   since #12 · v3 → v4 · 2 commit(s)');
    expect(result.stdout).toContain('  a6d2fbc  feat(ui): centre the graph  (OliverVea)');
  });

  test.each([
    [undefined, ''],
    [[{ url: 'https://beta.example.com' }], '→ https://beta.example.com'],
    [
      [
        { url: 'https://beta.example.com', label: 'Beta' },
        { url: 'https://x.example.com/d' },
      ],
      '→ https://beta.example.com (Beta); → https://x.example.com/d',
    ],
  ])("get shows a step's links in its note (%p)", async (links, text) => {
    const base = run();
    const step = { ...base.stages[0]!.steps[0]!, blocked: false, reason: null, links };
    const body = { ...base, stages: [{ ...base.stages[0]!, steps: [step] }] };
    const { fetch } = fakeFetch((req) =>
      onPath(req, '/api/pipelines') ? { body: slice([alpha]) } : { body },
    );
    const result = await pl(['run', 'get', 'alpha#15'], { fetch });
    const line = result.stdout.split('\n').find((l) => l.startsWith(`  ${step.name} `))!;
    expect(line.trimEnd().endsWith(text) && (text !== '' || !line.includes('→'))).toBe(
      true,
    );
  });

  test('get shows a matrix step with its progress and its cells under it', async () => {
    const base = run();
    const cell = (
      arch: string,
      status: 'succeeded' | 'failed',
      reason: string | null,
    ) => ({
      name: `build[os=linux,arch=${arch}]`,
      cell: { os: 'linux', arch },
      status,
      reason,
      attemptCount: 1,
      latestAttempt: 1,
      succeededAttempt: status === 'succeeded' ? 1 : null,
      startedAt: '2026-10-28T10:00:00Z',
      finishedAt: '2026-10-28T10:00:30Z',
    });
    const step = {
      ...base.stages[0]!.steps[0]!,
      name: 'build',
      status: 'failed' as const,
      reason: 'linux · arm64 failed: exit 1',
      latestAttempt: null,
      succeededAttempt: null,
      cells: [cell('x64', 'succeeded', null), cell('arm64', 'failed', 'exit 1')],
    };
    const body = { ...base, stages: [{ ...base.stages[0]!, steps: [step] }] };
    const { fetch } = fakeFetch((req) =>
      onPath(req, '/api/pipelines') ? { body: slice([alpha]) } : { body },
    );
    const result = await pl(['run', 'get', 'alpha#15'], { fetch });
    const lines = result.stdout.split('\n');
    const at = lines.findIndex((l) => l.startsWith('  build '));
    expect(lines[at]).toMatch(
      /^  build +failed +1\/2 cells .*linux · arm64 failed: exit 1/,
    );
    expect(lines[at + 1]).toMatch(/^    build\[os=linux,arch=x64\] +succeeded +@1\/1/);
    expect(lines[at + 2]).toMatch(
      /^    build\[os=linux,arch=arm64\] +failed +@1\/1 .*exit 1/,
    );
  });

  test('list pages with offset and limit', async () => {
    const { fetch, requests } = fakeFetch((req) =>
      onPath(req, '/api/pipelines')
        ? { body: slice([alpha]) }
        : { body: { items: [run()], offset: 20, limit: 20, totalCount: 41 } },
    );
    const result = await pl(['run', 'list', 'alpha', '--offset', '20'], { fetch });
    expect(result.code).toBe(0);
    expect(requests.at(-1)!.path).toBe(`/api/pipelines/${ID}/runs?offset=20&limit=20`);
    expect(result.stdout).toContain('#15');
    expect(result.stdout).toContain('21-21 of 41 run(s) · next: --offset 21');
  });

  test('pause and unpause post to the run; list notes a paused run', async () => {
    const pausedAt = '2026-10-28T10:05:00Z';
    const { fetch, requests } = fakeFetch((req) => {
      if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
      if (req.path.endsWith('/runs/15/pause')) return { body: run({ pausedAt }) };
      if (req.path.endsWith('/runs/15/unpause')) return { body: run() };
      return {
        body: { items: [run({ pausedAt })], offset: 0, limit: 20, totalCount: 1 },
      };
    });
    const paused = await pl(['run', 'pause', 'alpha#15'], { fetch });
    expect(paused.code).toBe(0);
    expect(requests.at(-1)!.method).toBe('POST');
    expect(paused.stdout).toBe(
      'alpha#15  paused: its current stage finishes; unpause with `pl run unpause alpha#15`\n',
    );
    const unpaused = await pl(['run', 'unpause', 'alpha#15'], { fetch });
    expect(requests.at(-1)!.path).toBe(`/api/pipelines/${ID}/runs/15/unpause`);
    expect(unpaused.stdout).toBe('alpha#15  Running\n');
    const list = await pl(['run', 'list', 'alpha'], { fetch });
    expect(list.stdout).toContain('paused');
  });

  test('continue sends only the changed fields, typed by the pinned version', async () => {
    const { fetch, requests } = fakeFetch((req) => {
      if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
      if (req.path === `/api/pipelines/${ID}/versions/4`)
        return {
          body: {
            id: ID,
            number: 4,
            manifest,
            manifestHash: '',
            commitSha: null,
            createdAt: '',
            stepVersions: {},
            modelVersions: {},
          },
        };
      return { body: run({ input: { mode: 'skip-last' } }) };
    });
    const result = await pl(
      ['run', 'continue', 'alpha#15', '--field', 'mode=skip-last'],
      { fetch },
    );
    expect(result.code).toBe(0);
    const post = requests.find((r) => r.method === 'POST')!;
    expect(post.path).toBe(`/api/pipelines/${ID}/runs/15/continue`);
    expect(post.body).toEqual({ input: { mode: 'skip-last' } });
    expect(result.stdout).toContain('alpha#15  Running (input {"mode":"skip-last"})');
    const none = await pl(['run', 'continue', 'alpha#15'], { fetch });
    expect(requests.at(-1)!.body).toEqual({});
    expect(none.code).toBe(0);
  });
});

describe('input answer', () => {
  test('types the answer by the external input model of the pinned manifest', async () => {
    const withApproval = JSON.parse(manifest);
    withApproval.models.Approval = {
      input: {
        type: 'object',
        properties: { approved: { type: 'boolean' }, comment: { type: 'string' } },
      },
    };
    const { fetch, requests } = fakeFetch((req) => {
      if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
      if (req.path === `/api/pipelines/${ID}/runs/15`) return { body: run() };
      if (req.path === `/api/pipelines/${ID}/versions/4`)
        return {
          body: {
            id: ID,
            number: 4,
            manifest: JSON.stringify(withApproval),
            manifestHash: '',
            commitSha: null,
            createdAt: '',
            stepVersions: {},
            modelVersions: {},
          },
        };
      return {
        body: {
          id: ID,
          pipelineId: ID,
          runId: ID,
          runNumber: 15,
          stepName: 'approve',
          number: 1,
          status: { type: 'scheduled', submissionAttempts: 0 },
          createdAt: '',
        },
      };
    });
    const result = await pl(
      [
        'input',
        'answer',
        'alpha#15/approve',
        '--field',
        'approved=true',
        '--field',
        'comment=ok',
      ],
      { fetch },
    );
    expect(result.code).toBe(0);
    const post = requests.find((r) => r.method === 'POST')!;
    expect(post.path).toBe(`/api/pipelines/${ID}/runs/15/steps/approve/input`);
    expect(post.body).toEqual({ name: null, value: { approved: true, comment: 'ok' } });
    expect(result.stdout).toBe('alpha#15/approve@1  scheduled\n');
  });
});
