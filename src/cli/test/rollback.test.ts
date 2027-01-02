import { describe, expect, test } from 'bun:test';
import type { Pipeline, RollbackPlan } from '@olve/api';
import { ID, fakeFetch, health, onPath, pl, slice } from './helpers';

const alpha = {
  id: ID,
  name: 'alpha',
  description: null,
  repo: null,
  health: health(),
  stages: [],
} satisfies Pipeline;

const cut = {
  id: '22222222-2222-2222-2222-222222222222',
  systemName: 'beta',
  displayName: null,
  versionNumber: 4,
  steps: ['deploy-beta'],
};

const plan = (extra: Partial<RollbackPlan> = {}): RollbackPlan => ({
  cut,
  build: 11,
  stages: [
    {
      stage: { id: cut.id, systemName: 'beta', displayName: null },
      current: 12,
      target: 11,
      reason: null,
      steps: [],
    },
    {
      stage: {
        id: '33333333-3333-3333-3333-333333333333',
        systemName: 'prod',
        displayName: null,
      },
      current: 11,
      target: null,
      reason: 'already on #11',
      steps: [],
    },
  ],
  order: [
    {
      step: 'smoke-beta',
      action: 'override',
      current: 12,
      attempted: null,
      target: 11,
      commit: null,
      problem: null,
    },
    {
      step: 'deploy-beta',
      action: 'rerun',
      current: 12,
      attempted: 13,
      target: 11,
      commit: 'abcdef0123',
      problem: null,
    },
  ],
  reverts: [12, 13],
  candidates: [],
  refusals: [],
  warnings: [],
  ...extra,
});

function server(p: RollbackPlan, outcome = 'started') {
  return fakeFetch((req) => {
    if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
    if (req.path.startsWith(`/api/pipelines/${ID}/rollback/plan`)) return { body: p };
    if (req.path === `/api/pipelines/${ID}/rollback` && req.method === 'POST')
      return {
        body: { outcome, plan: p, ...(outcome === 'started' ? { run: 14 } : {}) },
      };
    return { status: 404, body: { title: 'not found' } };
  });
}

