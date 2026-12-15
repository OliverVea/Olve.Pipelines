import { readAll, type Slice } from '@olve/client';
import type { Args } from './args';
import { CliError } from './errors';

/** The page size `--all` and whole-list reads ask for: the server's maximum. */
export const ALL_PAGE = 500;

export const MAX_INT = 2_147_483_647;

/** The options and flag of a paged list command. */
export const PAGING_OPTIONS = ['limit', 'offset'] as const;
export const PAGING_FLAGS = ['all'] as const;

/** The help lines of the paging options; `size` is the list's default page size. */
export const pagingHelp = (noun: string, size: number) =>
  `  --limit <n>    ${noun} per page (default ${size}, at most 500)
  --offset <n>   Skip the first n (default 0); the footer names the next page's --offset
  --all          Every one: reads all pages, each once`;

/** An integer option from `min` to `max`, or undefined when it is not given. */
export function intOption(
  text: string | undefined,
  name: string,
  min: number,
  max: number,
): number | undefined {
  if (text === undefined) return undefined;
  if (!/^\d+$/.test(text) || Number(text) < min || Number(text) > max)
    throw new CliError(
      max === MAX_INT
        ? `--${name} must be an integer from ${min} up.`
        : `--${name} must be an integer from ${min} to ${max}.`,
    );
  return Number(text);
}

/** The page a list call asks for; the server's default where left out. */
export type Page = { offset?: number; limit?: number };

/** Every item of a paged list, each once (a list that changes while it is read shifts items between pages). */
export const readEvery = <T>(
  fetchPage: (page: Page) => Promise<Slice<T>>,
  key?: (item: T) => unknown,
): Promise<T[]> => readAll(fetchPage, { limit: ALL_PAGE, key });

/**
 * What the paging options ask for: one slice (`--limit`, `--offset`), or with `--all` every page, each item once,
 * as one slice from offset 0.
 */
export async function readPaged<T>(
  args: Args,
  fetchPage: (page: Page) => Promise<Slice<T>>,
  key?: (item: T) => unknown,
): Promise<{ slice: Slice<T>; all: boolean }> {
  const limit = intOption(args.option('limit'), 'limit', 1, ALL_PAGE);
  const offset = intOption(args.option('offset'), 'offset', 0, MAX_INT);
  const all = args.flag('all');
  if (all && offset !== undefined)
    throw new CliError('--all reads from the start: drop --offset.');
  if (!all) return { slice: await fetchPage({ offset, limit }), all };
  const items = await readAll(fetchPage, { limit: limit ?? ALL_PAGE, key });
  return {
    slice: { items, offset: 0, limit: items.length, totalCount: items.length },
    all,
  };
}

/**
 * The footer under a page: which ones it shows of how many, and the next page's `--offset`. Undefined when the page
 * shows the whole list, unless `always`.
 */
export function pageFooter(
  slice: Slice<unknown>,
  noun: string,
  always = false,
): string | undefined {
  const last = slice.offset + slice.items.length;
  const more = last < slice.totalCount;
  if (!always && !more && slice.offset === 0) return undefined;
  return (
    `${slice.items.length ? `${slice.offset + 1}-${last}` : 'none'} of ${slice.totalCount} ${noun}` +
    (more ? ` · next: --offset ${last}` : '')
  );
}
