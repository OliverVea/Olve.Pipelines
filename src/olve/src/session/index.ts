/**
 * The shared Olve session: one sign-in at the central Dex, kept by `olve login` in
 * `~/.olve/session.json`, that every Olve CLI (pl, vr, wkvm, ...) uses for instances on that issuer.
 *
 * The login holds one refresh token covering every service seen on the issuer. A service is never
 * handed that login's token: each gets its own access token, minted by a refresh narrowed to its
 * audience (`aud` = [the service, olve-cli]) and cached per service.
 *
 * This folder is the source of truth in Olve.Template.Api (`src/olve/src/session/`) and is vendored
 * unchanged into each CLI; change it there and sync.
 */
import { refresh, TokenError, userOf } from './oidc';
import {
  emptyIssuer,
  normalizeIssuer,
  readSession,
  updateSession,
  updateSessionAsync,
  sessionPath,
  type AudienceToken,
  type Env,
  type IssuerSession,
} from './store';

export { OlveSessionError } from './errors';
export {
  normalizeIssuer,
  readSession,
  sessionPath,
  SESSION_SCHEMA,
  type IssuerSession,
  type SessionFile,
} from './store';

/** The central Dex's public client for every CLI. */
export const OLVE_CLI_CLIENT_ID = 'olve-cli';
/** The issuer `olve login` signs in to unless told otherwise (prod's central Dex). */
export const DEFAULT_ISSUER = 'https://auth.ovea.pro/dex';
export const BASE_SCOPES = ['openid', 'profile', 'email', 'groups', 'offline_access'];
const AUDIENCE_PREFIX = 'audience:server:client_id:';

export const audienceScope = (clientId: string): string =>
  `${AUDIENCE_PREFIX}${clientId}`;

/** The central Dex of each stage; `$OLVE_ISSUERS` (comma-separated) adds more, e.g. a local test Dex. */
export const CENTRAL_ISSUERS = [DEFAULT_ISSUER, 'https://auth-beta.ovea.pro/dex'];

/**
 * Whether an instance signs in through the shared session: its OIDC authority is a central Dex.
 * Any other authority (a bundled Dex at `https://<host>/dex`, a local one) keeps the CLI's own
 * per-profile login.
 */
export function isSharedIssuer(
  authority: string,
  env: Record<string, string | undefined>,
): boolean {
  const extra = (env.OLVE_ISSUERS ?? '').split(',').filter((s) => s.trim());
  return [...CENTRAL_ISSUERS, ...extra]
    .map(normalizeIssuer)
    .includes(normalizeIssuer(authority));
}

/**
 * The issuer `olve login` signs in to without --issuer: `$OLVE_ISSUER`, else the only issuer the
 * session knows (signed in or seen by a CLI), else prod's central Dex.
 */
export function defaultIssuer(env: Env, path: string = sessionPath(env)): string {
  if (env.OLVE_ISSUER) return normalizeIssuer(env.OLVE_ISSUER);
  const known = Object.keys(readSession(path).issuers);
  return known.length === 1 ? known[0]! : DEFAULT_ISSUER;
}

/**
 * The command that signs in to `issuer`: plain `olve login` when that is where `olve login` goes by
 * default (`defaultIssuer` for the session in `env`, or at `path`; given neither, prod's central Dex).
 */
export function loginCommandFor(issuer: string, env?: Env, path?: string): string {
  const key = normalizeIssuer(issuer);
  const fallback = env || path ? defaultIssuer(env ?? {}, path) : DEFAULT_ISSUER;
  return key === fallback ? 'olve login' : `olve login --issuer ${key}`;
}

export type SessionToken =
  { ok: true; token: string; user: string | null } | { ok: false; problem: string };

type Io = { fetch: typeof fetch; now(): Date; log?(message: string): void };

const SKEW_MS = 60_000;

const fresh = (token: AudienceToken | undefined, now: Date): token is AudienceToken =>
  !!token && !!token.expiresAt && Date.parse(token.expiresAt) > now.getTime() + SKEW_MS;

/**
 * Records that `audience` (a service's client ID) signs in through `issuer`, so the next
 * `olve login` asks for it. Says whether the current login already covers it.
 */
export function noteAudience(
  path: string,
  issuer: string,
  audience: string,
): { covered: boolean; user: string | null } {
  const key = normalizeIssuer(issuer);
  const existing = readSession(path).issuers[key];
  if (existing?.seen.includes(audience)) return covered(existing, audience);
  return updateSession(path, (session) => {
    const entry = (session.issuers[key] ??= emptyIssuer(OLVE_CLI_CLIENT_ID));
    if (!entry.seen.includes(audience)) entry.seen = [...entry.seen, audience].sort();
    return covered(entry, audience);
  });
}

/** A login covers an audience only while Dex still accepts it: a refused login needs a new sign-in. */
const covered = (entry: IssuerSession, audience: string) => ({
  covered:
    !!entry.login && !entry.login.refused && entry.login.audiences.includes(audience),
  user: entry.login?.user ?? null,
});

