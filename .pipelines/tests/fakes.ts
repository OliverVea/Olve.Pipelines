import { mkdirSync, mkdtempSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import type { Ctx } from '@olivervea/pipelines';
import { clock, type NpmOutcome } from '../npm-workflow';

export const RUN_URL = 'https://github.com/o/r/actions/runs/7';

export interface GitHubFake {
  /**
   * The dispatch answer: 200 with run details; 204 or 502 with none, or `lost` (the request throws), where
   * the run is then found by its request id; 401 creates no run.
   */
  dispatch?: 200 | 204 | 401 | 502 | 'lost';
  /** Other runs that carry this dispatch's run name: same workflow and event, or another workflow file. */
  impostor?: 'same workflow' | 'other workflow';
  /** Fake time from which the run shows in the run list (an orphaned dispatch found late). */
  listedFrom?: number;
  /** Polls before the run completes (default 1); `Infinity` never completes. */
  pollsUntilDone?: number;
  conclusion?: string;
  /** The `Outcome: …` step that succeeded; none when undefined. */
  outcome?: NpmOutcome;
  /** Polls of the run that answer HTTP 500 first. */
  failingPolls?: number;
  /** Reads of the run's jobs that answer HTTP 500 first. */
  failingJobReads?: number;
}

export interface Call {
  method: string;
  url: string;
  body?: unknown;
}

/** The GitHub Actions API for one dispatched run of npm-publish.yml, recording every call. */
export function githubFake(o: GitHubFake = {}) {
  const calls: Call[] = [];
  let title = '';
  let polls = 0;
  let failing = o.failingPolls ?? 0;
  let failingJobs = o.failingJobReads ?? 0;
  const handle = (url: string, init?: RequestInit): Response | undefined => {
    if (!url.startsWith('https://api.github.test/')) return undefined;
    const method = init?.method ?? 'GET';
    const body = init?.body ? JSON.parse(String(init.body)) : undefined;
    calls.push({ method, url, ...(body ? { body } : {}) });
    if (url.endsWith('/dispatches')) {
      const i = body.inputs;
      title = `npm ${i.action} ${i.version} ${i.request}`;
      if (o.dispatch === 'lost') throw new Error('socket hang up');
      if (o.dispatch === 502) return new Response('', { status: 502 });
      if (o.dispatch === 401)
        return Response.json(
          {
            message: 'Bad credentials',
            documentation_url: 'https://docs.github.com/rest',
            status: '401',
          },
          { status: 401 },
        );
      if (o.dispatch === 204) return new Response(null, { status: 204 });
      return Response.json({ workflow_run_id: 7, run_url: 'x', html_url: RUN_URL });
    }
    if (url.includes('/workflows/npm-publish.yml/runs?')) {
      const run = (id: number, path = '.github/workflows/npm-publish.yml') => ({
        id,
        html_url: `https://github.com/o/r/actions/runs/${id}`,
        display_title: title,
        event: 'workflow_dispatch',
        head_branch: 'main',
        path,
      });
      const listed = clock.now() >= (o.listedFrom ?? 0);
      return Response.json({
        workflow_runs: [
          ...(o.impostor === 'same workflow' ? [run(8)] : []),
          ...(o.impostor === 'other workflow' ? [run(8, '.github/workflows/x.yml')] : []),
          { ...run(6), display_title: `${title}x` },
          ...(listed ? [run(7)] : []),
        ],
      });
    }
    if (url.endsWith('/runs/7/cancel')) return new Response(null, { status: 202 });
    if (url.endsWith('/runs/7/jobs') && failingJobs-- > 0)
      return new Response('', { status: 502 });
    if (url.endsWith('/runs/7/jobs'))
      return Response.json({
        jobs: [
          {
            name: 'verify',
            steps: [
              { name: 'Check the pack', conclusion: 'success' },
              {
                name: 'Outcome: newer SDK on main',
                conclusion: o.outcome === 'newer SDK on main' ? 'success' : 'skipped',
              },
            ],
          },
          {
            name: 'publish',
            steps:
              o.outcome && o.outcome !== 'newer SDK on main'
                ? [{ name: `Outcome: ${o.outcome}`, conclusion: 'success' }]
                : [],
          },
        ],
      });
    if (url.endsWith('/runs/7')) {
      if (failing-- > 0) return new Response('', { status: 500 });
      polls++;
      const done = polls >= (o.pollsUntilDone ?? 1);
      return Response.json({
        id: 7,
        html_url: RUN_URL,
        status: done ? 'completed' : 'in_progress',
        conclusion: done ? (o.conclusion ?? 'success') : null,
      });
    }
    return new Response('', { status: 404 });
  };
  return {
    calls,
    handle,
    dispatches: () => calls.filter((c) => c.url.endsWith('/dispatches')),
  };
}

/** Replaces the workflow clock: sleeping advances time at once. Returns a restore function. */
export function fakeClock(start = 1_000_000) {
  const real = { ...clock };
  let now = start;
  clock.now = () => now;
  clock.sleep = async (ms: number) => {
    now += ms;
  };
  // Requests in tests answer at once; only a fake that hangs on purpose waits for this.
  clock.timeout = (ms: number) => AbortSignal.timeout(Math.min(ms, 200));
  return () => Object.assign(clock, real);
}

/** An http fake from handlers tried in order; anything unhandled is a 404. */
export function http(
  ...handlers: ((url: string, init?: RequestInit) => Response | undefined)[]
) {
  return {
    fetch: async (url: string, init?: RequestInit) => {
      for (const h of handlers) {
        const r = h(url, init);
        if (r) return r;
      }
      return new Response('', { status: 404 });
    },
  } as unknown as Ctx['http'];
}

export function sh(cmd: string) {
  const r = Bun.spawnSync(['sh', '-c', cmd]);
  if (r.exitCode !== 0) throw new Error(`${cmd}: ${r.stderr.toString()}`);
}

/** A packed SDK: package/package.json with `version`, and package/index.ts holding `code`. */
export function tgz(work: string, version: string, code: string) {
  const dir = mkdtempSync(join(work, 'pkg-'));
  mkdirSync(join(dir, 'package'));
  writeFileSync(
    join(dir, 'package', 'package.json'),
    `{\n  "name": "@olivervea/pipelines",\n  "version": "${version}",\n  "type": "module"\n}\n`,
  );
  writeFileSync(join(dir, 'package', 'index.ts'), code);
  const out = join(dir, 'package.tgz');
  sh(`tar -czf ${out} -C ${dir} package`);
  return out;
}

export const workDir = () => mkdtempSync(join(tmpdir(), 'npm-test-'));

/** npm holding `published` (version → tarball) and `distTags`, read anonymously. */
export function registryFake(
  published: Record<string, string>,
  distTags: Record<string, string> = {},
) {
  return (url: string): Response | undefined => {
    if (url.endsWith('/@olivervea%2fpipelines'))
      return Response.json({
        versions: Object.fromEntries(Object.keys(published).map((v) => [v, {}])),
        'dist-tags': distTags,
      });
    const meta = /%2fpipelines\/(.+)$/.exec(url);
    if (meta)
      return published[decodeURIComponent(meta[1]!)]
        ? Response.json({
            dist: { tarball: `https://npm.test/${decodeURIComponent(meta[1]!)}.tgz` },
          })
        : new Response('', { status: 404 });
    const file = /^https:\/\/npm\.test\/(.+)\.tgz$/.exec(url);
    if (file) return new Response(Bun.file(published[file[1]!]!));
    return undefined;
  };
}
