import { afterAll, describe, expect, test } from 'bun:test';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import type { Ctx } from '@olivervea/pipelines';
import { testFileRef, testHandler } from '@olivervea/pipelines/testing';
import { publishSdk } from '../steps/publish-sdk';

const pkg = {
  name: '@olivervea/pipelines',
  version: '2.0.0-beta.9',
  tarball: testFileRef({ step: 'build-sdk', path: 'package.tgz' }),
};
const publish = (npm: { enabled: boolean }) => ({
  publish: { server: { repository: 'r/s' }, harness: { repository: 'r/h' }, npm },
});

function fakes(result: { exitCode: number; output: string }) {
  const commands: string[] = [];
  const ctx = {
    files: { fetch: async () => '/tmp/package.tgz' },
    http: {
      fetch: async () => new Response('', { status: 404 }),
    } as unknown as Ctx['http'],
    sh: Object.assign(
      async (cmd: string | { script: string }) => {
        commands.push(String(cmd));
        await Bun.write(String(cmd).match(/> (\S+) 2>&1/)![1]!, result.output);
        if (result.exitCode !== 0)
          throw Object.assign(
            new Error(`\`bun publish\` failed with exit code ${result.exitCode}`),
            { exitCode: result.exitCode },
          );
      },
      { text: async () => '' },
    ),
  };
  return { ctx, commands };
}

