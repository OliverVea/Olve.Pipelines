/**
 * Against a real Dex with the mock connector (it signs in without a user): set OLVE_TEST_DEX to its
 * issuer, with clients olve-cli (public, redirect http://127.0.0.1:48690/callback), svc-a and svc-b
 * (trustedPeers: [olve-cli]) and svc-c (not trusting it). Skipped without it. CONTRIBUTING.md has
 * the config.
 */
import { afterAll, beforeAll, describe, expect, test } from 'bun:test';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { run, type Io } from '../src/cli';
import { readSession, sessionPath, sessionToken } from '../src/session';
import { claimsOf } from '../src/session/oidc';

const issuer = process.env.OLVE_TEST_DEX;
let home = '';

/** Plays the browser: follows Dex's redirects (the mock connector approves) to the loopback listener. */
async function followInBrowser(url: string): Promise<void> {
  let next = url;
  for (let i = 0; i < 10; i++) {
    const response = await fetch(next, { redirect: 'manual' });
    await response.body?.cancel();
    const location = response.headers.get('location');
    if (!location) return;
    next = new URL(location, next).toString();
    if (next.startsWith('http://127.0.0.1:4869')) {
      await (await fetch(next)).text();
      return;
    }
  }
}

function io(lines: string[]): Io {
  return {
    env: { OLVE_HOME: home, OLVE_ISSUER: issuer },
    fetch,
    now: () => new Date(),
    sleep: (ms) => Bun.sleep(ms),
    signal: new AbortController().signal,
    stdout: (l) => lines.push(l),
    stderr: (l) => lines.push(l),
    openBrowser: (url) => void followInBrowser(url),
    interactive: false,
    headless: false,
    execPath: process.execPath,
    platform: process.platform,
    exists: () => false,
    which: () => null,
    exec: async () => ({ code: 1, stdout: '', stderr: '' }),
  };
}

describe.skipIf(!issuer)('olve against Dex', () => {
  beforeAll(() => {
    home = mkdtempSync(join(tmpdir(), 'olve-dex-'));
  });
  afterAll(() => rmSync(home, { recursive: true, force: true }));

  test('a login covers the services seen; each gets a token for itself only', async () => {
    const path = sessionPath({ OLVE_HOME: home });
    for (const aud of ['svc-a', 'svc-b', 'svc-c', 'svc-missing']) {
      const before = await sessionToken(path, issuer!, aud, io([]));
      expect(before.ok).toBe(false);
    }

    const lines: string[] = [];
    const code = await run(['login'], io(lines));
    if (code !== 0) throw new Error(lines.join('\n'));
    expect(lines.join('\n')).toContain('refuses svc-c');
    expect(lines.join('\n')).toContain('refuses svc-missing');
    expect(lines.join('\n')).toContain('Covers: svc-a, svc-b.');

    const session = readSession(path).issuers[issuer!]!;
    expect(session.login?.audiences).toEqual(['svc-a', 'svc-b']);
    expect(session.seen).toEqual(['svc-a', 'svc-b']);
    expect(session.tokens).toEqual({});

    // Alternating audiences: every refresh rotates the one refresh token, narrowed each time.
    for (const aud of ['svc-a', 'svc-b']) {
      const result = await sessionToken(path, issuer!, aud, io([]));
      if (!result.ok) throw new Error(result.problem);
      const claims = claimsOf(result.token)!;
      expect(claims.aud).toEqual([aud, 'olve-cli']);
      expect(claims.azp).toBe('olve-cli');
    }
    const cached = readSession(path).issuers[issuer!]!.tokens;
    expect(Object.keys(cached).sort()).toEqual(['svc-a', 'svc-b']);

    // Force a refresh of a cached token: the rotated refresh token still covers both.
    const { updateSession } = await import('../src/session/store');
    updateSession(path, (s) => {
      for (const t of Object.values(s.issuers[issuer!]!.tokens))
        t.expiresAt = new Date(0).toISOString();
    });
    for (const aud of ['svc-b', 'svc-a']) {
      const result = await sessionToken(path, issuer!, aud, io([]));
      expect(result.ok && claimsOf(result.token)!.aud).toEqual([aud, 'olve-cli']);
    }

    const status: string[] = [];
    expect(await run(['status'], io(status))).toBe(0);
    expect(status.join('\n')).toContain('covers:      svc-a, svc-b');

    expect(await run(['logout'], io([]))).toBe(0);
    const after = await sessionToken(path, issuer!, 'svc-a', io([]));
    expect(after.ok).toBe(false);
  }, 30_000);
});
