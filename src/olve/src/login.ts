/**
 * `olve login`: the browser flow (code + PKCE on a fixed loopback port) or, over SSH and on headless
 * machines, the device flow, against the central Dex with the `olve-cli` client. It asks for every
 * service seen on that issuer, after checking with Dex which of them it may ask for.
 */
import { createServer, type Server } from 'node:http';
import {
  authorizeUrl,
  codeChallenge,
  createCodeVerifier,
  createState,
  exchangeCode,
  pollDevice,
  startDevice,
  type Discovery,
  type TokenSet,
} from './session/oidc';
import { OlveSessionError } from './session/errors';
import { renderQr } from './qr';

/** The loopback redirects the central Dex's olve-cli client allows. */
export const LOOPBACK_PORTS = [48690, 48691, 48692, 48693, 48694];
const BROWSER_TIMEOUT_MS = 5 * 60_000;

export type LoginIo = {
  fetch: typeof fetch;
  now(): Date;
  sleep(ms: number): Promise<void>;
  signal: AbortSignal;
  stderr(line: string): void;
  openBrowser(url: string): void;
  interactive: boolean;
};

export type Rejected = { audience: string; reason: string };

/**
 * Which of `audiences` Dex lets `clientId` ask for, found without the user: an authorization request
 * is checked (scopes, peers' trust) before Dex sends the browser on to its connector, so a refused
 * one comes straight back to the redirect URI with `error=invalid_scope`. Nothing listens on that
 * URI and the PKCE verifier is thrown away, so nothing a probe starts can be redeemed.
 */
export async function checkAudiences(
  fetchFn: typeof fetch,
  discovery: Discovery,
  clientId: string,
  baseScope: string,
  audiences: string[],
  audienceScope: (audience: string) => string,
): Promise<{ accepted: string[]; rejected: Rejected[] }> {
  const probe = async (list: string[]): Promise<string | null> => {
    const redirectUri = `http://127.0.0.1:${LOOPBACK_PORTS[0]}/callback`;
    const url = authorizeUrl(
      discovery,
      clientId,
      [baseScope, ...list.map(audienceScope)].join(' '),
      redirectUri,
      codeChallenge(createCodeVerifier()),
      createState(),
    );
    // Dex checks the scopes at /auth/<connector>, a hop after /auth: follow its own redirects
    // until it sends the browser elsewhere (the connector upstream: accepted) or to the redirect URI.
    let next = url;
    const dex = new URL(discovery.authorizationEndpoint).origin;
    for (let hop = 0; hop < 5; hop++) {
      let response: Response;
      try {
        response = await fetchFn(next, { redirect: 'manual' });
      } catch (error) {
        throw new OlveSessionError(
          `Could not reach ${discovery.authorizationEndpoint}: ${error instanceof Error ? error.message : error}`,
        );
      }
      await response.body?.cancel();
      if (response.status >= 400) return `refused (${response.status})`;
      const location = response.headers.get('location');
      if (!location) return null; // A page (e.g. a connector picker): nothing refused so far.
      next = new URL(location, next).toString();
      if (next.startsWith(redirectUri)) {
        const query = new URL(next).searchParams;
        const error = query.get('error');
        return error ? (query.get('error_description') ?? error) : null;
      }
      if (new URL(next).origin !== dex) return null;
    }
    return null;
  };

  if (audiences.length === 0 || (await probe(audiences)) === null)
    return { accepted: audiences, rejected: [] };
  const results = await Promise.all(
    audiences.map(async (a) => [a, await probe([a])] as const),
  );
  return {
    accepted: results.filter(([, reason]) => reason === null).map(([a]) => a),
    rejected: results
      .filter(([, reason]) => reason !== null)
      .map(([audience, reason]) => ({ audience, reason: reason! })),
  };
}

