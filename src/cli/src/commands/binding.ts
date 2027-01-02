import {
  bindingsCreate,
  bindingsGet,
  bindingsReconcile,
  bindingsSetBranch,
  bindingsSetPolling,
  bindingsStatus,
  bindingsUpdate,
  type PipelineBinding,
  type HeadCommit,
  type PipelineBindingStatus,
} from '@olve/api';
import { resolvePipeline } from '../address';
import { call } from '../api';
import { CliError } from '../errors';
import type { Output } from '../output';
import type { Command } from '../registry';
import { describeActivation, describePending } from './pipeline';

const utc = (iso: string) =>
  new Date(iso)
    .toISOString()
    .replace('T', ' ')
    .replace(/\.\d{3}Z$/, 'Z');

const newest = (head: HeadCommit | null | undefined) =>
  head ? `${head.sha} ${head.message.split('\n', 1)[0]}` : null;

const reconcileText = (result: string, at: string | null | undefined) =>
  at ? `${result} (last sync ${utc(at)})` : result;

export function printBinding(out: Output, b: PipelineBinding): void {
  out.line(`Binding:     ${b.id}`);
  out.line(`Pipeline:    ${b.pipelineId}`);
  out.line(`Repo:        ${b.repo}@${b.branch} (${b.path})`);
  out.line(`Credentials: ${b.credentialsSecret ?? '(none)'}`);
  if (!b.polls) out.line('Polling:     off (syncs only on reconcile or its webhook)');
}

function printBindingState(out: Output, s: PipelineBindingStatus): void {
  out.line(`Last push:   ${s.lastPushSha ?? '(none)'}`);
  if (s.head) out.line(`Newest:      ${newest(s.head)}`);
  out.line(`Reconciled:  ${s.lastReconciledSha ?? '(none)'}`);
  out.line(`Reconcile:   ${reconcileText(s.result, s.lastSyncTime)}`);
  out.line(
    `  commit:    ${s.reconcileSha ?? '(none)'}${s.reconcileInProgress ? ' (in progress)' : ''}`,
  );
  out.line(
    `  version:   ${s.reconciledVersion != null ? `v${s.reconciledVersion}` : '(none)'}`,
  );
  for (const problem of s.problems) out.line(`  problem: ${problem}`);
  for (const warning of s.warnings) out.line(`  warning: ${warning}`);
}

export function printStatus(out: Output, s: PipelineBindingStatus): void {
  out.line(`Branch:      ${s.branch}`);
  out.line(`Reconcile:   ${reconcileText(s.result, s.lastSyncTime)}`);
  out.line(
    `  commit:    ${s.reconcileSha ?? '(none)'}${s.reconcileInProgress ? ' (in progress)' : ''}`,
  );
  out.line(
    `  version:   ${s.reconciledVersion != null ? `v${s.reconciledVersion}` : '(none)'}`,
  );
  out.line(`Active:      ${describeActivation(s.activation) ?? '(no version)'}`);
  if (s.pending) out.line(`Pending:     ${describePending(s.pending)}`);
  out.line(`Last push:   ${s.lastPushSha ?? '(none)'}`);
  if (s.head) out.line(`Newest:      ${newest(s.head)}`);
  out.line(`Reconciled:  ${s.lastReconciledSha ?? '(none)'}`);
  if (s.problems.length) {
    out.line('Problems:');
    for (const problem of s.problems) out.line(`  - ${problem}`);
  }
  if (s.warnings.length) {
    out.line('Warnings:');
    for (const warning of s.warnings) out.line(`  - ${warning}`);
  }
}