describe('rollback', () => {
  test('prints the plan, and with --yes executes it with the steps it showed', async () => {
    const { fetch, requests } = server(plan());
    const result = await pl(
      ['rollback', 'alpha', '--until-stage', 'beta', '--build', '11', '--yes'],
      {
        fetch,
      },
    );
    expect(result.code).toBe(0);
    expect(requests.find((r) => r.path.includes('/rollback/plan'))!.path).toBe(
      `/api/pipelines/${ID}/rollback/plan?untilStage=beta&build=11`,
    );
    expect(result.stdout).toMatch(/beta\s+#12\s+#11/);
    expect(result.stdout).toMatch(/prod\s+#11\s+unchanged\s+already on #11/);
    expect(result.stdout).toMatch(/smoke-beta\s+override\s+#12\s+#11/);
    expect(result.stdout).toMatch(
      /deploy-beta\s+rerun\s+#12 \(tried #13\)\s+#11\s+abcdef0/,
    );
    const execute = requests.find((r) => r.method === 'POST')!;
    expect(execute.body).toEqual({
      untilStage: 'beta',
      build: 11,
      steps: [
        { step: 'smoke-beta', current: 12, target: 11 },
        { step: 'deploy-beta', current: 12, target: 11 },
      ],
    });
    expect(result.stdout).toContain('Started rollback run alpha#14');
  });

  // Catches: a rollback that blocked its cut stage's steps without saying which, or how to lift them.
  test('after executing, names the blocked steps and how to lift each', async () => {
    const twoSteps = { ...cut, steps: ['deploy-beta', 'smoke-beta'] };
    const { fetch } = server(plan({ cut: twoSteps }));
    const result = await pl(
      ['rollback', 'alpha', '--until-stage', 'beta', '--build', '11', '--yes'],
      {
        fetch,
      },
    );
    expect(result.code).toBe(0);
    expect(result.stdout).toContain(
      'Blocked the steps of stage beta: deploy-beta, smoke-beta.',
    );
    expect(result.stdout).toContain('  pl step unblock "alpha/deploy-beta"\n');
    expect(result.stdout).toContain('  pl step unblock "alpha/smoke-beta"\n');
    expect(result.stdout).not.toContain('pl unblock');
  });

  test('asks before executing, and a no changes nothing', async () => {
    const { fetch, requests } = server(plan());
    const asked: string[] = [];
    const result = await pl(
      ['rollback', 'alpha', '--until-stage', 'beta', '--build', '11'],
      {
        fetch,
        stdinIsTerminal: true,
        prompt: async (text) => {
          asked.push(text);
          return 'n';
        },
      },
    );
    expect(result.code).not.toBe(0);
    expect(asked[0]).toContain("Block stage beta's steps (deploy-beta) and roll back?");
    expect(requests.some((r) => r.method === 'POST')).toBe(false);
  });

  test('without a terminal or --yes it refuses to execute', async () => {
    const { fetch, requests } = server(plan());
    const result = await pl(
      ['rollback', 'alpha', '--until-stage', 'beta', '--build', '11'],
      {
        fetch,
        stdinIsTerminal: false,
      },
    );
    expect(result.code).not.toBe(0);
    expect(result.stderr).toContain('--yes');
    expect(requests.some((r) => r.method === 'POST')).toBe(false);
  });

  test('a refused plan asks whether to block anyway, and exits 1 after blocking', async () => {
    const refused = plan({
      order: [],
      reverts: [],
      refusals: [
        "'deploy-prod' can't go back to #11: build #11 never ran it successfully",
      ],
    });
    const { fetch } = server(refused, 'refused');
    const asked: string[] = [];
    const result = await pl(
      ['rollback', 'alpha', '--until-stage', 'beta', '--build', '11'],
      {
        fetch,
        stdinIsTerminal: true,
        prompt: async (text) => {
          asked.push(text);
          return 'y';
        },
      },
    );
    expect(asked[0]).toContain("Block stage beta's steps (deploy-beta) anyway");
    expect(result.stdout).toContain('build #11 never ran it successfully');
    expect(result.stdout).toContain('pl step unblock "alpha/deploy-beta"');
    expect(result.code).toBe(1);
  });

  test('the plan names a step that cannot be rerun, and why', async () => {
    const problem = "its image 'image' is a built image tarball, not a registry digest";
    const refused = plan({
      order: [
        {
          step: 'deploy-beta',
          action: 'rerun',
          current: 12,
          attempted: null,
          target: 11,
          commit: null,
          problem,
        },
      ],
      refusals: [`'deploy-beta' can't go back to #11: ${problem}`],
    });
    const { fetch, requests } = server(refused, 'refused');
    const result = await pl(
      ['rollback', 'alpha', '--until-stage', 'beta', '--build', '11'],
      {
        fetch,
        stdinIsTerminal: true,
        prompt: async () => 'n',
      },
    );
    expect(result.stdout).toMatch(
      /deploy-beta\s+rerun\s+#12\s+#11\s+-\s+its image 'image' is a built/,
    );
    expect(result.stdout).toContain('Refused (nothing would be rerun)');
    expect(requests.some((r) => r.method === 'POST')).toBe(false);
  });

  test('the plan shows warnings, and a stage by its display and system name', async () => {
    const warned = plan({
      warnings: [
        "secret REGISTRY_PASSWORD is not set: 'deploy-beta' roll back without it, as runs do while it is unset",
      ],
    });
    warned.stages[0]!.stage.displayName = 'Beta';
    const { fetch } = server(warned);
    const result = await pl(
      ['rollback', 'alpha', '--until-stage', 'beta', '--build', '11'],
      {
        fetch,
        stdinIsTerminal: true,
        prompt: async () => 'n',
      },
    );
    expect(result.stdout).toMatch(/Beta \(beta\)\s+#12\s+#11/);
    expect(result.stdout).toContain('Warnings:');
    expect(result.stdout).toContain('secret REGISTRY_PASSWORD is not set');
  });

  test('--dry-run prints the plan and changes nothing; a missing --until-stage value is a usage error', async () => {
    const { fetch, requests } = server(plan());
    const dry = await pl(
      [
        'rollback',
        'alpha',
        '--until-stage',
        'beta',
        '--build',
        '11',
        '--dry-run',
        '--json',
      ],
      {
        fetch,
        stdinIsTerminal: false,
      },
    );
    expect(dry.code).toBe(0);
    expect(JSON.parse(dry.stdout).order).toHaveLength(2);
    expect(requests.some((r) => r.method === 'POST')).toBe(false);
    const swallowed = await pl(
      ['rollback', 'alpha', '--until-stage', '--profile', 'beta'],
      {
        fetch,
      },
    );
    expect(swallowed.code).toBe(2);
    expect(swallowed.stderr).toContain("Option '--until-stage' requires a value.");
    const empty = await pl(['rollback', 'alpha', '--until-stage', ''], { fetch });
    expect(empty.code).toBe(2);
    const decimal = await pl(
      ['rollback', 'alpha', '--until-stage', 'beta', '--build', '2.0'],
      {
        fetch,
      },
    );
    expect(decimal.code).toBe(2);
  });
  // Catches: a rollback without --build that changes something, or that gives no way to pick a build.
  test('without --build it lists the builds to pick from and changes nothing', async () => {
    const listing = plan({
      build: null,
      stages: [],
      order: [],
      reverts: [],
      candidates: [
        {
          run: 12,
          versionStamp: 'v4',
          commit: 'abcdef0123',
          deployedAt: '2026-12-16T10:00:00Z',
        },
        { run: 9, versionStamp: 'v4', commit: null, deployedAt: '2026-12-15T10:00:00Z' },
      ],
    });
    const { fetch, requests } = server(listing);
    const result = await pl(['rollback', 'alpha', '--until-stage', 'beta'], {
      fetch,
      stdinIsTerminal: false,
    });
    expect(result.code).toBe(0);
    expect(requests.find((r) => r.path.includes('/rollback/plan'))!.path).toBe(
      `/api/pipelines/${ID}/rollback/plan?untilStage=beta`,
    );
    expect(result.stdout).toMatch(/#12\s+abcdef0\s+v4/);
    expect(result.stdout).toMatch(/#9\s+-\s+v4/);
    expect(result.stdout).toContain(
      'Pick one: pl rollback alpha --until-stage beta --build <build>',
    );
    expect(requests.some((r) => r.method === 'POST')).toBe(false);
  });

  test('--yes without --build is a usage error', async () => {
    const { fetch, requests } = server(plan());
    const result = await pl(['rollback', 'alpha', '--until-stage', 'beta', '--yes'], {
      fetch,
    });
    expect(result.code).toBe(2);
    expect(result.stderr).toContain('--yes needs --build');
    expect(requests.some((r) => r.path.includes('/rollback'))).toBe(false);
  });
});
