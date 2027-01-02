import { implement, step } from "@olivervea/pipelines";
import * as M from "../models";
import { slowly } from "./slow";

export const deployProd = implement(step({
  name: "deploy-prod",
  // Slow on purpose, for the rollback race tests (target=prod runs only): 60 s of work, and 20 s to shut down
  // when cancelled, within the 120 s timeout.
  description: "Pretends to deploy to prod (slowly: 60 s, and 20 s to stop when cancelled).",
  image: "alpine:3.22",
  input: { request: M.TestInput },
  timeoutSeconds: 120,
}), async ({ request }, ctx) => {
  await slowly(ctx, 60, 20);
  await ctx.sh(`echo "deploy-prod: pretending for $SHA (target=$TARGET)"`, { env: { SHA: request.sha, TARGET: request.target } });
});
