import type { PipelineHealth } from '@olve/api';
import { mkdtempSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { type Io, run } from '../src/cli';
import type { ProcessRunner } from '../src/process';

export type Recorded = {
  method: string;
  url: string;
  path: string;
  headers: Headers;
  body: unknown;
  signal: AbortSignal;
};

type Reply =
  | {
      status?: number;
      statusText?: string;
      body?: unknown;
      headers?: Record<string, string>;
      /** Server-sent events: each string is one chunk (a promise: sent once it resolves); the stream then stays open until the request aborts. */
      stream?: (string | Promise<string>)[];
      /** The server ends the stream after its chunks. */
      ends?: boolean;
    }
  | Error;

function parseBody(text: string): unknown {
  try {
    return JSON.parse(text);
  } catch {
    return text;
  }
}

/** A fetch stand-in that records each request and answers with `reply(request)`. */
export function fakeFetch(reply: (req: Recorded) => Reply) {
  const requests: Recorded[] = [];
  const fn = async (input: RequestInfo | URL, init?: RequestInit): Promise<Response> => {
    const request = new Request(input, init);
    const text = await request.text();
    const recorded: Recorded = {
      method: request.method,
      url: request.url,
      path: new URL(request.url).pathname + new URL(request.url).search,
      headers: request.headers,
      body: text ? parseBody(text) : undefined,
      signal: request.signal,
    };
    requests.push(recorded);
    const r = reply(recorded);
    if (r instanceof Error) throw r;
    const status = r.status ?? 200;
    if (r.stream) {
      const chunks = r.stream;
      const stream = new ReadableStream<Uint8Array>({
        start(controller) {
          const close = () => {
            try {
              controller.close();
            } catch {
              /* already closed */
            }
          };
          if (request.signal.aborted) return close();
          request.signal.addEventListener('abort', close, { once: true });
          void (async () => {
            for (const chunk of chunks) {
              const text = await chunk;
              if (request.signal.aborted) return;
              controller.enqueue(new TextEncoder().encode(text));
            }
            if (r.ends) close();
          })();
        },
      });
      return new Response(stream, {
        status,
        headers: { 'Content-Type': 'text/event-stream' },
      });
    }
    const body =
      r.body === undefined
        ? null
        : typeof r.body === 'string'
          ? r.body
          : JSON.stringify(r.body);
    return new Response(body, {
      status,
      statusText: r.statusText ?? '',
      headers: { 'Content-Type': 'application/json', ...(r.headers ?? {}) },
    });
  };
  return { fetch: fn as typeof fetch, requests };
}

export const TEST_API_URL = 'https://pipelines.example/';

/** A temp home whose default profile is the instance at {@link TEST_API_URL}, not logged in. */
export function homeWithInstance(): string {
  const home = mkdtempSync(join(tmpdir(), 'pl-test-'));
  writeFileSync(
    join(home, '.pl'),
    JSON.stringify({ profiles: { default: { apiUrl: TEST_API_URL } } }),
  );
  return home;
}

/** Runs `pl` with captured output, a temp home (by default with an instance and no login) and the given fetch. */
export async function pl(
  argv: string[],
  options: {
    fetch?: typeof fetch;
    env?: Record<string, string>;
    home?: string;
    sleep?: (ms: number, signal?: AbortSignal) => Promise<void>;
    stdin?: string;
    run?: ProcessRunner;
    stdinIsTerminal?: boolean;
    prompt?: (text: string) => Promise<string>;
    openBrowser?: (url: string) => void;
    /** Sees each write to stdout before it is captured; throwing plays a failed write. */
    onStdout?: (text: string) => void;
    /** The pl release version (`dev` when unset, like a local build). */
    version?: string;
  } = {},
) {
  const home = options.home ?? homeWithInstance();
  const stdout: string[] = [];
  const stderr: string[] = [];
  const io: Io = {
    stdout: (text) => {
      options.onStdout?.(text);
      stdout.push(text);
    },
    stderr: (line) => stderr.push(line),
    env: { HOME: home, ...(options.env ?? {}) },
    fetch: options.fetch,
    interactive: false,
    now: () => new Date('2026-10-28T12:00:00Z'),
    sleep: options.sleep ?? (async () => {}),
    stdoutBytes: (bytes) => stdout.push(new TextDecoder().decode(bytes)),
    stdin: async () => options.stdin ?? '',
    stdinIsTerminal: options.stdinIsTerminal ?? options.stdin === undefined,
    run: options.run,
    prompt: options.prompt,
    openBrowser: options.openBrowser,
    version: options.version,
  };
  const code = await run(argv, io);
  return { code, stdout: stdout.join(''), stderr: stderr.join('\n'), home };
}

export const ID = '11111111-1111-1111-1111-111111111111';

export const health = (overrides: Partial<PipelineHealth> = {}): PipelineHealth => ({
  status: 'Healthy',
  lastRun: null,
  lastSettledRun: null,
  runningRuns: 0,
  activation: null,
  draining: false,
  expiringSecrets: [],
  blockedSteps: [],
  heldRuns: [],
  pending: null,
  ...overrides,
});

/** A `@paged` operation's answer holding all of `items`. */
export const slice = <T>(items: T[], offset = 0, totalCount = offset + items.length) => ({
  items,
  offset,
  limit: Math.max(items.length, 1),
  totalCount,
});

/** Whether the request is for `path`, whatever its query (paged lists send their offset and limit). */
export const onPath = (req: Pick<Recorded, 'path'>, path: string) =>
  req.path.split('?')[0] === path;
