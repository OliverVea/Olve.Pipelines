import { posix, win32 } from 'node:path';
import type { Env } from '../session/store';
import { exeName } from './binary';

export {
  assetFor,
  describeOlveBeside,
  exeName,
  replaceBinary,
  updateOlveBeside,
  type OlveBeside,
} from './binary';

/**
 * The Olve CLIs `olve update --all` updates, in order. A new CLI adds its name here; it needs an
 * `update` command that also brings the olve beside it up to date (`updateOlveBeside`) and takes
 * `--olve-only`.
 */
export const OLVE_CLIS = ['pl', 'vr', 'wkvm'] as const;

export type Exec = (
  file: string,
  args: string[],
) => Promise<{ code: number; stdout: string; stderr: string }>;

export type UpdateIo = {
  env: Env;
  /** The running olve binary. */
  execPath: string;
  platform: NodeJS.Platform;
  version: string;
  exec: Exec;
  exists(path: string): boolean;
  /** The first `name` on PATH, if any. */
  which(name: string): string | null;
  stdout(line: string): void;
};

/** Paths of the platform olve runs on (tests run every platform's on any). */
const pathsOf = (io: UpdateIo) => (io.platform === 'win32' ? win32 : posix);

type Found = { name: string; path: string; version: string };

/** Where `name`'s install script puts it by default. */
function defaultInstallPath(name: string, io: UpdateIo): string | null {
  if (io.platform === 'win32')
    return io.env.LOCALAPPDATA
      ? pathsOf(io).join(
          io.env.LOCALAPPDATA,
          'Programs',
          name,
          exeName(name, io.platform),
        )
      : null;
  const home = io.env.HOME;
  return home ? pathsOf(io).join(home, '.local', 'bin', name) : null;
}

/** `<name> --version` prints `<name> <version>`; anything else (another tool of the same name) is not ours. */
async function versionOf(
  name: string,
  path: string,
  io: UpdateIo,
): Promise<string | null> {
  try {
    const { code, stdout } = await io.exec(path, ['--version']);
    const match = code === 0 ? new RegExp(`^${name} (\\S+)`).exec(stdout.trim()) : null;
    return match?.[1] ?? null;
  } catch {
    return null;
  }
}

async function find(
  name: string,
  io: UpdateIo,
  onlyBeside = false,
): Promise<Found | null> {
  const beside = pathsOf(io).join(
    pathsOf(io).dirname(io.execPath),
    exeName(name, io.platform),
  );
  const candidates = onlyBeside
    ? [beside]
    : [beside, defaultInstallPath(name, io), io.which(name)];
  const tried = new Set<string>();
  for (const path of candidates) {
    if (!path || tried.has(path) || !io.exists(path)) continue;
    tried.add(path);
    const version = await versionOf(name, path, io);
    if (version) return { name, path, version };
  }
  return null;
}

/** The last thing a failed command said, without its `error:` prefix. */
function failure(result: { code: number; stdout: string; stderr: string }): string {
  const lines = `${result.stderr}\n${result.stdout}`
    .split(/\r?\n/)
    .map((l) => l.trim())
    .filter(Boolean);
  const line = lines.find((l) => /^error:/i.test(l)) ?? lines.at(-1);
  return line?.replace(/^error:\s*/i, '') ?? `exited with ${result.code}`;
}

const outcome = (name: string, before: string, after: string): string =>
  before === after
    ? `${name}: ${after}, already current`
    : `${name}: ${before} -> ${after}`;

type Line = { line: string; ok: boolean };

async function runUpdate(
  cli: Found,
  args: string[],
  io: UpdateIo,
): Promise<string | null> {
  try {
    const result = await io.exec(cli.path, ['update', ...args]);
    return result.code === 0 ? null : failure(result);
  } catch (error) {
    return error instanceof Error ? error.message : String(error);
  }
}

/** olve itself: through the CLI installed beside it, which knows the server both came from. */
async function updateSelf(io: UpdateIo): Promise<Line> {
  if (io.version === 'dev')
    return {
      line: 'olve: error: runs from source; there is no binary to replace',
      ok: false,
    };
  let sibling: Found | null = null;
  for (const name of OLVE_CLIS) if ((sibling ??= await find(name, io, true))) break;
  if (!sibling)
    return {
      line: `olve: error: no ${OLVE_CLIS.join(', ')} beside ${io.execPath} to update from; reinstall olve with a service's install script`,
      ok: false,
    };
  const problem = await runUpdate(sibling, ['--olve-only'], io);
  if (problem)
    return { line: `olve: error: ${sibling.name} update: ${problem}`, ok: false };
  return afterSelf(io, sibling.name);
}

async function afterSelf(io: UpdateIo, via: string): Promise<Line> {
  const after = await versionOf('olve', io.execPath, io);
  return after
    ? { line: `${outcome('olve', io.version, after)} (from ${via}'s server)`, ok: true }
    : {
        line: `olve: error: ${io.execPath} --version failed after the update`,
        ok: false,
      };
}

/**
 * `olve update`: olve, from the server of the CLI installed beside it. `--all` first updates every
 * Olve CLI found on this machine with its own `update` (each from the server it is set up for, and
 * each also bringing the olve beside it up to date), then olve. One line each; a failure doesn't stop
 * the rest. Exit 1 when any failed.
 */
export async function update(all: boolean, io: UpdateIo): Promise<number> {
  const lines: Line[] = [];
  const report = (line: Line) => {
    lines.push(line);
    io.stdout(line.line);
  };
  let selfDone: Line | null = null;
  if (all)
    for (const name of OLVE_CLIS) {
      const cli = await find(name, io);
      if (!cli) continue;
      const problem = await runUpdate(cli, [], io);
      if (problem) {
        report({ line: `${name}: error: ${problem}`, ok: false });
        continue;
      }
      const after = await versionOf(name, cli.path, io);
      report(
        after
          ? { line: outcome(name, cli.version, after), ok: true }
          : {
              line: `${name}: error: ${cli.path} --version failed after the update`,
              ok: false,
            },
      );
      // Its update also brought the olve beside it, which is this one, up to date.
      if (
        !selfDone &&
        io.version !== 'dev' &&
        pathsOf(io).dirname(cli.path) === pathsOf(io).dirname(io.execPath)
      )
        selfDone = await afterSelf(io, name);
    }
  report(selfDone ?? (await updateSelf(io)));
  return lines.every((l) => l.ok) ? 0 : 1;
}
