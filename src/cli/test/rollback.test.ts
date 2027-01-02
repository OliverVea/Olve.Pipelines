import { describe, expect, test } from 'bun:test';
import type {
  Pipeline,
  RollbackCandidate,
  RollbackPreview,
  RollbackRun,
} from '@olve/api';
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
  steps: ['deploy-beta', 'smoke-beta'],
};

const preview: RollbackPreview = {
  cut,
  target: 15,
  steps: [
    { step: 'build', stage: 'build', action: 'reuse', publishes: false },
    { step: 'deploy-beta', stage: 'beta', action: 'rerun', publishes: false },
    { step: 'publish-cli', stage: 'publish', action: 'rollbackAction', publishes: false },
    { step: 'deploy-prod', stage: 'prod', action: 'firstRun', publishes: false },
    { step: 'publish-chart', stage: 'publish', action: 'firstRun', publishes: true },
  ],
  pauses: [17],
};

const started: RollbackRun = {
  number: 18,
  status: 'Running',
  cut,
  target: 15,
  paused: [17],
  heldAt: null,
  startedBy: 'oliver',
  createdAt: '2027-01-02T10:00:00Z',
  finishedAt: null,
};

const candidate = (run: number, commit: string | null): RollbackCandidate => ({
  id: `00000000-0000-0000-0000-0000000000${run}`,
  run,
  versionStamp: `2027.01.01.${run}`,
  status: 'Succeeded',
  commit,
  createdAt: '2027-01-01T10:00:00Z',
  finishedAt: '2027-01-01T11:00:00Z',
});

function server(refusal?: string) {
  return fakeFetch((req) => {
    if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
    if (req.path.startsWith(`/api/pipelines/${ID}/rollback/builds`))
      return { body: slice([candidate(16, 'abcdef0123'), candidate(15, null)]) };
    if (req.path.startsWith(`/api/pipelines/${ID}/rollback/preview`))
      return refusal
        ? { status: 409, body: { title: 'Conflict', status: 409, detail: refusal } }
        : { body: preview };
    if (req.path === `/api/pipelines/${ID}/rollback` && req.method === 'POST')
      return { body: started };
    if (req.path === `/api/pipelines/${ID}/rollback`)
      return { body: { latest: { ...started, heldAt: 'summary' } } };
    return { status: 404, body: { title: 'not found' } };
  });
}

const rollBack = ['rollback', 'alpha', '--until-stage', 'beta', '--build', '15'];

