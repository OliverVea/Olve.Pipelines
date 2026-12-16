import { implement, model, step, z, type RollbackContext } from "@olivervea/pipelines";

const Pkg = model("RbcPkg", z.object({ name: z.string(), version: z.string() }));
const Release = model("RbcRelease", z.object({ version: z.string() }));
const publish = step({ name: "publish", description: "", image: "alpine", input: { pkg: Pkg }, output: Release });

// The action gets the target's recorded input, both builds' outputs typed as the step's output, and the handler's ctx.
export const published = implement(publish, ({ pkg }) => ({ version: pkg.version }), {
  rollback: async ({ pkg }, rollback, ctx) => {
    const target: string | undefined = rollback.target.output?.version;
    const current: string | undefined = rollback.current?.output?.version;
    const run: number = rollback.target.run;
    ctx.log("moving back", { from: current, to: target, name: pkg.name, run });
    if (!target) return ctx.skip("the target published nothing");
    return { version: target };
  },
});

// Returning nothing records the target's output; a step without an output may define one too.
implement(publish, ({ pkg }) => ({ version: pkg.version }), { rollback: () => {} });
implement(step({ name: "plain", description: "", image: "alpine" }), () => {}, { rollback: () => {} });

export type Ctx = RollbackContext<typeof publish>;
