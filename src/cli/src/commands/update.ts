import { cliDownloadsDownload } from '@olve/api';
import {
  assetFor,
  describeOlveBeside,
  replaceBinary,
  updateOlveBeside,
  type OlveBeside,
} from '@olivervea/olve-session/update';
import { call } from '../api';
import { VERSION } from '../cli';
import { CliError, describe } from '../errors';
import type { Command, CommandContext } from '../registry';

async function download(ctx: CommandContext, asset: string): Promise<Uint8Array> {
  const bytes = await call(
    cliDownloadsDownload({ client: ctx.api, path: { asset }, parseAs: 'arrayBuffer' }),
  );
  return new Uint8Array(bytes as unknown as ArrayBuffer);
}

/** An instance without that olve download (one deployed before olve, or another platform) answers 404: olve is then left as it is. */
async function downloadOptional(
  ctx: CommandContext,
  asset: string,
): Promise<Uint8Array | null> {
  const result = await cliDownloadsDownload({
    client: ctx.api,
    path: { asset },
    parseAs: 'arrayBuffer',
  });
  if (result.response?.status === 404) return null;
  return new Uint8Array((await call(Promise.resolve(result))) as unknown as ArrayBuffer);
}

export const updateCommand: Command = {
  noun: 'update',
  summary:
    "Replace this pl and the olve beside it with the profile's server build (what /install.sh installs)",
  detail: `pl update [--olve-only]

  Downloads the pl the server was built with (GET /download/<asset>) and replaces this binary
  with it, so pl matches the server's contract; then does the same for olve (the shared sign-in)
  in the same directory, so olve never lags. --olve-only replaces olve alone (what \`olve update\`
  runs). From source (bun run) there is nothing to replace.`,
  flags: ['olve-only'],
  async run(ctx) {
    if (VERSION === 'dev')
      throw new CliError('This pl runs from source: there is no binary to replace.');
    const target = process.execPath;
    let asset: string | undefined;
    if (!ctx.args.flag('olve-only')) {
      asset = assetFor('pl');
      // An instance publishes pl for these two only (install.sh, install.ps1).
      if (asset !== 'pl-linux-x64' && asset !== 'pl-win-x64.exe')
        throw new CliError(`No pl is published for ${process.platform}-${process.arch}.`);
      const bytes = await download(ctx, asset);
      try {
        replaceBinary(target, bytes);
      } catch (error) {
        throw new CliError(`Could not replace ${target}: ${describe(error)}`);
      }
    }
    let olve: OlveBeside;
    try {
      olve = await updateOlveBeside(target, (a) => downloadOptional(ctx, a));
    } catch (error) {
      if (error instanceof CliError) throw error;
      throw new CliError(
        `Could not replace the olve beside ${target}: ${describe(error)}`,
      );
    }
    if (!asset && olve.status === 'unavailable')
      throw new CliError(`olve not updated: ${olve.reason}.`);
    ctx.out.emit({ asset: asset ?? null, path: asset ? target : null, olve }, () => {
      if (asset) ctx.out.line(`Updated ${target} from ${ctx.apiUrl}.`);
      ctx.out.line(describeOlveBeside(olve));
    });
  },
};
