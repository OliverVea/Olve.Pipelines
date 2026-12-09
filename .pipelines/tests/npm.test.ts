import { describe, expect, test } from 'bun:test';
import { prereleaseLine } from '../npm';

describe('prereleaseLine', () => {
  test('the highest published number of the same line', () => {
    expect(
      prereleaseLine('2.0.0-beta.9', [
        '2.0.0-beta.1',
        '2.0.0-beta.12',
        '2.0.0-beta.3',
        '2.1.0-beta.40',
        '1.9.0',
      ]),
    ).toEqual({ prefix: '2.0.0-beta.', ours: 9, highest: 12 });
  });
  test('nothing of the line on npm', () => {
    expect(prereleaseLine('2.0.0-beta.9', ['1.0.0'])).toEqual({
      prefix: '2.0.0-beta.',
      ours: 9,
      highest: null,
    });
  });
  test('a version that is not a numbered prerelease', () => {
    expect(prereleaseLine('2.0.0', ['2.0.0'])).toBeNull();
  });
});
