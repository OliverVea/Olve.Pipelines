import { describe, expect, test } from 'bun:test';
import { mkdirSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fakeFetch, pl, slice, onPath } from './helpers';

const API = 'https://pipelines-beta.example';
const CENTRAL = 'https://auth-beta.ovea.pro/dex';
const jwt = (claims: Record<string, unknown>) =>
  `e30.${Buffer.from(JSON.stringify(claims)).toString('base64url')}.sig`;

/** An instance on the central Dex, and that Dex's token endpoint. */
function central() {
  return fakeFetch((req) => {
    if (req.url === `${API}/api/config/frontend`)
      return {
        body: {
          oidcAuthority: CENTRAL,
          oidcClientId: 'olve-pipelines',
          oidcScopes: 'openid',
          apiReference: false,
        },
      };
    if (req.url === `${CENTRAL}/.well-known/openid-configuration`)
      return {
        body: {
          issuer: CENTRAL,
          authorization_endpoint: `${CENTRAL}/auth`,
          token_endpoint: `${CENTRAL}/token`,
          device_authorization_endpoint: `${CENTRAL}/device/code`,
        },
      };
    // The audience check's probe: a page, not a redirect back with an error, so nothing is refused.
    if (req.url.startsWith(`${CENTRAL}/auth?`)) return { body: {} };
    if (req.url === `${CENTRAL}/device/code`)
      return {
        body: {
          device_code: 'dc-1',
          user_code: 'ABCD-EFGH',
          verification_uri: `${CENTRAL}/device`,
          interval: 1,
        },
      };
    if (req.url === `${CENTRAL}/token`)
      return {
        body: {
          access_token: jwt({
            aud: ['olve-pipelines', 'olve-cli'],
            preferred_username: 'OliverVea',
          }),
          refresh_token: 'rt-2',
          expires_in: 3600,
        },
      };
    if (onPath(req, '/api/pipelines') && !req.headers.get('authorization'))
      return { status: 401, body: {} };
    if (onPath(req, '/api/pipelines')) return { body: slice([]) };
    return { status: 404, body: {} };
  });
}

const session = (home: string) =>
  JSON.parse(readFileSync(join(home, '.olve', 'session.json'), 'utf8'));

function signIn(home: string, audiences: string[]) {
  mkdirSync(join(home, '.olve'), { recursive: true });
  writeFileSync(
    join(home, '.olve', 'session.json'),
    JSON.stringify({
      schema: 1,
      issuers: {
        [CENTRAL]: {
          clientId: 'olve-cli',
          tokenEndpoint: `${CENTRAL}/token`,
          seen: audiences,
          login: {
            refreshToken: 'rt-1',
            scope: `openid profile email groups offline_access ${audiences.map((a) => `audience:server:client_id:${a}`).join(' ')}`,
            audiences,
            user: 'OliverVea',
            flow: 'browser',
            at: '2026-10-28T11:00:00Z',
          },
          tokens: {},
        },
      },
    }),
  );
}

const emptyHome = () => mkdtempSync(join(tmpdir(), 'pl-shared-'));

