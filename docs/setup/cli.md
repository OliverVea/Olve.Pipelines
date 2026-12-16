# The `pl` CLI

[← Index](index.md)

`pl` drives an instance: pipelines, runs, steps, secrets, config, bindings, and local development.

## Installing

Each release of Olve.Pipelines attaches `pl` to its
[GitHub release](https://github.com/OliverVea/Olve.Pipelines/releases); the install scripts in the repo
fetch the latest one:

```bash
curl -fsSL https://raw.githubusercontent.com/OliverVea/Olve.Pipelines/main/install.sh | sh   # to ~/.local/bin/pl (PL_INSTALL_DIR overrides)
irm https://raw.githubusercontent.com/OliverVea/Olve.Pipelines/main/install.ps1 | iex          # Windows
pl --version                                                                               # the release's version stamp
```

Every instance also serves the `pl` it was deployed with, which always matches its API: the same
scripts from the instance (`curl -fsSL https://<instance>/install.sh | sh`), or the binaries alone at
`/download/pl-linux-x64` and `/download/pl-win-x64.exe` (single executables; nothing else to install).
The scripts also install `olve`, the shared sign-in of the Olve CLIs (`/download/olve-linux-x64`,
`/download/olve-win-x64.exe`).
`PL_API_URL` makes the repo's script fetch from an instance. `pl update` replaces `pl` with the one the
profile's instance serves, then the `olve` beside it (`--olve-only`: olve alone, which is how `olve update`
updates through pl); `olve update --all` runs it with every other Olve CLI's `update`. From source (needs Bun):
`cd src/spec && bun install && bun run build`, then `cd src/cli && bun install && bun run build`
(writes `artifacts/cli/pl`).

```bash
pl login --api-url https://pipelines.example.com           # profile 'default'; add --device over SSH
pl login --profile beta --api-url https://pipelines-beta.example.com
```

