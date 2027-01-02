import type { Client } from '@olve/api/client';
import type { Args } from './args';
import type { Output } from './output';
import type { ProcessRunner } from './process';
import type { Env, Profile } from './profiles';

export type CommandContext = {
  args: Args;
  json: boolean;
  verbose: boolean;
  out: Output;
  /** Diagnostics on stderr, only with `--verbose`. */
  log(message: string): void;
  /** Warnings and progress on stderr, always. */
  stderr(line: string): void;
  api: Client;
  apiUrl: string;
  profile: Profile;
  /** Where the profile file lives. */
  configPath: string;
  env: Env;
  fetch: typeof fetch;
  /** Aborted on Ctrl+C. */
  signal: AbortSignal;
  now(): Date;
  /** Ends early, and disarms its timer, when `signal` aborts. */
  sleep(ms: number, signal?: AbortSignal): Promise<void>;
  /** stderr is a terminal (QR codes and progress belong there only then). */
  interactive: boolean;
  /** No browser a loopback redirect could reach: over SSH, or without a display. */
  headless: boolean;
  openBrowser(url: string): void;
  /** The whole of stdin, for `@-` inputs. */
  stdin(): Promise<string>;
  /** Raw bytes to stdout (file downloads). */
  stdoutBytes(bytes: Uint8Array): void;
  /** stdin is a terminal: nothing is piped, so a value must be prompted for or given otherwise. */
  stdinIsTerminal: boolean;
  /** Asks on the terminal; `hidden` for secrets (no echo). */
  prompt(text: string, options?: { hidden?: boolean }): Promise<string>;
  /** Starts child processes (bun, docker). */
  run: ProcessRunner;
  /** This pl's release version, or `dev` for a build without one. */
  version: string;
  /** A command's own exit code (waits and checks); 0 when unset. */
  exitCode?: number;
};

/** A flag, or with a `value` an option. Its help is one short line with no final period; a default goes in `default`. */
export type Option = {
  help: string;
  /** The value's name, shown as `<value>`; none for a flag. */
  value?: string;
  default?: string;
  /** The environment variable read when the option is not given. */
  env?: string;
  /** The usage line shows it without brackets. */
  required?: boolean;
  /** May be given more than once. */
  repeatable?: boolean;
};

/** A command's `--help` is generated from these fields (`help.ts`); there is no free text. */
export type Command = {
  noun: string;
  /** None for a verbless command (`pl trigger`, `pl login`). */
  verb?: string;
  /** One short sentence, no final period: `pl help` lists it, `--help` shows it under the usage line. */
  summary: string;
  /** The operands in the usage line, e.g. `<pipeline>#<run>`. */
  args?: string;
  /**
   * The usage line after `pl <command>`, when `args` followed by every option in brackets won't do
   * (alternatives such as `[--device | --browser]`). It names every flag and option.
   */
  usage?: string;
  /** Flags and options by name, in the order help lists them. A global one listed here shows in this command's help. */
  options?: Readonly<Record<string, Option>>;
  /** Short names: `{ o: 'output' }` is `-o`. */
  aliases?: Readonly<Record<string, string>>;
  /** At most two example command lines, only when they help. */
  examples?: readonly string[];
  /** Required positionals after the command words. */
  operands?: number;
  /** Builds the API client and refreshes the login first (default true). */
  usesApi?: boolean;
  run(ctx: CommandContext): Promise<void>;
};

export const commandKey = (command: Pick<Command, 'noun' | 'verb'>): string =>
  command.verb ? `${command.noun} ${command.verb}` : command.noun;

/** The names of the flags (`value` unset: true) or the options (false) among `options`. */
export const optionNames = (
  options: Readonly<Record<string, Option>> | undefined,
  flags: boolean,
): string[] =>
  Object.entries(options ?? {})
    .filter(([, o]) => (o.value === undefined) === flags)
    .map(([name]) => name);
