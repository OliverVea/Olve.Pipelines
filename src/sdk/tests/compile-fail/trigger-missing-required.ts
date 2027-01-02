import { base } from "../fixtures";

base()
  // @ts-expect-error -- expect: Property 'sha' is missing
  .onPush(e => ({ repo: e.ref }));
