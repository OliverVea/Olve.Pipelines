import type { TriggerNode } from '../builder/pipeline.ts';
import type { TriggerT } from './manifest-schema.ts';
import type { DescribeContext } from './context.ts';

export function describeTriggers(
  ctx: DescribeContext,
  triggers: readonly TriggerNode[],
): TriggerT[] {
  if (triggers.length > 1)
    ctx.problems.push("duplicate trigger 'push' (onPush may be used once)");
  return triggers.slice(0, 1).map(() => ({ kind: 'push', name: 'push' }));
}
