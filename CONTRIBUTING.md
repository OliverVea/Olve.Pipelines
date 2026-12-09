# Contributing

How the codebase is laid out and built. Using Olve.Pipelines: [docs/setup](docs/setup/index.md).
Design: [docs/design/pipelines-v2.md](docs/design/pipelines-v2.md) (the design, with the areas that
have their own docs beside it) and [docs/design/roadmap.md](docs/design/roadmap.md) (open gaps and
what comes next). Agents: [CLAUDE.md](CLAUDE.md), [AGENTS.md](AGENTS.md).

## Pull requests

- Open an issue first for anything bigger than a fix, so the shape is agreed before the code.
- A pull request's checks run on this project's own instance of Olve.Pipelines (`olve/ci`), and only
  for authors on its `Ci:Authors` list. A pull request from anyone else gets no checks until a
  maintainer has read it and runs them; until then, run `tools/check.sh` yourself (below).
- Pull requests land through the merge queue (`olve/merge-queue`), rebased onto `main`; history
  stays linear.
- A change to the API contract (`src/spec/`) is agreed on its own before the code behind it.
- Docs describe the system as it is: change them with the code, and never add a history note.
- Report security issues privately ([SECURITY.md](SECURITY.md)), not in a pull request.

## Project structure

```
src/
├── backend/                        The .NET projects (the solution, build props and global.json stay at the root)
│   ├── Olve.Pipelines/             API + scheduler (minimal API, Native AOT)
│   │   ├── Configuration/          Auth, telemetry, JSON, host, storage, DI wiring, the generated API's handlers
│   │   ├── Distribution/           /download/{asset} (latest publish-cli files), /install.sh|.ps1
│   │   ├── GitHub/                 GitHub client, push webhook payload + signature
│   │   ├── Health/                 /api/health, /api/ready
│   │   ├── Jobs/                   JobRunner, K8s executor, obsoletion, job (attempt) endpoints
│   │   ├── Kubernetes/             K8s client, pipeline Secrets, in-cluster credentials
│   │   │   └── Harness/            step / build / map-trigger / failure-handler Job specs, result collection
│   │   ├── Pipelines/              Pipeline entity, summaries, health, storage layout
│   │   │   ├── Failures/           onFailure dispatch, FailureContext
│   │   │   ├── Manifests/          manifest parser, validator (reconcile checks), entity versioning, JSON Schema
│   │   │   ├── Retention/          run/binary/leftover sweeps
│   │   │   ├── Runs/               Run, Attempt, run/attempt services, run endpoints, views
│   │   │   ├── Scheduling/         StageScheduler, run start (de-dup), continue/rerun, cancel, blocked steps, switch
│   │   │   ├── Sync/               bindings, deploy poll, reconcile, binding webhooks, config source
│   │   │   ├── Triggers/           push / poll / manual triggers, map-trigger, input validation
│   │   │   └── Versions/           PipelineVersion, activation (Active / Draining), version endpoints
│   │   └── Shared/                 AttachmentStore, startup runner, persistence, S3 presigning
│   ├── Olve.Pipelines.UnitTests/   Unit tests (TUnit + Rocks)
│   └── Olve.Pipelines.RealSystemTests/  Tests against a real server, Kubernetes and Garage (TUnit)
├── spec/                           The API contract (TypeSpec, one .tsp per area); bun run build → artifacts/ (gitignored): openapi.json, the server's generated C#, the TypeScript client, the API reference (docs/design/spec-first.md)
├── sdk/                            @olivervea/pipelines: authoring API, harness, olve-build, olve-dev (Bun)
├── harness/                        harness-base init image + end-to-end validation
├── client/                         @olve/client: the setup over the generated client both clients share (bearer, ApiError, typed SSE streams)
├── cli/                            `pl` operator CLI (Bun + TypeScript on the generated client, compiled per platform)
├── frontend/                       Dashboard UI (Lit + Vite + TypeScript)
└── deploy/
    ├── helm/                       Helm chart (values.yaml, values-beta.yaml, values-v2-beta.yaml, values-v2-prod.yaml, values-minimal.yaml)
    └── compose/                    The throwaway local instance's config and deployer (docker-compose.yml at the root)
.pipelines/                         This repo's own pipeline
.pipelines-test/                    Beta's fixture pipeline: maintainer-only, runs on this instance's beta, whose hosts it names
docs/setup/                         Setup guide, served at /docs
docs/design/                        v2 spec, plan, spike findings (spike code: git history, `d269107:spikes/`)
tools/real-system/                  The throwaway host the real-system tests run against
tools/recordings/                   Real exchanges with GitHub, Dex and k3s (see Recorded fixtures)
tools/version.cs                    CalVer versioning script
tools/template-parity.ts            What the olve-api template has that this repo lacks (Template parity)
.template.json                      Which olve-api template features apply here (Template parity)
```

