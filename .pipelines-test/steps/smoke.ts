import { implement, step } from "@olivervea/pipelines";
import * as M from "../models";
import { slowly } from "./slow";

export const smoke = implement(step({
  name: "smoke",
  // TIMES OUT ON PURPOSE, for the rollback race tests: a long step that holds a rollback until it ends. A red smoke
  // in a target=prod run of the fixture is expected, not a break. The Job's deadline is timeoutSeconds plus the
  // instance's 120 s start-up grace (165 s), so it sleeps 240 s.
  description: "Pretends to smoke-test prod; times out on purpose (rollback race tests).",
  image: "alpine:3.22",
  input: { request: M.TestInput },
  timeoutSeconds: 45,
}), async ({ request }, ctx) => {
  await slowly(ctx, 240, 5);
  await ctx.sh(`echo "smoke: pretending for $SHA (target=$TARGET)"`, { env: { SHA: request.sha, TARGET: request.target } });
});
