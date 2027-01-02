// The npm-publish workflow's logic (.github/workflows/npm-publish.yml); runs locally too:
//
//   bun .pipelines/npm-publish.ts inputs      check the dispatch inputs (env INPUT_*)
//   bun .pipelines/npm-publish.ts check       check the commit against main as fetched now, pack and decide; writes nothing to npm
//   bun .pipelines/npm-publish.ts publish     check it all again, then npm publish / npm dist-tag add
//
// Inputs come from the environment only, never from the workflow text: INPUT_ACTION, INPUT_SHA, INPUT_VERSION,
// INPUT_TAG, INPUT_FILES, INPUT_REQUEST, plus GITHUB_REF, GITHUB_SHA and GITHUB_RUN_ATTEMPT.
import { mkdtempSync, readdirSync, readFileSync, appendFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import type { Ctx } from '@olivervea/pipelines';
import {
  differences,
  filesDigest,
  NPM_TAGS,
  nextVersion,
  npmTarball,
  npmVersions,
  packedFiles,
  prereleaseLine,
  repack,
  unpack,
} from './npm';

export interface Inputs {
  action: 'publish' | 'dist-tag' | 'verify';
  version: string;
  tags: string[];
  sha?: string;
  files?: string;
  request: string;
}

/** The dispatch inputs, checked before anything else; an error names the bad input. */
export function parseInputs(env: Record<string, string | undefined>): Inputs {
  const get = (k: string) => env[`INPUT_${k}`]?.trim() ?? '';
  const fail = (m: string): never => {
    throw new Error(m);
  };
  if (env.GITHUB_REF !== 'refs/heads/main')
    fail(`the workflow runs only on main, not ${env.GITHUB_REF}`);
  // A re-run replays the original commit and inputs, up to 30 days later: the pipeline always dispatches anew.
  const attempt = env.GITHUB_RUN_ATTEMPT ?? '1';
  if (attempt !== '1')
    fail(`a re-run (attempt ${attempt}) is refused: dispatch the workflow again`);
  const action = get('ACTION');
  if (action !== 'publish' && action !== 'dist-tag' && action !== 'verify')
    fail(`action must be publish, dist-tag or verify, not '${action}'`);
  const version = get('VERSION');
  if (!/^\d+\.\d+\.\d+(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$/.test(version))
    fail(`version '${version}' is not a version`);
  const request = get('REQUEST');
  if (!/^[A-Za-z0-9._-]{1,100}$/.test(request))
    fail(`request '${request}' must be 1 to 100 of A-Z a-z 0-9 . _ -`);
  const tags = get('TAG') === '' ? [] : get('TAG').split(',');
  for (const t of tags)
    if (!(NPM_TAGS as readonly string[]).includes(t))
      fail(`tag '${t}' is not one of ${NPM_TAGS.join(', ')}`);
  if (action === 'publish' && tags.length !== 1) fail('a publish takes exactly one tag');
  if (action === 'dist-tag' && tags.length === 0) fail('a dist-tag takes a tag');
  const sha = get('SHA');
  if (sha !== '' && !/^[0-9a-f]{40}$/.test(sha))
    fail(`sha '${sha}' is not a full commit sha`);
  if (action !== 'dist-tag' && sha === '') fail(`a ${action} takes a sha`);
  const files = get('FILES');
  if (files !== '' && !/^[0-9a-f]{64}$/.test(files))
    fail(`files '${files}' is not a sha256`);
  if (action === 'publish' && files === '') fail('a publish takes files');
  return {
    action: action as Inputs['action'],
    version,
    tags,
    request,
    ...(sha ? { sha } : {}),
    ...(files ? { files } : {}),
  };
}

/** Runs git with `args`; `code` is its exit code, `out` its trimmed stdout. */
export type Git = (args: string[]) => Promise<{ code: number; out: string }>;

/**
 * Ties a publish or verify to main as it is now: `sha` must be on main, and the commit the run packs
 * (`head`, GITHUB_SHA) still main's tip or an ancestor of it. `newer` when src/sdk changed since `sha`
 * or since `head` (the run queued, or main moved on): a newer pipeline run publishes that SDK.
 */
export async function checkCommit(
  git: Git,
  inputs: Inputs,
  head: string,
): Promise<{ newer: boolean }> {
  const sha = inputs.sha;
  if (!sha) return { newer: false };
  const ok = async (args: string[]) => (await git(args)).code === 0;
  if (!(await ok(['cat-file', '-e', `${sha}^{commit}`])))
    throw new Error(`${sha} is not a commit of this repo`);
  if (!(await ok(['merge-base', '--is-ancestor', sha, head])))
    throw new Error(`${sha} is not on main`);
  if (!(await ok(['fetch', '--quiet', 'origin', 'main'])))
    throw new Error('fetching main failed');
  const tip = (await git(['rev-parse', 'FETCH_HEAD'])).out;
  if (!(await ok(['merge-base', '--is-ancestor', head, tip])))
    throw new Error(`main (${tip}) no longer contains ${head}`);
  if (inputs.action !== 'publish') return { newer: false };
  const changed = async (from: string, to: string) => {
    const { code } = await git(['diff', '--quiet', from, to, '--', 'src/sdk']);
    if (code > 1) throw new Error(`git diff ${from} ${to} failed`);
    return code === 1;
  };
  const newer = (await changed(sha, head)) || (await changed(head, tip));
  if (newer) console.log(`src/sdk changed on main since ${sha}: the newer run publishes`);
  return { newer };
}

type PackCtx = Pick<Ctx, 'http' | 'sh' | 'tmpDir'>;

export type Decision =
  | { next: 'publish'; tarball: string; name: string }
  | { next: 'dist-tag'; name: string }
  | { next: 'none'; outcome: 'already on npm' | 'verified' };

/**
 * What the workflow may do with these inputs, read-only: the version a publish asks for must be the
 * next one for the SDK in `sdkDir` (or already on npm with the same content), and its pack must have
 * the digest the pipeline sent; a dist-tag points at a version on npm of the SDK's prerelease line.
 */
export async function decide(
  ctx: PackCtx,
  inputs: Inputs,
  sdkDir: string,
  pack: (dir: string) => Promise<string> = (dir) => bunPack(ctx, dir),
): Promise<Decision> {
  const { name, version: repoVersion } = JSON.parse(
    readFileSync(join(sdkDir, 'package.json'), 'utf8'),
  ) as { name: string; version: string };
  const published = await npmVersions(ctx, name);
  const id = `${name}@${inputs.version}`;

  if (inputs.action === 'dist-tag') {
    if (!published.includes(inputs.version)) throw new Error(`${id} is not on npm`);
    const line = prereleaseLine(repoVersion, [])?.prefix;
    if (!line || prereleaseLine(inputs.version, [])?.prefix !== line)
      throw new Error(`${id} is not on the SDK's prerelease line (${repoVersion})`);
    return { next: 'dist-tag', name };
  }

  const ours = await repack(ctx, await pack(sdkDir), inputs.version);
  const registry = async () => packedFiles(await npmTarball(ctx, name, inputs.version));

  if (inputs.action === 'verify') {
    if (!published.includes(inputs.version)) throw new Error(`${id} is not on npm`);
    const theirs = await registry();
    const oursFiles = packedFiles(
      await unpack(ctx, ours.tarball, join(ctx.tmpDir, 'verify')),
    );
    const differ = differences(oursFiles, theirs);
    if (differ.length > 0)
      throw new Error(`the pack differs from npm's ${id}: ${differ.join(', ')}`);
    if (inputs.files && inputs.files !== ours.files)
      throw new Error(`the pack's files digest is ${ours.files}, not ${inputs.files}`);
    console.log(`the pack equals npm's ${id} (files ${ours.files})`);
    return { next: 'none', outcome: 'verified' };
  }

  if (ours.files !== inputs.files)
    throw new Error(
      `the pack of main has files digest ${ours.files}, not the pipeline's ${inputs.files}`,
    );
  if (published.includes(inputs.version)) {
    if (filesDigest(await registry()) !== ours.files)
      throw new Error(`${id} is already on npm with other content`);
    console.log(`${id} is already on npm with this content`);
    return { next: 'none', outcome: 'already on npm' };
  }
  const allowed = nextVersion(repoVersion, published);
  if (inputs.version !== allowed)
    throw new Error(
      `${id} is not the next version: ${allowed ?? 'none'} is (package.json ${repoVersion})`,
    );
  const line = prereleaseLine(inputs.version, published);
  if (line?.highest != null) {
    const newest = `${line.prefix}${line.highest}`;
    const theirs = packedFiles(await npmTarball(ctx, name, newest));
    const oursFiles = packedFiles(
      await unpack(ctx, ours.tarball, join(ctx.tmpDir, 'publish')),
    );
    if (differences(oursFiles, theirs, { ignoreVersion: true }).length === 0)
      throw new Error(`${id} would repeat ${newest}: the same content is on npm`);
  }
  return { next: 'publish', tarball: ours.tarball, name };
}

/** `bun pm pack` of `dir`, as build-sdk packs it. */
async function bunPack(ctx: PackCtx, dir: string): Promise<string> {
  const out = mkdtempSync(join(ctx.tmpDir, 'pack-'));
  await ctx.sh(`cd '${dir}' && bun pm pack --destination '${out}'`);
  const packed = readdirSync(out).filter((f) => f.endsWith('.tgz'));
  if (packed.length !== 1)
    throw new Error(`bun pm pack wrote ${JSON.stringify(packed)}, expected one .tgz`);
  return join(out, packed[0]!);
}

async function shell(cmd: string, opts: { capture?: boolean } = {}) {
  const p = Bun.spawn(['sh', '-c', cmd], {
    stdout: opts.capture ? 'pipe' : 'inherit',
    stderr: opts.capture ? 'pipe' : 'inherit',
  });
  const [out, err] = opts.capture
    ? await Promise.all([new Response(p.stdout).text(), new Response(p.stderr).text()])
    : ['', ''];
  const code = await p.exited;
  return { code, output: out + err };
}

function cliCtx(): PackCtx {
  const sh = async (cmd: string | { script: string }) => {
    const { code } = await shell(String(cmd));
    if (code !== 0) throw new Error(`${String(cmd)} failed with exit code ${code}`);
  };
  return {
    http: { fetch: (url: string, init?: RequestInit) => fetch(url, init) },
    sh: Object.assign(sh, { text: async () => '' }),
    tmpDir: mkdtempSync(join(tmpdir(), 'npm-publish-')),
  } as unknown as PackCtx;
}

const git: Git = async (args) => {
  const p = Bun.spawn(['git', ...args], { stdout: 'pipe', stderr: 'inherit' });
  const out = (await new Response(p.stdout).text()).trim();
  return { code: await p.exited, out };
};

async function main(command: string | undefined) {
  const inputs = parseInputs(process.env);
  const output = (k: string, v: string) => {
    console.log(`${k}=${v}`);
    if (process.env.GITHUB_OUTPUT)
      appendFileSync(process.env.GITHUB_OUTPUT, `${k}=${v}\n`);
  };
  if (command === 'inputs') return output('action', inputs.action);
  if (command !== 'check' && command !== 'publish')
    throw new Error('usage: bun .pipelines/npm-publish.ts inputs|check|publish');

  const ctx = cliCtx();
  const head = process.env.GITHUB_SHA ?? '';
  if (!/^[0-9a-f]{40}$/.test(head)) throw new Error('GITHUB_SHA is not set');
  const { newer } = await checkCommit(git, inputs, head);
  if (newer) return output('outcome', 'newer SDK on main');
  let sdkDir = 'src/sdk';
  if (inputs.action === 'verify') {
    sdkDir = join(ctx.tmpDir, 'sdk');
    await ctx.sh(
      `mkdir -p ${sdkDir} && git archive ${inputs.sha} src/sdk | tar -x -C ${sdkDir}`,
    );
    sdkDir = join(sdkDir, 'src/sdk');
  }
  const decision = await decide(ctx, inputs, sdkDir);
  if (command === 'check') {
    output('next', decision.next);
    if (decision.next === 'none') output('outcome', decision.outcome);
    return;
  }

  if (decision.next === 'none') return output('outcome', decision.outcome);
  if (decision.next === 'dist-tag') {
    for (const tag of inputs.tags)
      await ctx.sh(`npm dist-tag add '${decision.name}@${inputs.version}' ${tag}`);
    return output('outcome', 'tags moved');
  }
  const r = await shell(
    `npm publish '${decision.tarball}' --tag ${inputs.tags[0]} --access public`,
    { capture: true },
  );
  process.stdout.write(r.output);
  if (r.code === 0) return output('outcome', 'published');
  if (!r.output.includes('cannot publish over the previously published versions'))
    throw new Error(`npm publish failed with exit code ${r.code}`);
  // Another run published it first; fine when it is this content.
  const again = await decide(ctx, inputs, sdkDir);
  if (again.next !== 'none')
    throw new Error('npm refused the publish, and the version is not on npm');
  output('outcome', again.outcome);
}

if (import.meta.main)
  await main(process.argv[2]).catch((e: Error) => {
    console.error(`::error::${e.message}`);
    process.exit(1);
  });
