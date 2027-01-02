import { css, html, nothing } from 'lit';
import type { AttemptLink, PipelineStatus, RunStatus, RunStepStatus } from '@olve/api';
import { navigate } from '../router.js';

/**
 * Status vocabulary of the views: the contract's run, step and pipeline statuses, plus the
 * views' own `blocked`, `draining` and `paused`. A status the contract adds needs a tone here to compile.
 */
export type Status =
  RunStatus | RunStepStatus | PipelineStatus | 'blocked' | 'draining' | 'paused';
type MaybeStatus = Status | '' | null | undefined;

export type Tone = 'ok' | 'fail' | 'run' | 'ask' | 'wait' | 'skip' | 'idle' | 'off';

const TONES: Record<Lowercase<Status>, Tone> = {
  succeeded: 'ok',
  healthy: 'ok',
  failed: 'fail',
  unhealthy: 'fail',
  'running (unhealthy)': 'fail',
  'in-progress': 'run',
  running: 'run',
  'running (healthy)': 'run',
  scheduled: 'run',
  waiting: 'ask',
  held: 'wait',
  blocked: 'wait',
  draining: 'wait',
  paused: 'wait',
  skipped: 'skip',
  cancelled: 'off',
  obsolete: 'off',
  superseded: 'off',
  pending: 'idle',
  'not-run': 'idle',
  excluded: 'idle',
  reused: 'skip',
  idle: 'idle',
  disabled: 'off',
};

const normalise = (status: MaybeStatus) =>
  (status ?? '').toLowerCase() as Lowercase<Status> | '';

export function toneOf(status: MaybeStatus): Tone {
  const s = normalise(status);
  return s === '' ? 'idle' : TONES[s];
}

export function statusLabel(status: MaybeStatus): string {
  const s = normalise(status);
  switch (s) {
    case 'in-progress':
      return 'running';
    case 'not-run':
      return 'not run';
    case 'waiting':
      return 'waiting for input';
    case 'excluded':
      return 'not in run';
    case '':
      return 'unknown';
    default:
      return s;
  }
}

export function isActiveStatus(status: MaybeStatus): boolean {
  const s = normalise(status);
  return (
    s === 'running' ||
    s === 'in-progress' ||
    s === 'scheduled' ||
    s === 'pending' ||
    s === 'held' ||
    s === 'waiting'
  );
}

/** Whether an attempt status has a log to follow live (a waiting attempt has no pod yet). */
export function isLiveStatus(status: MaybeStatus): boolean {
  return isActiveStatus(status) && normalise(status) !== 'waiting';
}

export function formatDuration(
  from: Date | string | null | undefined,
  to: Date | string | null | undefined,
): string {
  if (!from) return '';
  const a = new Date(from).getTime();
  const b = to ? new Date(to).getTime() : Date.now();
  if (Number.isNaN(a) || Number.isNaN(b)) return '';
  let s = Math.max(0, Math.round((b - a) / 1000));
  if (s < 60) return `${s}s`;
  const m = Math.floor(s / 60);
  s %= 60;
  if (m < 60) return `${m}m${String(s).padStart(2, '0')}s`;
  return `${Math.floor(m / 60)}h${String(m % 60).padStart(2, '0')}m`;
}

export function formatSeconds(s: number | null | undefined): string {
  return s == null ? '—' : formatDuration(new Date(0), new Date(s * 1000));
}

export function median(values: number[]): number | null {
  if (!values.length) return null;
  const v = [...values].sort((a, b) => a - b);
  const mid = Math.floor(v.length / 2);
  return v.length % 2 ? v[mid] : (v[mid - 1] + v[mid]) / 2;
}

export function shortSha(sha: string | null | undefined): string {
  return sha ? sha.slice(0, 7) : '';
}

export function formatSize(bytes: number | null | undefined): string {
  if (bytes === null || bytes === undefined) return '';
  if (bytes < 1024) return `${bytes} B`;
  const units = ['KB', 'MB', 'GB'];
  let v = bytes / 1024;
  let i = 0;
  while (v >= 1024 && i < units.length - 1) {
    v /= 1024;
    i++;
  }
  return `${v.toFixed(v < 10 ? 1 : 0)} ${units[i]}`;
}