`pl login` caches the token and the API URL in a **profile** of `~/.pl` (or `$PIPELINES_CONFIG`):
`default`, or the one named by `--profile <name>` / `PIPELINES_PROFILE`. The profile also keeps the
flow its last login forced (`--device` or `--browser`), so logging in again is `pl login --profile beta`
with the same instance and flow; a new `--api-url`, `--device` or `--browser` replaces them. Every command uses the
selected profile; `pl profile list` shows them. `--api-url` / `PIPELINES_API_URL` override the URL per
command (the profile's token is sent only to the server it logged in to), `--token` passes a bearer
directly. There is no default instance: without a URL from any of them, a command that calls the API
asks for one. Global flags and options (`--profile`, `--api-url`, `--token`, `--json`, `--verbose`) may come
before or after the command.

An instance whose OIDC authority is the central Dex (`https://auth.ovea.pro/dex`, beta
`https://auth-beta.ovea.pro/dex`) has no `pl` login of its own: `pl login` records it in the profile and in
the shared Olve session (`~/.olve`), and says to run `olve login` until that session covers it. Commands
then use a token `olve`'s session mints for Olve.Pipelines alone; `olve logout` signs out. An instance
with its bundled Dex keeps its own `pl login`.

Exit codes: `0` success, `1` the operation failed, `2` usage error (unknown command or option, missing
argument), `130` cancelled with Ctrl-C; `pl wait` adds its own (below).

## Commands

Global flags: `--json`, `--verbose`/`-v`, `--help`/`-h`. `pl help`, `pl <noun> --help` and
`pl <command> --help` print the details.

**Lists are paged.** Every list command takes `--limit <n>` (a page's size, at most 500; the
default is the list's own, 100 unless the command says otherwise), `--offset <n>` (skip the
first n) and `--all` (read every page; an item that a change shifted onto the next page comes
once). When a page doesn't show the whole list, a footer says which ones it shows of how many
and names the next page's `--offset`. `--json` prints the slice as the API answers it:
`{ items, offset, limit, totalCount }` (with `--all`, every item and `totalCount` their number).
Reading pages one by one while the list changes, dedupe by `id`.

```bash
# pipelines — <pipeline> is an id or a name (quote names with spaces)
pl pipeline list [--summaries] [--limit <n>] [--offset <n>] [--all]   # shown by name: health, last run, active version, running/held, blocked steps
pl pipeline get <pipeline>
pl pipeline delete <pipeline>                          # also deletes its binding, runs, K8s Jobs and secrets
pl pipeline health <pipeline>
pl pipeline reliability <pipeline> [--runs <n>]        # failure rates, flakiness, failures for no real reason
pl pipeline versions <pipeline>                        # > marks the version runs start on
pl pipeline manifest <pipeline> [--version <n>] [--json]
pl pipeline switch <pipeline> <version> [--cancel-running]   # rollback = an older version
pl pipeline disable <pipeline> --reason <text> [--until <2027-01-25|timestamp|90m|12h|30d|2w>]   # no new runs start
pl pipeline enable <pipeline> [--push]                 # --push also runs the branch head, as a push would
pl pipeline disable-history <pipeline> [--limit <n>] [--offset <n>] [--all]   # who disabled and enabled it, when and why

# runs. Addresses: <pipeline>#<run>[/<step>[@<attempt>]]; a matrix cell is a step: '<pipeline>#<run>/<step>[os=linux,arch=x64]' (quote it: [...] is a shell glob)
pl trigger <pipeline> [--input <json|@file|@->] [--field k=v ...]   # prints <pipeline>#<run>
pl run list <pipeline> [--limit <n>] [--offset <n>] [--all]   # newest first, 20 a page; --page <n> --page-size <n> still work (offset = page × size)
pl run get <pipeline>#<run>
pl run cancel <pipeline>#<run>
pl run rerun <pipeline>#<run>
pl run continue <pipeline>#<run> [--field k=v ...] [--input <json|@file|@->]
pl run critical-path <pipeline> [--from <run> | --since-version <v>] [--to <run>] [--step <name>] [--all]   # where the time goes

# steps of a run (without @attempt: the latest successful attempt; logs: the latest attempt)
pl step output <pipeline>#<run>/<step>[@<attempt>]
pl step files <pipeline>#<run>/<step>[@<attempt>]
pl step file <pipeline>#<run>/<step>[@<attempt>] <path> [-o <file>]
pl step logs <pipeline>#<run>/<step>[@<attempt>] [--follow] [--interval <seconds>]
pl step rerun <pipeline>#<run>/<step>                 # a cell reruns alone; a matrix step's name reruns every cell
pl step cancel <pipeline>#<run>/<step>                 # the run ends Cancelled once the stage settles; a matrix step's name cancels its cells in flight
pl step history <pipeline>/<step> [--limit <n>] [--offset <n>] [--all]   # newest first by run, then attempt; 50 a page

# environments: what the deploy steps that declare env put where
pl env list [--pipeline <pipeline>] [--full] [--limit <n>] [--offset <n>] [--all]   # what each environment runs now: STATE ok | deploying | unknown, ATTEMPTED a newer attempt that did not succeed
pl env history <pipeline> <env> [--limit <n>] [--offset <n>] [--all] [--full]   # its deploy attempts, newest first by start, with their OUTCOME; 20 a page (at most 500), the footer names the next --offset, --all reads every page
                                                       # --json leaves out each record's input and output (they can be hundreds of KB); --full includes them

# rolling back (see rollback.md): <stage> is a stage's systemName
pl rollback <pipeline> --until-stage <stage> [--build <run>] [--yes|--dry-run]   # prints the plan, asks, then blocks the stage and reruns every step from it to the last with an older build's input
pl rollback <pipeline> [--continue]                    # the block and the newest rollback run; --continue resumes a failed one
pl unblock <pipeline>                                  # lift the block: the newest held run goes on

# blocking steps (an operator hold; use sparingly)
pl step blocked <pipeline> [--limit <n>] [--offset <n>] [--all]
pl step block <pipeline>/<step>                        # a matrix step holds all its cells; a cell can't be blocked
pl step unblock <pipeline>/<step>

# CI of pull requests. CI runs have numbers of their own: <pipeline>#ci<run>[/<step>[@<attempt>]] (<pipeline>#<run> is a deploy run); <pr> is 12 or #12
pl ci ls <pipeline> [--closed] [--limit <n>] [--offset <n>] [--all]   # newest first by number, 20 a page (--page/--page-size still work); PRs with their latest run: status, steps passed, run, commit; draft/conflict/stale
pl ci show <pipeline> <pr>                             # the PR and every CI run that tested it
pl ci get <pipeline>#ci<run>                           # what it tested, stages and steps; a reused step names the attempt it reuses
pl ci cancel <pipeline>#ci<run>
pl ci rerun <pipeline> <pr>                            # a new run of the PR's head; steps that succeeded on the same tree are reused
pl ci output <pipeline>#ci<run>/<step>[@<attempt>]
pl ci files <pipeline>#ci<run>/<step>[@<attempt>]
pl ci file <pipeline>#ci<run>/<step>[@<attempt>] <path> [-o <file>]
pl ci logs <pipeline>#ci<run>/<step>[@<attempt>] [--follow]   # --follow streams until the attempt ends
pl ci merge <pipeline> <pr>                            # add to the merge queue: tested rebased onto main, merged when green; refused for a draft, a conflict or a fork
pl ci dequeue <pipeline> <pr>                          # take it out; a queue run testing it is cancelled
pl ci queue <pipeline>                                 # the entries in order (state, place, runs, how they entered), then those merged or removed in the last day with why
pl ci reliability <pipeline> [--runs <n>]              # per CI step: flaky (passed on the same tree and code), reproduced, caught (a later head fixed it), unverified

# what's running (scheduled/in-progress attempts across pipelines)
pl attempts [--limit <n>] [--offset <n>] [--all]

# steps waiting for external input: answer (typed by the input's model) or decline
pl input list [--limit <n>] [--offset <n>] [--all]
pl input answer <pipeline>#<run>/<step> [--field k=v ...] [--value <json|@file|@->] [--name <input>]
pl input decline <pipeline>#<run>/<step> [--comment <text>]

# live change events (GET /api/events) until Ctrl+C
pl watch [<pipeline>] [--json]

# block until something happens (re-checks on live events; rides out the server restarting or a 5xx); exit 0 ok, 1 failed, 4 the run is held at a blocked step, 3 a step waits for a person's input, 124 --timeout
pl wait run <pipeline>#<run>[/<step>[@<attempt>]] [--until finished|started|held] [--timeout 45m]   # a step wait follows its latest attempt, also a rerun in an ended run
pl wait push <pipeline> <sha> [--until started|finished]   # the run the push trigger started for <sha> (a prefix); prints its address: addr=$(pl wait push p <sha>)
pl wait reconcile <pipeline> <sha>                         # the binding applied that config commit
pl wait rollback <pipeline>                                # the latest rollback run ended: 0 rolled back, 1 failed
pl wait ci <pipeline> <pr> [--timeout 30m] [--no-follow]   # the CI run of the PR's current head (a run of an older head doesn't count; a PR not seen yet is waited for); 1 also for a conflict or a PR closed without a run
pl wait ci <pipeline> <pr> --queue [--timeout 2h]           # the PR's latest queue entry: 0 merged; 1 removed (prints why and the failed step) or not in the queue

# secrets and bindings
pl secret list <pipeline> [--limit <n>] [--offset <n>] [--all]   # by name: declared-by, set/unset and expiry per secret
pl secret set <pipeline> <name> [--from-env <VAR> | --from-file <path>] [--trim] [--expires <date|90d>]   # default: stdin, verbatim; --trim drops trailing newlines
pl secret delete <pipeline> <name> [--force]           # --force: a secret the current config references
pl secret copy <source-pipeline>[/<name>] <target-pipeline> [--name <target-name>] [--overwrite]   # server-side; no /<name> = all
pl binding create <owner/repo> [--branch <b>] [--path <dir>] [--credentials-secret <key>]
pl binding get|status|reconcile <pipeline>
pl binding set-credentials <pipeline> [key]
pl binding set-branch <pipeline> <branch>             # same repo, keeps runs/versions/secrets
pl binding set-polling <pipeline> on|off              # off: syncs only on reconcile or its webhook

# config (one YAML document per pipeline, saved as immutable snapshots)
pl config get <pipeline> [--snapshot N]                # the YAML as saved
pl config set <pipeline> -f app.yml                    # validate against the active version, save as config #N+1
pl config history <pipeline> [--limit <n>] [--offset <n>] [--all]   # newest first
pl config rollback <pipeline> <N>                      # save snapshot N again as the newest
pl config check <pipeline> [--version V]               # problems, missing secrets, changed defaults; exit 1 if V can't activate

# local development (no service, except dev validate and --from/--config-from)
pl dev describe [--dir <path>] [--json]
pl dev validate [--dir <path>] [--json]
pl dev run <step> [--from <pipeline>#<run>] [--field k=v ...] [--input-file <f>] [--config <f.json> | --config-from <pipeline>] [--secret NAME=value ...] [--docker] [--json]
pl dev pipeline [--from <pipeline>#<run>] [--field k=v ...] [--config <f.json> | --config-from <pipeline>] [--until <step>] [--only a,b] [--secret NAME=value ...] [--docker] [--yes]

# installation
pl update [--olve-only]                                # this pl, then the olve beside it, from the profile's instance
pl bootstrap / pl teardown                             # cold install / remove of an instance
```

`pl dev` calls the SDK's `olve-dev` / `olve-build` through Bun (`$OLVE_BUN`, then `PATH`, then
`~/.bun/bin/bun`; SDK override `$OLVE_SDK`) and writes to `<dir>/.olve/`. Details:
[Local Development](local-development.md).
