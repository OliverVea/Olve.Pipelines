/**
 * `olve`: owns the shared sign-in of the Olve CLIs (`~/.olve/session.json`). `pl`, `reg`, `wkvm` and
 * the other CLIs read it for instances that sign in through the central Dex.
 */
import { browserFlow, checkAudiences, deviceFlow, type LoginIo } from './login';
import {
  audienceScope,
  BASE_SCOPES,
  DEFAULT_ISSUER,
  loginCommandFor,
  normalizeIssuer,
  OLVE_CLI_CLIENT_ID,
  OlveSessionError,
  readSession,
  sessionPath,
  sessionToken,
  type IssuerSession,
} from './session';
import { discover, userOf } from './session/oidc';
import { emptyIssuer, updateSession, type Env, type LoginFlow } from './session/store';
import { OLVE_CLIS, update, type UpdateIo } from './update';

export const VERSION = process.env.OLVE_VERSION ?? 'dev';

export type Io = LoginIo &
  Omit<UpdateIo, 'version'> & {
    env: Env;
    headless: boolean;
    stdout(line: string): void;
  };

const HELP = `olve - the shared sign-in of the Olve CLIs

Usage:
  olve login [--issuer <url>] [--device | --browser]
  olve logout [--issuer <url>]
  olve status [--json]
  olve token --audience <client-id> [--issuer <url>]
  olve update [--all]
  olve --version

login    Sign in to the central Dex (default ${DEFAULT_ISSUER}, or --issuer / $OLVE_ISSUER).
         Asks for every service pl, reg, wkvm, ... have seen on that issuer; run it again when
         one of them says the session does not cover it yet. The browser flow runs unless this
         is an SSH session or a machine with no display; force a flow with --device or --browser.
logout   Forget the sign-in (one issuer with --issuer, else every one). The services seen stay.
status   Who is signed in where, which services the sign-in covers and which it does not yet.
token    Print an access token for one service (its client ID): aud is that service only.
update   Replace this olve with the one served by the server of the CLI installed beside it
         (${OLVE_CLIS.join(', ')}), through that CLI's \`update --olve-only\`. With --all, first run
         \`update\` of every Olve CLI on this machine (${OLVE_CLIS.join(', ')}; each from the server it is
         set up for), skipping those not installed. One line each: old -> new version, already
         current, or the error; a failure does not stop the rest, and makes the exit code 1.

The session lives in ~/.olve/session.json ($OLVE_HOME overrides ~/.olve), owner-only.`;

type Parsed = { command: string; options: Map<string, string>; flags: Set<string> };

const OPTIONS = new Set(['issuer', 'audience']);
const FLAGS = new Set(['device', 'browser', 'json', 'help', 'version', 'all']);

function parse(argv: string[]): Parsed {
  const options = new Map<string, string>();
  const flags = new Set<string>();
  let command = '';
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i]!;
    if (arg === '-h') flags.add('help');
    else if (arg.startsWith('--')) {
      const [name, inline] = arg.slice(2).split('=', 2) as [string, string | undefined];
      if (OPTIONS.has(name)) {
        const value = inline ?? argv[++i];
        if (!value) throw new OlveSessionError(`--${name} needs a value.`);
        options.set(name, value);
      } else if (FLAGS.has(name)) flags.add(name);
      else throw new OlveSessionError(`Unknown option --${name}. See \`olve --help\`.`);
    } else if (!command) command = arg;
    else throw new OlveSessionError(`Unexpected argument '${arg}'. See \`olve --help\`.`);
  }
  return { command, options, flags };
}

export async function run(argv: string[], io: Io): Promise<number> {
  try {
    const args = parse(argv);
    if (args.flags.has('version') || args.command === 'version') {
      io.stdout(`olve ${VERSION}`);
      return 0;
    }
    switch (args.command) {
      case 'login':
        return await login(args, io);
      case 'logout':
        return logout(args, io);
      case 'status':
        return status(args, io);
      case 'token':
        return await token(args, io);
      case 'update':
        return await update(args.flags.has('all'), { ...io, version: VERSION });
      case '':
      case 'help':
        io.stdout(HELP);
        return 0;
      default:
        throw new OlveSessionError(
          `Unknown command '${args.command}'. See \`olve --help\`.`,
        );
    }
  } catch (error) {
    if (error instanceof OlveSessionError) {
      io.stderr(`error: ${error.message}`);
      return 1;
    }
    throw error;
  }
}

const issuerOf = (args: Parsed, io: Io): string =>
  normalizeIssuer(args.options.get('issuer') ?? io.env.OLVE_ISSUER ?? DEFAULT_ISSUER);