/** Click handler for in-app links: client-side navigation on plain left clicks. */
export function navClick(e: MouseEvent): void {
  if (
    e.defaultPrevented ||
    e.button !== 0 ||
    e.metaKey ||
    e.ctrlKey ||
    e.shiftKey ||
    e.altKey
  )
    return;
  const a = (e.currentTarget as HTMLElement).closest('a');
  const href = a?.getAttribute('href');
  if (!href || a?.target === '_blank') return;
  e.preventDefault();
  navigate(href);
}

export const pipelinePath = (id: string) => `/pipeline/${id}`;
export const runPath = (id: string, n: number | null | undefined) =>
  `/pipeline/${id}/run/${n ?? ''}`;
export const runsPath = (id: string) => `/pipeline/${id}/runs`;
export const versionsPath = (id: string) => `/pipeline/${id}/versions`;
export const secretsPath = (id: string) => `/pipeline/${id}/secrets`;
export const configPath = (id: string) => `/pipeline/${id}/config`;
export const bindingPath = (id: string) => `/pipeline/${id}/binding`;
export const stepLogsPath = (
  id: string,
  run: number | null | undefined,
  step: string,
  attempt?: number | null,
) =>
  `/pipeline/${id}/run/${run ?? ''}/step/${encodeURIComponent(step)}/logs${attempt ? `?attempt=${attempt}` : ''}`;
/** The overview with the step's sheet open. */
export const stepPath = (id: string, step: string) =>
  `${pipelinePath(id)}?step=${encodeURIComponent(step)}`;
export const stepRunsPath = (id: string, step: string) =>
  `${pipelinePath(id)}/step/${encodeURIComponent(step)}/runs`;
export const criticalPathPath = (id: string) => `${pipelinePath(id)}/critical-path`;
export const ciPath = (id: string) => `${pipelinePath(id)}/ci`;
export const ciQueuePath = (id: string) => `${ciPath(id)}/queue`;
export const ciClosedPath = (id: string) => `${ciPath(id)}/closed`;
export const ciRunPath = (id: string, n: number | null | undefined) =>
  `${ciPath(id)}/run/${n ?? ''}`;
export const ciStepLogsPath = (
  id: string,
  run: number,
  step: string,
  attempt?: number | null,
) =>
  `${ciRunPath(id, run)}/step/${encodeURIComponent(step)}/logs${attempt ? `?attempt=${attempt}` : ''}`;

