import { LitElement, html, css, nothing, svg } from 'lit';
import { customElement, state, query } from 'lit/decorators.js';
import { api, extractErrorMessage } from '../api/client.js';
import {
  attemptsList,
  bindingsCreate,
  pipelinesDelete,
  pipelinesList,
  runsGet,
  type ActiveAttempt,
  type Pipeline,
  type PipelineStepSummary,
} from '@olve/api';
import { readAll } from '@olve/client';
import { navigate } from '../router.js';
import { formatRelative } from './relative-time.js';
import './confirm-delete-dialog.js';
import type { ConfirmDeleteDialog } from './confirm-delete-dialog.js';
import {
  sharedStyles,
  toneOf,
  statusLabel,
  navClick,
  runPath,
  secretsPath,
  stepPath,
  ciPath,
} from '../styles/ui.js';
import { expiryText } from '../model/secrets.js';
import { disabledTitle, shortDay } from '../model/availability.js';
import { pullTags } from '../model/ci.js';
import { toActivation } from '../model/versions.js';
import { heldBeforeSteps } from '../model/pause.js';
import { LiveController } from '../api/events.js';
import { favorites, onFavoritesChanged } from '../model/favorites.js';
import './favorite-star.js';

const GITHUB_MARK = svg`<svg viewBox="0 0 16 16" fill="currentColor" aria-hidden="true"><path d="M8 0C3.58 0 0 3.58 0 8c0 3.54 2.29 6.53 5.47 7.59.4.07.55-.17.55-.38 0-.19-.01-.82-.01-1.49-2.01.37-2.53-.49-2.69-.94-.09-.23-.48-.94-.82-1.13-.28-.15-.68-.52-.01-.53.63-.01 1.08.58 1.23.82.72 1.21 1.87.87 2.33.66.07-.52.28-.87.51-1.07-1.78-.2-3.64-.89-3.64-3.95 0-.87.31-1.59.82-2.15-.08-.2-.36-1.02.08-2.12 0 0 .67-.21 2.2.82.64-.18 1.32-.27 2-.27.68 0 1.36.09 2 .27 1.53-1.04 2.2-.82 2.2-.82.44 1.1.16 1.92.08 2.12.51.56.82 1.27.82 2.15 0 3.07-1.87 3.75-3.65 3.95.29.25.54.73.54 1.48 0 1.07-.01 1.93-.01 2.2 0 .21.15.46.55.38A8.01 8.01 0 0 0 16 8c0-4.42-3.58-8-8-8z" /></svg>`;

