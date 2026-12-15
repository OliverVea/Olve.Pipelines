// Reading a whole `@paged` list. The same semantics as `pageAll` in @olivervea/typespec-csharp/paging (the emitter's
// TS helper), kept here so the frontend and `pl` need no new dependency: page after page from offset 0, until a page
// is empty or the offset reaches `totalCount` (read again from every page, so a list that grows is read to its new
// end), dropping an item whose id was already yielded (an item added before the current offset pushes the next page's
// first items back into view).

/** One slice of a paged list, as a `@paged` operation answers it. */
export interface Slice<T> {
  items: T[];
  offset: number;
  limit: number;
  totalCount: number;
}

/** The page `pageAll` asks for: spread it into the operation's query. */
export interface PageRequest {
  offset: number;
  /** Set only when `pageAll`'s `limit` option is. */
  limit?: number;
}

/** What `fetchPage` answers: the slice, or a Hey API result holding it (its `error` is thrown). */
export type PageResult<T> = Slice<T> | { data?: Slice<T> | undefined; error?: unknown };

export interface PageAllOptions<T> {
  /** The page size to ask for; the operation's default when left out. */
  limit?: number;
  /** An item's identity; its `id` when left out. */
  key?: (item: T) => unknown;
}

const byId = (item: unknown) => (item as { id?: unknown } | null)?.id;

/** Yields every item of a paged list, dropping one whose identity (its `id`, else `key`) it already yielded. */
export async function* pageAll<T>(
  fetchPage: (page: PageRequest) => Promise<PageResult<T>>,
  options: PageAllOptions<T> = {},
): AsyncGenerator<T, void, undefined> {
  const key = options.key ?? byId;
  const seen = new Set<unknown>();
  let offset = 0;
  for (;;) {
    const page: PageRequest =
      options.limit === undefined ? { offset } : { offset, limit: options.limit };
    const slice = unwrap(await fetchPage(page));
    for (const item of slice.items) {
      const id = key(item);
      if (id === undefined || id === null)
        throw new TypeError(
          'pageAll: an item has no id; pass `key` to say what identifies one.',
        );
      if (seen.has(id)) continue;
      seen.add(id);
      yield item;
    }
    if (slice.items.length === 0) return;
    offset = slice.offset + slice.items.length;
    if (offset >= slice.totalCount) return;
  }
}

/** Every item of a paged list, as an array (`pageAll` collected). */
export async function readAll<T>(
  fetchPage: (page: PageRequest) => Promise<PageResult<T>>,
  options: PageAllOptions<T> = {},
): Promise<T[]> {
  const items: T[] = [];
  for await (const item of pageAll(fetchPage, options)) items.push(item);
  return items;
}

function unwrap<T>(result: PageResult<T>): Slice<T> {
  if (isSlice<T>(result)) return result;
  if (result && typeof result === 'object' && ('data' in result || 'error' in result)) {
    if (isSlice<T>(result.data)) return result.data;
    if (result.error !== undefined) {
      if (result.error instanceof Error) throw result.error;
      throw new Error('pageAll: fetching a page failed.', { cause: result.error });
    }
  }
  throw new TypeError(
    'pageAll: fetchPage must answer a slice { items, offset, limit, totalCount } or { data: slice }.',
  );
}

function isSlice<T>(value: unknown): value is Slice<T> {
  const v = value as Partial<Slice<T>> | null | undefined;
  return (
    !!v &&
    Array.isArray(v.items) &&
    Number.isInteger(v.offset) &&
    Number.isInteger(v.totalCount)
  );
}
