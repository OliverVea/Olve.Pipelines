#!/usr/bin/env bun
import { spawn } from 'node:child_process';
import { existsSync } from 'node:fs';
import { run } from './cli';

/** cmd's `start` would cut the authorization URL at its first `&`, so Windows uses url.dll. */
function openBrowser(url: string): void {
  const [command, ...args] =
    process.platform === 'darwin'
      ? ['open', url]
      : process.platform === 'win32'
        ? ['rundll32', 'url.dll,FileProtocolHandler', url]
        : ['xdg-open', url];
  try {
    spawn(command!, args, { stdio: 'ignore', detached: true })
      .on('error', () => {})
      .unref();
  } catch {
    // The URL is printed too.
  }
}

const env = process.env;
const controller = new AbortController();
process.on('SIGINT', () => controller.abort());

const code = await run(process.argv.slice(2), {
  env,
  fetch,
  now: () => new Date(),
  sleep: (ms) => Bun.sleep(ms),
  signal: controller.signal,
  stdout: (line) => console.log(line),
  stderr: (line) => console.error(line),
  openBrowser,
  execPath: process.execPath,
  platform: process.platform,
  exists: existsSync,
  which: (name) => Bun.which(name),
  exec: async (file, args) => {
    const child = Bun.spawn([file, ...args], {
      stdout: 'pipe',
      stderr: 'pipe',
      stdin: 'ignore',
    });
    const [stdout, stderr, code] = await Promise.all([
      new Response(child.stdout).text(),
      new Response(child.stderr).text(),
      child.exited,
    ]);
    return { code, stdout, stderr };
  },
  interactive: process.stderr.isTTY === true,
  headless:
    !!(env.SSH_CONNECTION || env.SSH_TTY) ||
    (process.platform === 'linux' && !env.DISPLAY && !env.WAYLAND_DISPLAY),
});
process.exit(code);