@customElement('pipeline-list-view')
export class PipelineListView extends LitElement {
  static styles = [
    sharedStyles,
    css`
      :host {
        display: block;
      }

      .header {
        display: flex;
        align-items: center;
        gap: 1rem;
        margin-bottom: 1rem;
      }

      .header h2 {
        margin: 0;
        font-size: 1.5rem;
        flex: 1;
      }

      .docs-link,
      .add-btn {
        display: inline-flex;
        align-items: center;
        gap: 0.35rem;
        padding: 0.35rem 0.7rem;
        border-radius: var(--radius);
        border: 1px solid var(--color-border);
        background: var(--color-surface);
        color: var(--color-text);
        font-size: 0.85rem;
        text-decoration: none;
        cursor: pointer;
        transition:
          background var(--transition),
          border-color var(--transition);
      }

      .docs-link:hover,
      .add-btn:hover {
        background: var(--color-surface-hover);
        border-color: var(--color-primary);
        text-decoration: none;
      }

      .docs-link svg,
      .add-btn svg {
        width: 1rem;
        height: 1rem;
      }

      .rows {
        display: grid;
        grid-template-columns: repeat(auto-fill, minmax(min(100%, 30rem), 1fr));
        gap: 0.75rem;
      }

      .pipeline-row {
        display: grid;
        grid-template-columns: minmax(0, 13rem) minmax(0, 1fr) auto;
        grid-template-areas: 'status graph menu';
        align-items: center;
        gap: 1rem;
        padding: 0.6rem 0.5rem 0.6rem 1rem;
        background: var(--color-surface);
        border: 1px solid var(--color-border);
        border-radius: var(--radius-lg);
        box-shadow: var(--shadow);
        transition: border-color var(--transition);
        cursor: pointer;
      }

      .pipeline-row:hover {
        border-color: var(--color-primary);
      }

      .pr-status {
        grid-area: status;
        min-width: 0;
      }

      .pr-graph {
        grid-area: graph;
        min-width: 0;
        display: flex;
        justify-content: center;
      }

      .pr-menu {
        grid-area: menu;
        align-self: center;
        display: flex;
        align-items: center;
        gap: 0.35rem;
      }

      .pipeline-row.has-tags {
        grid-template-areas:
          'status graph menu'
          'tags tags tags';
        grid-template-rows: 1fr auto;
        row-gap: 0.45rem;
      }

      .pc-tags {
        grid-area: tags;
        display: flex;
        align-items: center;
        flex-wrap: wrap;
        gap: 0.3rem 0.4rem;
        font-size: 0.78rem;
        color: var(--color-text-muted);
      }

      .section {
        margin: 0 0 0.6rem;
        font-size: 0.8rem;
        font-weight: 600;
        letter-spacing: 0.06em;
        text-transform: uppercase;
        color: var(--color-text-muted);
      }

      .rows + .section {
        margin-top: 1.25rem;
      }

      @media (max-width: 640px) {
        .pipeline-row {
          grid-template-columns: minmax(0, 1fr) auto;
          grid-template-areas:
            'status menu'
            'graph graph';
          gap: 0.6rem 0.5rem;
          padding: 0.6rem 0.5rem 0.75rem 0.85rem;
        }
        .pr-menu {
          align-self: start;
        }
        .pipeline-row.has-tags {
          grid-template-areas:
            'status menu'
            'tags tags'
            'graph graph';
          grid-template-rows: auto auto 1fr;
        }
      }

      .pc-title {
        display: block;
        overflow: hidden;
        text-overflow: ellipsis;
        white-space: nowrap;
        font-weight: 600;
        font-size: 1rem;
        color: var(--color-text);
        text-decoration: none;
      }

      .pc-title:hover {
        color: var(--color-primary);
      }

      .pc-repo {
        display: inline-flex;
        align-items: center;
        gap: 0.3rem;
        max-width: 100%;
        margin-top: 0.1rem;
        font-size: 0.78rem;
        color: var(--color-text-muted);
        text-decoration: none;
      }

      .pc-repo:hover {
        color: var(--color-primary);
      }

      .pc-repo svg {
        flex-shrink: 0;
        width: 0.85rem;
        height: 0.85rem;
      }

      .pc-repo span {
        overflow: hidden;
        text-overflow: ellipsis;
        white-space: nowrap;
      }

      .btn-delete {
        background: none;
        border: 1px solid var(--color-border);
        color: var(--color-text-muted);
        padding: 0.25rem 0.5rem;
        border-radius: var(--radius);
        font-size: 0.8rem;
        transition: all var(--transition);
      }

      .btn-delete:hover {
        border-color: var(--color-danger);
        color: var(--color-danger);
      }

      .cubes {
        display: flex;
        align-items: center;
        gap: 4px;
        width: max-content;
        max-width: 100%;
        padding: 3px;
        overflow-x: auto;
      }
      .col {
        display: flex;
        flex-direction: column;
        gap: 4px;
      }
      .cube {
        display: block;
        width: 10px;
        height: 10px;
        box-sizing: border-box;
        border-radius: 2px;
        background: var(--tone);
        border: 1.5px solid var(--tone);
        transition: transform var(--transition);
      }
      .cube:hover,
      .cube:focus-visible {
        transform: scale(1.25);
        text-decoration: none;
      }
      .cube.never {
        --tone: var(--color-pending);
        background: transparent;
        border-style: dashed;
      }
      .cube.scheduled,
      .cube.skipped {
        background: color-mix(in srgb, var(--tone) 22%, transparent);
      }
      .cube.t-off {
        background: color-mix(in srgb, var(--tone) 55%, transparent);
        border-color: transparent;
      }
      .cube.paused {
        background: color-mix(in srgb, var(--tone) 22%, transparent);
        border-style: dashed;
      }
      .cube.blocked {
        outline: 1.5px solid var(--color-warning);
        outline-offset: 1px;
      }
      .cube.in-progress {
        animation: pulse 1.6s ease-in-out infinite;
      }
      @media (prefers-reduced-motion: reduce) {
        .cube.in-progress {
          animation: none;
        }
      }

      .tag {
        font-size: 0.72rem;
        padding: 0 0.45rem;
        border-radius: 999px;
        border: 1px solid var(--color-border);
      }
      .tag.warn {
        color: var(--color-warning);
        border-color: color-mix(in srgb, var(--color-warning) 50%, transparent);
      }
      .tag.bad {
        color: var(--color-danger);
        border-color: color-mix(in srgb, var(--color-danger) 50%, transparent);
      }
      .tag.ask {
        color: var(--color-ask);
        border-color: color-mix(in srgb, var(--color-ask) 50%, transparent);
        border-style: dashed;
      }
      .tag.run {
        color: var(--color-primary);
        border-color: color-mix(in srgb, var(--color-primary) 50%, transparent);
      }
      .tag.open {
        color: inherit;
      }
      .tag.toned {
        color: var(--tone);
        border-color: color-mix(in srgb, var(--tone) 50%, transparent);
      }
      .tag.toned a {
        color: inherit;
      }
      .tag.live {
        display: inline-flex;
        align-items: center;
        gap: 0.3rem;
      }
      .tag.live .dot {
        width: 0.5rem;
        height: 0.5rem;
      }

      .pipeline-row.disabled .pr-graph {
        opacity: 0.45;
      }
      .tag.reason {
        max-width: 100%;
        overflow: hidden;
        text-overflow: ellipsis;
        white-space: nowrap;
      }

      .pc-empty {
        font-size: 0.8rem;
        color: var(--color-text-muted);
        font-style: italic;
      }

      .empty {
        color: var(--color-text-muted);
        padding: 2rem;
        text-align: center;
      }

      .error {
        color: var(--color-danger);
        padding: 1rem;
      }
    `,
  ];

