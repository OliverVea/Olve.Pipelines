import { describe, expect, test } from 'bun:test';
import { stepImage } from '../src/dev/images';
import type { DevStep, Json } from '../src/dev/manifest';
import { renderManifest } from '../src/dev/render';
import { parseManifest } from '../src/dev/manifest';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';

const DIGEST = `sha256:${'0123456789abcdef'.repeat(4)}`;
const step = (imageFrom?: string): DevStep => ({
  name: 'test',
  kind: 'custom',
  image: imageFrom === undefined ? 'alpine:3.22' : '',
  ...(imageFrom !== undefined ? { imageFrom } : {}),
  output: null,
  secrets: [],
  input: {},
  optionalInputs: {},
  isFailureHandler: false,
  externalInputs: {},
  preflight: false,
  cellsInputs: {},
});
const build = (image: Json): Json => ({ build: image });

describe('stepImage (the service rule, StepImages.Resolve)', () => {
  test.each([
    [
      'tag and digest',
      build({
        repository: 'registry.ovea.pro/olve-trains-build',
        tag: 'src-1a2b',
        digest: DIGEST,
      }),
      `registry.ovea.pro/olve-trains-build:src-1a2b@${DIGEST}`,
    ],
    [
      'a tag that is not a tag',
      build({ repository: 'ghcr.io/o/x', tag: '-bad tag', digest: DIGEST }),
      `ghcr.io/o/x@${DIGEST}`,
    ],
    [
      'no tag',
      build({ repository: 'ghcr.io/o/x', digest: DIGEST }),
      `ghcr.io/o/x@${DIGEST}`,
    ],
  ])('%s', (_name, input, expected) =>
    expect(stepImage(step('build'), input)).toBe(expected),
  );

  test.each([
    ['no such input', { other: {} }, "input 'build' of step 'test' is not an image"],
    [
      'not an object',
      build('ghcr.io/o/x'),
      "input 'build' of step 'test' is not an image",
    ],
    [
      'no digest',
      build({ repository: 'ghcr.io/o/x', tag: 'v1' }),
      "input 'build' of step 'test' has no sha256 digest",
    ],
    [
      'a digest that is not sha256',
      build({ repository: 'ghcr.io/o/x', tag: 'v1', digest: 'sha256:ABC' }),
      "input 'build' of step 'test' has no sha256 digest",
    ],
    [
      'no repository',
      build({ repository: '', tag: 'v1', digest: DIGEST }),
      "input 'build' of step 'test' has no repository",
    ],
  ])('refuses %s', (_name, input, message) =>
    expect(() => stepImage(step('build'), input as Json)).toThrow(message),
  );

  test('a fixed image is used as written, whatever the input', () =>
    expect(stepImage(step(), null)).toBe('alpine:3.22'));
});

test('describe shows a step with imageFrom as from input <key>', () => {
  const text = readFileSync(join(import.meta.dir, 'fixtures/demo.manifest.json'), 'utf8');
  const m = parseManifest(text.replace('"image": "alpine"', '"imageFrom": "source"'));
  const lines: string[] = [];
  renderManifest((l) => lines.push(l), m);
  expect(lines).toContain(
    '  1.  src                  from input source -> Source  [secrets: TOKEN]',
  );
});
