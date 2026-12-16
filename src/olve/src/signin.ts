/**
 * Signing in to a central Dex: what `olve login` does, and what a CLI's own `login` runs when its
 * instance is on a central Dex the shared session does not cover yet, so the first sign-in to a new
 * instance is one command. It asks for every service seen on the issuer, after checking with Dex
 * which of them it may ask for, and keeps the result in `~/.olve/session.json`.
 */
import { browserFlow, checkAudiences, deviceFlow, type LoginIo } from './login';
import {
  audienceScope,
  BASE_SCOPES,
  loginCommandFor,
  normalizeIssuer,
  OLVE_CLI_CLIENT_ID,
  OlveSessionError,
  readSession,
  sessionPath,
  sessionToken,
} from './session';
import { discover, userOf } from './session/oidc';
import { emptyIssuer, updateSession, type Env, type LoginFlow } from './session/store';

export type SignInIo = LoginIo & { env: Env; headless: boolean };

export type SignedIn = {
  issuer: string;
  user: string | null;
  flow: LoginFlow;
  /** The services the new login covers. */
  covers: string[];
};

/**
 * Signs in to `issuer` (browser flow, or the device flow when `headless` or `forced`), covering every
 * service seen there. A service Dex refuses for the olve-cli client is left out with a warning.
 */
export async function signIn(
  issuer: string,
  io: SignInIo,
  forced: LoginFlow | null = null,
): Promise<SignedIn> {
  const key = normalizeIssuer(issuer);
  const path = sessionPath(io.env);
  const discovery = await discover(io.fetch, key);
  const known = readSession(path).issuers[key];
  const clientId = known?.clientId ?? OLVE_CLI_CLIENT_ID;
  const seen = known?.seen ?? [];
  const base = BASE_SCOPES.join(' ');

  const { accepted, rejected } = await checkAudiences(
    io.fetch,
    discovery,
    clientId,
    base,
    seen,
    audienceScope,
  );
  for (const { audience, reason } of rejected)
    io.stderr(
      `warning: ${key} refuses ${audience} for ${clientId} (${reason}); leaving it out. Register it in the central Dex with trustedPeers: [${clientId}].`,
    );

  const flow: LoginFlow =
    forced ??
    (io.headless && discovery.deviceAuthorizationEndpoint ? 'device' : 'browser');
  const scope = [base, ...accepted.map(audienceScope)].join(' ');
  let tokens;
  try {
    tokens =
      flow === 'device'
        ? await deviceFlow(io, discovery, clientId, scope)
        : await browserFlow(io, discovery, clientId, scope);
  } catch (error) {
    // A refusal the check could not see (e.g. Dex shows a connector picker first): drop the
    // services Dex names, so the next login leaves them out.
    const refused = [
      ...String(error instanceof Error ? error.message : error).matchAll(
        /audience:server:client_id:([^"\s,\]]+)/g,
      ),
    ].map((m) => m[1]!);
    if (refused.length) {
      updateSession(path, (session) => {
        const entry = session.issuers[key];
        if (entry) entry.seen = entry.seen.filter((a) => !refused.includes(a));
      });
      throw new OlveSessionError(
        `${key} refuses ${refused.join(', ')} for ${clientId}; they are left out now. Run \`${loginCommandFor(key, io.env)}\` again.`,
      );
    }
    throw error;
  }
  if (!tokens.refreshToken)
    throw new OlveSessionError(
      `${key} issued no refresh token (offline_access not granted), so there is no session to keep.`,
    );

  const user = userOf(tokens.idToken ?? tokens.accessToken);
  updateSession(path, (session) => {
    const entry = (session.issuers[key] ??= emptyIssuer(clientId));
    entry.tokenEndpoint = discovery.tokenEndpoint;
    entry.seen = entry.seen.filter((a) => !rejected.some((r) => r.audience === a));
    // The login's own token covers every audience at once; no service is handed it.
    entry.login = {
      refreshToken: tokens.refreshToken!,
      scope,
      audiences: accepted,
      user,
      flow,
      at: io.now().toISOString(),
    };
    entry.tokens = {};
  });
  // Use the new session once now, so a refresh token Dex no longer accepts (the sign-in page was
  // approved twice, and the second approval replaced this one) fails here, not at the first command.
  if (accepted.length) {
    const check = await sessionToken(path, key, accepted[0]!, io);
    if (!check.ok) throw new OlveSessionError(check.problem);
  }
  return { issuer: key, user, flow, covers: accepted };
}