  @state() declare private _pipelines: Pipeline[];
  @state() declare private _waiting: ActiveAttempt[];
  /** Per pipeline id: the steps a paused run won't start yet. */
  @state() declare private _pausedBefore: Map<string, Map<string, number[]>>;
  @state() declare private _loading: boolean;
  @state() declare private _error: string | null;
  @state() declare private _loaded: boolean;
  @state() declare private _deleting: Pipeline | null;
  @state() declare private _favorites: Set<string>;
  private _unsubscribe?: () => void;
  @query('confirm-delete-dialog') declare private _confirmDelete: ConfirmDeleteDialog;

  constructor() {
    super();
    this._pipelines = [];
    this._waiting = [];
    this._pausedBefore = new Map();
    this._loading = true;
    this._error = null;
    this._loaded = false;
    this._deleting = null;
    this._favorites = favorites();
    new LiveController(
      this,
      () => this._load(true),
      () => true,
    );
  }

  connectedCallback(): void {
    super.connectedCallback();
    this._unsubscribe = onFavoritesChanged(() => (this._favorites = favorites()));
    this._load();
  }

  disconnectedCallback(): void {
    super.disconnectedCallback();
    this._unsubscribe?.();
  }

  private async _load(silent = false) {
    if (!silent) {
      this._loading = true;
      this._error = null;
    }
    try {
      const [pipelines, waiting] = await Promise.all([
        readAll((page) => pipelinesList({ client: api, query: page }), { limit: 500 }),
        readAll(
          (page) => attemptsList({ client: api, query: { status: 'waiting', ...page } }),
          { limit: 500 },
        ).catch(() => null),
      ]);
      // The API answers pipelines by id; shown by name.
      this._pipelines = (pipelines ?? []).sort((a, b) =>
        (a.name ?? '').localeCompare(b.name ?? ''),
      );
      this._waiting = waiting ?? [];
      void this._loadPaused(this._pipelines);
      this._loaded = true;
      this._error = null;
    } catch (e) {
      const message = extractErrorMessage(e);
      this._error = silent && this._loaded ? `Couldn't refresh: ${message}` : message;
    } finally {
      if (!silent) this._loading = false;
    }
  }

