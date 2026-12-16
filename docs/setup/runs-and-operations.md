# Runs & Operations

[← Index](index.md) · [Subject Index](subjects.md)

What happens after a trigger: runs, attempts, scheduling, and how to inspect and steer them with
`pl` or the UI.

## Runs and attempts

A **run** is one execution of one pinned pipeline version. It stores its input and, through its
attempts, every step's output (the **pool**). Runs are numbered per pipeline — the build number.

| Run field | |
|---|---|
| number | monotonic per pipeline: `my-app#12` |
| version | the pipeline version it pinned at start (never changes) |
| config | the config snapshot it pinned at start (`config #5`) and its effective config; see [Pipeline Config](configuration.md#runs-pin-their-config) |
| version stamp | `yyyy.MM.dd.<number>` (UTC creation date), e.g. `2026.10.22.6`; `ctx.run.version`, the `imageBuild` tag |
| trigger | `Push`, `Poll`, `Webhook` or `Manual` |
| status | `Running`, `Succeeded`, `Failed`, `Cancelled`, `Superseded` |
| links | `supersededBy`, `rerunOf` |

An **attempt** is one execution of one step in a run, run as **one Kubernetes Job**. Reruns add
attempts (`@1`, `@2`, …). Attempt statuses: `Waiting` (for its external inputs), `Scheduled`, `InProgress`, `Succeeded`, `Failed`,
`Skipped` (with a reason), `Cancelled`, `Obsolete`. Later stages consume a step's **latest
successful attempt**.

A failed step halts the run at its stage barrier: the run is `Failed` and the next stage doesn't
start — unless the step opted in to `retries: n`, in which case a failed attempt is retried
automatically (a new attempt in a fresh pod) until it has failed 1 + n times in a row.

## Scheduling rules

- **One in progress per step.** Across all runs of a pipeline, at most one attempt per step name is
  `InProgress`. A newer run's attempt of the same step waits for it.
- **Latest-wins.** When attempts of one step are waiting (`Scheduled`), only the newest run's
  runs; the older ones become `Obsolete` and their runs `Superseded` (linked to the newer run).
- **Runs flow on concurrently.** Starting a run leaves older runs running. Under a stream of pushes
  an older run keeps moving through the later stages (deploy-beta, then prod) while newer ones build
  behind it; runs only meet at a step, under the two rules above. A run past a step is never
  stopped by a newer one.
- **De-duplication (automatic triggers only).** The key is the mapped input. A push and a poll for
  the same commit make one run. An automatic trigger is dropped when a running run on the same
  version has the same input, or when the most recent automatic run has the same input, wasn't
  cancelled and started less than **1 hour** ago. (Comparing with the latest run only means
  A → B → A deploys A again.)
- **Explicit actions always create work.** `pl trigger`, the UI form, reruns and continues are never
  de-duplicated.
- **Blocked steps.** A blocked step holds a run that reaches it — see [Blocking Steps](blocking-steps.md).
- **Switching versions.** Runs carry on with the version they pinned; new runs start on the active
  version — see [Switch and rollback](binding-and-reconcile.md#switch-and-rollback).

## Addresses

```
<pipeline>#<run>                     a run                     my-app#12
<pipeline>#<run>/<step>              latest successful attempt my-app#12/deploy-beta
<pipeline>#<run>/<step>@<attempt>    a specific attempt        my-app#12/deploy-beta@1
<pipeline>#<run>/<step>/<path>       a file of that attempt    my-app#12/build/image.tar
<pipeline>#<run>/<step>[<axis>=<v>,…] a matrix cell           'my-app#12/build-cli[os=linux,arch=x64]@1'
<pipeline>/<step>                    a step across runs        my-app/deploy-beta
```

A matrix cell takes `@<attempt>` and `/<path>` like a step. Quote cell addresses in the shell:
zsh and bash read an unquoted `[...]` as a glob.

`<pipeline>` is the pipeline id or name (quote names with spaces). Without `@attempt`, `pl step logs`
shows the latest attempt whatever its status; output and files use the latest successful one.

## Operating runs

| Do this | `pl` | UI |
|---|---|---|
| Start a run | `pl trigger <pipeline> [--input json\|@file] [--field k=v …]` — prints `<pipeline>#<run>` | Pipeline view → trigger form (run plan preview) |
| List runs | `pl run list <pipeline>` | Runs tab: each run's newest commit; open a row for all its changes |
| Inspect a run | `pl run get <pipeline>#<run>` — input, version and config snapshot (`v8, config #5`), what started it, its changes, stages, each step's status/reason, blocked/held and links (`→ <url>`) | Run view: version, trigger (its event and timeline), critical path, input, changes |
| Cancel | `pl run cancel <pipeline>#<run>` | Run view → Cancel |
| Rerun the whole run | `pl run rerun <pipeline>#<run>` | Run view → Trigger again: the pipeline's trigger form, filled in with the run's input |
| Continue with changed input | `pl run continue <pipeline>#<run> --field deployTo=prod` | — |
| Rerun one step | `pl step rerun <pipeline>#<run>/<step>` | Run view → step → Rerun |
| Answer a waiting step | `pl input answer <pipeline>#<run>/<step> [--field k=v …\|--value json]`, `pl input decline … [--comment]`, `pl input list` | Run view → the answer form above the stages; a "waiting for input" chip in the pipeline list |
| Output, files, logs | `pl step output\|files\|file\|logs <address>` (`logs --follow`) | Run view → step |
| A step's history | `pl step history <pipeline>/<step>` | `/pipeline/<id>/step/<name>/runs` |
| Health | `pl pipeline health <pipeline>`, `pl pipeline list` | Pipeline list |
| Disable a pipeline | `pl pipeline disable <pipeline> --reason <text> [--until <when>]`, `pl pipeline enable <pipeline> [--push]`, `pl pipeline disable-history <pipeline>` | Pipeline list and pipeline page show it (no buttons) |
| Reliability of the steps | `pl pipeline reliability <pipeline>` | `/pipeline/<id>/reliability` |

- **Trigger.** The body is the pipeline input. `--field` values are typed by the active version's
  input model (`sha=0123` stays a string); the model's defaults fill the rest. Invalid input is
  rejected with every problem listed and nothing starts. The response says whether the run
  `started` or was `queued` behind a version switch.
- **Cancel** cancels the run and its scheduled *and in-progress* attempts (their Jobs are deleted). On a run that already finished but still has active attempts (e.g. a superseded
  run's deploy), only those attempts are cancelled.
- **Rerun run** creates a new run with the same input on the version a run started now would use,
  linked via `rerunOf`. The input is re-validated against that version; the new run pins the current
  config snapshot. *Trigger again* does the same from the trigger form, where the input can change
  first (`POST …/runs?rerunOf=<n>`).
- **Changes** are what a run brings since the newest older run that succeeded: its version and config
  snapshot when they differ, and for push runs the commits between the two pushes, newest first
  (from GitHub through the binding, at most 250 listed). Superseded, failed and cancelled runs in
  between don't count, so the commits they carried show up in the next run that succeeds
  (`GET …/runs/changes?from=&to=`).
- **Continue** keeps the completed stages and re-evaluates `when` for the rest. Changed fields are
  merged over the stored input and validated against the run's pinned input model. A field a
  completed step already consumed (e.g. `sha`) can't change — this is "promote what you tested".
- **Rerun step** adds an attempt with the same pinned version and current pool input. Allowed when
  the run has finished, or when that step's latest attempt failed or was cancelled. In a failed or
  cancelled run the rerun continues the run: later stages run once the step succeeds. In a
  succeeded run only the step reruns, and the run stays Succeeded.
- **Cancel step** (`pl step cancel <pipeline>#<run>/<step>`) cancels that step's scheduled or
  in-progress attempt (its Job is deleted). A cancelled attempt is treated like any other: the other
  steps of its stage keep running, and once the stage settles the run ends Cancelled. To carry on,
  `pl step rerun <address>`.
- **Answer** gives a step's [external input](pipeline-reference.md#steps): a step with external
  inputs gets a `Waiting` attempt when its stage starts, and runs once every input is answered. The
  value is validated against the input's model; `--field` values are typed by it. The answer and who
  gave it are recorded on the attempt. **Decline** fails the step without running it (`declined by
  <you>: <comment>`), so the run fails at the stage barrier. A newer run reaching the same step
  makes the older waiting attempt obsolete; cancel works as on any attempt. There is no time limit.
  Inputs answered by a callback or a poll need no one: the run view says what a waiting step waits
  for, the UI offers a form only for inputs a person may answer, and `pl wait` exits 3 only then.
- **Continue and rerun need the run's version to be active.** After a switch, re-trigger instead.
- **Continue and step rerun keep the run's config snapshot.** To use newer config, start a new run.

## Disabling a pipeline

Disable a pipeline that should not deploy for a while: a project that is parked, or a target that is
down for maintenance. A disabled pipeline starts no new runs; everything else keeps working.

```bash
pl pipeline disable "Olve.AiRpg" --reason "Parked while it isn't being developed" --until 30d
pl pipeline enable "Olve.AiRpg"            # or wait for --until
pl pipeline enable "Olve.AiRpg" --push     # and run the branch head now
pl pipeline disable-history "Olve.AiRpg"
```

- **The reason is required.** `--until` (a date, a timestamp, or `90m`, `12h`, `30d`, `2w` from now)
  enables the pipeline by itself at that time, also across restarts; without it, the pipeline stays
  disabled until someone enables it. Disabling a disabled pipeline replaces its reason and `--until`.
- **Triggers are skipped, not queued.** Pushes, poll and webhook triggers are recorded as skipped
  (the push's commit, the polled value) and never replayed: enabling doesn't run what arrived
  meanwhile. `pl pipeline enable --push` starts a run for the bound branch's head, as a push would.
  A webhook delivery is still accepted (2xx), so its sender doesn't retry it.
- **Explicit starts are refused** with the reason (409): `pl trigger`, `pl run rerun`,
  `pl step rerun` and `pl run continue`.
- **Runs in progress finish.** Their stages keep scheduling, automatic retries apply, and unblocking a
  step or answering a step's input resumes them. Cancel them as usual if they must stop.
- **Everything else carries on**: reconcile (so the active version stays current), `pl pipeline
  switch`, config and secrets, and pull request CI with its previews and merge queue. `olve/ci` is a
  required check, so refusing CI would leave every pull request unmergeable; a merged pull request is
  a push, and that is skipped.
- **Visible everywhere.** Health says `Disabled` (never `Unhealthy`, also while a run finishes), with
  the reason, who disabled it and when, the enable-at time and what was skipped. `pl pipeline list`
  adds a DISABLED column; the web UI shows it on the pipeline list and the pipeline page.
- **Audit.** `pl pipeline disable-history` lists every disable and enable: who, when, the reason, the
  enable-at time and how many triggers were skipped. An enable at the enable-at time is recorded as
  by `enable-at`.
- Anyone who may trigger the pipeline may disable and enable it.

## Matrix runs

A [matrix step](pipeline-reference.md#steps) runs once per cell, each cell its own attempt and K8s
Job. A cell is named `<step>[<axis>=<value>,…]` in axis order (`build-cli[os=linux,arch=x64]`); its
attempts, logs, files, reruns and addresses use that name, and its label is the values joined with
` · ` (`linux · x64`).

- **One step in its stage.** The cells start together and the stage barrier waits for every cell.
  Each cell counts against `Jobs:MaxConcurrent`; with `maxParallel: n` at most n of the step's cells
  run at once in a run, the rest stay scheduled.
- **Status.** The step's status is rolled up from its cells: a failed cell fails it, a cell still
  going keeps it going, and it succeeds when every cell succeeded or was skipped. Its reason names
  the failure: `windows · x64 failed: <reason>`, or `2 cells failed. windows · x64 failed: <reason>`.
  `pl run get` lists the cells under their step, with the cells finished (`3/5 cells`).
- **Failure.** With `keepRunning()` (the default) every cell runs to the end. With
  `cascadeFailure()`, once a cell's last allowed attempt failed (its `retries` used up), the step's
  other scheduled and running cells are cancelled with the reason `cancelled: <label> failed`. A
  failure that will still be retried cascades nothing.
- **Reading a matrix step.** A later step gets one `{ cell, output }` per cell that produced an
  output, in cell order; skipped cells are left out. When every cell was skipped, the reader is
  skipped like the reader of a skipped step.
- **Rerun and cancel.** A cell address reruns or cancels that cell; the matrix step's own name
  reruns every cell (`pl step rerun` prints the first) or cancels every cell in flight. A cell a
  cascade cancelled can be rerun like any other.
- **Blocking** works on the matrix step's name and holds all its cells; a cell can't be blocked on
  its own.
- **History.** `pl step history <pipeline>/<step>` of a matrix step lists its cells' attempts; a
  cell's own name lists only that cell.

Health (`pl pipeline list`):

| Status | Meaning |
|---|---|
| `Healthy` | nothing running; the latest settled run succeeded |
| `Running (Healthy)` | a run is running; the latest settled run did not fail |
| `Running (Unhealthy)` | a run is running; the latest settled run failed |
| `Unhealthy` | nothing running; the latest settled run failed |
| `Idle` | no settled run and nothing running |

Cancelled and superseded runs are ignored; skipped steps never count as unhealthy.

What's running across all pipelines: `pl attempts` (`GET /api/attempts?status=active`, paged: see
[Lists and paging](#lists-and-paging)) lists every
waiting, scheduled or in-progress attempt by address (`<pipeline>#<run>/<step>@<attempt>`);
`pl input list` (`?status=waiting`) only the ones waiting for input.

## Where the time goes

`pl run critical-path <pipeline> [--from <run> | --since-version <v>] [--to <run>]` (default: the latest
20 runs; `--since-version` starts at the first run on that pipeline version) shows each
run's critical path and each step's part in it:

```
RUN  STATUS     PATH   IDLE  INPUT  CRITICAL PATH
#61  Succeeded  3m28s  -     -      source 7s → build-cli 2m08s → publish-images 20s → deploy-beta 18s → …

STEP          ON PATH  TOTAL   SHARE  AVG WHEN ON  WAIT
build-server  6/20     26m43s  28.7%  4m27s        2m08s
build-cli     9/20     20m32s  22.1%  2m17s        4m19s
```

- A stage is a barrier, so its critical step is the one that finished last. It is charged from the
  stage's first attempt to that finish; **WAIT** is the part before the step's first attempt started
  (scheduling, image pull, pod start).
- Automatic retries count toward their stage (`test×2`); a later rerun of a step doesn't, and is
  noted. Time between stages (a held run, a later `continue`) is **IDLE**, charged to no step.
- Time a step waits for its [external inputs](pipeline-reference.md#steps) (a visual-regression verdict, a person's
  answer) is **INPUT**, charged to no step either: a stage's critical step is the one that finished
  last once its waiting is taken out, so a parallel step that ran longer is charged instead.
- **LEAD** is the time before a run's first step: from the push (GitHub's push time, when the webhook
  carried it) or from when the server noticed the new commit, through *detect* (push → webhook or
  poll), *check* (branch head read and the config commit applied, a reconcile included), *map* (the
  map-trigger Job) and *start* (→ the first stage's attempts). Automatic runs only; it is recorded on
  the run as `trigger.origin`.
- **AVG OVERHEAD** is the average part of a step's time on the path spent outside its step container
  once it was picked up (WAIT is not in it; a preflight is), over the runs that recorded it. An attempt's time splits
  into *queued* (created → picked up), *preflight* (the step's preflight Job, when it has one), *input*
  (waiting for its external inputs; not drawn in the UI's phase bar), *pod start* (Job submitted, pod scheduled, sandbox up), *fetch*
  (the init container downloading the step binary and input), *image* (pulling and starting the step's
  image), *active* (the step container), *notice* (until the server saw the pod finish) and *collect*
  (logs and result). Attempts from before these
  timings were recorded show `-`. The API returns them as `phases` on step history and run steps.
- `--step <name>` also lists the runs that step was on the critical path in. Only succeeded runs are
  reported unless `--all`. `--json` gives the whole report (`GET …/runs/critical-path`).

In the UI, the overview's status card shows the median critical path of the latest 20 runs and
links to `/pipeline/<id>/critical-path`: the same report for the last 20, 50 or 100 runs, or since a
version.

## Step reliability

`pl pipeline reliability <pipeline> [--runs <n>]` reports how reliable a pipeline's steps were, from
their attempts, for any step and not only tests:

```
Covers runs #12..#111 (100 of the latest 100, 2026-08-02 10:04:11 to 2026-10-30 18:22:40).
Failed for no real reason: 3 of 82 settled runs (3.7%): #110, #98, #91; retries absorbed 2 more.

STEP          ATTEMPTS  FAILED  RATE   OWN  INFRA  TIMEOUT  FLAKY  REPRODUCED  UNVERIFIED  LATEST/USUAL
beta-test     96        9       9.4%   8    1      0        3      2           3           above usual (40.0% vs 5.8%)
build-server  90        2       2.2%   0    2      0        0      0           0           0.0% vs 2.5%
```

It only reports: nothing fails, holds or retries on these numbers, and no pipeline can gate on them.

- **The window.** The latest 100 runs (`--runs`, at most 500), whatever their status. The first line
  says which runs and dates that is. Retention limits how far back it reaches: with fewer runs than
  asked for and older ones gone, the report says retention removed them.
- **Failure rate.** Failed attempts over attempts that succeeded or failed. An attempt a person
  declined, one the scheduler failed without running, and skipped, cancelled and obsolete attempts
  aren't outcomes of the step and don't count. A high rate alone is no defect: a test or validation
  step should fail on real problems, so the rate is shown without a verdict.
- **Above usual** compares a step with itself: at least 3 of its latest 10 attempts failed, and their
  rate is at least 25 points above the rate of the attempts before them. A step needs 20 attempts for
  this, and one that always fails often stays usual.
- **Own, infra, timeout.** *Own* means the step ran and reported a failure, an invalid output or an
  unexpected exit code. *Infra* means the platform around it failed: the pod, image pull, the
  download into the pod, the result upload, an out-of-memory kill, a lost Job or a launch that didn't
  work. *Timeout* is `timeoutSeconds` passing.
- **Flaky, reproduced, unverified** split a step's own failures by what happened when the same
  execution ran again. Two attempts are the same execution with the same code, step definition,
  config snapshot and input. *Flaky*: it also succeeded, in a retry, a step rerun or another run.
  *Reproduced*: it failed again and never succeeded. *Unverified*: it never ran again, which is why
  most failures of a pipeline nobody reruns land here. A file in the input is compared by content, so
  the same file from another run matches; answers to external inputs are part of the input, so a
  changed answer is a different execution.
- **Failed for no real reason** is the chance a run fails for no real reason, as observed: of the
  runs that succeeded or failed, the share a flaky, infra or timeout failure stopped, whether or not a
  rerun then rescued them. A failure a step's `retries` covered didn't stop the run, and shows as
  *absorbed*. Cancelled, superseded and running runs don't count.

The numbers have limits:

- A flaky failure nobody reran isn't seen, so the rate is a lower bound.
- Same input doesn't mean same world. A deploy that failed until someone fixed the cluster, or an
  image tag that moved under the same step definition, reads as flaky.
- Timeouts count as infrastructure, though a step can hang by itself. Check the logs when `TIMEOUT` grows.

In the UI, `/pipeline/<id>/reliability` shows the same report for the last 50, 100 or 500 runs. `--json`
gives the whole report (`GET …/reliability`).

## Lists and paging

Every list the API answers is paged by offset: the request takes `offset` (default 0) and `limit`, and
the answer is a slice `{ items, offset, limit, totalCount }`. A bad `offset` or `limit` (not an
integer, negative, a `limit` under 1 or over the list's maximum) is a 400 naming the field and its
range. In the OpenAPI document each paged operation carries `x-olve-paged` with its limits. Each list
has a fixed order on fields that never change, ties broken by id, so a page holds the same items until
the list itself changes; every item has an `id`.

| List | Order | Default / max `limit` |
|---|---|---|
| `GET /api/pipelines` | id (a name follows the manifest, so it can change; `pl` and the UI show them by name) | 100 / 500 |
| `GET /api/attempts?status=active\|waiting` | created, then id | 100 / 500 |
| `GET /api/environments` | pipeline id, environment, step | 100 / 500 |
| `GET /api/pipelines/{id}/runs[?pushSha=]` | run number, newest first | 50 / 500 |
| `GET /api/pipelines/{id}/runs/{n}/attempts`, `…/ci/runs/{n}/attempts` | step, attempt number, then id | 100 / 500 |
| `GET /api/pipelines/{id}/runs/{n}/steps/{step}/attempts` | attempt number, then id | 100 / 500 |
| `GET /api/pipelines/{id}/steps/{step}/history` | run number, then attempt number, newest first | 50 / 500 |
| `GET /api/pipelines/{id}/blocked-steps` | step name | 100 / 500 |
| `GET /api/pipelines/{id}/availability` | newest first | 100 / 500 |
| `GET /api/pipelines/{id}/config/history` | snapshot number, newest first | 100 / 500 |
| `GET /api/pipelines/{id}/secrets` | name | 100 / 500 |
| `GET /api/pipelines/{id}/ci/pulls?state=open\|closed` | pull request number, newest first | 50 / 500 |
| `GET /api/pipelines/{id}/environments/{env}/deployments` | start, newest first | 20 / 500 |

A list that changes while it is read page by page shifts its items: one added before the current
offset pushes the next page's first item back into view, so it comes twice; dedupe by `id`. (One
removed before the offset pulls an item past the next page's start; read again if that matters.) `pl`'s
`--all` and the web UI read every page this way. In TypeScript, `pageAll` from
`@olivervea/typespec-csharp/paging` does it for any generated client.

## Live events

`GET /api/events[?pipeline=<id>]` is a server-sent event stream (needs a session, like other reads) of
small change notices: `run`, `attempt`, `version`, `blocked`, `binding`, `pipeline`, `config`,
`pending`, `queued`, `secrets`, `poll`, each with the
pipeline id and just enough to know what to reload (shapes: the `ChangeEvent` events of the OpenAPI document, `/docs/openapi.json`).
A UI or script re-fetches on each notice instead of polling:

```
GET /api/events?pipeline=<id>          Authorization: Bearer <token>
event: attempt
data: {"pipelineId":"…","run":12,"step":"build","attempt":1,"status":"in-progress"}
id: 1761131820000-42
```

Every connection starts with `hello`; a reconnect whose `Last-Event-ID` is stale, or from before a
restart, gets `resync` (refetch everything, nothing is replayed). `ping` arrives every 15 s while
idle. Open the stream before loading the page's data, so nothing falls between the two.
`pl watch [<pipeline>]` prints the events, and `pl wait` uses them.

A running attempt's log streams from `GET …/runs/<n>/steps/<step>/logs/stream[?attempt=]`: `log`
events carry new text (`reset: true` means replace what you have, e.g. when the step container
takes over from the init container), and `end` carries the final status. The server re-reads the
pod log every 2 s, so this is "live" to within a couple of seconds.

## How a step runs

Each attempt is a Kubernetes Job in the instance's runner namespace, under the runner hardening
(gVisor runtime class, Pod Security baseline, NetworkPolicy):

1. **Init container** (`harness-base`, a 2.4 MB static busybox image with a bundled glibc loader)
   downloads the version's compiled binary (a zstd- or, from older SDKs, gzip-compressed tar) and the attempt's `input.json` through
   pre-signed URLs into a shared `/olve` volume. A step that declares config gets its entries of the
   run's effective config in `input.json` under `$config` (`ctx.config`).
2. **Step container** — the step's declared image — runs
   `/olve/lib/ld-linux-x86-64.so.2 --library-path /olve/lib /olve/step run <step>`. That works on
   debian, Alpine (musl), kaniko and distroless images; child processes use the image's own libc and
   tools. `TMPDIR=/olve/tmp`.
3. The harness validates the input, calls the handler, validates the output strictly, and uploads
   `output.json` + output files as `result.tar.gz` through a pre-signed PUT.
4. The service unpacks it into storage under `runs/<pipelineId>/<run>/<step>/<attempt>/` and keeps
   the pod log there too.

The step gets env vars `OLVE_RUN`, `OLVE_ATTEMPT`, `OLVE_RUN_ID`, `OLVE_PIPELINE`,
`OLVE_VERSION_STAMP`, its declared secrets (same names), and pre-signed URLs for the files in its
input. Its deadline (`activeDeadlineSeconds`) is the step's `timeoutSeconds` (default 3600, max
21600) plus a startup grace. Repo code never runs in the service. If the service restarts — for
example because a step just redeployed it — it reattaches to running Jobs by name and collects them.

Harness exit codes in a failed attempt's reason: `1` handler threw, `65` input invalid, `66` output
invalid, `74` result upload failed, `78` pipeline invalid, `130`/`143` cancelled or deadline. Full
contract: [src/sdk/README.md "Harness contract"](https://github.com/OliverVea/Olve.Pipelines/blob/main/src/sdk/README.md#harness-contract-service--step-binary).

## Storage

Each instance has its own Garage (S3-compatible) bucket:

```
versions/<pipelineId>/builds/<sha>/step.tar.gz      compiled binary per config commit
versions/<pipelineId>/<n>/manifest.json             one manifest per version
runs/<pipelineId>/<run>/run.json                    the run, its attempts and the deployments they made
runs/<pipelineId>/<run>/<step>/<attempt>/output.json
runs/<pipelineId>/<run>/<step>/<attempt>/files/…    a directory ref dir/ is stored as dir.tar
runs/<pipelineId>/<run>/<step>/<attempt>/log
runs/<pipelineId>/<run>/_failure/<handler>/<id>/    failure-handler input + log
```

A file reference carries its full address (`{ run, step, attempt, path, sha256 }`), so continues and
reruns reuse earlier outputs without copying them. `pl step file` downloads one stored file
(`GET /api/pipelines/{pipelineId}/runs/{number}/steps/{step}/files/{path}?attempt=<n>`; a directory
ref downloads as a tar). It is the one read outside the OpenAPI document, which has no binary bodies.

## Environments

A step that declares [`env`](pipeline-reference.md#steps) (`env: "prod"`) is a deploy to that
environment. Each attempt of it that starts deploying (its Job runs, past any preflight) is recorded
as a **deployment**: the run and attempt, the run's pinned version and config snapshot, the commit
(the input's `source.sha`, else the branch head the push fired for, which a `pl run rerun` with the
same input keeps), the step's input as it ran (image digests, the source tree the chart comes from),
its output and links, when it started and finished, and its **outcome**:

| Outcome | The attempt |
|---|---|
| `in-progress` | is running: the environment may be part-way to its build |
| `succeeded` | succeeded: the environment got its build |
| `failed` | failed or timed out after it started |
| `cancelled` | was cancelled after it started |
| `lost` | its Job vanished (a server restart found it gone) or its pod was evicted |

An attempt that ends before it starts deploying (it could not launch, was cancelled while scheduled
or waiting, or its preflight failed) touched nothing and is not recorded; neither is one whose handler
skipped. A deployment is kept in its run's `run.json` and goes when the run does.

```sh
pl env list [--pipeline <pipeline>] [--full]                    # what each environment of each pipeline runs now, and its state
pl env history <pipeline> <env> [--limit n] [--offset n] [--all] [--full]   # the environment's deploy attempts, newest first, with their outcome
```

What an environment runs now is its newest **successful** deployment by finish time, one per deploy
step: a rerun of an older run's deploy counts from when it ran. Its **state** comes from its newest
attempt:

- `ok`: the newest attempt succeeded;
- `deploying`: an attempt is running;
- `unknown`: the newest attempt failed, was cancelled or was lost, so the environment may run the
  last good build, the attempted one, or a mix. Only a later successful deploy to it clears this.

`pl env list` shows the state, the last successful deployment and, in ATTEMPTED, the newer attempt
with its outcome; an environment that never had a successful deploy shows only its newest attempt.
STAGE is the [stage](pipeline-reference.md#stages) the step ran in, when the pipeline names it. The
API is `GET /api/environments` (each row is the last successful deployment, else the newest attempt,
with `state` and `attempted`) and `GET /api/pipelines/{pipelineId}/environments/{env}/deployments`
(every attempt, with `outcome`).

`pl env history` and its API list the attempts newest first by when they **started** deploying, then
by run and attempt, so an attempt keeps its place when it finishes. They come in slices: `limit`
attempts (default 20, 1 to 500) from `offset` (default 0), answered as `{items, offset, limit,
totalCount}`; `pl` prints the next page's `--offset` below the table. A newer attempt that starts
between two reads shifts the later slices by one, so the same attempt can come twice: each record's
`id` (its attempt's id) tells them apart, and `--all` reads every slice and keeps each attempt once.
A record's input can be hundreds of kilobytes. Both operations take `view=summary`, which leaves out
`input` and `output` (also on `attempted`) and keeps the rest, including `images`, the tags of the
images the attempt deployed; the default is `view=full`. `pl` asks for the summary, and `--full`
for everything: with `--json` the full records, in the table each attempt's input and output below
it.

## Retention

A run is deleted only when it is **both** older than the instance's `Retention:MinRunAgeDays`
(default 183 days) **and** not among its pipeline's `Retention:KeepLatestRuns` newest runs (default
20); a running run never is. An instance's operator may set other values (see
[Running an Instance](self-hosting.md#server-configuration)). Its outputs, files, logs and failure-handler objects go with
it. A compiled binary is kept while the active/draining version or any retained run uses it, and
deleted 7 days after that. Leftovers (objects of deleted runs, stale result archives, URL Secrets,
leaked step Jobs) are swept too. Step and build Jobs are deleted a day after they finish (their logs and outputs are in storage).

Those three thresholds are the instance's defaults. A pipeline sets its own in its definition
(see [`retention`](pipeline-reference.md#retention)):

```ts
export default pipeline({ name: "my-app", input: M.DeployRequest, retention: { keepLatestRuns: 50, minRunAgeDays: 30 } })
```

The policy in force is the one in the pipeline's active version; a field left unset keeps the
instance's value.

Runs that hold a successful [deployment](#environments) are the builds an environment can go back
to, so a pipeline's `retention` can't shorten their life below the instance's thresholds: such a run
is kept while newer than the instance's age threshold **or** among its pipeline's newest runs by the
instance's count (183 days and 20 runs by default), or longer if the
pipeline's `retention` says so. The run of what each environment runs now is never deleted, and
neither is the run of a newer attempt that did not succeed (an environment in state `unknown`), so
what was attempted there stays visible.

Retention runs 2 minutes after start-up and then daily, and is a **dry run by default**: it logs
what it would delete. An operator turns it on with `Retention__DryRun=false`; every threshold is a
`Retention:*` setting (see [Running an Instance](self-hosting.md#server-configuration)).

## See also

- [Blocking Steps](blocking-steps.md) — hold runs at a step
- [Rolling Back](rollback.md) — put older builds back into the environments
- [Binding, Reconcile & Versions](binding-and-reconcile.md) — where versions come from
- [Troubleshooting](troubleshooting.md)
