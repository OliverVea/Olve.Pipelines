// Runs the npm-publish GitHub Actions workflow (.github/workflows/npm-publish.yml), the only publisher npm
// trusts for @olivervea/pipelines: dispatch it on main, find the run, wait for it, cancel it at the deadline.
import { randomUUID } from 'node:crypto';
import type { Ctx } from '@olivervea/pipelines';
import { npmDistTags } from './npm';

export const NPM_WORKFLOW = 'npm-publish.yml';

/** The time seam: tests replace these. */
export const clock = {
  now: () => Date.now(),
  sleep: (ms: number) => Bun.sleep(ms),
  timeout: (ms: number) => AbortSignal.timeout(ms),
};

/** A failed workflow call; `url` is the run's page once the run is known. */
export class NpmWorkflowError extends Error {
  constructor(
    message: string,
    readonly url?: string,
  ) {
    super(message);
  }
}

/** What a successful run did, from its `Outcome: …` step (the workflow names one per result). */
export const NPM_OUTCOMES = [
  'published',
  'already on npm',
  'newer SDK on main',
  'tags moved',
  'verified',
] as const;
export type NpmOutcome = (typeof NPM_OUTCOMES)[number];

export type NpmWorkflowInputs =
  | { action: 'publish'; sha: string; version: string; tag: string; files: string }
  | { action: 'dist-tag'; version: string; tag: string };

export interface NpmWorkflowTarget {
  apiUrl: string;
  repo: string;
  token: string;
  /** Epoch ms: the whole call (dispatch, lookup, wait) ends by then, cancelling the run. */
  deadline: number;
}

type WorkflowCtx = Pick<Ctx, 'http' | 'log' | 'link' | 'signal' | 'run'>;

interface WorkflowRun {
  id: number;
  html_url: string;
  status: string;
  conclusion: string | null;
  display_title?: string;
  event?: string;
  head_branch?: string;
  path?: string;
}

class AmbiguousRun extends Error {
  constructor(readonly urls: string[]) {
    super('ambiguous run');
  }
}

const POLL_MS = 10_000;