  private async _loadPaused(pipelines: Pipeline[]) {
    const entries = await Promise.all(
      pipelines
        .filter((p) => p.health?.pausedRuns?.length)
        .map(async (p): Promise<[string, Map<string, number[]>]> => {
          const runs = await Promise.all(
            (p.health?.pausedRuns ?? []).map((r) =>
              runsGet({ client: api, path: { pipelineId: p.id ?? '', number: r.number } })
                .then((x) => x.data ?? null)
                .catch(() => null),
            ),
          );
          return [p.id ?? '', heldBeforeSteps(runs.filter((x) => x !== null))];
        }),
    );
    this._pausedBefore = new Map(entries);
  }

  render() {
    return html`
      <div class="header">
        <h2>Pipelines</h2>
        <a class="docs-link" href="/docs/index" @click=${this._navToDocs}>
          <svg
            viewBox="0 0 24 24"
            fill="none"
            stroke="currentColor"
            stroke-width="2"
            stroke-linecap="round"
            stroke-linejoin="round"
          >
            <path d="M4 19.5A2.5 2.5 0 0 1 6.5 17H20" />
            <path d="M6.5 2H20v20H6.5A2.5 2.5 0 0 1 4 19.5v-15A2.5 2.5 0 0 1 6.5 2z" />
          </svg>
          <span>Docs</span>
        </a>
        <button class="add-btn" type="button" @click=${this._create}>
          <svg
            viewBox="0 0 24 24"
            fill="none"
            stroke="currentColor"
            stroke-width="2"
            stroke-linecap="round"
            stroke-linejoin="round"
          >
            <path d="M12 5v14" />
            <path d="M5 12h14" />
          </svg>
          <span>Add pipeline</span>
        </button>
      </div>
      ${this._error ? html`<p class="error">${this._error}</p>` : ''}
      ${
        !this._loaded
          ? ''
          : this._pipelines.length
            ? this._renderLists()
            : html`<p class="empty">No pipelines yet. Add one to bind a repository.</p>`
      }
      <confirm-delete-dialog
        .name=${this._deleting?.name ?? ''}
        consequence="Its runs, versions, binding and secrets are deleted. This can't be undone."
        .onConfirm=${this._delete}
      ></confirm-delete-dialog>
    `;
  }

  /** Favorites, other pipelines, then disabled ones (most recently disabled first). */
  private _renderLists() {
    const rows = (list: Pipeline[]) =>
      html`<div class="rows">${list.map((p) => this._renderRow(p))}</div>`;
    const active = this._pipelines.filter((p) => !p.health?.disabled);
    const disabled = this._pipelines
      .filter((p) => p.health?.disabled)
      .sort(
        (a, b) =>
          Date.parse(b.health?.disabled?.at ?? '') -
          Date.parse(a.health?.disabled?.at ?? ''),
      );
    const starred = active.filter((p) => this._favorites.has(p.id ?? ''));
    const rest = active.filter((p) => !this._favorites.has(p.id ?? ''));
    const top = starred.length
      ? html`<h3 class="section">Favorites</h3>
          ${rows(starred)}
          ${
            rest.length
              ? html`<h3 class="section">Other pipelines</h3>
                  ${rows(rest)}`
              : nothing
          }`
      : rest.length
        ? rows(rest)
        : nothing;
    return html`${top}
    ${
      disabled.length
        ? html`<h3 class="section">Disabled pipelines</h3>
            ${rows(disabled)}`
        : nothing
    }`;
  }