/** Shared styles for the v2 views (buttons, pills, status dots, panels). */
export const sharedStyles = css`
  :host {
    display: block;
  }
  *,
  *::before,
  *::after {
    box-sizing: border-box;
  }
  a {
    color: var(--color-primary);
    text-decoration: none;
  }
  a:hover {
    text-decoration: underline;
  }
  code,
  .mono {
    font-family: var(--font-mono);
    font-size: 0.86em;
  }
  .muted {
    color: var(--color-text-muted);
  }
  .error {
    color: var(--color-danger);
  }
  .errors {
    margin: 0.5rem 0;
    padding: 0.5rem 0.75rem;
    border-left: 3px solid var(--color-danger);
    background: color-mix(in srgb, var(--color-danger) 8%, transparent);
    color: var(--color-text);
    font-size: 0.85rem;
    border-radius: 0 var(--radius) var(--radius) 0;
  }
  .errors p {
    margin: 0.15rem 0;
  }

  h2 {
    margin: 0;
    font-size: 1.35rem;
    font-weight: 650;
    letter-spacing: -0.01em;
  }
  h3 {
    margin: 0 0 0.6rem;
    font-size: 0.95rem;
    font-weight: 650;
  }

  .btn {
    display: inline-flex;
    align-items: center;
    gap: 0.35rem;
    padding: 0.3rem 0.7rem;
    border-radius: var(--radius);
    border: 1px solid var(--color-border);
    background: var(--color-surface);
    color: var(--color-text);
    font-size: 0.82rem;
    line-height: 1.4;
    white-space: nowrap;
    transition:
      background var(--transition),
      border-color var(--transition);
  }
  .btn:hover:not(:disabled) {
    background: var(--color-surface-hover);
    border-color: var(--color-primary);
  }
  .btn:disabled {
    opacity: 0.5;
    cursor: not-allowed;
  }
  .btn.primary {
    background: var(--color-primary);
    border-color: var(--color-primary);
    color: var(--color-surface);
  }
  .btn.primary:hover:not(:disabled) {
    background: var(--color-primary-hover);
    border-color: var(--color-primary-hover);
  }
  .btn.danger:hover:not(:disabled) {
    border-color: var(--color-danger);
    color: var(--color-danger);
  }
  a.btn:hover {
    text-decoration: none;
  }
  .btn.small {
    padding: 0.15rem 0.5rem;
    font-size: 0.75rem;
  }
  .btn:focus-visible,
  a:focus-visible,
  select:focus-visible,
  input:focus-visible,
  textarea:focus-visible {
    outline: 2px solid var(--color-primary);
    outline-offset: 1px;
  }

  .pill {
    display: inline-flex;
    align-items: center;
    gap: 0.3rem;
    padding: 0.05rem 0.5rem;
    border-radius: 999px;
    font-size: 0.75rem;
    line-height: 1.5;
    border: 1px solid var(--color-border);
    color: var(--color-text-muted);
    background: var(--color-surface);
    white-space: nowrap;
  }
  .pill.paused {
    color: var(--color-warning);
    border-color: color-mix(in srgb, var(--color-warning) 50%, transparent);
    background: color-mix(in srgb, var(--color-warning) 10%, transparent);
    font-weight: 600;
  }

  /* Status: a dot plus a word. Tone drives colour; shape distinguishes the
     "nothing happened" states so colour isn't the only signal. */
  .st {
    display: inline-flex;
    align-items: center;
    gap: 0.35rem;
    font-size: 0.8rem;
    white-space: nowrap;
  }
  .dot {
    width: 0.6rem;
    height: 0.6rem;
    border-radius: 50%;
    flex-shrink: 0;
    background: var(--tone, var(--color-pending));
    border: 1.5px solid var(--tone, var(--color-pending));
  }
  .t-ok {
    --tone: var(--color-success);
  }
  .t-fail {
    --tone: var(--color-danger);
  }
  .t-run {
    --tone: var(--color-primary);
  }
  .t-ask {
    --tone: var(--color-ask);
  }
  .t-ask .dot,
  .dot.t-ask {
    background: transparent;
  }
  .t-wait {
    --tone: var(--color-warning);
  }
  .t-skip {
    --tone: var(--color-success);
  }
  .t-skip .dot,
  .dot.t-skip {
    background: transparent;
  }
  .t-idle {
    --tone: var(--color-pending);
  }
  .t-idle .dot,
  .dot.t-idle {
    background: transparent;
    border-style: dashed;
  }
  .t-off {
    --tone: var(--color-text-muted);
  }
  .t-off .dot,
  .dot.t-off {
    background: transparent;
  }
  .t-run .dot,
  .dot.t-run {
    animation: pulse 1.6s ease-in-out infinite;
  }
  @keyframes pulse {
    50% {
      opacity: 0.35;
    }
  }
  @media (prefers-reduced-motion: reduce) {
    .t-run .dot,
    .dot.t-run {
      animation: none;
    }
  }

  .panel {
    background: var(--color-surface);
    border: 1px solid var(--color-border);
    border-radius: var(--radius-lg);
    padding: 0.9rem 1rem;
  }
  section + section {
    margin-top: 1.5rem;
  }

  table {
    width: 100%;
    border-collapse: collapse;
    font-size: 0.85rem;
  }
  th,
  td {
    text-align: left;
    padding: 0.35rem 0.5rem;
    border-bottom: 1px solid var(--color-border);
    vertical-align: middle;
  }
  th {
    color: var(--color-text-muted);
    font-weight: 500;
    font-size: 0.78rem;
  }
  tbody tr:hover {
    background: var(--color-surface-hover);
  }
  .seg {
    display: inline-flex;
    border: 1px solid var(--color-border);
    border-radius: var(--radius);
    overflow: hidden;
    background: var(--color-surface);
  }
  .seg button {
    border: 0;
    background: transparent;
    color: var(--color-text);
    padding: 0.2rem 0.6rem;
    font-size: 0.76rem;
  }
  .seg button + button {
    border-left: 1px solid var(--color-border);
  }
  .seg button:hover {
    background: var(--color-surface-hover);
  }
  .seg button[aria-pressed='true'] {
    background: var(--color-primary);
    color: var(--color-surface);
  }
  .seg button:focus-visible {
    outline: 2px solid var(--color-primary);
    outline-offset: -2px;
  }

  .table-wrap {
    overflow-x: auto;
  }
  .num {
    font-variant-numeric: tabular-nums;
  }

  .back {
    color: var(--color-text-muted);
    font-size: 0.85rem;
  }
  .back:hover {
    color: var(--color-primary);
  }
  .crumbs {
    display: flex;
    gap: 0.4rem;
    align-items: center;
    font-size: 0.85rem;
    color: var(--color-text-muted);
    margin-bottom: 0.4rem;
  }
  .crumbs a {
    color: var(--color-text-muted);
  }
  .crumbs a:hover {
    color: var(--color-primary);
  }

  dialog {
    border: 1px solid var(--color-border);
    border-radius: var(--radius-lg);
    background: var(--color-surface);
    color: var(--color-text);
    padding: 1.1rem 1.25rem;
    max-width: min(560px, calc(100vw - 2rem));
    width: 100%;
    box-shadow: 0 10px 30px rgba(4, 32, 55, 0.25);
  }
  dialog::backdrop {
    background: rgba(4, 32, 55, 0.35);
  }
  .dialog-actions {
    display: flex;
    justify-content: flex-end;
    gap: 0.5rem;
    margin-top: 1rem;
  }
`;

