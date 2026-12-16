import { implement, model, step, z } from "@olivervea/pipelines";

const Release = model("RbfRelease", z.object({ version: z.string() }));
const publish = step({ name: "publish", description: "", image: "alpine", output: Release });

implement(publish, () => ({ version: "1" }), {
  rollback: (_input, rollback) => {
    // @ts-expect-error -- expect: Property 'tag' does not exist
    void rollback.target.output?.tag;
  },
});
implement(publish, () => ({ version: "1" }), {
  // @ts-expect-error -- expect: is not assignable to type
  rollback: () => ({ version: 1 }),
});
