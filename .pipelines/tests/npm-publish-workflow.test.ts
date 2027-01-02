// .github/workflows/npm-publish.yml matches what the steps send and read, and keeps its security shape.
import { afterEach, beforeEach, describe, expect, test } from 'bun:test';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import type { Ctx } from '@olivervea/pipelines';
import { NPM_OUTCOMES, NPM_WORKFLOW, runNpmWorkflow } from '../npm-workflow';
import { fakeClock, githubFake, http } from './fakes';

interface Step {
  name?: string;
  run?: string;
  uses?: string;
}
interface Job {
  needs?: string;
  environment?: string;
  permissions?: Record<string, string>;
  steps: Step[];
}
const workflow = Bun.YAML.parse(
  readFileSync(join(import.meta.dir, '../../.github/workflows', NPM_WORKFLOW), 'utf8'),
) as {
  on: { workflow_dispatch: { inputs: Record<string, { required?: boolean }> } };
  env: Record<string, string>;
  permissions: Record<string, string>;
  concurrency: { group: string; 'cancel-in-progress': boolean };
  jobs: Record<string, Job>;
};
const inputs = workflow.on.workflow_dispatch.inputs;
const steps = Object.values(workflow.jobs).flatMap((j) => j.steps);

let restore: () => void;
beforeEach(() => (restore = fakeClock()));
afterEach(() => restore());

/** The inputs runNpmWorkflow dispatches for `sent`. */
async function dispatched(sent: Parameters<typeof runNpmWorkflow>[2]) {
  const gh = githubFake({ outcome: 'published' });
  const ctx = {
    http: http(gh.handle),
    log: () => {},
    link: () => {},
    signal: new AbortController().signal,
    run: { number: 1, attempt: 1 } as Ctx['run'],
  };
  const target = {
    apiUrl: 'https://api.github.test',
    repo: 'o/r',
    token: 't',
    deadline: 1e12,
  };
  await runNpmWorkflow(ctx, target, sent);
  return (gh.dispatches()[0]!.body as { inputs: Record<string, string> }).inputs;
}

describe('npm-publish.yml', () => {
  test('declares exactly the inputs the steps send, and passes each to the script as INPUT_*', async () => {
    const publish = await dispatched({
      action: 'publish',
      sha: 'a'.repeat(40),
      version: '2.0.0-beta.9',
      tag: 'next',
      files: 'f'.repeat(64),
    });
    const tag = await dispatched({
      action: 'dist-tag',
      version: '2.0.0-beta.9',
      tag: 'beta',
    });
    expect(Object.keys(inputs).sort()).toEqual(Object.keys(publish).sort());
    for (const sent of [publish, tag])
      for (const [name, spec] of Object.entries(inputs))
        if (spec.required) expect(sent).toHaveProperty(name);
    for (const name of Object.keys(inputs))
      expect(workflow.env[`INPUT_${name.toUpperCase()}`]).toBe(`\${{ inputs.${name} }}`);
  });

  test('names one Outcome step per outcome the steps understand, and nothing else', () => {
    const outcomes = new Set(
      steps.filter((s) => s.name?.startsWith('Outcome: ')).map((s) => s.name!.slice(9)),
    );
    expect([...outcomes].sort()).toEqual([...NPM_OUTCOMES].sort());
  });

  test('no run line interpolates an expression: inputs reach scripts through env only', () => {
    for (const s of steps) expect(s.run ?? '').not.toContain('${{');
  });

  test('only the publish job, after verify, gets the OIDC token and the npm-publish environment', () => {
    expect(workflow.permissions).toEqual({ contents: 'read' });
    const { verify, publish } = workflow.jobs;
    expect(Object.keys(workflow.jobs).sort()).toEqual(['publish', 'verify']);
    expect(verify).not.toHaveProperty('environment');
    expect(verify).not.toHaveProperty('permissions');
    expect(publish).toMatchObject({
      needs: 'verify',
      environment: 'npm-publish',
      permissions: { contents: 'read', 'id-token': 'write' },
    });
  });

  test('runs one at a time, never cancelling a running run', () => {
    expect(workflow.concurrency).toEqual({
      group: 'npm-publish',
      'cancel-in-progress': false,
    });
  });

  test('pins every action by commit', () => {
    for (const s of steps.filter((s) => s.uses))
      expect(s.uses).toMatch(/^[\w.-]+\/[\w.-]+@[0-9a-f]{40}$/);
  });
});