  private _renderRow(p: Pipeline) {
    const pills = this._renderPills(p);
    return html`
      <div
        class="pipeline-row ${p.health?.disabled ? 'disabled' : ''} ${
          pills ? 'has-tags' : ''
        }"
        @click=${(e: MouseEvent) => this._cardClick(e, p)}
      >
        <div class="pr-status">
          <a
            class="pc-title"
            href="/pipeline/${p.id}"
            title=${p.name ?? ''}
            @click=${(e: Event) => this._navToPipeline(e, p.name ?? '')}
            >${p.name}</a
          >
          ${
            p.repo
              ? html`<a
                  class="pc-repo"
                  href=${this._repoUrl(p.repo)}
                  target="_blank"
                  rel="noopener"
                  >${GITHUB_MARK}<span>${p.repo}</span></a
                >`
              : nothing
          }
        </div>
        <div class="pr-graph">
          ${
            p.stages?.length
              ? this._renderCubes(p)
              : html`<span class="pc-empty">No steps yet</span>`
          }
        </div>
        <div class="pr-menu">
          <favorite-star .pipelineId=${p.id ?? ''}></favorite-star>
          <button class="btn-delete" type="button" @click=${() => this._askDelete(p)}>
            Delete
          </button>
        </div>
        ${pills ? html`<div class="pc-tags">${pills}</div>` : nothing}
      </div>
    `;
  }

  /** Stages left to right, a stage's steps stacked and centred. */
  private _renderCubes(p: Pipeline) {
    const held = new Set(
      (p.health?.heldRuns ?? []).map((r) => r.heldAt).filter((x): x is string => !!x),
    );
    const blocked = new Set(p.health?.blockedSteps ?? []);
    const paused = this._pausedBefore.get(p.id ?? '') ?? new Map<string, number[]>();
    return html`<div class="cubes">
      ${(p.stages ?? []).map(
        (s) =>
          html`<div class="col">
            ${(s.steps ?? []).map((st) =>
              this._cube(p.id ?? '', st, held, blocked, paused),
            )}
          </div>`,
      )}
    </div>`;
  }

  private _cube(
    pipelineId: string,
    step: PipelineStepSummary,
    held: Set<string>,
    blocked: Set<string>,
    paused: Map<string, number[]>,
  ) {
    const name = step.name ?? '';
    const waiting = held.has(name) || paused.has(name);
    const status = held.has(name)
      ? 'held'
      : paused.has(name)
        ? 'paused'
        : (step.status ?? '');
    const label = status ? statusLabel(status) : 'never run';
    const tip = [
      name,
      label,
      step.runNumber && !waiting ? `#${step.runNumber}` : '',
      step.at && !waiting ? formatRelative(new Date(step.at)) : '',
      blocked.has(name) ? 'blocked' : '',
    ]
      .filter(Boolean)
      .join(' · ');
    return html`<a
      class="cube t-${toneOf(status)} ${status || 'never'} ${
        blocked.has(name) ? 'blocked' : ''
      }"
      href=${stepPath(pipelineId, name)}
      @click=${navClick}
      title=${tip}
      aria-label=${tip}
    ></a>`;
  }