/**
 * The compact page header: one `.line` (title, status, key actions), with `.more` for a
 * toggle. On phones the line splits at `.br`: title and buttons first, the rest below.
 */
export const headerStyles = css`
  .line {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 0.3rem 0.75rem;
  }
  .line h2 {
    min-width: 0;
    overflow-wrap: anywhere;
  }
  .line .spacer {
    flex: 1;
  }
  .br {
    display: none;
  }
  .crumb {
    color: var(--color-text-muted);
    font-weight: 500;
  }
  .sep {
    margin: 0 0.35rem;
    color: var(--color-text-muted);
    font-weight: 400;
  }
  .more {
    display: inline-flex;
    align-items: center;
    gap: 0.25rem;
    padding: 0.1rem 0.2rem;
    border: 0;
    background: transparent;
    color: var(--color-text-muted);
    font-size: 0.78rem;
  }
  .more::after {
    content: '▸';
    transition: transform var(--transition);
  }
  .more[aria-expanded='true']::after {
    transform: rotate(90deg);
  }
  .more:hover {
    color: var(--color-text);
  }
  .more:focus-visible {
    outline: 2px solid var(--color-primary);
    border-radius: var(--radius);
  }
  @media (max-width: 640px) {
    .line {
      gap: 0.25rem 0.6rem;
    }
    .line h2 {
      font-size: 1.15rem;
    }
    .line > * {
      order: 3;
    }
    .line > h2 {
      order: 0;
    }
    .line > .spacer,
    .line > .btn {
      order: 1;
    }
    .line > .br {
      order: 2;
      display: block;
      flex-basis: 100%;
      height: 0;
    }
  }
`;

export type PipelineTab =
  'overview' | 'runs' | 'ci' | 'versions' | 'config' | 'secrets' | 'binding';

/** The tab bar shared by a pipeline's pages; CI only for a pipeline that declares it. */
export function pipelineTabs(id: string, active: PipelineTab, bound = true, ci = false) {
  const tabs: [PipelineTab, string, string][] = [
    ['overview', 'Overview', pipelinePath(id)],
    ['runs', 'Runs', runsPath(id)],
    ...(ci || active === 'ci'
      ? [['ci', 'CI', ciPath(id)] as [PipelineTab, string, string]]
      : []),
    ['versions', 'Versions', versionsPath(id)],
    ['config', 'Config', configPath(id)],
    ['secrets', 'Secrets', secretsPath(id)],
    ...(bound
      ? [['binding', 'Binding', bindingPath(id)] as [PipelineTab, string, string]]
      : []),
  ];
  return html`<nav class="tabs" aria-label="Pipeline">
    ${tabs.map(
      ([key, label, href]) =>
        html`<a
          href=${href}
          @click=${navClick}
          aria-current=${key === active ? 'page' : 'false'}
          >${label}</a
        >`,
    )}
  </nav>`;
}

