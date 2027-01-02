import { describe, expect, test } from 'bun:test';
import type { Pipeline, Run, RunStage, RunStep } from '@olve/api';
import { parseTimeout, waitSettings } from '../src/wait';
import { ID, fakeFetch, health, pl, slice, onPath } from './helpers';

waitSettings.fallbackMs = 1;
waitSettings.reconnectMs = 1;
waitSettings.errorMs = 1;

const alpha = {
  id: ID,
  name: 'alpha',
  description: null,
  repo: null,
  health: health(),
  stages: [],
} satisfies Pipeline;

const run = (
  number: number,
  status: Run['status'],
  overrides: Partial<Run> = {},
): Run => ({
  id: ID,
  number,
  status,
  triggerKind: 'Push',
  versionNumber: 4,
  versionStamp: `2026.10.28.${number}`,
  createdAt: '2026-10-28T10:00:00Z',
  finishedAt: null,
  heldAt: null,
  supersededByNumber: null,
  rerunOfNumber: null,
  configSnapshot: null,
  versionId: ID,
  commitSha: null,
  input: { sha: 'abcdef1234' },
  continuable: true,
  stages: [],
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

const stepView = (name: string, overrides: Partial<RunStep> = {}): RunStep => ({
  name,
  stepVersion: 1,
  status: 'pending',
  reason: null,
  attemptCount: 0,
  latestAttempt: null,
  succeededAttempt: null,
  startedAt: null,
  finishedAt: null,
  blocked: false,
  ...overrides,
});

const events = {
  stream: ['event: hello\ndata: {"type":"hello","lastEventId":"1-0"}\n\n'],
};

describe('wait', () => {
  test('--timeout parses durations', () => {
    expect(parseTimeout('90s')).toBe(90_000);
    expect(parseTimeout('30m')).toBe(1_800_000);
    expect(parseTimeout('2h')).toBe(7_200_000);
    expect(parseTimeout('5')).toBe(5_000);
    expect(() => parseTimeout('x')).toThrow('Invalid --timeout');
  });

  test('wait run follows a superseded run to the end, unless --no-follow', async () => {
    const detail = (n: number) =>
      n === 14
        ? run(14, 'Superseded', { supersededByNumber: 15 })
        : n === 15
          ? run(15, 'Superseded', { supersededByNumber: 16 })
          : run(16, 'Succeeded');
    const { fetch } = fakeFetch((req) => {
      if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
      if (req.path.startsWith('/api/events')) return events;
      const n = Number(req.path.split('/').at(-1));
      return { body: detail(n) };
    });
    const followed = await pl(['wait', 'run', 'alpha#14'], { fetch });
    expect(followed.code).toBe(0);
    expect(followed.stdout).toBe('alpha#16  Succeeded\n');
    expect(followed.stderr).toContain('alpha#14 superseded by #15, following');
    const stopped = await pl(['wait', 'run', 'alpha#14', '--no-follow'], { fetch });
    expect(stopped.code).toBe(1);
    expect(stopped.stdout).toBe('alpha#14  Superseded\n');
    const json = await pl(['wait', 'run', 'alpha#14', '--no-follow', '--json'], {
      fetch,
    });
    expect(json.code).toBe(1);
    expect(JSON.parse(json.stdout)).toMatchObject({ number: 14, status: 'Superseded' });
  });

  test('a step waiting for a person ends the wait with exit 3; a step wait reports its status', async () => {
    const stages: RunStage[] = [
      {
        index: 0,
        when: [],
        steps: [
          {
            name: 'build',
            stepVersion: 1,
            status: 'succeeded',
            reason: null,
            attemptCount: 1,
            latestAttempt: 1,
            succeededAttempt: 1,
            startedAt: null,
            finishedAt: null,
            blocked: false,
          },
          {
            name: 'approve',
            stepVersion: 1,
            status: 'waiting',
            reason: null,
            attemptCount: 1,
            latestAttempt: 1,
            succeededAttempt: null,
            startedAt: null,
            finishedAt: null,
            blocked: false,
            waitingFor: ['person'],
          },
        ],
      },
    ];
    const { fetch } = fakeFetch((req) => {
      if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
      if (req.path.startsWith('/api/events')) return events;
      return { body: run(7, 'Running', { stages }) };
    });
    const waiting = await pl(['wait', 'run', 'alpha#7'], { fetch });
    expect(waiting.code).toBe(3);
    expect(waiting.stdout).toBe('alpha#7/approve  waiting for input\n');
    const step = await pl(['wait', 'run', 'alpha#7/build'], { fetch });
    expect(step.code).toBe(0);
    expect(step.stdout).toBe('alpha#7/build  succeeded\n');
  });

  test('a step wait takes a matrix cell', async () => {
    const cell = {
      name: 'build[os=linux]',
      cell: { os: 'linux' },
      status: 'failed' as const,
      reason: 'exit 1',
      attemptCount: 1,
      latestAttempt: 1,
      succeededAttempt: null,
      startedAt: null,
      finishedAt: null,
    };
    const stages: RunStage[] = [
      {
        index: 0,
        when: [],
        steps: [stepView('build', { status: 'failed', cells: [cell] })],
      },
    ];
    const { fetch } = fakeFetch((req) => {
      if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
      if (req.path.startsWith('/api/events')) return events;
      return { body: run(7, 'Failed', { stages }) };
    });
    const result = await pl(['wait', 'run', 'alpha#7/build[os=linux]'], { fetch });
    expect(result.code).toBe(1);
    expect(result.stdout).toBe('alpha#7/build[os=linux]  failed (exit 1)\n');
  });

  test('a step wait follows a rerun in an ended run; @<attempt> must be the latest', async () => {
    const stages = (status: RunStep['status'], latestAttempt: number): RunStage[] => [
      {
        index: 0,
        when: [],
        steps: [
          stepView('build', { status, latestAttempt, attemptCount: latestAttempt }),
        ],
      },
    ];
    let polls = 0;
    const { fetch } = fakeFetch((req) => {
      if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
      if (req.path.startsWith('/api/events')) return events;
      polls += 1;
      return {
        body: run(7, 'Failed', {
          stages: stages(polls < 3 ? 'in-progress' : 'succeeded', 2),
        }),
      };
    });
    const rerun = await pl(['wait', 'run', 'alpha#7/build@2'], { fetch });
    expect(rerun.code).toBe(0);
    expect(rerun.stdout).toBe('alpha#7/build  succeeded\n');
    expect(polls).toBe(3);
    const stale = await pl(['wait', 'run', 'alpha#7/build@1'], { fetch });
    expect(stale.code).not.toBe(0);
    expect(stale.stderr).toContain('is at @2, not @1');

    const { fetch: failed } = fakeFetch((req) => {
      if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
      if (req.path.startsWith('/api/events')) return events;
      return { body: run(7, 'Failed', { stages: stages('pending', 0) }) };
    });
    const never = await pl(['wait', 'run', 'alpha#7/build'], { fetch: failed });
    expect(never.code).toBe(1);
    expect(never.stdout).toBe('alpha#7/build  pending (run Failed)\n');
  });

  test('a held run ends the wait with exit 4, unless a step is still running', async () => {
    const stages: RunStage[] = [
      {
        index: 0,
        when: [],
        steps: [
          stepView('deploy', { status: 'held', blocked: true }),
          stepView('verify', { status: 'pending', blocked: true }),
          stepView('side', { status: 'in-progress' }),
        ],
      },
    ];
    let polls = 0;
    const { fetch } = fakeFetch((req) => {
      if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
      if (req.path.startsWith('/api/events')) return events;
      polls += 1;
      const side =
        polls < 2
          ? stages
          : [{ index: 0, when: [], steps: [stepView('side', { status: 'succeeded' })] }];
      return { body: run(7, 'Running', { heldAt: 'deploy', stages: side }) };
    });
    const parallel = await pl(['wait', 'run', 'alpha#7/side'], { fetch });
    expect(parallel.code).toBe(0);
    expect(parallel.stdout).toBe('alpha#7/side  succeeded\n');

    const { fetch: heldFetch } = fakeFetch((req) => {
      if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
      if (req.path.startsWith('/api/events')) return events;
      return { body: run(7, 'Running', { heldAt: 'deploy', stages }) };
    });
    const whole = await pl(['wait', 'run', 'alpha#7'], { fetch: heldFetch });
    expect(whole.code).toBe(4);
    expect(whole.stdout).toBe('alpha#7  held at deploy\n');
    const later = await pl(['wait', 'run', 'alpha#7/verify'], { fetch: heldFetch });
    expect(later.code).toBe(4);
    expect(later.stdout).toBe('alpha#7/verify  held at deploy\n');
    const asked = await pl(['wait', 'run', 'alpha#7', '--until', 'held'], {
      fetch: heldFetch,
    });
    expect(asked.code).toBe(0);
  });

  test('a paused run waits while its stage deploys, then exits 4 once it stops at the barrier', async () => {
    const pausedAt = '2026-10-28T10:05:00Z';
    let polls = 0;
    const { fetch } = fakeFetch((req) => {
      if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
      if (req.path.startsWith('/api/events')) return events;
      polls += 1;
      const build = stepView('build', {
        status: polls < 2 ? 'in-progress' : 'succeeded',
      });
      const stages: RunStage[] = [
        { index: 0, when: [], steps: [build] },
        { index: 1, when: [], steps: [stepView('deploy')] },
      ];
      return { body: run(7, 'Running', { pausedAt, stages }) };
    });
    const whole = await pl(['wait', 'run', 'alpha#7'], { fetch });
    expect(polls).toBeGreaterThan(1);
    expect(whole.code).toBe(4);
    expect(whole.stdout).toBe('alpha#7  paused\n');

    let finishing = 0;
    const { fetch: lastStage } = fakeFetch((req) => {
      if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
      if (req.path.startsWith('/api/events')) return events;
      finishing += 1;
      const steps = [stepView('build', { status: 'succeeded' })];
      return {
        body: run(7, finishing < 2 ? 'Running' : 'Succeeded', {
          pausedAt: finishing < 2 ? pausedAt : null,
          stages: [{ index: 0, when: [], steps }],
        }),
      };
    });
    const last = await pl(['wait', 'run', 'alpha#7'], { fetch: lastStage });
    expect(last.code).toBe(0);
    expect(last.stdout).toBe('alpha#7  Succeeded\n');
  });

  test('wait push finds the run the push trigger recorded for the sha, however old', async () => {
    const queries: string[] = [];
    const { fetch } = fakeFetch((req) => {
      if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
      if (req.path.startsWith('/api/events')) return events;
      if (req.path.startsWith(`/api/pipelines/${ID}/runs?`)) {
        queries.push(req.path.slice(req.path.indexOf('?')));
        const filtered = req.path.includes('pushSha=abcdef');
        return {
          body: {
            items: filtered
              ? [run(3, 'Running', { input: {}, pushSha: 'abcdef1234' })]
              : [],
            offset: 0,
            limit: 1,
            totalCount: filtered ? 1 : 0,
          },
        };
      }
      if (req.path.endsWith('/runs/3'))
        return { body: run(3, 'Running', { input: {}, pushSha: 'abcdef1234' }) };
      return { status: 404 };
    });
    const started = await pl(['wait', 'push', 'alpha', 'ABCDEF', '--timeout', '2s'], {
      fetch,
    });
    expect(started.stdout).toBe('alpha#3\n');
    expect(started.code).toBe(0);
    expect(queries).toEqual(['?offset=0&limit=1&pushSha=abcdef']);
  });

  test('wait push finds the run by its input sha, prints its address, and reports a failed reconcile', async () => {
    let calls = 0;
    const { fetch } = fakeFetch((req) => {
      if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
      if (req.path.startsWith('/api/events')) return events;
      if (req.path.startsWith(`/api/pipelines/${ID}/runs?`))
        return {
          body: {
            items: [run(21, 'Running', { input: { sha: 'ffff' } }), run(20, 'Running')],
            offset: 0,
            limit: 15,
            totalCount: 2,
          },
        };
      if (req.path.endsWith('/runs/21'))
        return { body: run(21, 'Running', { input: { sha: 'ffff' } }) };
      if (req.path.endsWith('/runs/20'))
        return { body: run(20, ++calls > 1 ? 'Succeeded' : 'Running') };
      return { status: 404 };
    });
    const started = await pl(['wait', 'push', 'alpha', 'abcdef'], { fetch });
    expect(started.code).toBe(0);
    expect(started.stdout).toBe('alpha#20\n');
    const finished = await pl(
      ['wait', 'push', 'alpha', 'ABCDEF', '--until', 'finished'],
      { fetch },
    );
    expect(finished.code).toBe(0);
    expect(finished.stdout).toBe('alpha#20  Succeeded\n');
    expect(finished.stderr).toContain('alpha#20 is the run of abcdef');

    const { fetch: failing } = fakeFetch((req) => {
      if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
      if (req.path.startsWith('/api/events')) return events;
      if (req.path.startsWith(`/api/pipelines/${ID}/runs?`))
        return { body: { items: [], offset: 0, limit: 15, totalCount: 0 } };
      return {
        body: {
          result: 'Error',
          reconcileSha: 'abcdef999',
          problems: ['step x: image empty'],
          reconcileInProgress: false,
          lastReconciledSha: null,
          reconciledVersion: null,
          pending: null,
        },
      };
    });
    const failed = await pl(['wait', 'push', 'alpha', 'abcdef'], { fetch: failing });
    expect(failed.code).toBe(1);
    expect(failed.stdout).toBe('reconcile of abcdef failed: step x: image empty\n');
  });

  // No pause may outlive the wait: an armed timer keeps the process alive.
  test.each([
    [
      'run',
      ['wait', 'run', 'alpha#1'],
      `/api/pipelines/${ID}/runs/1`,
      { body: run(1, 'Running') },
      { body: run(1, 'Succeeded') },
      0,
      'alpha#1  Succeeded\n',
    ],
    [
      'push',
      ['wait', 'push', 'alpha', 'abcdef'],
      `/api/pipelines/${ID}/binding/status`,
      { body: { result: 'Success', reconcileInProgress: true, problems: [] } },
      {
        body: {
          result: 'Error',
          reconcileSha: 'abcdef999',
          reconcileInProgress: false,
          problems: ['step x: image empty'],
        },
      },
      1,
      'reconcile of abcdef failed: step x: image empty\n',
    ],
    [
      'reconcile',
      ['wait', 'reconcile', 'alpha', 'abcdef'],
      `/api/pipelines/${ID}/binding/status`,
      { body: { result: 'Success', reconcileInProgress: true, problems: [] } },
      {
        body: {
          result: 'Success',
          lastReconciledSha: 'abcdef9999',
          reconciledVersion: 3,
          reconcileInProgress: false,
          problems: [],
          pending: null,
        },
      },
      0,
      'alpha: abcdef9 applied (v3)\n',
    ],
    [
      'ci',
      ['wait', 'ci', 'alpha', '12'],
      `/api/pipelines/${ID}/ci/pulls/12`,
      { status: 404 },
      { body: { state: 'closed', latestRun: null, conflict: false } },
      1,
      'alpha #12  closed without a CI run\n',
    ],
  ] as const)(
    'wait %s ends its pause and its event stream as soon as it has the result',
    async (_, argv, checked, before, after, code, stdout) => {
      let paused!: () => void;
      const firstPause = new Promise<void>((resolve) => (paused = resolve));
      const pauses = new Set<object>();
      // Like a timer that only an abort disarms.
      const sleep = (_ms: number, signal?: AbortSignal) =>
        new Promise<void>((resolve) => {
          if (signal?.aborted) return resolve();
          const pause = {};
          pauses.add(pause);
          paused();
          signal?.addEventListener(
            'abort',
            () => {
              pauses.delete(pause);
              resolve();
            },
            { once: true },
          );
        });
      let checks = 0;
      const { fetch, requests } = fakeFetch((req) => {
        if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
        if (req.path.startsWith('/api/events'))
          return {
            stream: [firstPause.then(() => 'event: resync\ndata: {"type":"resync"}\n\n')],
          };
        if (req.path.startsWith(`/api/pipelines/${ID}/runs?`))
          return { body: { items: [], offset: 0, limit: 15, totalCount: 0 } };
        if (req.path === checked) return ++checks === 1 ? before : after;
        return { status: 404 };
      });

      const result = await pl([...argv], { fetch, sleep });

      expect({ code: result.code, stdout: result.stdout }).toEqual({ code, stdout });
      expect(checks).toBe(2);
      expect(pauses.size).toBe(0);
      const stream = requests.find((r) => r.path.startsWith('/api/events'))!;
      expect(stream.signal.aborted).toBe(true);
    },
  );

  test('a retryable failure is retried; --timeout gives up with 124', async () => {
    let calls = 0;
    const { fetch } = fakeFetch((req) => {
      if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
      if (req.path.startsWith('/api/events')) return events;
      return ++calls < 3
        ? { status: 503, body: { errors: [{ message: 'draining' }] } }
        : { body: run(5, 'Failed') };
    });
    const result = await pl(['wait', 'run', 'alpha#5'], { fetch });
    expect(result.code).toBe(1);
    expect(result.stdout).toBe('alpha#5  Failed\n');
    expect(result.stderr).toContain('server unavailable (draining); retrying');

    const { fetch: forever } = fakeFetch((req) => {
      if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
      if (req.path.startsWith('/api/events')) return events;
      return { body: run(5, 'Running') };
    });
    const timedOut = await pl(['wait', 'run', 'alpha#5', '--timeout', '0.05s'], {
      fetch: forever,
      sleep: (ms) => new Promise((r) => setTimeout(r, ms)),
    });
    expect(timedOut.code).toBe(124);
    expect(timedOut.stderr).toContain('Timed out after 0.05s (alpha#5: Running).');
  });
  test('wait rollback exits 0 when the rollback run succeeds, 1 when it fails or none ran', async () => {
    const latest = (status: string) => ({
      number: 7,
      status,
      cut: {
        id: 'c',
        systemName: 'beta',
        displayName: null,
        versionNumber: 1,
        steps: [],
      },
      startedBy: null,
      createdAt: '2026-12-16T00:00:00Z',
      steps: [
        {
          step: 'deploy-beta',
          action: 'rerun',
          current: 6,
          target: 5,
          status: 'Succeeded',
        },
      ],
      reverts: [6],
    });
    const serve = (body: unknown) =>
      fakeFetch((req) => {
        if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
        if (req.path.startsWith('/api/events')) return events;
        if (req.path === `/api/pipelines/${ID}/rollback`) return { body };
        return { status: 404, body: { title: 'not found' } };
      });
    const ok = await pl(['wait', 'rollback', 'alpha'], {
      fetch: serve({ latest: latest('Succeeded') }).fetch,
    });
    expect(ok.code).toBe(0);
    expect(ok.stdout).toBe('alpha#7  rolled back\n');
    const failed = await pl(['wait', 'rollback', 'alpha'], {
      fetch: serve({ latest: latest('Failed') }).fetch,
    });
    expect(failed.code).toBe(1);
    expect(failed.stdout).toContain(
      "alpha#7  rollback Failed; the cut stage's steps stay blocked (plan again with `pl rollback alpha --until-stage beta --build 5`)\n",
    );
    const none = await pl(['wait', 'rollback', 'alpha'], {
      fetch: serve({ latest: null }).fetch,
    });
    expect(none.code).toBe(1);
    expect(none.stdout).toContain('no rollback has run');
  });
});
