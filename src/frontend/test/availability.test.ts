import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import type { PipelineDisabled } from '@olve/api';
import { disabledText, skippedText } from '../src/model/availability.js';

const now = new Date('2026-12-05T12:00:00Z');

const disabled = (overrides: Partial<PipelineDisabled> = {}): PipelineDisabled => ({
  reason: "Parked while it isn't being developed",
  by: 'oliver',
  at: '2026-12-03T12:00:00Z',
  enableAt: null,
  skippedCount: 0,
  skipped: [],
  ...overrides,
});

describe('disabledText', () => {
  beforeEach(() => vi.useFakeTimers({ now }));
  afterEach(() => vi.useRealTimers());

  test('names who, when and why, and until someone enables it', () =>
    expect(disabledText(disabled(), now)).toBe(
      "Disabled by oliver 2 days ago: Parked while it isn't being developed. Until someone enables it.",
    ));

  test('says when it enables itself', () =>
    expect(disabledText(disabled({ enableAt: '2027-02-01T12:00:00Z' }), now)).toMatch(
      /Enables 1 Feb 2027 \d\d:00 \(in 58 days\)\.$/,
    ));
});

describe('skippedText', () => {
  beforeEach(() => vi.useFakeTimers({ now }));
  afterEach(() => vi.useRealTimers());

  test('nothing skipped is no line', () => expect(skippedText(disabled())).toBeNull());

  test.each([
    [
      'the newest push: its commit and when',
      3,
      {
        kind: 'push',
        trigger: 'push',
        at: '2026-12-05T11:48:00Z',
        detail: '4f2a9c1abcdef',
      },
      '3 triggers skipped while disabled (newest: push 4f2a9c1, 12 minutes ago). They are not replayed.',
    ],
    [
      'a trigger whose name is not its kind',
      1,
      { kind: 'poll', trigger: 'release', at: '2026-12-05T09:00:00Z', detail: 'v2' },
      "1 trigger skipped while disabled (newest: poll 'release' v2, 3 hours ago). They are not replayed.",
    ],
    [
      'a queued start: no name, no detail',
      2,
      { kind: 'queued', trigger: null, at: '2026-12-04T12:00:00Z', detail: null },
      '2 triggers skipped while disabled (newest: queued, 1 day ago). They are not replayed.',
    ],
  ] as const)('%s', (_, skippedCount, newest, text) =>
    expect(skippedText(disabled({ skippedCount, skipped: [{ ...newest }] }))).toBe(text),
  );
});
