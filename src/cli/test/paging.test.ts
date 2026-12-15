import { describe, expect, test } from 'bun:test';
import type { Pipeline, PipelineSecret } from '@olve/api';
import { pageAll } from '@olve/client';
import { ID, fakeFetch, health, onPath, pl, slice } from './helpers';

const alpha = {
  id: ID,
  name: 'alpha',
  description: null,
  repo: null,
  health: health(),
  stages: [],
} satisfies Pipeline;

const secret = (name: string): PipelineSecret => ({
  id: name,
  name,
  description: null,
  declaredBy: ['build'],
  isSet: true,
  expiresAt: null,
});

/** A paged secrets list that gains `added` at its head after the first page was read. */
function shifting(names: string[], added: string) {
  let served = 0;
  return fakeFetch((req) => {
    if (onPath(req, '/api/pipelines')) return { body: slice([alpha]) };
    const url = new URL(`https://x${req.path}`);
    const offset = Number(url.searchParams.get('offset') ?? 0);
    const limit = Number(url.searchParams.get('limit') ?? 100);
    const list = served++ === 0 ? names : [added, ...names];
    return {
      body: slice(list.slice(offset, offset + limit).map(secret), offset, list.length),
    };
  });
}

describe('paged lists', () => {
  test('--all reads every page and keeps each item once while the list shifts', async () => {
    const { fetch, requests } = shifting(['B', 'C', 'D', 'E', 'F'], 'A');
    const out = await pl(['secret', 'list', 'alpha', '--all', '--limit', '2', '--json'], {
      fetch,
    });
    expect(out.code).toBe(0);
    const read = JSON.parse(out.stdout);
    expect(read.items.map((s: PipelineSecret) => s.name)).toEqual([
      'B',
      'C',
      'D',
      'E',
      'F',
    ]);
    expect(read.totalCount).toBe(5);
    // A page started over at the item the shift pushed back; the list's new length decides the end.
    expect(requests.filter((r) => r.path.includes('/secrets')).length).toBe(3);
  });

  test('one page names the next --offset', async () => {
    const { fetch, requests } = shifting(['B', 'C', 'D'], 'A');
    const out = await pl(['secret', 'list', 'alpha', '--limit', '2'], { fetch });
    expect(out.code).toBe(0);
    expect(requests.at(-1)!.path).toBe(`/api/pipelines/${ID}/secrets?limit=2`);
    expect(out.stdout).toContain('1-2 of 3 secret(s) · next: --offset 2');
  });

  test('a page that shows the whole list has no footer', async () => {
    const { fetch } = shifting(['B'], 'A');
    const out = await pl(['secret', 'list', 'alpha'], { fetch });
    expect(out.stdout).not.toContain(' of ');
  });

  test('--all with --offset, and a --limit over 500, are refused', async () => {
    const { fetch } = shifting(['B'], 'A');
    const both = await pl(['secret', 'list', 'alpha', '--all', '--offset', '2'], {
      fetch,
    });
    expect(both.code).not.toBe(0);
    expect(both.stderr).toContain('--all reads from the start');
    const big = await pl(['pipeline', 'list', '--limit', '501'], { fetch });
    expect(big.stderr).toContain('--limit must be an integer from 1 to 500');
  });

  test('--page and --offset are not mixed', async () => {
    const { fetch } = shifting(['B'], 'A');
    const out = await pl(['run', 'list', 'alpha', '--page', '1', '--offset', '3'], {
      fetch,
    });
    expect(out.stderr).toContain('older form of --offset and --limit');
  });
});

describe('pageAll', () => {
  test('stops at totalCount, at an empty page, and throws a failed page', async () => {
    const pages: { offset: number; limit?: number }[] = [];
    const items = [];
    for await (const item of pageAll(
      async (page) => {
        pages.push(page);
        const all = [{ id: 1 }, { id: 2 }, { id: 3 }];
        return { data: slice(all.slice(page.offset, page.offset + 2), page.offset, 3) };
      },
      { limit: 2 },
    ))
      items.push(item);
    expect(items).toEqual([{ id: 1 }, { id: 2 }, { id: 3 }]);
    expect(pages).toEqual([
      { offset: 0, limit: 2 },
      { offset: 2, limit: 2 },
    ]);
    const failing = pageAll(async () => ({ error: new Error('boom') }));
    await expect(failing.next()).rejects.toThrow('boom');
  });
});
