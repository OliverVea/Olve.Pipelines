import { afterEach, beforeEach, describe, expect, test } from 'bun:test';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { run, type Io } from '../src/cli';
import {
  defaultIssuer,
  isSharedIssuer,
  loginCommandFor,
  noteAudience,
  OlveSessionError,
  readSession,
  sessionPath,
  sessionToken,
} from '../src/session';
import { updateSession } from '../src/session/store';

const ISSUER = 'https://auth.ovea.pro/dex';
const now = new Date('2026-12-09T12:00:00Z');
let home = '';
let path = '';

const jwt = (claims: Record<string, unknown>) =>
  `e30.${Buffer.from(JSON.stringify(claims)).toString('base64url')}.sig`;

function signIn(audiences: string[]) {
  updateSession(path, (s) => {
    s.issuers[ISSUER] = {
      clientId: 'olve-cli',
      tokenEndpoint: `${ISSUER}/token`,
      seen: audiences,
      login: {
        refreshToken: 'rt-0',
        scope: `openid profile email groups offline_access ${audiences.map((a) => `audience:server:client_id:${a}`).join(' ')}`,
        audiences,
        user: 'OliverVea',
        flow: 'browser',
        at: now.toISOString(),
      },
      tokens: {},
    };
  });
}

type Call = { body: URLSearchParams };
function fakeDex(respond: (body: URLSearchParams, n: number) => Response) {
  const calls: Call[] = [];
  const fetchFn = (async (_url: string, init?: RequestInit) => {
    const body = new URLSearchParams(String(init?.body));
    calls.push({ body });
    await Bun.sleep(20);
    return respond(body, calls.length);
  }) as unknown as typeof fetch;
  return { calls, io: { fetch: fetchFn, now: () => now } };
}

const ok = (n: number, aud: string) =>
  Response.json({
    access_token: jwt({ aud: [aud, 'olve-cli'], preferred_username: 'OliverVea' }),
    refresh_token: `rt-${n}`,
    expires_in: 3600,
  });

beforeEach(() => {
  home = mkdtempSync(join(tmpdir(), 'olve-'));
  path = sessionPath({ OLVE_HOME: home });
});
afterEach(() => rmSync(home, { recursive: true, force: true }));

describe('isSharedIssuer', () => {
  test('a central Dex is the shared session; a bundled or other Dex is not', () => {
    expect(isSharedIssuer('https://auth.ovea.pro/dex/', {})).toBe(true);
    expect(isSharedIssuer('https://auth-beta.ovea.pro/dex', {})).toBe(true);
    expect(isSharedIssuer('https://kvm-private.ovea.pro/dex', {})).toBe(false);
    expect(isSharedIssuer('http://127.0.0.1:5556/dex', {})).toBe(false);
    expect(
      isSharedIssuer('http://127.0.0.1:5556/dex', {
        OLVE_ISSUERS: 'http://127.0.0.1:5556/dex',
      }),
    ).toBe(true);
  });

  test('the login command names a non-default issuer', () => {
    expect(loginCommandFor('https://auth.ovea.pro/dex/')).toBe('olve login');
    expect(loginCommandFor('https://auth-beta.ovea.pro/dex')).toBe(
      'olve login --issuer https://auth-beta.ovea.pro/dex',
    );
  });

  test('olve login needs no --issuer when the session knows only one issuer', () => {
    const env = { OLVE_HOME: home };
    const beta = 'https://auth-beta.ovea.pro/dex';
    expect(defaultIssuer(env)).toBe(ISSUER);
    noteAudience(path, beta, 'olve-webkvm');
    expect(defaultIssuer(env)).toBe(beta);
    expect(loginCommandFor(beta, env)).toBe('olve login');
    expect(defaultIssuer({ ...env, OLVE_ISSUER: `${ISSUER}/` })).toBe(ISSUER);
    noteAudience(path, ISSUER, 'olve-webkvm');
    expect(defaultIssuer(env)).toBe(ISSUER);
    expect(loginCommandFor(beta, env)).toBe(`olve login --issuer ${beta}`);
  });
});