export const bindingCommands: Command[] = [
  {
    noun: 'binding',
    verb: 'create',
    operands: 1,
    summary: 'Create a pipeline bound to a GitHub repo (GitOps)',
    args: '<owner/repo>',
    options: {
      branch: { value: 'name', help: 'Branch to track', default: 'main' },
      path: {
        value: 'dir',
        help: 'Pipeline directory in the repo',
        default: '.pipelines',
      },
      'credentials-secret': {
        value: 'key',
        help: "The pipeline's secret holding a GitHub token (none for a public repo)",
      },
    },
    examples: [
      'pl binding create OliverVea/Olve.Pipelines --credentials-secret GITHUB_TOKEN',
    ],
    async run(ctx) {
      const binding = await call(
        bindingsCreate({
          client: ctx.api,
          body: {
            repo: ctx.args.operand(0)!,
            branch: ctx.args.option('branch') ?? null,
            path: ctx.args.option('path') ?? null,
            credentialsSecret: ctx.args.option('credentials-secret') ?? null,
          },
        }),
      );
      ctx.out.emit(binding, () => printBinding(ctx.out, binding));
    },
  },
  {
    noun: 'binding',
    verb: 'get',
    operands: 1,
    summary: "Show a pipeline's GitOps binding",
    args: '<pipeline>',
    async run(ctx) {
      const { id } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      const [binding, status] = await Promise.all([
        call(bindingsGet({ client: ctx.api, path: { pipelineId: id } })),
        call(bindingsStatus({ client: ctx.api, path: { pipelineId: id } })),
      ]);
      ctx.out.emit({ binding, status }, () => {
        printBinding(ctx.out, binding);
        printBindingState(ctx.out, status);
      });
    },
  },
  {
    noun: 'binding',
    verb: 'status',
    operands: 1,
    summary: "Show the binding's reconcile status and the resulting version",
    args: '<pipeline>',
    async run(ctx) {
      const { id } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      const status = await call(
        bindingsStatus({ client: ctx.api, path: { pipelineId: id } }),
      );
      ctx.out.emit(status, () => printStatus(ctx.out, status));
    },
  },
  {
    noun: 'binding',
    verb: 'set-credentials',
    operands: 1,
    summary: "Set or clear the secret holding the binding's GitHub token",
    args: '<pipeline> [<secret>]',
    async run(ctx) {
      const { id } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      const binding = await call(
        bindingsUpdate({
          client: ctx.api,
          path: { pipelineId: id },
          body: { credentialsSecret: ctx.args.operand(1) ?? null },
        }),
      );
      ctx.out.emit(binding, () => printBinding(ctx.out, binding));
    },
  },
  {
    noun: 'binding',
    verb: 'set-branch',
    operands: 2,
    summary: 'Move the binding to another branch of the same repo',
    args: '<pipeline> <branch>',
    async run(ctx) {
      const { id } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      const binding = await call(
        bindingsSetBranch({
          client: ctx.api,
          path: { pipelineId: id },
          body: { branch: ctx.args.operand(1)! },
        }),
      );
      ctx.out.emit(binding, () => printBinding(ctx.out, binding));
    },
  },
  {
    noun: 'binding',
    verb: 'set-polling',
    operands: 2,
    summary: "Turn the binding's polling of GitHub on or off",
    args: '<pipeline> on|off',
    async run(ctx) {
      const text = ctx.args.operand(1)!;
      if (text !== 'on' && text !== 'off')
        throw new CliError(`Polling must be on or off, got '${text}'.`);
      const { id } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      const binding = await call(
        bindingsSetPolling({
          client: ctx.api,
          path: { pipelineId: id },
          body: { polls: text === 'on' },
        }),
      );
      ctx.out.emit(binding, () => printBinding(ctx.out, binding));
    },
  },
  {
    noun: 'binding',
    verb: 'reconcile',
    operands: 1,
    summary: 'Reconcile the bound config now (also retries a failed commit)',
    args: '<pipeline>',
    options: {
      rebuild: { help: 'Reconcile the current commit again although it is applied' },
    },
    async run(ctx) {
      const { id, label } = await resolvePipeline(ctx.api, ctx.args.operand(0)!);
      await call(
        bindingsReconcile({
          client: ctx.api,
          path: { pipelineId: id },
          query: { rebuild: ctx.args.flag('rebuild') || undefined },
        }),
      );
      if (!ctx.json)
        ctx.out.line(
          `Reconcile of ${label} queued; follow it with \`pl binding status ${label}\`.`,
        );
    },
  },
];