async function login(args: Parsed, io: Io): Promise<number> {
  const issuer = issuerOf(args, io);
  const path = sessionPath(io.env);
  const discovery = await discover(io.fetch, issuer);
  const clientId = readSession(path).issuers[issuer]?.clientId ?? OLVE_CLI_CLIENT_ID;
  const seen = readSession(path).issuers[issuer]?.seen ?? [];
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
      `warning: ${issuer} refuses ${audience} for ${clientId} (${reason}); leaving it out. Register it in the central Dex with trustedPeers: [${clientId}].`,
    );

  const forced: LoginFlow | null = args.flags.has('device')
    ? 'device'
    : args.flags.has('browser')
      ? 'browser'
      : null;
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
    if (refused.length)
      updateSession(path, (session) => {
        const entry = session.issuers[issuer];
        if (entry) entry.seen = entry.seen.filter((a) => !refused.includes(a));
      });
    if (refused.length)
      throw new OlveSessionError(
        `${issuer} refuses ${refused.join(', ')} for ${clientId}; they are left out now. Run \`${loginCommandFor(issuer)}\` again.`,
      );
    throw error;
  }
  if (!tokens.refreshToken)
    throw new OlveSessionError(
      `${issuer} issued no refresh token (offline_access not granted), so there is no session to keep.`,
    );

  const user = userOf(tokens.idToken ?? tokens.accessToken);
  updateSession(path, (session) => {
    const entry = (session.issuers[issuer] ??= emptyIssuer(clientId));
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

  io.stdout(`Signed in to ${issuer}${user ? ` as ${user}` : ''}.`);
  io.stdout(
    accepted.length
      ? `Covers: ${accepted.join(', ')}.`
      : 'Covers no service yet: `pl`, `reg` or `wkvm login` against an instance on this issuer adds it; then run `olve login` again.',
  );
  return 0;
}

function logout(args: Parsed, io: Io): number {
  const path = sessionPath(io.env);
  const only = args.options.get('issuer');
  const issuers = updateSession(path, (session) => {
    const keys = only ? [normalizeIssuer(only)] : Object.keys(session.issuers);
    const out: string[] = [];
    for (const key of keys) {
      const entry = session.issuers[key];
      if (!entry?.login) continue;
      entry.login = null;
      entry.tokens = {};
      out.push(key);
    }
    return out;
  });
  io.stdout(issuers.length ? `Signed out of ${issuers.join(', ')}.` : 'Not signed in.');
  return 0;
}

function describeIssuer(issuer: string, entry: IssuerSession, now: Date) {
  const missing = entry.seen.filter((a) => !entry.login?.audiences.includes(a));
  return {
    issuer,
    signedIn: !!entry.login,
    user: entry.login?.user ?? null,
    since: entry.login?.at ?? null,
    flow: entry.login?.flow ?? null,
    covers: entry.login?.audiences ?? [],
    notCovered: missing,
    tokens: Object.fromEntries(
      Object.entries(entry.tokens).map(([aud, t]) => [
        aud,
        {
          expiresAt: t.expiresAt,
          fresh: !!t.expiresAt && Date.parse(t.expiresAt) > now.getTime(),
        },
      ]),
    ),
  };
}

function status(args: Parsed, io: Io): number {
  const path = sessionPath(io.env);
  const entries = Object.entries(readSession(path).issuers).map(([issuer, entry]) =>
    describeIssuer(issuer, entry, io.now()),
  );
  if (args.flags.has('json')) {
    io.stdout(JSON.stringify({ path, issuers: entries }, null, 2));
    return entries.some((e) => e.signedIn) ? 0 : 1;
  }
  if (!entries.length) {
    io.stdout(`No Olve session (${path}). Run \`olve login\`.`);
    return 1;
  }
  for (const e of entries) {
    io.stdout(
      e.signedIn
        ? `${e.issuer}: signed in${e.user ? ` as ${e.user}` : ''} since ${e.since} (${e.flow})`
        : `${e.issuer}: not signed in`,
    );
    if (e.covers.length) io.stdout(`  covers:      ${e.covers.join(', ')}`);
    if (e.notCovered.length)
      io.stdout(
        `  not covered: ${e.notCovered.join(', ')} - run \`${loginCommandFor(e.issuer)}\``,
      );
    for (const [aud, t] of Object.entries(e.tokens))
      io.stdout(
        `  token ${aud}: ${t.fresh ? `valid until ${t.expiresAt}` : 'expired, renewed on use'}`,
      );
  }
  return entries.some((e) => e.signedIn) ? 0 : 1;
}

async function token(args: Parsed, io: Io): Promise<number> {
  const audience = args.options.get('audience');
  if (!audience) throw new OlveSessionError('olve token needs --audience <client-id>.');
  const result = await sessionToken(
    sessionPath(io.env),
    issuerOf(args, io),
    audience,
    io,
  );
  if (!result.ok) throw new OlveSessionError(result.problem);
  io.stdout(result.token);
  return 0;
}
