import { describe, expect, test } from 'vitest';
import type { Run, RunSummary } from '@olve/api';
import {
  canPause,
  canUnpause,
  heldBeforeSteps,
  pauseConfirm,
  pausedBy,
  shownStatus,
  unpauseConfirm,
} from '../src/model/pause.js';

const run = (o: Partial<RunSummary> = {}): RunSummary => ({
  id: '00000000-0000-0000-0000-000000000001',
  number: 44,
  status: 'Running',
  triggerKind: 'Push',
  versionNumber: 7,
  versionStamp: '2027.01.02.44',
  createdAt: '2027-01-02T10:00:00Z',
  finishedAt: null,
  heldAt: null,
  supersededByNumber: null,
  rerunOfNumber: null,
  ...o,
});
const paused = (o: Partial<RunSummary> = {}) =>
  run({ pausedAt: '2027-01-02T10:05:00Z', pausedBy: 'oliver', pausedStage: 2, ...o });

const stage = (
  index: number,
  displayName: string | null,
  systemName: string | null,
  steps: string[] = [],
) => ({
  index,
  displayName,
  systemName,
  when: [],
  steps: steps.map((name) => ({ name })),
});
const beta = stage(1, 'Beta', 'beta');
const smoke = stage(2, null, 'smoke');
const prod = stage(3, 'Prod', 'prod', ['deploy-prod', 'publish-sdk']);

describe('what a run shows and offers', () => {
  test.each([
    ['running, unpaused, executing', run(), true, 'Running', true, false],
    ['running, unpaused, between steps', run(), false, 'Running', false, false],
    ['paused, its stage still runs', paused(), true, 'Running', false, true],
    ['paused, nothing runs', paused(), false, 'paused', false, true],
    ['paused and failed', paused({ status: 'Failed' }), false, 'Failed', false, true],
    [
      'a rollback run',
      run({ rollback: { cut: {} as never, reverts: [] } }),
      true,
      'Running',
      false,
      false,
    ],
    [
      'superseded keeps no pause to lift',
      paused({ status: 'Superseded' }),
      false,
      'Superseded',
      false,
      false,
    ],
  ])('%s', (_, r, executing, status, pause, unpause) => {
    expect(shownStatus(r, executing)).toBe(status);
    expect(canPause(r, executing)).toBe(pause);
    expect(canUnpause(r)).toBe(unpause);
  });
});

describe('who paused it', () => {
  test.each([
    [paused(), 'by oliver'],
    [paused({ pausedBy: null, pausedByRollback: 47 }), 'by rollback run #47'],
    [paused({ pausedBy: null }), ''],
  ])('%#', (r, text) => expect(pausedBy(r)).toBe(text));
});

describe('confirm texts', () => {
  test.each([
    [
      pauseConfirm(46, beta, smoke),
      "Pause run #46? Beta's steps finish, but smoke won't start until you unpause it.",
    ],
    [
      pauseConfirm(46, null, null),
      'Pause run #46? Its current stage finishes, but no later stage starts until you unpause it.',
    ],
    [
      unpauseConfirm(paused(), smoke, prod, false),
      'Unpause run #44? Prod starts right away: deploy-prod and publish-sdk.',
    ],
    [
      unpauseConfirm(paused({ number: 45 }), beta, smoke, true),
      "Unpause run #45? It goes on to smoke once Beta's steps finish.",
    ],
    [
      unpauseConfirm(paused({ status: 'Failed', number: 45 }), beta, smoke, false),
      'Unpause run #45? A rerun of it then carries on past Beta.',
    ],
    [
      unpauseConfirm(paused(), null, null, false),
      'Unpause run #44? It carries on with its next stage.',
    ],
  ])('%#', (actual, expected) => expect(actual).toBe(expected));
});

test("the steps a paused run won't start name it", () => {
  const runs = [
    { number: 44, pausedStage: 2, stages: [beta, smoke, prod] },
    {
      number: 45,
      pausedStage: 1,
      stages: [beta, stage(2, null, 'smoke', ['smoke-beta']), prod],
    },
  ] as unknown as Run[];
  expect([...heldBeforeSteps(runs)]).toEqual([
    ['deploy-prod', [44]],
    ['publish-sdk', [44]],
    ['smoke-beta', [45]],
  ]);
});