  /** The card's pills: the newest run in its status colour first. */
  private _renderPills(p: Pipeline) {
    const h = p.health;
    if (!h) return null;
    const a = toActivation(h.activation);
    const last = h.lastRun;
    const held = h.heldRuns ?? [];
    const blocked = h.blockedSteps ?? [];
    const expiring = h.expiringSecrets ?? [];
    const waiting = this._waiting.filter((w) => String(w.pipelineId) === p.id);
    const tags = pullTags(h.ci);
    const tone = toneOf(last?.status);
    return html`
      ${
        last
          ? html`<span class="tag toned t-${tone} ${tone === 'run' ? 'live' : ''}"
              >${tone === 'run' ? html`<span class="dot"></span>` : nothing}<span
                ><a href=${runPath(p.id ?? '', last.number)} @click=${navClick}
                  >#${last.number}</a
                >
                ${statusLabel(last.status)}
                <relative-time
                  .value=${last.finishedAt ?? last.createdAt}
                ></relative-time></span
            ></span>`
          : html`<span class="tag">never run</span>`
      }
      ${
        h.disabled
          ? html`<span class="tag reason" title=${disabledTitle(h.disabled)}
                >${h.disabled.reason}</span
              >${
                h.disabled.enableAt
                  ? html`<span class="tag">until ${shortDay(h.disabled.enableAt)}</span>`
                  : nothing
              }`
          : nothing
      }
      ${
        a.kind === 'draining'
          ? html`<span class="tag warn">switching v${a.from} → v${a.to}</span>`
          : nothing
      }
      ${a.kind === 'none' ? html`<span class="tag">no version</span>` : nothing}
      ${
        (h.runningRuns ?? 0) > 1
          ? html`<span class="tag run">${h.runningRuns} running</span>`
          : nothing
      }
      ${
        expiring.length
          ? html`<a
              class="tag ${expiring.some((e) => e.expired) ? 'bad' : 'warn'}"
              href=${secretsPath(p.id ?? '')}
              @click=${navClick}
              title=${expiring.map((e) => expiryText(e, new Date())).join('\n')}
              >${expiring.some((e) => e.expired) ? 'secret expired' : 'secret expiring'}</a
            >`
          : nothing
      }
      ${
        waiting.length
          ? html`<a
              class="tag ask"
              href="${runPath(p.id ?? '', waiting[0].run)}?step=${encodeURIComponent(
                waiting[0].step ?? '',
              )}"
              @click=${navClick}
              >${waiting.length} waiting for input</a
            >`
          : nothing
      }
      ${
        tags.open
          ? html`<a class="tag open" href=${ciPath(p.id ?? '')} @click=${navClick}
              >${tags.open}</a
            >`
          : nothing
      }
      ${
        tags.failing
          ? html`<a class="tag bad" href=${ciPath(p.id ?? '')} @click=${navClick}
              >${tags.failing}</a
            >`
          : nothing
      }
      ${tags.running ? html`<span class="tag run">${tags.running}</span>` : nothing}
      ${held.length ? html`<span class="tag warn">${held.length} held</span>` : nothing}
      ${
        h.pausedRuns?.length
          ? html`<span class="tag warn">${h.pausedRuns.length} paused</span>`
          : nothing
      }
      ${
        blocked.length
          ? html`<span class="tag warn">${blocked.length} blocked</span>`
          : nothing
      }
    `;
  }

  private _repoUrl(repo: string): string {
    // Bindings store an "owner/name" slug; render a GitHub URL. If a full URL is
    // ever stored, pass it through.
    if (repo.startsWith('http://') || repo.startsWith('https://')) return repo;
    return `https://github.com/${repo}`;
  }

  private _navToDocs(e: Event) {
    e.preventDefault();
    navigate('/docs/index');
  }

  // Links, cubes and buttons keep their own targets; text selection doesn't navigate.
  private _cardClick(e: MouseEvent, p: Pipeline) {
    if (
      e.composedPath().some((el) => el instanceof HTMLElement && el.matches('a, button'))
    )
      return;
    if (window.getSelection()?.toString()) return;
    const href = `/pipeline/${p.id}`;
    if (e.ctrlKey || e.metaKey) window.open(href, '_blank');
    else navigate(href, { pipelineName: p.name ?? '' });
  }

  private _navToPipeline(e: Event, name: string) {
    e.preventDefault();
    const href = (e.currentTarget as HTMLAnchorElement).getAttribute('href')!;
    navigate(href, { pipelineName: name });
  }

  private async _create() {
    const repo = window.prompt('Repository (owner/name)');
    if (!repo) return;
    this._error = null;
    try {
      await bindingsCreate({ client: api, body: { repo } });
    } catch (e) {
      this._error = extractErrorMessage(e);
      return;
    }
    await this._load();
  }

  private async _askDelete(p: Pipeline) {
    this._deleting = p;
    await this.updateComplete;
    this._confirmDelete.open();
  }

  private _delete = async () => {
    const id = this._deleting?.id;
    if (!id) return;
    try {
      await pipelinesDelete({ client: api, path: { pipelineId: id } });
    } catch (e) {
      throw new Error(extractErrorMessage(e), { cause: e });
    }
    this._deleting = null;
    await this._load();
  };
}

declare global {
  interface HTMLElementTagNameMap {
    'pipeline-list-view': PipelineListView;
  }
}
