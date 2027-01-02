import {
  implement,
  step,
  optional,
  PushedImage,
  Source,
  type CtxOf,
  type StepInput,
} from '@olivervea/pipelines';
import { NPM_DISPATCH_TOKEN, PUBLISH, REGISTRY_SECRETS, SOURCE } from '../config';
import * as M from '../models';
import { CRANE_IMAGE } from '../images';
import { clock, moveDistTags, moveDistTagsBestEffort } from '../npm-workflow';
import { githubRelease, markLatestRelease } from '../github-release';
import { releaseImage, tagImage } from '../registry';

const TIMEOUT_SECONDS = 900;

const promoteStep = step({
  name: 'promote',
  description:
    "Moves the release tags to this run's artifacts, here and in the release repositories: the image digests, the npm version and a GitHub release with pl (no rebuild).",
  image: CRANE_IMAGE,
  input: {
    source: Source,
    server: PushedImage,
    harness: optional(PushedImage),
    sdk: optional(M.SdkRelease),
    cli: optional(M.CliRelease),
  },
  config: [PUBLISH, SOURCE],
  secrets: [NPM_DISPATCH_TOKEN, ...REGISTRY_SECRETS],
  timeoutSeconds: TIMEOUT_SECONDS,
});

export const promote = implement(
  promoteStep,
  (input, ctx) => promoteTo(input, ctx, 'release'),
  {
    // Moving the tags is the same going back; the target's GitHub release exists already and only becomes the latest again.
    rollback: (input, _rollback, ctx) => promoteTo(input, ctx, 'rollback'),
  },
);

type PromoteInput = StepInput<(typeof promoteStep)['input']>;
type PromoteCtx = CtxOf<typeof promoteStep>;

/** Moves the release tags to these artifacts; a rollback makes the existing GitHub release the latest instead of creating one. */
async function promoteTo(
  { source, server, harness, sdk, cli }: PromoteInput,
  ctx: PromoteCtx,
  mode: 'release' | 'rollback',
): Promise<void> {
  // The npm wait leaves two minutes for the GitHub release after it.
  const npmDeadline = clock.now() + (TIMEOUT_SECONDS - 120) * 1000;
  const { publish } = ctx.config;
  const tag = publish.imageTags.release;
  await tagImage(ctx, server, tag, publish.server);
  for (const to of publish.server.release)
    await releaseImage(ctx, server, publish.server, to, [tag]);
  if (harness) {
    await tagImage(ctx, harness, tag, publish.harness);
    for (const to of publish.harness.release)
      await releaseImage(ctx, harness, publish.harness, to, [tag]);
  }

  if (!publish.npm.enabled)
    ctx.log('npm publishing is turned off (publish.npm.enabled): no dist-tag moved');
  else if (!sdk) ctx.log('no SDK version was published by this run: no dist-tag moved');
  else {
    const to = {
      apiUrl: ctx.config.source.apiUrl,
      repo: source.repo,
      name: sdk.name,
      version: sdk.version,
      tags: [publish.npm.releaseTag].flat(),
    };
    const token = process.env.NPM_DISPATCH_TOKEN?.trim();
    if (mode === 'rollback') await moveDistTagsBestEffort(ctx, { ...to, token });
    else {
      if (!token) throw new Error('NPM_DISPATCH_TOKEN is not set');
      await moveDistTags(ctx, { ...to, token, deadline: npmDeadline }, to);
    }
  }

  const github = publish.cli.github;
  if (!github.enabled)
    return ctx.log('GitHub releases are turned off (publish.cli.github.enabled)');
  if (!cli)
    return ctx.log(
      'no pl was released by this run (publish.cli.enabled): no GitHub release',
    );
  const token = process.env.GHCR_TOKEN?.trim();
  if (!token) throw new Error('GHCR_TOKEN is not set');
  const image = publish.server.release[0]?.repository ?? server.repository;
  const lines = [
    cli.olveLinuxX64
      ? `\`pl\` ${cli.version}: \`pl-linux-x64\` and \`pl-win-x64.exe\` below, with \`olve\` (the shared sign-in) beside them.`
      : `\`pl\` ${cli.version}: \`pl-linux-x64\` and \`pl-win-x64.exe\` below.`,
    '',
    `- Server image: \`${image}:${server.tag}\` (\`${server.digest}\`)`,
    ...(sdk ? [`- SDK: \`${sdk.name}@${sdk.version}\` on npm`] : []),
  ];
  if (mode === 'rollback') {
    if (github.prerelease)
      return ctx.log(
        `GitHub releases are prereleases (publish.cli.github.prerelease): v${cli.version} stays as it is`,
      );
    await markLatestRelease(ctx, {
      apiUrl: ctx.config.source.apiUrl,
      repo: source.repo,
      token,
      tag: `v${cli.version}`,
    });
    return;
  }
  await githubRelease(ctx, {
    apiUrl: ctx.config.source.apiUrl,
    repo: source.repo,
    token,
    tag: `v${cli.version}`,
    sha: source.sha,
    name: `Olve.Pipelines ${cli.version}`,
    body: lines.join('\n'),
    prerelease: github.prerelease,
    assets: await Promise.all(
      [cli.linuxX64, cli.winX64, cli.olveLinuxX64, cli.olveWinX64]
        .filter((f) => f !== undefined)
        .map((f) => ctx.files.fetch(f)),
    ),
  });
}