## Build & test

```bash
dotnet build                                                   # Build (compiles src/spec/ first; needs bun)
dotnet test                                                    # Tests
dotnet run --project src/backend/Olve.Pipelines                        # Run locally

cd src/spec && bun install && bun run build                    # The contract alone: artifacts/spec/openapi.json, artifacts/generated/backend/*.g.cs and the TypeScript client artifacts/clients/ts
cd src/sdk && bun install && bun run check                         # SDK: prettier, type-check, compile-fail cases, runtime tests
cd src/frontend && npm install && npm run build                    # Frontend (tsc + vite)
cd src/cli && bun install && bun test                              # pl (src/cli/README.md)
cd src/olve && bun install && bun test                             # olve, the shared sign-in (src/olve/README.md)
```

The server build compiles the contract when it changed (Olve.TypeSpec's `TypeSpecContract` target:
`tsp compile` in `src/spec/`) and compiles the generated `artifacts/generated/backend/*.g.cs`;
`-p:SkipSpecGen=true` compiles already-generated files without bun (the deploy's `spec` step emits
them for `compile-server` and `test`).

### Real-system tests

`src/backend/Olve.Pipelines.RealSystemTests` runs against a real server, Kubernetes and Garage. It isn't
part of `dotnet build` or `dotnet test` at the root. The tests don't start a host, so start one first:

```bash
tools/real-system/host.sh up                                   # a throwaway host on http://localhost:5000
dotnet run --project src/backend/Olve.Pipelines.RealSystemTests  # add -- --output Detailed for the host-size lines
tools/real-system/host.sh down                                 # remove it and its data
```

A host needs x86-64 Linux, Docker Compose that may run privileged containers (k3s), the .NET SDK and Bun:
images come from public registries, and every cluster action goes through the host's own k3s container.
Slot `n` uses ports `5000+10n`, `15643+10n`, `15680+10n` and `15900+10n` on 127.0.0.1 and the Docker subnet
`172.29.(81+n).0/24`; pick slots whose ports and subnet are free.

The header of `tools/real-system/host.sh` covers a pool of hosts (`TEST_TARGETS`, `TEST_TARGETS_FILE`), the
reset and the sweeper. The tests refuse a target whose cluster doesn't carry the host's marker Secret.

A test takes a host with `await using var server = await TestServer.LeaseAsync();`. It creates its own
pipelines (`server.NewPipelineAsync()`) and names anything else with `TestServer.NewName()`, asserts only
on what it owns, and never cleans up: retention with short thresholds and the sweeper do that. A disruptive
test is marked `[ExclusiveServer]`. Each contract in `Contracts/` runs the same assertions on the real
system here and on the fake in the unit tests (`Olve.Pipelines.UnitTests/RealSystem/FakeContractTests.cs`).

Every deploy with an ssh beta target runs this tier and the browser tests in the `real-system-test` step,
through `tools/real-system/gate.sh` on the beta machine: it runs after `beta-test`, and a failure stops the
deploy before prod. The script's header covers its slot and memory limits, all set from the environment (`GATE_SLOTS`
defaults to the slots the deploy uses). Run it yourself to see what the step sees, from a checkout with no
`artifacts/`.

### Chaos tests

`Olve.Pipelines.RealSystemTests/Chaos` injects scripted faults at known risky moments of a run, each with a
checked invariant. The tests are `[Explicit]`: the default real-system run leaves them out, no pipeline runs
them, and they sit outside the flake budget. Each is `[ExclusiveServer]`, so the host is reset afterwards.

```bash
tools/real-system/host.sh up 1
tools/real-system/host.sh chaos 1                              # every family, every moment once, from a random seed
tools/real-system/host.sh chaos 1 ServerCrashTests             # one family
CHAOS_ROUNDS=3 tools/real-system/host.sh chaos 1 OutageTests   # three times over
CHAOS_SEEDS=17,18 tools/real-system/host.sh chaos 1 ServerCrashTests        # replay seeds
CHAOS_SEEDS=17 CHAOS_CONTROL=1 tools/real-system/host.sh chaos 1 ServerCrashTests   # the harmless twin of the fault, same moment
```

The families are `ServerCrashTests` (SIGKILL through a run's life), `OutageTests` (Garage down, the Kubernetes
API frozen), `PodDeletionTests` and `DrainRestartTests` (a restart right after a `--cancel-running` switch cancelled a run).

