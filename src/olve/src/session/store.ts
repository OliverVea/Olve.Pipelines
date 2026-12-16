/**
 * `~/.olve/session.json` (`$OLVE_HOME/session.json`): the shared sign-in of every Olve CLI, one entry
 * per issuer so beta's and prod's central Dex sit side by side. Owner-only, written through a temp
 * file, and shared with every running CLI: reads that lead to a write, and every refresh, hold the
 * `session.lock` directory beside it.
 */
import {
  mkdirSync,
  readFileSync,
  renameSync,
  rmSync,
  statSync,
  writeFileSync,
} from 'node:fs';
import { dirname, join } from 'node:path';
import { OlveSessionError } from './errors';

/** The file's shape; a file with a higher number was written by a newer CLI and is not touched. */
export const SESSION_SCHEMA = 1;

export type Env = Record<string, string | undefined>;

export type LoginFlow = 'browser' | 'device';

export type IssuerLogin = {
  /** The one refresh token for this issuer; it rotates on every refresh. */
  refreshToken: string;
  /** The scopes the login was granted; refreshes narrow to a subset of them. */
  scope: string;
  /** The services (client IDs) the login covers. */
  audiences: string[];
  user: string | null;
  flow: LoginFlow;
  /** ISO timestamp. */
  at: string;
  /**
   * Set when Dex refused this login's refresh token. The login is kept (who, since when, what it
   * covered, tokens still valid) so status and errors can say what happened; only a new sign-in
   * replaces it.
   */
  refused?: { at: string; reason: string } | null;
};

export type AudienceToken = {
  /** An access token whose `aud` is this service (and the olve-cli client that asked for it). */
  accessToken: string;
  /** ISO timestamp. */
  expiresAt: string | null;
};

export type IssuerSession = {
  clientId: string;
  tokenEndpoint: string | null;
  /** Every service seen signing in through this issuer; the next login asks for all of them. */
  seen: string[];
  login: IssuerLogin | null;
  tokens: Record<string, AudienceToken>;
};

export type SessionFile = {
  schema: number;
  issuers: Record<string, IssuerSession>;
};

/** `$OLVE_HOME/session.json`, else `~/.olve/session.json`. */
export function sessionPath(env: Env): string {
  const home = env.OLVE_HOME || join(env.HOME || env.USERPROFILE || '.', '.olve');
  return join(home, 'session.json');
}

export const normalizeIssuer = (issuer: string): string =>
  issuer.trim().replace(/\/+$/, '');

export const emptyIssuer = (clientId: string): IssuerSession => ({
  clientId,
  tokenEndpoint: null,
  seen: [],
  login: null,
  tokens: {},
});

export function readSession(path: string): SessionFile {
  let text: string;
  try {
    text = readFileSync(path, 'utf8');
  } catch (error) {
    if ((error as { code?: string }).code === 'ENOENT')
      return { schema: SESSION_SCHEMA, issuers: {} };
    throw new OlveSessionError(
      `Could not read the Olve session '${path}': ${describe(error)}`,
    );
  }
  let file: Partial<SessionFile>;
  try {
    file = JSON.parse(
      text.charCodeAt(0) === 0xfeff ? text.slice(1) : text,
    ) as SessionFile;
  } catch (error) {
    throw new OlveSessionError(
      `Could not read the Olve session '${path}': ${describe(error)}`,
    );
  }
  if (typeof file.schema === 'number' && file.schema > SESSION_SCHEMA)
    throw new OlveSessionError(
      `The Olve session '${path}' was written by a newer olve (schema ${file.schema}); update this CLI.`,
    );
  const issuers: Record<string, IssuerSession> = {};
  for (const [issuer, entry] of Object.entries(file.issuers ?? {}))
    issuers[issuer] = {
      ...emptyIssuer(entry.clientId),
      ...entry,
      seen: entry.seen ?? [],
      tokens: entry.tokens ?? {},
    };
  return { schema: SESSION_SCHEMA, issuers };
}

export function writeSession(path: string, session: SessionFile): void {
  const temp = `${path}.${process.pid}.tmp`;
  try {
    mkdirSync(dirname(path), { recursive: true, mode: 0o700 });
    writeFileSync(temp, JSON.stringify({ ...session, schema: SESSION_SCHEMA }, null, 2), {
      mode: 0o600,
    });
    renameSync(temp, path);
  } catch (error) {
    rmSync(temp, { force: true });
    throw new OlveSessionError(
      `Could not write the Olve session '${path}': ${describe(error)}`,
    );
  }
}

const lockDir = (path: string) => join(dirname(path), 'session.lock');
const LOCK_STALE_MS = 60_000;
const LOCK_WAIT_MS = 15_000;

function tryLock(path: string): boolean {
  const dir = lockDir(path);
  try {
    mkdirSync(dirname(path), { recursive: true, mode: 0o700 });
    mkdirSync(dir);
    return true;
  } catch (error) {
    if ((error as { code?: string }).code !== 'EEXIST')
      throw new OlveSessionError(
        `Could not lock the Olve session '${path}': ${describe(error)}`,
      );
    try {
      // A CLI that died holding it: take it over.
      if (Date.now() - statSync(dir).mtimeMs > LOCK_STALE_MS)
        rmSync(dir, { recursive: true, force: true });
    } catch {
      // Released meanwhile: the next try takes it.
    }
    return false;
  }
}

const unlock = (path: string) => rmSync(lockDir(path), { recursive: true, force: true });

const busy = (path: string) =>
  new OlveSessionError(
    `Could not lock the Olve session '${path}': another CLI holds it.`,
  );

/** Holds the session lock while `fn` reads and changes the file; writes what `fn` returns. */
export function updateSession<T>(path: string, fn: (session: SessionFile) => T): T {
  const deadline = Date.now() + LOCK_WAIT_MS;
  while (!tryLock(path)) {
    if (Date.now() > deadline) throw busy(path);
    Bun.sleepSync(50);
  }
  try {
    const session = readSession(path);
    const result = fn(session);
    writeSession(path, session);
    return result;
  } finally {
    unlock(path);
  }
}

/** {@link updateSession} for work that awaits, such as a refresh between the read and the write. */
export async function updateSessionAsync<T>(
  path: string,
  fn: (session: SessionFile) => Promise<T>,
): Promise<T> {
  const deadline = Date.now() + LOCK_WAIT_MS;
  while (!tryLock(path)) {
    if (Date.now() > deadline) throw busy(path);
    await Bun.sleep(50);
  }
  try {
    const session = readSession(path);
    const result = await fn(session);
    writeSession(path, session);
    return result;
  } finally {
    unlock(path);
  }
}

export function describe(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}