describe('publish-sdk', () => {
  process.env.NPM_TOKEN = 'token';

  test('a rollback moves the prerelease dist-tag back to the target, publishing nothing', async () => {
    const f = fakes({ exitCode: 0, output: '' });
    const calls: { url: string; method?: string; body?: unknown }[] = [];
    f.ctx.http = {
      fetch: async (url: string, init?: RequestInit) => {
        calls.push({ url, method: init?.method, body: init?.body });
        return new Response('', { status: 200 });
      },
    } as unknown as Ctx['http'];
    const target = { name: '@olivervea/pipelines', version: '2.0.0-beta.7' };
    const r = await testHandler(
      publishSdk,
      { pkg },
      {
        ctx: f.ctx,
        config: publish({ enabled: true }),
        rollback: {
          target: { run: 7, version: '2026.12.16.7', output: target },
          current: {
            run: 9,
            version: '2026.12.16.9',
            output: { ...target, version: '2.0.0-beta.9' },
          },
        },
      },
    );
    expect(r).toMatchObject({ status: 'succeeded', output: target });
    expect(f.commands).toEqual([]);
    expect(calls).toEqual([
      {
        url: 'https://registry.npmjs.org/-/package/@olivervea%2fpipelines/dist-tags/next',
        method: 'PUT',
        body: '"2.0.0-beta.7"',
      },
    ]);
  });

  test('publishes the packed tarball under the prerelease tag', async () => {
    const f = fakes({ exitCode: 0, output: '+ @olivervea/pipelines@2.0.0-beta.9\n' });
    const r = await testHandler(
      publishSdk,
      { pkg },
      { ctx: f.ctx, config: publish({ enabled: true }) },
    );
    expect(r).toMatchObject({
      status: 'succeeded',
      output: { name: '@olivervea/pipelines', version: '2.0.0-beta.9' },
    });
    expect(f.commands[0]).toMatch(/^bun publish \S+\.tgz --tag next --access public > /);
  });

  test('npm publishing turned off is a skip, without asking npm', async () => {
    const f = fakes({ exitCode: 0, output: '' });
    const r = await testHandler(
      publishSdk,
      { pkg },
      { ctx: { ...f.ctx, http: undefined }, config: publish({ enabled: false }) },
    );
    expect(r).toMatchObject({
      status: 'skipped',
      reason:
        'npm publishing is turned off (publish.npm.enabled): @olivervea/pipelines@2.0.0-beta.9 not published',
    });
    expect(f.commands).toEqual([]);
  });

  test('a version another run published after the lookup is a skip', async () => {
    const output =
      'error: You cannot publish over the previously published versions: 2.0.0-beta.9\n';
    const r = await testHandler(
      publishSdk,
      { pkg },
      { ctx: fakes({ exitCode: 1, output }).ctx, config: publish({ enabled: true }) },
    );
    expect(r).toMatchObject({
      status: 'skipped',
      reason: '@olivervea/pipelines@2.0.0-beta.9 was published by another run',
    });
  });

  test('any other publish error fails the step', async () => {
    const r = await testHandler(
      publishSdk,
      { pkg },
      {
        ctx: fakes({ exitCode: 1, output: 'error: 403 Forbidden\n' }).ctx,
        config: publish({ enabled: true }),
      },
    );
    expect(r).toMatchObject({ status: 'failed', error: { kind: 'handler' } });
  });

  describe('the version is worked out from npm', () => {
    const work = mkdtempSync(join(tmpdir(), 'publish-sdk-'));
    afterAll(() => rmSync(work, { recursive: true, force: true }));
    const run = (cmd: string) => {
      const r = Bun.spawnSync(['sh', '-c', cmd]);
      if (r.exitCode !== 0) throw new Error(`${cmd}: ${r.stderr.toString()}`);
    };
    /** A packed SDK: package/package.json with `version`, and package/index.ts holding `code`. */
    const tgz = (version: string, code: string) => {
      const dir = mkdtempSync(join(work, 'pkg-'));
      mkdirSync(join(dir, 'package'));
      writeFileSync(
        join(dir, 'package', 'package.json'),
        `{\n  "name": "@olivervea/pipelines",\n  "version": "${version}",\n  "type": "module"\n}\n`,
      );
      writeFileSync(join(dir, 'package', 'index.ts'), code);
      const out = join(dir, 'package.tgz');
      run(`tar -czf ${out} -C ${dir} package`);
      return out;
    };
    const versionIn = (tarball: string) => {
      const dir = mkdtempSync(join(work, 'read-'));
      run(`tar -xzf ${tarball} -C ${dir}`);
      return (
        JSON.parse(readFileSync(join(dir, 'package', 'package.json'), 'utf8')) as {
          version: string;
        }
      ).version;
    };

    /** npm holds `published` (version → tarball); our pack is `ours`. */
    function registry(published: Record<string, string>, ours: string) {
      const commands: string[] = [];
      const ctx = {
        files: { fetch: async () => ours },
        http: {
          fetch: async (url: string) => {
            if (url.endsWith('/@olivervea%2fpipelines'))
              return Response.json({
                versions: Object.fromEntries(Object.keys(published).map((v) => [v, {}])),
              });
            const meta = /%2Fpipelines\/(.+)$/.exec(url);
            if (meta)
              return Response.json({
                dist: { tarball: `https://npm.test/${decodeURIComponent(meta[1]!)}.tgz` },
              });
            const file = /^https:\/\/npm\.test\/(.+)\.tgz$/.exec(url);
            if (file) return new Response(Bun.file(published[file[1]!]!));
            return new Response('', { status: 404 });
          },
        } as unknown as Ctx['http'],
        sh: Object.assign(
          async (cmd: string | { script: string }) => {
            const c = String(cmd);
            if (!c.startsWith('bun publish')) return run(c);
            commands.push(c);
            await Bun.write(c.match(/> (\S+) 2>&1/)![1]!, '');
          },
          { text: async () => '' },
        ),
      };
      return { ctx, commands };
    }
    const publishOf = (commands: string[]) =>
      commands.map((c) => c.match(/^bun publish (\S+\.tgz) /)![1]!);

    test('the same content as the newest on npm publishes nothing and outputs that version', async () => {
      const f = registry(
        {
          '2.0.0-beta.9': tgz('2.0.0-beta.9', 'a'),
          '2.0.0-beta.11': tgz('2.0.0-beta.11', 'b'),
        },
        tgz('2.0.0-beta.9', 'b'),
      );
      const r = await testHandler(
        publishSdk,
        { pkg },
        { ctx: f.ctx, config: publish({ enabled: true }) },
      );
      expect(r).toMatchObject({
        status: 'succeeded',
        output: { name: '@olivervea/pipelines', version: '2.0.0-beta.11' },
      });
      expect(f.commands).toEqual([]);
    });

    test('changed content without a bump is published as the next free version', async () => {
      const f = registry(
        {
          '2.0.0-beta.9': tgz('2.0.0-beta.9', 'a'),
          '2.0.0-beta.11': tgz('2.0.0-beta.11', 'b'),
        },
        tgz('2.0.0-beta.9', 'c'),
      );
      const r = await testHandler(
        publishSdk,
        { pkg },
        { ctx: f.ctx, config: publish({ enabled: true }) },
      );
      expect(r).toMatchObject({
        status: 'succeeded',
        output: { name: '@olivervea/pipelines', version: '2.0.0-beta.12' },
      });
      const [published] = publishOf(f.commands);
      expect(versionIn(published!)).toBe('2.0.0-beta.12');
    });

    test('a bump above everything on npm is published as it is', async () => {
      const ours = tgz('2.0.0-beta.9', 'c');
      const f = registry({ '2.0.0-beta.8': tgz('2.0.0-beta.8', 'a') }, ours);
      const r = await testHandler(
        publishSdk,
        { pkg },
        { ctx: f.ctx, config: publish({ enabled: true }) },
      );
      expect(r).toMatchObject({
        status: 'succeeded',
        output: { version: '2.0.0-beta.9' },
      });
      expect(publishOf(f.commands)).toEqual([ours]);
    });
  });
});