describe('olve --help', () => {
  test('every command prints help with --help or -h and does nothing else', async () => {
    for (const argv of [
      ['login', '--help'],
      ['login', '-h'],
      ['logout', '--help'],
      ['update', '--all', '-h'],
      ['token', '--help'],
    ]) {
      const out: string[] = [];
      const io = {
        env: { OLVE_HOME: home },
        fetch: () => {
          throw new Error(`${argv.join(' ')} reached the network`);
        },
        now: () => now,
        stdout: (l: string) => out.push(l),
        stderr: (l: string) => out.push(l),
        openBrowser: () => {
          throw new Error(`${argv.join(' ')} opened a browser`);
        },
        exec: () => {
          throw new Error(`${argv.join(' ')} ran a CLI`);
        },
      } as unknown as Io;
      expect(await run(argv, io)).toBe(0);
      expect(out[0]).toStartWith('olve - the shared sign-in of the Olve CLIs');
    }
    expect(readSession(path).issuers).toEqual({});
  });
});

describe('sessionToken', () => {
  test('without a login it says to run olve login, and remembers the service', async () => {
    const { io } = fakeDex(() => new Response(null, { status: 500 }));
    const result = await sessionToken(path, ISSUER, 'olve-webkvm', io);
    expect(result).toEqual({
      ok: false,
      problem: `Not signed in to ${ISSUER}. Run \`olve login\`.`,
    });
    expect(readSession(path).issuers[ISSUER]?.seen).toEqual(['olve-webkvm']);
  });

  test('a service the login does not cover asks for a new login', async () => {
    signIn(['olve-pipelines']);
    const { io, calls } = fakeDex(() => new Response(null, { status: 500 }));
    const result = await sessionToken(path, ISSUER, 'olve-webkvm', io);
    expect(result.ok).toBe(false);
    expect(!result.ok && result.problem).toContain('does not cover olve-webkvm yet');
    expect(calls).toHaveLength(0);
    expect(noteAudience(path, ISSUER, 'olve-webkvm').covered).toBe(false);
  });

  test('mints a token narrowed to the one audience, rotates the refresh token and caches it', async () => {
    signIn(['olve-pipelines', 'olve-webkvm']);
    const { io, calls } = fakeDex((_b, n) => ok(n, 'olve-webkvm'));
    const first = await sessionToken(path, ISSUER, 'olve-webkvm', io);
    expect(first.ok).toBe(true);
    expect(calls).toHaveLength(1);
    expect(calls[0]!.body.get('scope')).toBe(
      'openid profile email groups offline_access audience:server:client_id:olve-webkvm',
    );
    expect(calls[0]!.body.get('refresh_token')).toBe('rt-0');
    const entry = readSession(path).issuers[ISSUER]!;
    expect(entry.login?.refreshToken).toBe('rt-1');
    expect(Object.keys(entry.tokens)).toEqual(['olve-webkvm']);

    const second = await sessionToken(path, ISSUER, 'olve-webkvm', io);
    expect(second).toEqual(first);
    expect(calls).toHaveLength(1);
  });

  test('two CLIs at once refresh once: the second waits on the lock and takes the new token', async () => {
    signIn(['olve-webkvm']);
    const { io, calls } = fakeDex((_b, n) => ok(n, 'olve-webkvm'));
    const [a, b] = await Promise.all([
      sessionToken(path, ISSUER, 'olve-webkvm', io),
      sessionToken(path, ISSUER, 'olve-webkvm', io),
    ]);
    expect(calls).toHaveLength(1);
    expect(a).toEqual(b);
  });

  test('a refused refresh keeps the login, says why, and needs a new sign-in', async () => {
    signIn(['olve-pipelines', 'olve-webkvm']);
    updateSession(path, (s) => {
      s.issuers[ISSUER]!.tokens['olve-webkvm'] = {
        accessToken: 'still-good',
        expiresAt: new Date(now.getTime() + 3_600_000).toISOString(),
      };
    });
    const { io, calls } = fakeDex(() =>
      Response.json(
        {
          error: 'invalid_request',
          error_description:
            'Refresh token is invalid or has already been claimed by another client.',
        },
        { status: 400 },
      ),
    );
    const result = await sessionToken(path, ISSUER, 'olve-pipelines', io);
    expect(result.ok).toBe(false);
    expect(!result.ok && result.problem).toContain('refused the Olve session');
    expect(!result.ok && result.problem).toContain('already been claimed');
    expect(!result.ok && result.problem).toContain('Run `olve login`');
    const entry = readSession(path).issuers[ISSUER]!;
    expect(entry.login?.user).toBe('OliverVea');
    expect(entry.login?.refused?.reason).toContain('already been claimed');
    expect(entry.seen).toEqual(['olve-pipelines', 'olve-webkvm']);
    // The next login is needed (pl login signs in again), but a token minted before still works.
    expect(noteAudience(path, ISSUER, 'olve-pipelines').covered).toBe(false);
    expect(await sessionToken(path, ISSUER, 'olve-webkvm', io)).toEqual({
      ok: true,
      token: 'still-good',
      user: 'OliverVea',
    });
    // Asking again does not hit Dex with the dead refresh token.
    const again = await sessionToken(path, ISSUER, 'olve-pipelines', io);
    expect(!again.ok && again.problem).toContain('refused the Olve session');
    expect(calls).toHaveLength(1);
  });

  test('a service Dex will not mint a token for is dropped; the login stays', async () => {
    signIn(['olve-pipelines', 'olve-webkvm']);
    const { io } = fakeDex((body, n) =>
      body.get('scope')?.includes('olve-webkvm')
        ? Response.json(
            {
              error: 'invalid_scope',
              error_description: 'Client olve-cli is not a trusted peer',
            },
            { status: 400 },
          )
        : ok(n, 'olve-pipelines'),
    );
    const refused = await sessionToken(path, ISSUER, 'olve-webkvm', io);
    expect(!refused.ok && refused.problem).toContain('rest of the Olve session is kept');
    const entry = readSession(path).issuers[ISSUER]!;
    expect(entry.login?.refused ?? null).toBeNull();
    expect(entry.login?.audiences).toEqual(['olve-pipelines']);
    expect((await sessionToken(path, ISSUER, 'olve-pipelines', io)).ok).toBe(true);
  });

  test('olve status shows a refused session and what to run', async () => {
    signIn(['olve-pipelines']);
    updateSession(path, (s) => {
      s.issuers[ISSUER]!.login!.refused = { at: now.toISOString(), reason: 'gone' };
    });
    const lines: string[] = [];
    const code = await run(['status'], {
      env: { OLVE_HOME: home },
      fetch,
      now: () => now,
      sleep: async () => {},
      signal: new AbortController().signal,
      stdout: (l: string) => lines.push(l),
      stderr: (l: string) => lines.push(l),
    } as unknown as Io);
    expect(code).toBe(1);
    expect(lines.join('\n')).toContain('but Dex refused the session');
    expect(lines.join('\n')).toContain('run `olve login`');
  });

  test('an unreachable Dex keeps the session and the last token', async () => {
    signIn(['olve-webkvm']);
    updateSession(path, (s) => {
      s.issuers[ISSUER]!.tokens['olve-webkvm'] = {
        accessToken: 'old',
        expiresAt: now.toISOString(),
      };
    });
    const io = {
      fetch: (async () => {
        throw new Error('ECONNREFUSED');
      }) as unknown as typeof fetch,
      now: () => now,
    };
    const result = await sessionToken(path, ISSUER, 'olve-webkvm', io);
    expect(result).toEqual({ ok: true, token: 'old', user: 'OliverVea' });
    expect(readSession(path).issuers[ISSUER]?.login?.refreshToken).toBe('rt-0');
  });
});

describe('the session file', () => {
  test('a file from a newer olve is refused, not overwritten', () => {
    writeFileSync(join(home, 'session.json'), JSON.stringify({ schema: 2, issuers: {} }));
    expect(() => readSession(path)).toThrow(OlveSessionError);
    expect(() => noteAudience(path, ISSUER, 'x')).toThrow('newer olve');
  });
});
