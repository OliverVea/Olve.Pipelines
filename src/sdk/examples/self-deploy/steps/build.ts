import { readdirSync } from 'node:fs';
import { join } from 'node:path';
import { implement, Source, step } from '@olivervea/pipelines';
import * as M from '../models';
import { versionFor } from '../release';

export const build = implement(
  step({
    name: 'build',
    description: 'Builds the image and the chart.',
    image:
      'ghcr.io/osscontainertools/kaniko:v1.29.3-debug@sha256:b9229ece04c20943b9e18b01d7d9872ad65dcc633681a5109022f65b545c02a9',
    input: { source: Source },
    output: M.BuildArtifact,
    timeoutSeconds: 1800,
  }),
  async ({ source }, ctx) => {
    const tree = await ctx.files.fetch(source.tree);
    const files = readdirSync(tree, { recursive: true }).length;
    const version = versionFor(ctx.run.version, source.sha);
    const image = await ctx.output.write(
      'image.tar',
      `fake image ${version} (${files} entries)\n`,
    );
    const chartDir = join(ctx.tmpDir, 'chart');
    await ctx.sh(
      `mkdir -p "${chartDir}/templates" && echo "version: ${version}" > "${chartDir}/Chart.yaml"`,
    );
    const chart = await ctx.output.dir(chartDir, { name: 'chart' });
    return { version, commit: { repo: source.repo, sha: source.sha }, image, chart };
  },
);