/** What to tell the user about a login Dex refused, and how to put it right. */
export const refusedProblem = (
  issuer: string,
  refused: { at: string; reason: string },
  login: string,
): string =>
  `Dex at ${issuer} refused the Olve session's refresh token at ${refused.at} (${refused.reason}). ` +
  `Dex keeps one olve-cli sign-in per account, so this happens when the account signs in again ` +
  `elsewhere, or when one sign-in page is approved twice (e.g. the link and the QR code). ` +
  `Run \`${login}\` and approve once.`;

/**
 * An access token for `audience` from the shared session: the cached one while it is fresh, else
 * one minted by a refresh narrowed to that audience. The refresh holds the lock across read,
 * request and write, since the refresh token rotates. `problem` says what the user should run.
 */
export async function sessionToken(
  path: string,
  issuer: string,
  audience: string,
  io: Io,
): Promise<SessionToken> {
  const key = normalizeIssuer(issuer);
  const { covered: isCovered } = noteAudience(path, key, audience);
  // After noting the audience, so a first issuer is the default and needs no --issuer.
  const login = loginCommandFor(key, undefined, path);
  const entry = readSession(path).issuers[key];
  if (!entry?.login)
    return { ok: false, problem: `Not signed in to ${key}. Run \`${login}\`.` };
  const cached = entry.tokens[audience];
  // A token minted before a refusal is still good until it expires.
  if (entry.login.refused && !fresh(cached, io.now()))
    return { ok: false, problem: refusedProblem(key, entry.login.refused, login) };
  if (!isCovered && !entry.login.refused)
    return {
      ok: false,
      problem: `The Olve session for ${key} does not cover ${audience} yet. Run \`${login}\` to add it.`,
    };
  if (fresh(cached, io.now()))
    return { ok: true, token: cached.accessToken, user: entry.login.user };

  return updateSessionAsync(path, async (session): Promise<SessionToken> => {
    const current = session.issuers[key];
    if (!current?.login || !current.tokenEndpoint)
      return { ok: false, problem: `Not signed in to ${key}. Run \`${login}\`.` };
    const again = current.tokens[audience];
    if (fresh(again, io.now())) {
      io.log?.(`olve session: ${audience} token already refreshed by another CLI`);
      return { ok: true, token: again.accessToken, user: current.login.user };
    }
    if (current.login.refused)
      return { ok: false, problem: refusedProblem(key, current.login.refused, login) };
    const scope = [
      ...current.login.scope
        .split(' ')
        .filter((s) => s && !s.startsWith(AUDIENCE_PREFIX)),
      audienceScope(audience),
    ].join(' ');
    io.log?.(
      `olve session: minting a ${audience} token (refresh narrowed to its audience)`,
    );
    try {
      const renewed = await refresh(
        io.fetch,
        current.tokenEndpoint,
        current.clientId,
        current.login.refreshToken,
        io.now,
        scope,
      );
      current.login = {
        ...current.login,
        refreshToken: renewed.refreshToken || current.login.refreshToken,
        user: userOf(renewed.accessToken) ?? current.login.user,
      };
      current.tokens = {
        ...current.tokens,
        [audience]: {
          accessToken: renewed.accessToken,
          expiresAt: renewed.expiresAt ?? null,
        },
      };
      return { ok: true, token: renewed.accessToken, user: current.login.user };
    } catch (error) {
      if (error instanceof TokenError && error.error === 'invalid_scope') {
        // Dex will not mint this one service's token (e.g. it no longer trusts olve-cli): the
        // login and the other services' tokens stay.
        current.login = {
          ...current.login,
          audiences: current.login.audiences.filter((a) => a !== audience),
        };
        return {
          ok: false,
          problem: `Dex at ${key} refused a token for ${audience} (${error.message}); the rest of the Olve session is kept. Check that the central Dex registers ${audience} with trustedPeers: [${current.clientId}], then run \`${login}\`.`,
        };
      }
      if (error instanceof TokenError && error.status >= 400 && error.status < 500) {
        // Revoked, expired, replaced or no longer allowed upstream: only a new login helps. Keep
        // the record (and tokens still valid) so the user is told what happened, not signed out.
        const refused = { at: io.now().toISOString(), reason: error.message };
        current.login = { ...current.login, refused };
        return { ok: false, problem: refusedProblem(key, refused, login) };
      }
      io.log?.(
        `olve session: refresh failed: ${error instanceof Error ? error.message : error}`,
      );
      const stale: AudienceToken | undefined = current.tokens[audience];
      if (stale) return { ok: true, token: stale.accessToken, user: current.login.user };
      return {
        ok: false,
        problem: `Could not get a token for ${audience} from ${key}: ${error instanceof Error ? error.message : error}`,
      };
    }
  });
}
