// Sleeps for the rollback race tests. Only target=prod runs of the fixture reach the steps that use it
// (deploy-prod, smoke); the deployer's beta-test runs target=beta and never waits on them.
import type { Ctx } from "@olivervea/pipelines";

/** Waits `ms`, or until the step is cancelled (ctx.signal); true when the time ran out. */
export function sleep(ms: number, ctx: Ctx): Promise<boolean> {
  return new Promise((resolve) => {
    if (ctx.signal.aborted) return resolve(false);
    const timer = setTimeout(() => resolve(true), ms);
    ctx.signal.addEventListener("abort", () => { clearTimeout(timer); resolve(false); }, { once: true });
  });
}

/**
 * Sleeps `seconds`; when cancelled meanwhile (SIGTERM: a cancel, a rollback stopping it, the deadline), it takes
 * `stopSeconds` to exit, like a server draining its connections, so the pod is still shutting down for a while.
 */
export async function slowly(ctx: Ctx, seconds: number, stopSeconds: number): Promise<void> {
  ctx.log("working", { seconds });
  if (await sleep(seconds * 1000, ctx)) return;
  ctx.log("cancelled: shutting down", { seconds: stopSeconds });
  await new Promise((r) => setTimeout(r, stopSeconds * 1000));
  throw new Error(`cancelled; shut down after ${stopSeconds} s`);
}
