# Olve.Pipelines

Typed GitOps CI/CD on Kubernetes. A pipeline is TypeScript in the repo it deploys
(`.pipelines/`): typed **models**, **steps** that consume and produce them, **handlers** that
implement the steps, and sequential **stages** of parallel steps, so a wiring mistake is a compile
error. A push builds the definition into a new version and runs it; every step is a Kubernetes Job,
in any x86-64 image. Pull requests get CI, with a merge queue and preview environments. You drive it
with the `pl` CLI or the web UI.

It started as the CD for a homelab, and deploys itself.

```ts
export default pipeline({ name: "my-app", input: M.DeployRequest })
  .onPush(e => ({ repo: e.repository.full_name, sha: e.after, deployTo: "prod" }))
  .stage([source, from => ({ repo: from.input.repo, sha: from.input.sha })])
  .stage(build, test)                                      // parallel; inputs matched by model
  .when({ deployTo: "prod" }, p => p.stage(deploy));
```

This repo's own pipeline, [`.pipelines/`](.pipelines), builds every component once, deploys beta,
tests it, deploys prod and promotes the same artifacts.

![The Olve.Pipelines pipeline in the web UI: its last run succeeded, and the step graph runs from source through parallel build, test and publish steps to beta, prod and promote](docs/images/self-deploy.png)

## Install `pl`

```bash
curl -fsSL https://raw.githubusercontent.com/OliverVea/Olve.Pipelines/main/install.sh | sh   # Linux, to ~/.local/bin/pl
irm https://raw.githubusercontent.com/OliverVea/Olve.Pipelines/main/install.ps1 | iex          # Windows
```

That installs the latest [release](https://github.com/OliverVea/Olve.Pipelines/releases). An
instance also serves the `pl` it was deployed with: `curl -fsSL https://<instance>/install.sh | sh`.
Then `pl login --api-url https://<instance>` (add `--device` over SSH).

## Get an instance

An instance is the server, its own storage (Garage) and a Kubernetes namespace it runs Jobs in.

**Try it on your machine.** The compose stack builds everything from this checkout, including a
single-node k3s, and needs only Docker (with privileged containers):

```bash
git clone https://github.com/OliverVea/Olve.Pipelines && cd Olve.Pipelines
docker compose up -d --build      # first run: several minutes. UI and API at http://localhost:5080
```

Log in as `dev@example.com` / `password` (Dex). Details:
[a local instance](docs/setup/self-hosting.md#a-local-instance-with-docker-compose).

**On your own cluster.** Install the published chart with its minimal profile (the server and its
Garage, no ingress, auth off), at the release of your `pl`:

```bash
pl bootstrap -n <namespace>          # --version <release> installs another release
```

Turning on auth, ingress and the rest: [A First Real Instance](docs/setup/first-instance.md), and the
[requirements and configuration](docs/setup/self-hosting.md).

## Adding a pipeline to your repo

1. Add `.pipelines/` (an ordinary TypeScript package: `package.json` with `main` naming the entry point, `bun.lock`), written
   against the SDK `@olivervea/pipelines` ([src/sdk/](src/sdk/README.md)). See
   [Getting Started](docs/setup/getting-started.md) and the
   [Pipeline Reference](docs/setup/pipeline-reference.md).
2. Check it locally: `pl dev describe`, `pl dev validate`, `pl dev run <step>`.
3. `pl binding create <owner/repo>`, the only way to create a pipeline.
4. `printf '%s' "$VALUE" | pl secret set "<pipeline>" <NAME>` for each declared secret, and
   `pl config set "<pipeline>" -f app.yml` if it declares config.
5. Push. `pl binding status "<pipeline>"` shows the reconcile, and
   `pl wait push "<pipeline>" <sha> --until finished` follows the run.

The repo is the only writer of a pipeline's shape: no endpoint changes it. Operations (trigger,
cancel, rerun, continue, block a step, switch versions, secrets, config) go through `pl` or the web
UI.

## Core commands

```bash
pl pipeline list                                  # health, last run, active version
pl run list "<pipeline>"                          # newest first
pl run get "<pipeline>#<run>"                     # stages and each step's status
pl step logs "<pipeline>#<run>/<step>" --follow
pl trigger "<pipeline>" --field k=v               # a manual run
pl run continue "<pipeline>#<run>" --field k=v    # go on with changed input
pl step rerun "<pipeline>#<run>/<step>"           # a failed or cancelled run continues downstream
pl wait run "<pipeline>#<run>"                    # exit 0 succeeded, 1 failed
```

Every command: [The `pl` CLI](docs/setup/cli.md), or `pl help`.

## Docs

Every instance serves the docs at `/docs` (raw Markdown; agents start at `/docs/llms.txt`).

- [Overview](docs/setup/index.md) · [Getting Started](docs/setup/getting-started.md) · [Subject Index](docs/setup/subjects.md)
- [Pipeline Reference](docs/setup/pipeline-reference.md) · [Pipeline Config](docs/setup/configuration.md) · [Local Development](docs/setup/local-development.md)
- [Runs & Operations](docs/setup/runs-and-operations.md) · [Blocking Steps](docs/setup/blocking-steps.md) · [Troubleshooting](docs/setup/troubleshooting.md)
- [The `pl` CLI](docs/setup/cli.md) · [API Reference](docs/setup/api-reference.md) (generated from `api.json`)
- [Running an Instance](docs/setup/self-hosting.md) · [A First Real Instance](docs/setup/first-instance.md) · [Deploying to Docker Compose](docs/setup/compose-deploy.md)

## Repository

| Path | What |
|---|---|
| `src/backend/Olve.Pipelines/` | The server: API, scheduler, Kubernetes executor (minimal API, Native AOT) |
| `src/cli/` | `pl` (Bun + TypeScript) |
| `src/sdk/` | `@olivervea/pipelines`: the authoring API, the harness, the build and dev tools (Bun) |
| `src/frontend/` | The web UI (Lit + Vite) |
| `src/deploy/helm/`, `docker-compose.yml`, `src/deploy/compose/` | The Helm chart; a local instance |
| `src/harness/` | The step pods' init image |
| `docs/setup/` | User docs (served at `/docs`); `docs/design/`: specs and plans |

Working on Olve.Pipelines itself: [CONTRIBUTING.md](CONTRIBUTING.md).