/** Authorization code + PKCE with the redirect to a loopback listener on one of the allowed ports. */
export async function browserFlow(
  io: LoginIo,
  discovery: Discovery,
  clientId: string,
  scope: string,
): Promise<TokenSet> {
  const verifier = createCodeVerifier();
  const state = createState();

  let resolveCode!: (code: string) => void;
  let rejectCode!: (error: Error) => void;
  const code = new Promise<string>((resolve, reject) => {
    resolveCode = resolve;
    rejectCode = reject;
  });

  const server = createServer((request, response) => {
    const url = new URL(request.url ?? '/', 'http://127.0.0.1');
    const page = (status: number, message: string) => {
      response.writeHead(status, { 'Content-Type': 'text/html; charset=utf-8' });
      response.end(
        `<!doctype html><meta charset="utf-8"><title>olve login</title>` +
          `<body style="font-family:system-ui;max-width:32rem;margin:4rem auto;text-align:center"><h2>${message}</h2>`,
      );
    };
    if (url.pathname !== '/callback') return page(404, 'Not found.');
    const error = url.searchParams.get('error');
    if (error) {
      page(200, 'Login failed. You can close this tab and return to the terminal.');
      return rejectCode(
        new OlveSessionError(
          `Authorization failed: ${error} - ${url.searchParams.get('error_description') ?? error}`,
        ),
      );
    }
    if (url.searchParams.get('state') !== state) {
      page(400, 'State mismatch. You can close this tab.');
      return rejectCode(
        new OlveSessionError(
          'OAuth state mismatch - aborting (possible CSRF or a stale redirect).',
        ),
      );
    }
    const received = url.searchParams.get('code');
    if (!received) {
      page(400, 'Missing authorization code. You can close this tab.');
      return rejectCode(new OlveSessionError('Authorization redirect carried no code.'));
    }
    page(200, 'Login successful. You can close this tab and return to the terminal.');
    resolveCode(received);
  });

  const port = await listen(server);
  const timer = setTimeout(
    () =>
      rejectCode(
        new OlveSessionError(
          `No browser redirect within ${BROWSER_TIMEOUT_MS / 60_000} minutes. Run \`olve login --device\` to log in without a local browser.`,
        ),
      ),
    BROWSER_TIMEOUT_MS,
  );
  const onAbort = () =>
    rejectCode(
      new OlveSessionError('Login cancelled before the browser redirect arrived.'),
    );
  io.signal.addEventListener('abort', onAbort, { once: true });
  try {
    const redirectUri = `http://127.0.0.1:${port}/callback`;
    const url = authorizeUrl(
      discovery,
      clientId,
      scope,
      redirectUri,
      codeChallenge(verifier),
      state,
    );
    io.stderr("Opening your browser to log in. If it doesn't open, visit:");
    io.stderr('');
    io.stderr(`  ${url}`);
    io.stderr('');
    io.openBrowser(url);
    io.stderr('Waiting for the authentication redirect...');
    return await exchangeCode(
      io.fetch,
      discovery.tokenEndpoint,
      clientId,
      await code,
      redirectUri,
      verifier,
      io.now,
    );
  } finally {
    clearTimeout(timer);
    io.signal.removeEventListener('abort', onAbort);
    server.close();
  }
}

async function listen(server: Server): Promise<number> {
  for (const port of LOOPBACK_PORTS) {
    const ok = await new Promise<boolean>((resolve) => {
      const onError = () => resolve(false);
      server.once('error', onError);
      server.listen(port, '127.0.0.1', () => {
        server.removeListener('error', onError);
        resolve(true);
      });
    });
    if (ok) return port;
  }
  throw new OlveSessionError(
    `Could not start a loopback listener on any of the ports ${LOOPBACK_PORTS.join(', ')}; use --device.`,
  );
}

/** RFC 8628, for SSH and headless machines: open a URL anywhere, approve, done. */
export async function deviceFlow(
  io: LoginIo,
  discovery: Discovery,
  clientId: string,
  scope: string,
): Promise<TokenSet> {
  if (!discovery.deviceAuthorizationEndpoint)
    throw new OlveSessionError(
      `${discovery.issuer} does not advertise a device-authorization endpoint; use --browser.`,
    );
  const device = await startDevice(
    io.fetch,
    discovery.deviceAuthorizationEndpoint,
    clientId,
    scope,
  );
  const link = device.verificationUriComplete ?? device.verificationUri;
  io.stderr(
    'To log in, scan this QR code or open the URL below, then approve the request:',
  );
  io.stderr('');
  const qr = io.interactive ? renderQr(link) : undefined;
  if (qr) io.stderr(qr);
  io.stderr(`  URL:  ${device.verificationUri}`);
  if (device.verificationUriComplete)
    io.stderr(`  Link: ${device.verificationUriComplete}`);
  io.stderr(`  Code: ${device.userCode}`);
  io.stderr('');
  io.stderr('Waiting for approval...');
  return pollDevice(io.fetch, discovery.tokenEndpoint, clientId, device, io);
}
