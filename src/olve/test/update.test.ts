import { describe, expect, test } from 'bun:test';
import { mkdtempSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import {
  assetFor,
  replaceBinary,
  update,
  updateOlveBeside,
  type UpdateIo,
} from '../src/update';

const dirWith = (files: Record<string, string>) => {
  const dir = mkdtempSync(join(tmpdir(), 'olve-update-'));
  for (const [name, text] of Object.entries(files)) writeFileSync(join(dir, name), text);
  return dir;
};
const bytes = (text: string) => new TextEncoder().encode(text);

describe('replacing a binary', () => {
  // Catches: an update failing on Windows, where a running exe can be renamed but not overwritten.
  test('on Windows the running binary is renamed aside before the new one takes its name', () => {
    const dir = dirWith({ 'wkvm.exe': 'old', 'wkvm.exe.1.old': 'older' });
    const target = join(dir, 'wkvm.exe');
    replaceBinary(target, bytes('new'), 'win32', 2);
    expect(readFileSync(target, 'utf8')).toBe('new');
    expect(readdirSync(dir).sort()).toEqual(['wkvm.exe', 'wkvm.exe.2.old']);
    expect(readFileSync(join(dir, 'wkvm.exe.2.old'), 'utf8')).toBe('old');
  });

  test('elsewhere the new binary replaces the old in place', () => {
    const dir = dirWith({ wkvm: 'old' });
    const target = join(dir, 'wkvm');
    replaceBinary(target, bytes('new'), 'linux');
    expect(readFileSync(target, 'utf8')).toBe('new');
    expect(readdirSync(dir)).toEqual(['wkvm']);
  });
});

describe('the olve beside a CLI', () => {
  test('is installed, then updated, and left alone when the server has the same bytes', async () => {
    const dir = dirWith({ wkvm: 'cli' });
    const served = { bytes: bytes('olve-1') };
    const asked: string[] = [];
    const download = async (asset: string) => {
      asked.push(asset);
      return served.bytes;
    };
    const cli = join(dir, 'wkvm');
    expect((await updateOlveBeside(cli, download, 'linux', 'x64')).status).toBe(
      'installed',
    );
    expect((await updateOlveBeside(cli, download, 'linux', 'x64')).status).toBe(
      'current',
    );
    served.bytes = bytes('olve-2');
    expect((await updateOlveBeside(cli, download, 'linux', 'x64')).status).toBe(
      'updated',
    );
    expect(readFileSync(join(dir, 'olve'), 'utf8')).toBe('olve-2');
    expect(asked[0]).toBe('olve-linux-x64');
  });

  // Catches: pl update failing against an instance deployed before olve was published.
  test('a server without olve leaves it alone', async () => {
    const dir = dirWith({ 'pl.exe': 'cli' });
    const result = await updateOlveBeside(
      join(dir, 'pl.exe'),
      async () => null,
      'win32',
      'x64',
    );
    expect(result).toEqual({
      status: 'unavailable',
      reason: 'the server has no olve-win-x64.exe',
    });
    expect(readdirSync(dir)).toEqual(['pl.exe']);
  });

  test('assets follow the install scripts', () => {
    expect(assetFor('olve', 'win32', 'x64')).toBe('olve-win-x64.exe');
    expect(assetFor('reg', 'darwin', 'arm64')).toBe('reg-darwin-arm64');
    expect(assetFor('olve', 'win32', 'arm64')).toBeUndefined();
  });
});

/** A fake machine: binaries by path, each with a version and what its `update` does. */
function machine(
  bins: Record<
    string,
    { version: string; update?: () => { code: number; stderr?: string } }
  >,
  options: { path?: Record<string, string>; execPath?: string } = {},
) {
  const versions = new Map(Object.entries(bins).map(([p, b]) => [p, b.version]));
  const calls: string[] = [];
  const out: string[] = [];
  const io: UpdateIo = {
    env: { HOME: '/home/o' },
    execPath: options.execPath ?? '/home/o/.local/bin/olve',
    platform: 'linux',
    version: bins[options.execPath ?? '/home/o/.local/bin/olve']?.version ?? '1',
    exists: (p) => versions.has(p),
    which: (name) => options.path?.[name] ?? null,
    stdout: (l) => out.push(l),
    exec: async (file, args) => {
      calls.push([file, ...args].join(' '));
      const name = file.split('/').at(-1)!;
      if (args[0] === '--version')
        return name === 'reg' && file.startsWith('/windows')
          ? { code: 1, stdout: '', stderr: 'ERROR: Invalid syntax.' }
          : { code: 0, stdout: `${name} ${versions.get(file)}\n`, stderr: '' };
      const result = bins[file]!.update?.() ?? { code: 0 };
      return { code: result.code, stdout: '', stderr: result.stderr ?? '' };
    },
  };
  return { io, calls, out, versions };
}

describe('olve update', () => {
  test('updates olve through the CLI beside it, with --olve-only', async () => {
    const m = machine({
      '/home/o/.local/bin/olve': { version: '1' },
      '/home/o/.local/bin/wkvm': {
        version: '5',
        update: () => {
          m.versions.set('/home/o/.local/bin/olve', '2');
          return { code: 0 };
        },
      },
    });
    expect(await update(false, m.io)).toBe(0);
    expect(m.calls).toContain('/home/o/.local/bin/wkvm update --olve-only');
    expect(m.out).toEqual(["olve: 1 -> 2 (from wkvm's server)"]);
  });

  test('says where it would update from when no CLI is beside it', async () => {
    const m = machine({ '/home/o/.local/bin/olve': { version: '1' } });
    expect(await update(false, m.io)).toBe(1);
    expect(m.out[0]).toStartWith(
      'olve: error: no pl, reg, wkvm beside /home/o/.local/bin/olve',
    );
  });

  test('--all: one line per installed CLI, skipping missing ones and going on past a failure', async () => {
    const m = machine(
      {
        '/home/o/.local/bin/olve': { version: '1' },
        '/home/o/.local/bin/pl': { version: '7', update: () => ({ code: 0 }) },
        '/opt/bin/wkvm': {
          version: '5',
          update: () => ({
            code: 1,
            stderr: 'error: Not signed in to https://kvm.example.\n',
          }),
        },
        // Windows' own reg.exe on PATH is not ours.
        '/windows/reg': { version: 'x' },
      },
      { path: { wkvm: '/opt/bin/wkvm', reg: '/windows/reg' } },
    );
    m.io.exec = ((exec) => async (file: string, args: string[]) => {
      if (file.endsWith('/pl') && args[0] === 'update') {
        m.versions.set('/home/o/.local/bin/pl', '8');
        m.versions.set('/home/o/.local/bin/olve', '2');
      }
      return exec(file, args);
    })(m.io.exec);
    expect(await update(true, m.io)).toBe(1);
    expect(m.out).toEqual([
      'pl: 7 -> 8',
      'wkvm: error: Not signed in to https://kvm.example.',
      "olve: 1 -> 2 (from pl's server)",
    ]);
    expect(m.calls.filter((c) => c.includes('update'))).toEqual([
      '/home/o/.local/bin/pl update',
      '/opt/bin/wkvm update',
    ]);
  });

  test('--all reports a CLI that is already current', async () => {
    const m = machine({
      '/home/o/.local/bin/olve': { version: '1' },
      '/home/o/.local/bin/reg': { version: '3', update: () => ({ code: 0 }) },
    });
    expect(await update(true, m.io)).toBe(0);
    expect(m.out).toEqual([
      'reg: 3, already current',
      "olve: 1, already current (from reg's server)",
    ]);
  });
});