describe('an instance on the central Dex', () => {
  test('pl login on an instance the session does not cover signs in itself: one command', async () => {
    const home = emptyHome();
    const { fetch, requests } = central();

    const out = await pl(['login', '--api-url', API, '--profile', 'beta', '--device'], {
      fetch,
      home,
    });

    expect(out.code).toBe(0);
    expect(out.stderr).toContain(
      `signs in through the Olve session for ${CENTRAL}, which does not cover it yet: signing in.`,
    );
    expect(out.stderr).toContain('ABCD-EFGH');
    expect(out.stdout).toContain('signed in as OliverVea');
    const device = requests.find((r) => r.url === `${CENTRAL}/device/code`)!;
    expect(new URLSearchParams(String(device.body)).get('scope')).toBe(
      'openid profile email groups offline_access audience:server:client_id:olve-pipelines',
    );
    const profile = JSON.parse(readFileSync(join(home, '.pl'), 'utf8')).profiles.beta;
    expect(profile).toEqual({
      apiUrl: API,
      auth: null,
      shared: { issuer: CENTRAL, audience: 'olve-pipelines' },
    });
    const entry = session(home).issuers[CENTRAL];
    expect(entry.seen).toEqual(['olve-pipelines']);
    expect(entry.login.audiences).toEqual(['olve-pipelines']);
    expect(entry.login.flow).toBe('device');
  });

  test('once olve login covers it, commands use a token narrowed to its audience', async () => {
    const home = emptyHome();
    const { fetch, requests } = central();
    signIn(home, ['olve-pipelines']);
    await pl(['login', '--api-url', API], { fetch, home });

    const login = await pl(['login'], { fetch, home });
    expect(login.code).toBe(0);
    expect(login.stdout).toContain('signed in as OliverVea');

    const list = await pl(['pipeline', 'list'], { fetch, home });
    expect(list.code).toBe(0);
    const token = requests.find((r) => r.url === `${CENTRAL}/token`)!;
    expect(new URLSearchParams(String(token.body)).get('scope')).toBe(
      'openid profile email groups offline_access audience:server:client_id:olve-pipelines',
    );
    const call = requests.find((r) => r.path === '/api/pipelines')!;
    expect(call.headers.get('authorization')).toStartWith('Bearer e30.');
    expect(session(home).issuers[CENTRAL].login.refreshToken).toBe('rt-2');
  });

  test('without a session, a command goes without a token and the 401 says to log in', async () => {
    const home = emptyHome();
    const { fetch } = central();
    writeFileSync(
      join(home, '.pl'),
      JSON.stringify({
        profiles: {
          default: {
            apiUrl: API,
            shared: { issuer: CENTRAL, audience: 'olve-pipelines' },
          },
        },
      }),
    );

    const out = await pl(['pipeline', 'list'], { fetch, home });

    expect(out.code).toBe(1);
    expect(out.stderr).toContain(`Run \`pl login\``);
  });

  test('a profile the session does not cover yet can still log in: the auth config needs no token', async () => {
    const home = mkdtempSync(join(tmpdir(), 'pl-shared-'));
    const { fetch } = central();
    signIn(home, ['some-other-service']);
    writeFileSync(
      join(home, '.pl'),
      JSON.stringify({
        profiles: {
          default: {
            apiUrl: API,
            shared: { issuer: CENTRAL, audience: 'olve-pipelines' },
          },
        },
      }),
    );

    const out = await pl(['login', '--device'], { fetch, home });

    expect(out.code).toBe(0);
    expect(out.stdout).toContain('signed in as OliverVea');
    expect(session(home).issuers[CENTRAL].login.audiences).toContain('olve-pipelines');
    const after = await pl(['pipeline', 'list'], { fetch, home });
    expect(after.code).toBe(0);
  });

  test('a session Dex refuses is kept, the 401 says why, and one pl login fixes it', async () => {
    const home = emptyHome();
    let refuse = true;
    const dex = central();
    const fetch = (async (input: RequestInfo | URL, init?: RequestInit) => {
      const request = new Request(input, init);
      const body = await request.clone().text();
      // The first refresh: Dex no longer has the login's refresh token (another approval replaced it).
      if (
        request.url === `${CENTRAL}/token` &&
        refuse &&
        body.includes('refresh_token')
      ) {
        refuse = false;
        return Response.json(
          {
            error: 'invalid_request',
            error_description:
              'Refresh token is invalid or has already been claimed by another client.',
          },
          { status: 400 },
        );
      }
      return dex.fetch(request);
    }) as typeof globalThis.fetch;
    signIn(home, ['olve-pipelines']);
    await pl(['login', '--api-url', API], { fetch, home });

    const list = await pl(['pipeline', 'list'], { fetch, home });
    expect(list.code).toBe(1);
    expect(list.stderr).toContain('Not authenticated (401)');
    expect(list.stderr).toContain('refused the Olve session');
    expect(list.stderr).toContain('already been claimed');
    const kept = session(home).issuers[CENTRAL].login;
    expect(kept.user).toBe('OliverVea');
    expect(kept.refused.reason).toContain('already been claimed');

    const login = await pl(['login', '--device'], { fetch, home });
    expect(login.code).toBe(0);
    expect(login.stdout).toContain('signed in as OliverVea');
    expect(session(home).issuers[CENTRAL].login.refused ?? null).toBeNull();
    const after = await pl(['pipeline', 'list'], { fetch, home });
    expect(after.code).toBe(0);
  });
});