/** Dispatches the workflow and waits for its run; a run that doesn't succeed in time fails the call. */
export async function runNpmWorkflow(
  ctx: WorkflowCtx,
  target: NpmWorkflowTarget,
  inputs: NpmWorkflowInputs,
): Promise<{ outcome: NpmOutcome; url: string }> {
  const api = `${target.apiUrl.replace(/\/+$/, '')}/repos/${target.repo}/actions`;
  const headers = {
    authorization: `Bearer ${target.token}`,
    accept: 'application/vnd.github+json',
    'x-github-api-version': '2022-11-28',
  };
  const left = () => target.deadline - clock.now();
  const call = (url: string, init: RequestInit = {}) =>
    bounded(ctx, target.deadline).fetch(url, {
      ...init,
      headers: { ...headers, ...(init.headers as Record<string, string>) },
    });
  const request = `olve-${ctx.run.number}-${ctx.run.attempt}-${randomUUID().slice(0, 8)}`;
  const label = `npm ${inputs.action} ${inputs.version} ${inputs.tag}`;

  const title = `npm ${inputs.action} ${inputs.version} ${request}`;

  // A lost answer (timeout, network, 5xx) may still have created the run: it is looked for by its request id.
  let details: { workflow_run_id?: number; html_url?: string } = {};
  try {
    const res = await call(`${api}/workflows/${NPM_WORKFLOW}/dispatches`, {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({
        ref: 'main',
        inputs: { ...inputs, request },
        return_run_details: true,
      }),
    });
    if (!res.ok && res.status < 500)
      throw new NpmWorkflowError(
        `dispatching ${NPM_WORKFLOW} (${label}) failed: HTTP ${res.status} ${(await res.text()).slice(0, 200)}`,
      );
    if (res.ok && res.status === 200)
      details = (await res.json().catch(() => ({}))) as typeof details;
    else await res.body?.cancel().catch(() => {});
    if (!res.ok)
      ctx.log('the dispatch answered an error; looking for its run', {
        status: res.status,
      });
  } catch (e) {
    if (e instanceof NpmWorkflowError || ctx.signal.aborted) throw e;
    ctx.log('the dispatch got no answer; looking for its run', {
      error: (e as Error).message,
    });
  }
  ctx.log('dispatched the npm workflow', { action: inputs.action, request });

  /** The run of this dispatch, by its request id in the run name; never a guess between several. */
  const findRun = async (): Promise<WorkflowRun | undefined> => {
    const list = await call(
      `${api}/workflows/${NPM_WORKFLOW}/runs?event=workflow_dispatch&branch=main&per_page=50`,
    );
    if (!list.ok) {
      await list.body?.cancel().catch(() => {});
      return undefined;
    }
    const matches = (
      ((await list.json()) as { workflow_runs?: WorkflowRun[] }).workflow_runs ?? []
    ).filter(
      (r) =>
        r.display_title === title &&
        r.event === 'workflow_dispatch' &&
        r.head_branch === 'main' &&
        r.path === `.github/workflows/${NPM_WORKFLOW}`,
    );
    if (matches.length > 1) throw new AmbiguousRun(matches.map((r) => r.html_url));
    return matches[0];
  };

  let run: Pick<WorkflowRun, 'id' | 'html_url'> | undefined =
    details.workflow_run_id && details.html_url
      ? { id: details.workflow_run_id, html_url: details.html_url }
      : undefined;
  if (run) ctx.link(run.html_url, label);
  let current: WorkflowRun | undefined;
  for (;;) {
    if (ctx.signal.aborted || left() <= 0) {
      if (!run) run = await findRun().catch(() => undefined);
      if (run) await cancel(ctx, `${api}/runs/${run.id}/cancel`, headers);
      const where = run?.html_url ?? `https://github.com/${target.repo}/actions`;
      throw new NpmWorkflowError(
        `the npm workflow (${label}) didn't finish in time${run ? ' and was cancelled' : ''}: ${where}`,
        run?.html_url,
      );
    }
    try {
      if (!run) {
        run = await findRun();
        if (run) {
          ctx.link(run.html_url, label);
          continue;
        }
      } else {
        const got = await call(`${api}/runs/${run.id}`);
        if (got.ok) current = (await got.json()) as WorkflowRun;
        else await got.body?.cancel().catch(() => {});
        if (current?.status === 'completed') break;
      }
    } catch (e) {
      if (e instanceof AmbiguousRun)
        throw new NpmWorkflowError(
          `several npm workflow runs carry this dispatch's request id (${request}); none is trusted: ${e.urls.join(' ')}`,
        );
      if (ctx.signal.aborted) continue;
      ctx.log('reading the npm workflow run failed; trying again', {
        error: (e as Error).message,
      });
    }
    await clock.sleep(Math.min(POLL_MS, Math.max(left(), 0)));
  }

  const url = current!.html_url;
  if (current!.conclusion !== 'success')
    throw new NpmWorkflowError(
      `the npm workflow (${label}) ended ${current!.conclusion}: ${url}`,
      url,
    );
  let outcome: NpmOutcome | undefined;
  for (;;) {
    try {
      outcome = await outcomeOf(call, `${api}/runs/${current!.id}/jobs`);
      break;
    } catch (e) {
      if (ctx.signal.aborted || left() <= 0)
        throw new NpmWorkflowError(
          `the npm workflow (${label}) finished, but its outcome couldn't be read: ${(e as Error).message}: ${url}`,
          url,
        );
      await clock.sleep(Math.min(POLL_MS, Math.max(left(), 0)));
    }
  }
  if (!outcome)
    throw new NpmWorkflowError(
      `the npm workflow (${label}) succeeded but reported no outcome: ${url}`,
      url,
    );
  ctx.log('the npm workflow finished', { action: inputs.action, outcome, url });
  return { outcome, url };
}

