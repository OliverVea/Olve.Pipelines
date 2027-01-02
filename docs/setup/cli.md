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

`pl login` saves the instance's URL in a **profile** of `~/.pl` (or `$PIPELINES_CONFIG`; a file only
you can read): `default`, or the one named by `--profile <name>` / `PIPELINES_PROFILE`. It finds the
instance's sign-in through `/api/config/frontend` and signs you in through the browser, with a
redirect to a local port. Over SSH, or on Linux without a display, it uses the device flow instead: scan the QR code
it prints, or open the URL on another device. `--device` or `--browser` forces one. Logging in again
is `pl login --profile beta`, with the same instance; a new `--api-url` replaces it. Every command uses
the selected profile; `pl profile list` shows them. `--api-url` / `PIPELINES_API_URL` override the URL
per command (the profile's token is sent only to the server it logged in to), `--token` /
`PIPELINES_API_TOKEN` pass a bearer directly. There is no default instance: without a URL from any of
them, a command that calls the API asks for one. Global flags and options (`--profile`, `--api-url`,
`--token`, `--json`, `--verbose`) may come before or after the command.

Where the tokens live depends on the instance's sign-in:

- **Its bundled Dex:** `pl login` keeps the access and refresh tokens in the profile and refreshes
  them as they expire. The profile also keeps the flow its last login forced, so a later
  `pl login --profile beta` uses it again until `--device` or `--browser` replaces it.
- **The central Dex** (its OIDC authority is `https://auth.ovea.pro/dex`, beta
  `https://auth-beta.ovea.pro/dex`): the profile holds no tokens. `pl login` records the instance in
  the profile and in the shared Olve session (`~/.olve`) and, when that session doesn't cover the
  instance yet, signs in to that Dex itself, as `olve login` does. Commands then use a token the
  session mints for Olve.Pipelines alone; `olve logout` signs out.

Exit codes: `0` success, `1` the operation failed, `2` usage error (unknown command or option, missing
argument), `130` cancelled with Ctrl-C; `pl wait` adds its own (below).

## Commands

Global flags: `--json`, `--verbose`/`-v`, `--help`/`-h`. `pl help` lists every command,
`pl <noun> --help` a noun's commands, and `pl <command> --help` its usage line and options, with
their defaults. This page and the ones it links hold the rest.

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
pl run pause <pipeline>#<run>                          # its current stage finishes; no later stage starts until unpaused
pl run unpause <pipeline>#<run>
pl run rerun <pipeline>#<run>
pl run continue <pipeline>#<run> [--field k=v ...] [--input <json|@file|@->]
pl run critical-path <pipeline> [--from <run> | --since-version <v>] [--to <run>] [--step <name>] [--all]   # where the time goes

# steps of a run (without @attempt: the latest successful attempt; logs: the latest attempt)
pl step output <pipeline>#<run>/<step>[@<attempt>]
pl step files <pipeline>#<run>/<step>[@<attempt>]
pl step file <pipeline>#<run>/<step>[@<attempt>] <path> [-o <file>]
pl step logs <pipeline>#<run>/<step>[@<attempt>] [--follow] [--interval <seconds>]
pl step attempts <pipeline>#<run>/<step> [--limit <n>] [--offset <n>] [--all]   # oldest first, 100 a page; each attempt's status and the image its Job ran
pl step rerun <pipeline>#<run>/<step>                 # a cell reruns alone; a matrix step's name reruns every cell
pl step cancel <pipeline>#<run>/<step>                 # the run ends Cancelled once the stage settles; a matrix step's name cancels its cells in flight
pl step history <pipeline>/<step> [--limit <n>] [--offset <n>] [--all]   # newest first by run, then attempt; 50 a page

# rolling back (see rollback.md): <stage> is a stage's systemName
pl rollback <pipeline> --until-stage <stage>          # lists the builds to roll back to; changes nothing
pl rollback <pipeline> --until-stage <stage> --build <run> [--yes|--dry-run]   # prints the plan, asks, then blocks the stage's steps (it prints each `pl step unblock` to lift them) and takes every step from it on that runs a newer build back to <run>, rerunning it with that build's input
pl rollback <pipeline>                                 # the newest rollback run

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

# block until something happens (re-checks on live events; rides out the server restarting or a 5xx); exit 0 ok, 1 failed, 4 the run is held at a blocked step or paused at a barrier, 3 a step waits for a person's input, 124 --timeout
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

## Waiting

`pl wait` blocks until something happens, then prints the result on stdout; progress goes to stderr.
It re-checks on the pipeline's live events, and every minute in case the stream stalls, and rides
out the server restarting or answering a 5xx. It exits 0 on success and 1 on failure, 3 when a step
waits for a person's input (answer it with `pl input answer`, or decline it), 4 when the run is held
at a blocked step (a person has to unblock it; wait again afterwards) and 124 when `--timeout`
(`90s`, `30m`, `2h`) passes. Without `--timeout` it waits as long as it takes. With `--json` it
prints what it ended on instead of the line: the run (also for a step), the CI run, the queue
entry or the binding status; `pl wait rollback` prints its line either way.

- **A run** (`pl wait run <pipeline>#<run>`): `Succeeded` exits 0, `Failed` or `Cancelled` 1.
  `--until started` returns once the run exists, `--until held` once it is held at a blocked step
  (1 if it finishes first).
- **A step** (`pl wait run <pipeline>#<run>/<step>`): succeeded, skipped or excluded exits 0; failed
  or cancelled, or the run ended without running it, 1. `--until started` returns once the step has
  an attempt. The wait follows the step's latest attempt, also a rerun in a run that has already
  ended, so `@<attempt>` must name that attempt. A matrix cell is a step
  (`'my-app#412/build-cli[os=linux,arch=x64]'`, quoted); the matrix step's own name waits for every
  cell, its status rolled up from theirs.
- **Superseded runs are followed** to the run that superseded them (named on stderr), and the
  result is that run's. `--no-follow` stops at the superseded run instead, with exit 1.
- **A push** (`pl wait push <pipeline> <sha>`) waits until the run the push trigger started for that
  commit (a prefix is enough) exists, and prints its address: `addr=$(pl wait push my-app 6881313)`.
  A run started otherwise counts when its input field `sha` is that commit and it is among the newest
  15 runs. It exits 1 when the binding's reconcile of that commit failed, since no run will start.
  `--until finished` then waits for that run as `pl wait run` does; when a newer push supersedes it,
  the wait follows the newer run, which contains the commit.
- **A config commit** (`pl wait reconcile <pipeline> <sha>`) waits until the binding applied it and
  prints the version it switched to, or exits 1 when its reconcile fails. The commit must touch the
  binding path or its local dependencies: no other commit is reconciled.
- **A pull request's CI** (`pl wait ci <pipeline> <pr>`) waits for the run of its current head and
  prints its address and status (`my-app#ci12  Succeeded`). Right after a push, the new head's run
  starts once the head has been still for a minute; until then the wait keeps waiting rather than
  report the previous head's result. A pull request the instance hasn't seen yet (just opened) is
  waited for too, and one that never gets CI keeps the wait going until `--timeout`. It exits 1 also
  when no run of the head can come: the pull request conflicts with the branch (no run until a push
  lets it merge), or it closed without one. A run of the head that started before the branch moved
  on still counts. With `--queue` it waits for the pull request's latest merge-queue entry instead:
  0 once it merged, 1 when it was removed (it prints why, and the failed step when a run failed) or
  isn't in the queue.
- **A rollback** (`pl wait rollback <pipeline>`): see [Rolling Back](rollback.md).
