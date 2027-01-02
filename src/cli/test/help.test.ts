import { describe, expect, test } from 'bun:test';
import { commands } from '../src/commands';
import { HELP_WIDTH, commandHelp, nounHelp, usage } from '../src/help';
import { commandKey } from '../src/registry';
import { pl } from './helpers';

/**
 * `pl <command> --help` is the usage line (wrapped at most), one sentence, the options and at most two
 * examples: nothing else. The prose belongs in docs/setup.
 */
function sections(help: string) {
  const lines = help.split('\n');
  let i = 0;
  const usageLines = [lines[i++]!];
  while (lines[i]?.startsWith(' ')) usageLines.push(lines[i++]!);
  expect(lines[i++]).toBe('');
  const summary = lines[i++]!;
  expect(lines[i++]).toBe('');
  expect(lines[i++]).toBe('Options:');
  const options: string[] = [];
  while (lines[i]?.startsWith('  -')) options.push(lines[i++]!);
  const examples: string[] = [];
  if (i < lines.length) {
    expect(lines[i++]).toBe('');
    expect(lines[i++]).toMatch(/^Examples?:$/);
    while (lines[i]?.startsWith('  ')) examples.push(lines[i++]!);
  }
  expect(lines.slice(i)).toEqual([]);
  return { usageLines, summary, options, examples };
}

describe('help', () => {
  for (const command of commands) {
    const key = commandKey(command);
    test(`pl ${key} --help: usage, one sentence, options, examples`, () => {
      const help = commandHelp(command);
      for (const line of help.split('\n'))
        expect(line.length).toBeLessThanOrEqual(HELP_WIDTH);

      const { usageLines, summary, options, examples } = sections(help);
      expect(usageLines[0]!.startsWith(`Usage: pl ${key}`)).toBe(true);
      expect(summary).toMatch(/^[A-Z][^\n]*[^.]\.$/);
      expect(summary.slice(0, -1)).not.toMatch(/\.\s/);
      expect(options.at(-1)).toMatch(/^ {2}-h, --help +Show this help$/);
      expect(examples.length).toBeLessThanOrEqual(2);
      for (const example of examples) expect(example).toContain(`pl ${key}`);

      const usageText = usageLines.join(' ');
      for (const name of Object.keys(command.options ?? {})) {
        const spelled = `--${name}(?![\\w-])`;
        expect(usageText).toMatch(new RegExp(spelled));
        const listed = new RegExp(`^ {2}(-\\w, )?${spelled}`);
        expect(options.filter((line) => listed.test(line))).toHaveLength(1);
      }
      expect(options).toHaveLength(Object.keys(command.options ?? {}).length + 1);
    });
  }

  test('`pl --help` lists every command in one line', () => {
    const text = usage(commands);
    const lines = text.split('\n');
    for (const line of lines) expect(line.length).toBeLessThanOrEqual(HELP_WIDTH);
    expect(lines[0]).toBe('Usage: pl <command> [options]');
    for (const command of commands)
      expect(
        lines.filter((line) => line.startsWith(`  ${commandKey(command)}  `)),
      ).toHaveLength(1);
  });

  test('`pl <noun> --help` lists its commands in one line each', () => {
    for (const noun of new Set(commands.map((c) => c.noun))) {
      const lines = nounHelp(commands, noun).split('\n');
      for (const line of lines) expect(line.length).toBeLessThanOrEqual(HELP_WIDTH);
      expect(lines.slice(0, 3)).toEqual([
        `Usage: pl ${noun} <command> [options]`,
        '',
        'Commands:',
      ]);
      expect(lines.slice(3)).toHaveLength(commands.filter((c) => c.noun === noun).length);
    }
  });

  test('the runner prints it: `pl help`, `pl <noun> --help`, `pl <command> --help`', async () => {
    const login = commands.find((c) => c.noun === 'login')!;
    const help = await pl(['login', '--profile', 'beta', '--help']);
    expect(help.code).toBe(0);
    expect(help.stdout).toBe(`${commandHelp(login)}\n`);
    expect((await pl(['help'])).stdout).toBe(`${usage(commands)}\n`);
    expect((await pl(['--help'])).stdout).toBe(`${usage(commands)}\n`);
    expect((await pl(['ci', '--help'])).stdout).toBe(`${nounHelp(commands, 'ci')}\n`);
  });
});
