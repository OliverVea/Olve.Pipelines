import { createHash } from 'node:crypto';
import {
  chmodSync,
  existsSync,
  readdirSync,
  readFileSync,
  renameSync,
  rmSync,
  writeFileSync,
} from 'node:fs';
import { basename, dirname, join } from 'node:path';

/** The `/download/<asset>` name of a CLI for a platform, as install.sh and install.ps1 pick it. */
export function assetFor(
  cli: string,
  platform: string = process.platform,
  arch: string = process.arch,
): string | undefined {
  const suffix = (<Record<string, string>>{
    'linux-x64': 'linux-x64',
    'linux-arm64': 'linux-arm64',
    'darwin-arm64': 'darwin-arm64',
    'darwin-x64': 'darwin-x64',
    'win32-x64': 'win-x64.exe',
  })[`${platform}-${arch}`];
  return suffix && `${cli}-${suffix}`;
}

/** The file name a CLI is installed under: `<cli>.exe` on Windows. */
export const exeName = (cli: string, platform: string = process.platform): string =>
  platform === 'win32' ? `${cli}.exe` : cli;

/**
 * Puts `bytes` at `target`. Windows can't overwrite a running exe (this one, or a `watch` elsewhere) but
 * can rename it, so there the old one goes aside as `<name>.<time>.old` first; copies no process runs
 * any more are removed on the next replace. Elsewhere the new file is renamed over the old.
 */
export function replaceBinary(
  target: string,
  bytes: Uint8Array,
  platform: NodeJS.Platform = process.platform,
  now: number = Date.now(),
): void {
  const temp = `${target}.new`;
  writeFileSync(temp, bytes);
  chmodSync(temp, 0o755);
  if (platform === 'win32') {
    removeOldCopies(target);
    if (existsSync(target)) renameSync(target, `${target}.${now}.old`);
  }
  renameSync(temp, target);
}

function removeOldCopies(target: string): void {
  const dir = dirname(target);
  const prefix = `${basename(target)}.`;
  for (const name of readdirSync(dir))
    if (name.startsWith(prefix) && name.endsWith('.old'))
      try {
        rmSync(join(dir, name));
      } catch {
        // Still running: the next replace removes it.
      }
}

const sha256 = (bytes: Uint8Array): string =>
  createHash('sha256').update(bytes).digest('hex');

export type OlveBeside =
  | { status: 'installed' | 'updated' | 'current'; path: string }
  | { status: 'unavailable'; reason: string };

/**
 * Brings the `olve` beside a CLI binary (`cliPath`) to the one its server serves, so `olve` never lags
 * the CLI it was installed with. `download` returns the asset's bytes, or null when the server has none.
 * A byte-identical file is left alone.
 */
export async function updateOlveBeside(
  cliPath: string,
  download: (asset: string) => Promise<Uint8Array | null>,
  platform: NodeJS.Platform = process.platform,
  arch: string = process.arch,
): Promise<OlveBeside> {
  const asset = assetFor('olve', platform, arch);
  if (!asset)
    return {
      status: 'unavailable',
      reason: `no olve is published for ${platform}-${arch}`,
    };
  const bytes = await download(asset);
  if (!bytes) return { status: 'unavailable', reason: `the server has no ${asset}` };
  const path = join(dirname(cliPath), exeName('olve', platform));
  const existed = existsSync(path);
  if (existed && sha256(readFileSync(path)) === sha256(bytes))
    return { status: 'current', path };
  replaceBinary(path, bytes, platform);
  return { status: existed ? 'updated' : 'installed', path };
}

/** One line for a CLI's `update` output about the olve beside it. */
export function describeOlveBeside(result: OlveBeside): string {
  switch (result.status) {
    case 'installed':
      return `Installed olve at ${result.path}.`;
    case 'updated':
      return `Updated ${result.path}.`;
    case 'current':
      return `${result.path} is already current.`;
    case 'unavailable':
      return `olve not updated: ${result.reason}.`;
  }
}