export const tabStyles = css`
  .tabs {
    display: flex;
    gap: 0.25rem;
    margin-top: 0.9rem;
    border-bottom: 1px solid var(--color-border);
    overflow-x: auto;
    scrollbar-width: none;
  }
  .tabs a {
    flex: none;
    padding: 0.45rem 0.7rem;
    margin-bottom: -1px;
    border-bottom: 2px solid transparent;
    color: var(--color-text-muted);
    font-size: 0.88rem;
    font-weight: 500;
    text-decoration: none;
    transition:
      color var(--transition),
      border-color var(--transition);
  }
  .tabs a:hover {
    color: var(--color-text);
    border-bottom-color: var(--color-border);
  }
  .tabs a[aria-current='page'] {
    color: var(--color-text);
    border-bottom-color: var(--color-primary);
  }
  .tabs a:focus-visible {
    outline: 2px solid var(--color-primary);
    outline-offset: -2px;
    border-radius: var(--radius);
  }
`;

/** A card of labelled values: `.status` > `.cell` (`.grow` takes the rest) > `.label`, `.value`, `.sub`. */
export const statusCardStyles = css`
  .status {
    display: flex;
    flex-wrap: wrap;
    margin-top: 0.75rem;
    background: var(--color-surface);
    border: 1px solid var(--color-border);
    border-radius: var(--radius-lg);
    box-shadow: var(--shadow);
  }
  .cell {
    display: flex;
    flex-direction: column;
    gap: 0.1rem;
    min-width: 0;
    padding: 0.55rem 1rem;
  }
  .cell:not(:last-child) {
    border-right: 1px solid var(--color-border);
  }
  .cell.grow {
    flex: 1;
  }
  .label {
    font-size: 0.68rem;
    font-weight: 600;
    letter-spacing: 0.06em;
    text-transform: uppercase;
    color: var(--color-text-muted);
  }
  .value {
    font-size: 0.98rem;
    font-weight: 600;
    color: var(--color-text);
    text-decoration: none;
    overflow-wrap: anywhere;
  }
  a.value:hover {
    color: var(--color-primary);
  }
  .value.st {
    display: inline-flex;
    align-items: center;
    gap: 0.4rem;
  }
  .sub {
    font-size: 0.78rem;
    color: var(--color-text-muted);
  }
  @media (max-width: 640px) {
    .cell {
      flex: 1 1 40%;
      padding: 0.5rem 0.75rem;
      border-bottom: 1px solid var(--color-border);
    }
    .cell:not(:last-child) {
      border-right: 0;
    }
    .cell.grow {
      flex-basis: 100%;
      border-bottom: 0;
    }
  }
`;

/** A step's links (`ctx.link`): what it made or deployed, opened in a new tab. */
export function stepLinks(links: readonly AttemptLink[] | null | undefined) {
  if (!links?.length) return nothing;
  const stop = (e: Event) => e.stopPropagation();
  return html`<span class="step-links">
    ${links.map(
      (l) =>
        html`<a
          class="step-link"
          href=${l.url}
          target="_blank"
          rel="noopener noreferrer"
          title=${l.url}
          @click=${stop}
          @keydown=${stop}
          ><svg
            viewBox="0 0 24 24"
            fill="none"
            stroke="currentColor"
            stroke-width="2"
            stroke-linecap="round"
            stroke-linejoin="round"
            aria-hidden="true"
          >
            <path d="M15 3h6v6" />
            <path d="M10 14 21 3" />
            <path d="M18 13v6a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h6" /></svg
          >${l.label || linkHost(l.url)}</a
        >`,
    )}
  </span>`;
}

function linkHost(url: string): string {
  try {
    const u = new URL(url);
    return u.host + (u.pathname === '/' ? '' : u.pathname);
  } catch {
    return url;
  }
}

export const stepLinkStyles = css`
  .step-links {
    display: inline-flex;
    flex-wrap: wrap;
    gap: 0.2rem 0.6rem;
    min-width: 0;
  }
  .step-link {
    display: inline-flex;
    align-items: center;
    gap: 0.25rem;
    max-width: 100%;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--color-primary);
    font-size: 0.8rem;
    text-decoration: none;
  }
  .step-link:hover {
    text-decoration: underline;
  }
  .step-link svg {
    flex-shrink: 0;
    width: 0.8rem;
    height: 0.8rem;
  }
`;