A seed fixes the fault: moment, delay, downtime. It doesn't fix the server's timers, so a replay reproduces
at a rate: run it a few times, and compare with `CHAOS_CONTROL=1` before calling a failure a bug. A failure
prints its seed. A test reaches a fault only through `TestServer.ArmFaultAsync`, which is `host.sh fault`. It
anchors on a server log line, so a changed log message shows up as `fault: the server logged nothing matching …`.

### Browser tests

`src/frontend/e2e` runs the main UI flows in Chromium ([Playwright](https://playwright.dev)) against the same
host, serving the production bundle. It is its own package, so neither `npm run build` nor the deploy installs it:

```bash
tools/real-system/host.sh up                                   # a throwaway host, as above
tools/real-system/host.sh ui                                   # after up: build the web UI into it; again after a frontend change
cd src/frontend/e2e && npm install && npx playwright install chromium
npm test                                                       # TEST_TARGETS picks the hosts, as above
```

The tests follow the rules above: each binds its own `e2e-` pipelines through the generated client, asserts only
on what it owns and never cleans up, and the run starts by applying the same guard to every target. Don't run
them on a host the real-system tests are using: those can reset it. The host has no sign-in, because its API has
auth off, so the tests seed the session the app would have stored after one; sign-in itself isn't covered. A test
fails on any uncaught error in the page. On a failure, `artifacts/real-system/browser/results` holds a trace for
`npx playwright show-trace`.

### Recorded fixtures

`tools/recordings/<system>/*.json` holds real exchanges with GitHub, Dex and k3s, one file each: the capture
date, source and system version, the request, the response, and the body fields removed at capture (`elided`).
`Olve.Pipelines.UnitTests/Recordings` replays them through the code that reads those systems, and
`GitHubStandInTests` checks the stand-in against them. Anything written by hand that stands for one of these
systems is listed in `tools/recordings/hand-written.json`, and never carries capture metadata.

A run of the unit tests reports how current the recordings are in one line, and this never fails a build:

| System | Goes out of date |
|---|---|
| GitHub | 60 days after capture (`expired`) |
| Dex | as soon as `docker-compose.yml` or `src/deploy/helm/values.yaml` pins another version (`stale`) |
| k3s | as soon as `docker-compose.yml` or `tools/real-system/compose.yml` pins another version (`stale`) |

`dotnet test` hides what a test process prints, so the line goes to `artifacts/recorded-fixtures.txt`: the
`test` step and `tools/check.sh --full` show it. The homelab's k3s version isn't pinned in the repo, so what
this tracks is the image the throwaway hosts run.

To re-record, run one of these from the repo root:

```bash
dotnet run --project src/backend/Olve.Pipelines.Recorder -- github      # anonymous reads of a public repo; no token is ever read
dotnet run --project src/backend/Olve.Pipelines.Recorder -- dex         # a throwaway container on the pinned image
tools/real-system/host.sh up 3                                          # k3s needs a host, then:
dotnet run --project src/backend/Olve.Pipelines.Recorder -- k3s 3
dotnet run --project src/backend/Olve.Pipelines.Recorder -- status      # the one-line report
```

Each command replaces that system's files and prints the diff, leaving nothing staged. It scrubs secrets,
keeps only listed headers, and writes nothing if a scan of the result still finds one. A person approves every
re-record: commit the diff to approve, restore the directory to reject.

### Check before you push

`tools/check.sh` runs what the deploy's `spec`, `test`, `build-sdk`, `build-frontend` and `check-cli`
steps run, per project (SDK, `.pipelines`, the contract, frontend, `pl`, the .NET server), plus a rule
that neither client builds an `/api/` URL by hand:

```bash
tools/check.sh                 # fast tier: formatting, lint, type checks, the spec compiles, generated files current, pipeline valid
tools/check.sh --changed       # only the projects changed against the upstream branch (plus uncommitted work)
tools/check.sh --full          # plus the unit tests, the SDK test suite, the frontend build and the template-parity report
tools/check.sh --fix           # format and regenerate first (prettier, dotnet format, manifest schema)
```

Formatting: prettier for all TypeScript (`.prettierrc` at the root; `*.md`, generated files and the
SDK's compile-fail fixtures are ignored), `dotnet format` for C#. Agent sessions run
`tools/check.sh --hook` before every `git push` (a `PreToolUse` hook in `.claude/settings.json`);
for your own pushes, `git config core.hooksPath .githooks` installs the same gate as a git
`pre-push` hook.

Every deploy checks the fresh v2 beta in the `beta-test` step (`.pipelines/steps/beta-test.ts`):
readiness, the API's reads and error shape, that an anonymous mutation is refused, the event stream,
the frontend bundle and the install script.

## Logging conventions

Structured `ILogger<T>` with named placeholders; log human-readable names next to ids. Failures
are logged with `ILogger.LogProblems(...)` (`src/backend/Olve.Pipelines/Shared/ResultProblemLogExtensions.cs`),
which flattens a `ResultProblem` set into `ProblemCount` / `ProblemMessages` / `MaxSeverity`.
What an operator sees: [docs/setup/self-hosting.md](docs/setup/self-hosting.md#logging).

## The contract, its clients and the API reference

The API is the TypeSpec contract in `src/spec/` (one `.tsp` per area). `bun run build` there, which
the server build runs when the contract changed, writes everything derived from it under the
gitignored `artifacts/`: the OpenAPI document, the server's generated C# surface (operation
handlers, models, JSON context) and the TypeScript client `@olve/api` (Hey API). Nothing generated is committed; the deploy's `spec` step emits the same files for the build
steps, and the frontend type-checks against the client.

An API change is a `.tsp` change plus the handler class behind the operation (one per operation,
in the area's folder; Olve.TypeSpec's source generator registers every handler class, and two
handlers for one operation don't compile). The server refuses to start while
an operation has no handler, and a handler can only answer the statuses its operation declares.

The contract is the API's documentation: an operation's `@summary`, its doc comment and `@useAuth`
(bearer everywhere unless `NoAuth`). The server serves the compiled OpenAPI document at
`/docs/openapi.json`. Every endpoint but the web UI is an operation, the step file download and
the inbound hooks included (`EndpointAuthTests` enforces it).

### Clients

The frontend (`src/frontend/`) and `pl` (`src/cli/`) call the server only through the generated
TypeScript client, set up by `@olve/client` (`src/client/`, see its README); `tools/check.sh`
rejects hand-built `/api/` URLs.

## Versioning

The server, `pl`, the images and the Helm chart share one version, the deploy run's stamp
(`yyyy.MM.dd.<run>`, chart `yyyyMMdd.<run>.0`); prod's `promote` step makes a GitHub release of it,
with the commits since the previous release grouped by conventional-commit type as its notes. The
SDK has its own `2.0.0-beta.N`, which `publish-sdk` works out, so a change to `src/sdk` needs no bump:
it compares the packed SDK with the newest `2.0.0-beta.N` on npm (ignoring the version field), publishes
nothing when they match, and otherwise publishes it as the next free N. `src/sdk/package.json`'s version
is a floor: bumped above everything on npm, it is published as it is.

No version range ties the two. A server accepts a pipeline when it can read its manifest
(`apiVersion: "2.0"`, closed objects: `ManifestParser`, then `ManifestValidator`) and, at run time,
its result envelope (`HarnessEnvelope`). So an SDK feature the manifest records needs the server
change released first (CLAUDE.md, "Server first"), and a server change keeps older SDKs working
only if it adds optional fields: a new required field, or a removed or renamed one, breaks
pipelines on older SDKs, and `RunPlan` re-reads the stored manifests of versions already made. Mark
such a change `!` in its commit. While the SDK is `beta` that may happen; the user docs say so
(`docs/setup/getting-started.md`, "Which SDK versions a server accepts").

```bash
dotnet run tools/version.cs                                          # 0.0.0-dev+cb9a99b
dotnet run tools/version.cs -- --ci --run-number 42                  # 2026.3.28.42+cb9a99b
dotnet run tools/version.cs -- --ci --run-number 42 --rid linux-x64  # artifact name
```

## Template parity

Olve.Pipelines predates the `olve-api` template, and much of the template came from here, so
`.template.json` has no template `version` yet; it records the template features that don't fit here.
`tools/template-parity.ts` compares the repo with the template's feature manifest (`template-features.json` on the template's `main`) and lists what is
missing, adopted and opted out. It is a report: `tools/check.sh --full` runs it and never fails on it.

```bash
bun tools/template-parity.ts                    # against the template's main
bun tools/template-parity.ts --manifest <path>  # against a template checkout's template-features.json
bun tools/template-parity.ts --strict           # exit 1 when a feature is missing
```

A feature counts as adopted when its check passes. Opting out is the user's decision, recorded with
its reason:

```json
{
  "template": "olve-api",
  "version": "2026.11.14.23",
  "features": {
    "pwa": "declined: no browser UI yet",
    "frontend-stack": "n/a: Lit by design"
  }
}
```

`declined` is a choice that may change; `n/a` means the feature doesn't fit this service. `adopted` marks
a `manual` feature, one no file check can see. Features the template introduced after `version` are
tagged "new since"; after taking them over (by hand, from the template's diff), raise `version` to the
template version compared against.
