import { cells, fromInput, implement, model, pipeline, PushedImage, secret, step, z } from "@olivervea/pipelines";
import type { Equal, Expect } from "../type-assert";

const Req = model("ImgReq", z.object({ sha: z.string() }));
const Mine = model("MineImage", z.object({ repository: z.string(), tag: z.string(), digest: z.string() }));

const test = implement(
  step({ name: "test", description: "", image: fromInput("build"), input: { build: PushedImage, req: Req } }),
  async ({ build }) => {
    type _ = Expect<Equal<typeof build.digest, string>>;
  },
);
step({ name: "own-model", description: "", image: fromInput("img"), input: { img: Mine } });
step({
  name: "matrix",
  description: "",
  image: fromInput("build"),
  input: { build: PushedImage },
  matrix: { axes: { os: ["linux", "mac"] } },
});
step({ name: "fixed", description: "", image: "alpine", input: { built: cells(PushedImage) } });

const push = implement(
  step({ name: "push", description: "", image: "kaniko", input: { req: Req }, output: PushedImage }),
  async () => ({ repository: "r", tag: "t", digest: "d" }),
);

const TOKEN = secret("REGISTRY_TOKEN", "pull token");
const USER = secret("REGISTRY_USER", "pull user");
pipeline({
  name: "t",
  input: Req,
  imagePull: {
    "registry.ovea.pro": { username: "olve", password: TOKEN },
    "ghcr.io": { username: USER, password: TOKEN },
  },
})
  .stage(push)
  .stage(test);