async function outcomeOf(
  call: (url: string) => Promise<Response>,
  url: string,
): Promise<NpmOutcome | undefined> {
  const res = await call(url);
  if (!res.ok)
    throw new Error(`reading the npm workflow's jobs failed: HTTP ${res.status}`);
  const { jobs = [] } = (await res.json()) as {
    jobs?: { steps?: { name: string; conclusion: string | null }[] }[];
  };
  const done = jobs
    .flatMap((j) => j.steps ?? [])
    .filter((s) => s.conclusion === 'success' && s.name.startsWith('Outcome: '))
    .map((s) => s.name.slice('Outcome: '.length))
    .filter((o): o is NpmOutcome => (NPM_OUTCOMES as readonly string[]).includes(o));
  return done.at(-1);
}

/** `ctx.http` whose requests also end at `deadline` (epoch ms). */
function bounded(ctx: Pick<Ctx, 'http' | 'signal'>, deadline: number): Ctx['http'] {
  return {
    ...ctx.http,
    fetch: (url, init) =>
      ctx.http.fetch(url, {
        ...init,
        signal: AbortSignal.any([
          ctx.signal,
          clock.timeout(Math.max(deadline - clock.now(), 1000)),
        ]),
      }),
  };
}

/** Best-effort: its own short timeout, since ctx.signal may be the reason for cancelling. */
async function cancel(ctx: WorkflowCtx, url: string, headers: Record<string, string>) {
  const f = ctx.signal.aborted ? fetch : ctx.http.fetch;
  try {
    const res = await f(url, {
      method: 'POST',
      headers,
      signal: AbortSignal.timeout(10_000),
    });
    await res.body?.cancel().catch(() => {});
    ctx.log('cancelled the npm workflow run', { url, status: res.status });
  } catch (e) {
    ctx.log('cancelling the npm workflow run failed', {
      url,
      error: (e as Error).message,
    });
  }
}

/**
 * Points `tags` at `name@version` through the workflow, only those not there already (read
 * anonymously from the registry), in one run.
 */
export async function moveDistTags(
  ctx: WorkflowCtx,
  target: NpmWorkflowTarget,
  o: { name: string; version: string; tags: readonly string[] },
): Promise<void> {
  const current = await npmDistTags({ http: bounded(ctx, target.deadline) }, o.name);
  const move = o.tags.filter((t) => current[t] !== o.version);
  if (move.length === 0) {
    ctx.log('npm dist-tags already in place', {
      package: `${o.name}@${o.version}`,
      tags: o.tags.join(','),
    });
    return;
  }
  const { outcome, url } = await runNpmWorkflow(ctx, target, {
    action: 'dist-tag',
    version: o.version,
    tag: move.join(','),
  });
  if (outcome !== 'tags moved')
    throw new NpmWorkflowError(
      `the npm workflow answered '${outcome}' to moving ${move.join(',')}: ${url}`,
      url,
    );
  ctx.log('npm dist-tag', { package: `${o.name}@${o.version}`, tags: move.join(',') });
}

/** Seconds a rollback waits for the npm workflow before it goes on without the tag moves. */
export const ROLLBACK_WAIT_SECONDS = 120;

/**
 * A rollback's dist-tag moves: never fails the rollback, which must not wait on GitHub. A failure
 * is logged and linked on the attempt, naming the tags left where they are.
 */
export async function moveDistTagsBestEffort(
  ctx: WorkflowCtx,
  o: {
    apiUrl: string;
    repo: string;
    token: string | undefined;
    name: string;
    version: string;
    tags: readonly string[];
  },
): Promise<void> {
  const deadline = clock.now() + ROLLBACK_WAIT_SECONDS * 1000;
  try {
    if (!o.token) throw new Error('NPM_DISPATCH_TOKEN is not set');
    await moveDistTags(ctx, { ...o, token: o.token, deadline }, o);
  } catch (e) {
    if (ctx.signal.aborted) throw e;
    const message = (e as Error).message;
    const link =
      (e instanceof NpmWorkflowError && e.url) || `https://github.com/${o.repo}/actions`;
    ctx.link(link, 'npm dist-tag NOT moved');
    ctx.log('npm dist-tags NOT moved: the rollback goes on without them', {
      package: `${o.name}@${o.version}`,
      tags: o.tags.join(','),
      error: message,
      fix: `gh workflow run ${NPM_WORKFLOW} -f action=dist-tag -f version=${o.version} -f tag=${o.tags.join(',')} -f request=manual-<date>`,
    });
  }
}
