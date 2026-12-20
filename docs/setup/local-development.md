# Local Development (`pl dev`)

[← Index](index.md) · [Subject Index](subjects.md)

`pl dev` runs a v2 pipeline from your checkout: no service, no login (except `pl dev validate`), no
push. It shells out to the SDK's `olve-dev` / `olve-build` through Bun.

- **Bun** is found via `$OLVE_BUN`, then `PATH`, then `~/.bun/bin/bun`.
- **The SDK** is the `@olivervea/pipelines` your pipeline resolves: run `bun install` in the pipeline
  directory first. In another repo that is `"@olivervea/pipelines": "<version>"` from npm (see
  [Getting Started](getting-started.md#the-sdk)); in this repo it is `file:../src/sdk`. Override with
  `$OLVE_SDK`. Without `pl`, the same tools run as `bunx olve-dev describe .` and
  `bunx olve-build . --out .olve/out` from the pipeline directory.
- **The pipeline directory** defaults to `.pipelines`; `--dir <path>` picks another (e.g.
  `--dir .pipelines-test`).
- Everything is written to `<dir>/.olve/` — keep it git-ignored.

## 1. Describe and validate

```sh
pl dev describe [--json]       # manifest summary + describe-time checks; exit 78 on problems
pl dev validate [--json]       # describe, then the service's reconcile checks; exit 78 if invalid
```

`pl dev describe` evaluates the entry point and what it imports (never running handlers) exactly
like the build Job and prints the input model, secrets, triggers, stages, `when` blocks, failure handlers
and the CI checks.
`--json` prints the canonical manifest. For this repo's fixture:

```text
$ pl dev describe --dir .pipelines-test
v2 test fixture — End-to-end fixture: file refs between steps, a parallel stage, nested and multi-field when blocks, and a config select.

input:    TestInput { mode="normal" (normal|skip-last|fail), sha*, smoke=true, target="beta" (none|beta|prod) }
secrets:  none
triggers: none (manual only)

stages:
  1.  hello                alpine:3.22 -> Greeting
  2.  count                debian:trixie-slim -> LineCount
      echo                 busybox:1.37
  3.  send-signals         alpine:3.22 -> SignalsSent
  4.  called-back          alpine:3.22  [waits for: signal (Signal)]  [preflight]
      polled               alpine:3.22  [waits for: signal (Signal)]
  when mode in ["normal"]:
    5.  last                 alpine:3.22 -> Summary
    when target in ["beta", "prod"]:
      6.  deploy-beta          alpine:3.22
      when target in ["prod"]:
        7.  deploy-prod          alpine:3.22
        when mode in ["normal"] and smoke in [true]:
          8.  smoke                alpine:3.22
  select on config notify.channel:
    log:
      9.  notify-log           alpine:3.22
    none:
    webhook:
      9.  notify-webhook       alpine:3.22

failure handlers:
  log-failure            on any step
```

`pl dev validate` posts the manifest to the instance you are logged in to
(`POST /api/manifests/validate`), which runs the same checks reconcile runs — nothing is persisted.
Errors exit 78; warnings alone exit 0. Run it before pushing a pipeline change.

`tsc` (`bun run typecheck` with the template `package.json`) catches wiring errors before either.

## 2. Run one step from source

```sh
pl dev run <step> --field sha=<40 hex>       # pipeline-input fields, typed by the input model
pl dev run build                             # next step: inputs come from the local pool
pl dev run checkout --input-file in.json     # use input.json verbatim
pl dev run deploy-beta                       # declared secrets come from your environment (or --secret NAME=value)
pl dev run beta-test --config-from <pipeline>  # the config that pipeline's runs get
pl dev run spec --from <pipeline>#<run>       # on a real run's input, outputs and config
pl dev run build-cli --cell os=linux          # a matrix step: the cells with os=linux (default: every cell)
```

The step runs through the same harness path as in the cluster: validate input → handler → validate
output → `<dir>/.olve/work/`. It prints the result envelope; the exit code is the harness's (0 ok or
skipped, 1 handler threw, 65 input invalid, 66 output invalid, 78 pipeline invalid). `--json` prints
the raw envelope.

- **External inputs.** Nothing waits locally: pass a step's external values in `--input-file`. A step
  with a preflight runs it first (`running the preflight of '<step>'`); a failed preflight is the
  step's outcome and the handler doesn't run.
- **Config.** A step that declares config entries reads them from `$config` in its `input.json`.
  `--config-from <pipeline>` uses that pipeline's effective config (what `pl config check <pipeline>
  --json` prints as `effective`: the saved document with defaults applied); `--config <file.json>`
  takes one from a file. The config also picks each `select` case: a step several cases share (same
  name) needs one, and the step learns its case through `OLVE_CASES` as in the cluster. Without a
  config, a step that reads config fails its input validation.
- **Local pool.** `<dir>/.olve/pool.json` holds the pipeline input and each step's latest local
  outcome. A step's `input.json` is built from its manifest mappings, the way the service builds it:
  `input.*` refs read the pipeline input (your `--field k=v` values over the pool's previous input,
  then the model's defaults); step refs read earlier steps' outputs. Output files are copied into
  `<dir>/.olve/files/` and passed as `OLVE_FILES_DIR`, so running steps in order chains them, file
  references included.
- **From a real run.** `--from <pipeline>#<run>` replaces the pool with that run's input, the output
  of each step's latest successful attempt (a step skipped, excluded or failed there is recorded as
  such) and the run's config, which a step gets unless you pass `--config` or `--config-from`. Files a
  step's input references are downloaded into `<dir>/.olve/files/` the first time a step needs them
  and checked against their sha256. Later `pl dev run`s keep using that pool, so you can rerun one step
  of a real run on its real data, change it, and run it again. `--field` values go over the run's
  input. Needs a session on the run's instance (`pl login`).
