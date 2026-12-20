import { BuiltImage, cells, external, fromInput, model, optional, pipeline, PushedImage, secret, step, z } from "@olivervea/pipelines";

const Plain = model("PlainImg", z.object({ repository: z.string() }));

// @ts-expect-error -- expect: fromInput needs a required PushedImage input
step({ name: "a", description: "", image: fromInput("img"), input: { img: optional(PushedImage) } });

// @ts-expect-error -- expect: fromInput needs a required PushedImage input
step({ name: "b", description: "", image: fromInput("img"), input: { img: cells(PushedImage) } });

// @ts-expect-error -- expect: fromInput needs a required PushedImage input
step({ name: "c", description: "", image: fromInput("img"), input: { img: external(PushedImage, { title: "Image?" }) } });

// @ts-expect-error -- expect: fromInput needs a required PushedImage input
step({ name: "d", description: "", image: fromInput("img"), input: { img: BuiltImage } });

// @ts-expect-error -- expect: fromInput needs a required PushedImage input
step({ name: "e", description: "", image: fromInput("img"), input: { img: Plain } });

// @ts-expect-error -- expect: fromInput needs a required PushedImage input
step({ name: "f", description: "", image: fromInput("img"), input: { img: z.object({ repository: z.string(), tag: z.string(), digest: z.string() }) } });

// @ts-expect-error -- expect: '"nope"'
step({ name: "g", description: "", image: fromInput("nope"), input: { img: PushedImage } });

// @ts-expect-error -- expect: ImageFrom<"img">
step({ name: "h", description: "", image: fromInput("img") });

const Req = model("ImgReq2", z.object({ sha: z.string() }));
// @ts-expect-error -- expect: Type 'string' is not assignable to type 'Secret<string>'
pipeline({ name: "t", input: Req, imagePull: { "ghcr.io": { username: "u", password: "plain" } } });
