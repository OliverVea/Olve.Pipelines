import { globalAliases, globals } from './args';
import { type Command, type Option, commandKey } from './registry';

/** No help line is wider; a long usage line wraps to it. */
export const HELP_WIDTH = 100;

/** `pl --help`: every command in one line each, then the global options. */
export function usage(commands: readonly Command[]): string {
  return [
    'Usage: pl <command> [options]',
    '',
    'The operator CLI of Olve.Pipelines.',
    '',
    'Commands:',
    ...commandList(commands),
    '',
    'Options:',
    ...optionList(
      [
        ...Object.entries(globals),
        ['version', { help: 'Print the pl version (alone: pl --version)' }],
      ],
      globalAliases,
    ),
  ].join('\n');
}

/** `pl <noun> --help`: the noun's commands. */
export function nounHelp(commands: readonly Command[], noun: string): string {
  return [
    `Usage: pl ${noun} <command> [options]`,
    '',
    'Commands:',
    ...commandList(commands.filter((c) => c.noun === noun)),
  ].join('\n');
}

/** `pl <command> --help`: the usage line, the summary, the options, at most two examples. */
export function commandHelp(command: Command): string {
  const key = commandKey(command);
  const own = Object.entries(command.options ?? {});
  const lines = [
    ...wrap(`Usage: pl ${key}`, command.usage ?? usageTail(command.args, own)),
    '',
    `${command.summary}.`,
    '',
    'Options:',
    ...optionList([...own, ['help', { help: 'Show this help' }]], {
      ...globalAliases,
      ...command.aliases,
    }),
  ];
  const examples = command.examples ?? [];
  if (examples.length)
    lines.push(
      '',
      examples.length === 1 ? 'Example:' : 'Examples:',
      ...examples.map((e) => `  ${e}`),
    );
  return lines.join('\n');
}

function commandList(commands: readonly Command[]): string[] {
  const width = Math.max(...commands.map((c) => commandKey(c).length));
  return commands.map((c) => `  ${commandKey(c).padEnd(width)}  ${c.summary}`);
}

const spelled = (name: string, option: Option): string =>
  option.value === undefined ? `--${name}` : `--${name} <${option.value}>`;

function usageTail(args: string | undefined, options: [string, Option][]): string {
  const parts = options.map(([name, option]) => {
    const text = option.required ? spelled(name, option) : `[${spelled(name, option)}]`;
    return option.repeatable ? `${text}...` : text;
  });
  return [args, ...parts].filter(Boolean).join(' ');
}

function optionList(
  options: readonly (readonly [string, Option])[],
  aliases: Readonly<Record<string, string>>,
): string[] {
  const short = new Map(Object.entries(aliases).map(([alias, name]) => [name, alias]));
  const rows = options.map(([name, option]) => {
    const alias = short.get(name);
    const notes = [
      option.env && `env: ${option.env}`,
      option.default && `default: ${option.default}`,
    ].filter(Boolean);
    return {
      left: `${alias ? `-${alias}, ` : ''}${spelled(name, option)}`,
      right: notes.length ? `${option.help} (${notes.join('; ')})` : option.help,
    };
  });
  const width = Math.max(...rows.map((r) => r.left.length));
  return rows.map((r) => `  ${r.left.padEnd(width)}  ${r.right}`);
}

/** Wraps a usage line to {@link HELP_WIDTH}, breaking only between bracketed groups. */
function wrap(head: string, tail: string): string[] {
  const words: string[] = [];
  let depth = 0;
  let word = '';
  for (const char of `${tail} `) {
    if (char === ' ' && depth === 0) {
      if (word) words.push(word);
      word = '';
      continue;
    }
    if (char === '[' || char === '(') depth++;
    if (char === ']' || char === ')') depth = Math.max(0, depth - 1);
    word += char;
  }
  const render = (i: number, ws: readonly string[]) =>
    [i === 0 ? head : ' '.repeat(head.length), ...ws].join(' ');
  const lines: string[][] = [[]];
  for (const w of words) {
    const current = lines[lines.length - 1]!;
    if (current.length && render(lines.length - 1, [...current, w]).length > HELP_WIDTH)
      lines.push([w]);
    else current.push(w);
  }
  return lines.map((ws, i) => render(i, ws));
}