- **Matrix steps.** A matrix step runs every cell in turn, each with `OLVE_CELL` set as in the
  cluster, or only the cells `--cell axis=value,…` matches (`--cell os=linux,arch=x64`). Each cell's
  outcome is kept in the pool under its name (`build-cli[os=linux,arch=x64]`), and a later step's
  `cells(…)` input gets the succeeded cells in cell order.
- **Missing inputs.** If a required input's step never ran, `pl dev run` fails with a hint to run it
  first. If that step was skipped, an optional input is left out.
- **Secrets.** Only the step's declared secrets reach it, from `--secret NAME=value` or your
  environment; every other declared secret is removed from the child's environment. A declared
  secret that isn't set is a warning — the handler fails only if it reads it. Secrets are never
  pulled from the cluster.

## 3. Run one step in its real image

```sh
pl dev run build --docker
```

Compiles the real binary with `olve-build` into `<dir>/.olve/build`, extracts the glibc loader libs
from the `harness-base` image (once, into `<dir>/.olve/lib/<tag>/`), stages `/olve` (`step`, `lib/`,
`input.json`, `work/`, `tmp/`) into a container of the step's declared image, and runs
`/olve/lib/ld-linux-x86-64.so.2 --library-path /olve/lib /olve/step run <step>` with
`OLVE_DIR=/olve` and `TMPDIR=/olve/tmp`, the pool's files mounted read-only. `/olve/work` is copied
back to `<dir>/.olve/work`. This catches what source runs can't: a missing shell or tool in the
image, no `/tmp` (kaniko), libc surprises. Needs Docker.

A step with `image: fromInput(key)` runs in the image its input names, `repository:tag@digest`, by
the service's rule; `pl dev describe` shows it as `from input <key>`. Docker pulls it with your own
registry login (`imagePull` applies only on the instance). `--image <ref>` runs it in another image,
e.g. one built locally that no registry has:

```sh
pl dev run test --docker --image app-build:dev
```

## 4. Run the whole pipeline locally

```sh
pl dev pipeline --field sha=<sha> --field deployTo=beta [--until <step>] [--only a,b] [--docker] [--yes]
```

- Runs the stages in order; the steps of a stage, and a matrix step's cells, run one after another
  locally. A failed cell lets the step's other cells run, then stops the run.
- Evaluates `when` blocks against the input and propagates skips. A failed step stops the run (exit =
  the harness exit code).
- Asks for confirmation before each step that declares secrets (those do real things); without a
  terminal it refuses unless `--yes`.
- A full run starts a fresh pool; `--only` reuses the pool for every step it doesn't run.
- `--from <pipeline>#<run>` starts from that run's pool instead (see above); with `--only` it runs some
  steps locally on that run's data.
- `--until <step>` stops after the stage containing `<step>`.
- Failure handlers are not run.
- With `--config` / `--config-from`, each `select` runs only the case that config picks; without
  one, every case's steps run.

This repo's fixture reaches its own beta's signal-test service from `send-signals` on, so elsewhere it
stops before that step:

```text
$ pl dev pipeline --dir .pipelines-test --field sha=abcdef1 --field mode=skip-last --until echo
…
result:
  hello  succeeded
  count  succeeded
  echo   succeeded
```

## Unit-testing handlers

```ts
import { testHandler } from "@olivervea/pipelines/testing";
import { deployBeta } from "../steps";

const r = await testHandler(deployBeta, { artifact }, { secrets: { SSH_PRIVATE_KEY: "k" }, ctx: { http: fakeHttp } });
expect(r).toMatchObject({ status: "succeeded" });
```

`testHandler` uses the same validation path as a real run; replace any part of `ctx`. See
[src/sdk/README.md "Testing handlers"](https://github.com/OliverVea/Olve.Pipelines/blob/main/src/sdk/README.md#testing-handlers).

There is no "run on the cluster from a laptop": pushing to the bound branch does that.