describe('rollback', () => {
  // Catches: a rollback that starts without saying what it runs, or leaves the operator without the way back.
  test('with --yes, shows what runs, rolls back and says how to unblock and unpause', async () => {
    const { fetch, requests } = server();
    const result = await pl([...rollBack, '--yes'], { fetch });

    expect(result.code).toBe(0);
    expect(requests.find((r) => r.path.includes('/rollback/preview'))!.path).toBe(
      `/api/pipelines/${ID}/rollback/preview?untilStage=beta&build=15`,
    );
    expect(result.stdout).toMatch(/build\s+build\s+reuse\s+its output is reused/);
    expect(result.stdout).toMatch(
      /prod\s+deploy-prod\s+firstRun\s+runs for the first time/,
    );
    expect(result.stdout).toMatch(
      /publish-cli\s+rollbackAction\s+runs its rollback action/,
    );
    expect(result.stdout).toMatch(
      /publish-chart\s+firstRun\s+runs for the first time: it publishes/,
    );
    expect(requests.find((r) => r.method === 'POST')!.body).toEqual({
      untilStage: 'beta',
      build: 15,
    });
    expect(result.stdout).toContain(
      'Started rollback run alpha#18: build #15 from stage beta on.',
    );
    expect(result.stdout).toContain('  pl step unblock "alpha/deploy-beta"\n');
    expect(result.stdout).toContain('  pl step unblock "alpha/smoke-beta"\n');
    expect(result.stdout).toContain(
      'Paused #17; each goes on once unpaused:\n  pl run unpause alpha#17\n',
    );
    expect(result.stdout).toContain('pl wait rollback alpha');
  });

  test('asks before rolling back, naming the block and the pauses; a no changes nothing', async () => {
    const { fetch, requests } = server();
    const asked: string[] = [];
    const result = await pl(rollBack, {
      fetch,
      stdinIsTerminal: true,
      prompt: async (text) => {
        asked.push(text);
        return 'n';
      },
    });
    expect(result.code).not.toBe(0);
    expect(asked[0]).toBe(
      "Block stage beta's steps (deploy-beta, smoke-beta), pause #17 and deploy #15 from stage beta on? [y/N] ",
    );
    expect(requests.some((r) => r.method === 'POST')).toBe(false);
  });

  test('without a terminal or --yes it changes nothing', async () => {
    const { fetch, requests } = server();
    const result = await pl(rollBack, { fetch, stdinIsTerminal: false });
    expect(result.code).not.toBe(0);
    expect(result.stderr).toContain('--yes');
    expect(requests.some((r) => r.method === 'POST')).toBe(false);
  });

  test('a refusal is printed with its reason and changes nothing', async () => {
    const reason =
      "Build #15 didn't finish step 'test' before stage 'beta': it is failed.";
    const { fetch, requests } = server(reason);
    const result = await pl([...rollBack, '--yes'], { fetch });
    expect(result.code).not.toBe(0);
    expect(result.stderr).toContain(reason);
    expect(requests.some((r) => r.method === 'POST')).toBe(false);
  });

  test('--dry-run prints the preview and changes nothing; bad arguments are usage errors', async () => {
    const { fetch, requests } = server();
    const dry = await pl([...rollBack, '--dry-run', '--json'], {
      fetch,
      stdinIsTerminal: false,
    });
    expect(dry.code).toBe(0);
    expect(JSON.parse(dry.stdout).steps).toHaveLength(5);
    expect(requests.some((r) => r.method === 'POST')).toBe(false);
    const swallowed = await pl(
      ['rollback', 'alpha', '--until-stage', '--profile', 'beta'],
      { fetch },
    );
    expect(swallowed.code).toBe(2);
    expect(swallowed.stderr).toContain("Option '--until-stage' requires a value.");
    expect((await pl(['rollback', 'alpha', '--until-stage', ''], { fetch })).code).toBe(
      2,
    );
    expect(
      (
        await pl(['rollback', 'alpha', '--until-stage', 'beta', '--build', '2.0'], {
          fetch,
        })
      ).code,
    ).toBe(2);
    const yes = await pl(['rollback', 'alpha', '--until-stage', 'beta', '--yes'], {
      fetch,
    });
    expect(yes.code).toBe(2);
    expect(yes.stderr).toContain('--yes needs --build');
  });

  // Catches: a rollback without --build that changes something, or gives no way to pick a build.
  test('without --build it lists the builds to pick from and changes nothing', async () => {
    const { fetch, requests } = server();
    const result = await pl(['rollback', 'alpha', '--until-stage', 'beta'], {
      fetch,
      stdinIsTerminal: false,
    });
    expect(result.code).toBe(0);
    expect(requests.find((r) => r.path.includes('/rollback/builds'))!.path).toBe(
      `/api/pipelines/${ID}/rollback/builds?untilStage=beta`,
    );
    expect(result.stdout).toMatch(/#16\s+Succeeded\s+abcdef0\s+2027\.01\.01\.16/);
    expect(result.stdout).toMatch(/#15\s+Succeeded\s+-\s+2027\.01\.01\.15/);
    expect(result.stdout).toContain(
      'Pick one: pl rollback alpha --until-stage beta --build <build>',
    );
    expect(requests.some((r) => r.method === 'POST')).toBe(false);
  });

  test('without a stage it shows the latest rollback run and what holds it', async () => {
    const { fetch } = server();
    const result = await pl(['rollback', 'alpha'], { fetch });
    expect(result.code).toBe(0);
    expect(result.stdout).toMatch(
      /alpha#18\s+Running\s+rollback until beta to #15\s+by oliver/,
    );
    expect(result.stdout).toContain("Held at blocked step 'summary'.");
    expect(result.stdout).toContain('Paused #17 when it started.');
  });
});
