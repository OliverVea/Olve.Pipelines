import { describe, expect, test } from 'bun:test';
import { nextVersion, prereleaseLine } from '../npm';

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

describe('nextVersion', () => {
  const rows: [string, string, string[], string | null][] = [
    [
      'the next free N of the line',
      '2.0.0-beta.9',
      ['2.0.0-beta.9', '2.0.0-beta.11'],
      '2.0.0-beta.12',
    ],
    [
      'a bump above the line as it is',
      '2.0.0-beta.13',
      ['2.0.0-beta.11'],
      '2.0.0-beta.13',
    ],
    ['the first of a new line', '2.1.0-beta.0', ['2.0.0-beta.11'], '2.1.0-beta.0'],
    ['a release not on npm', '2.0.0', ['2.0.0-beta.11'], '2.0.0'],
    ['a release already on npm: none', '2.0.0', ['2.0.0'], null],
  ];
  test.each(rows)('%s', (_, repo, published, expected) => {
    expect(nextVersion(repo, published)).toBe(expected);
  });
});
