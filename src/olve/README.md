# olve: the shared sign-in of the Olve CLIs

`olve` owns one sign-in at the central Dex (`https://auth.ovea.pro/dex`, beta
`https://auth-beta.ovea.pro/dex`) and keeps it in `~/.olve/session.json`. `pl`, `vr`, `wkvm` and the
other Olve CLIs read that session for every instance that signs in through the central Dex. An instance
with a bundled Dex keeps its CLI's own per-profile login (`pl login`, `vr login`, ...), unchanged.

```bash
olve login                                         # the only issuer the session knows, else prod's; browser, or the device flow over SSH
olve login --issuer https://auth-beta.ovea.pro/dex # beta's, when the session knows both
olve status                                        # who, where, which services it covers
olve token --audience olve-webkvm                  # an access token for one service, e.g. for curl
olve logout                                        # forget the sign-in (the services seen stay)
olve update                                        # this olve, from the server of the CLI beside it
olve update --all                                  # every Olve CLI on this machine, then olve
```

## Updating

- **olve has no server of its own.** Each service with a CLI serves the `olve` built from its own commit
  at `/download/olve-<platform>`, and its install script puts it beside its CLI. So **olve updates from
  the server of the CLI installed beside it**: `olve update` runs that CLI's `update --olve-only` (the
  first of `pl`, `vr`, `wkvm` in olve's own directory), which downloads olve from the instance the CLI
  is set up for (its selected profile, `--url`, or its URL variable). With no CLI beside it, olve says
  so; reinstall it with a service's install script.
- **A CLI's `update` also updates olve.** `pl update`, `vr update` and `wkvm update` replace their own
  binary and then the `olve` beside it (`updateOlveBeside`), so olve never lags the CLI it came with.
  A byte-identical olve is left alone; a server that has no olve yet leaves it alone with a note.
- **`olve update --all`** runs `update` of every Olve CLI it finds (`OLVE_CLIS` in `src/update/`, in
  olve's own directory, the install script's default directory, or on `PATH`; a binary whose
  `--version` isn't `<name> <version>`, like another tool of the same name on `PATH`, isn't one), each from the server
  it is set up for, then updates olve. It prints one line per CLI: `old -> new`, `already current`, or
  the error, carries on past a failure and exits 1 if any failed. CLIs not installed are skipped.
- **A new CLI** adds its name to `OLVE_CLIS` and gives its `update` the `--olve-only` flag and the
  `updateOlveBeside` call (see WebKVM's `src/cli/src/commands/update.ts`).
- On Windows a running exe can't be overwritten, so `replaceBinary` renames it aside
  (`<name>.<time>.old`) and removes old copies on the next update.

## How it works

- **One login, one refresh token per issuer.** `olve login` signs in with the public client `olve-cli`
  (loopback redirects `http://127.0.0.1:48690-48694/callback`, or `/device/callback`), asking for
  `openid profile email groups offline_access` and `audience:server:client_id:<service>` for every service
  seen on that issuer.
- **Services seen.** A CLI that meets an instance whose OIDC authority is a central Dex (the two above,
  plus any in `$OLVE_ISSUERS`, comma-separated) records the instance's client ID as seen on that issuer.
  If the login does not cover it yet (or there is none), the CLI's own `login` signs in again itself
  (`signIn` in `src/signin.ts`, the same flow as `olve login`), so the first sign-in to a new instance is
  one command: `wkvm --profile beta login`. Any other authority (a bundled Dex, a local one) keeps the
  CLI's own login.
- **Which issuer.** `olve login` signs in to `--issuer`, else `$OLVE_ISSUER`, else the only issuer the
  session knows, else prod's central Dex; the hints the CLIs print name `--issuer` only when it is needed.
- **Help.** `--help` and `-h` print the help and do nothing else, on every command.
- **A token per service.** No service is handed the login's token. A service gets an access token minted
  by a refresh narrowed to its audience, so its `aud` is `[<service>, olve-cli]` (Dex always adds the
  client that asked). Tokens are cached per service and re-minted a minute before they expire.
- **Concurrency.** Every refresh holds the `session.lock` directory beside the file across read, request
  and write: the refresh token rotates, so two CLIs refreshing with the same one would fail. A lock older
  than a minute is taken over.
- **Refused services.** Before the login, `olve` checks each seen service with Dex (an authorization
  request is refused before the user sees anything when a peer is unknown or doesn't trust `olve-cli`)
  and leaves refused ones out with a warning.
- **A refused session is kept, not wiped.** Dex keeps one `olve-cli` refresh token per account: signing in
  again elsewhere, or approving one device sign-in twice (the link and the QR code), deletes the one this
  session holds. When Dex refuses a refresh, the login stays with `refused` set (Dex's reason and when):
  tokens minted before still work until they expire, `olve status` and the CLIs say what happened and what
  to run, and a CLI's own `login` signs in again. A refusal for one service only (`invalid_scope`) drops
  that service and keeps the rest. Right after a sign-in, `olve` mints one service's token, so a session
  Dex already refuses fails at login rather than at the first command.
- **The file.** Owner-only (`0600`, directory `0700`), `$OLVE_HOME` overrides `~/.olve`, versioned by
  `schema`; a CLI refuses a file written by a newer `olve` rather than overwrite it.

For a service to be covered, the central Dex lists its client with `trustedPeers: [olve-cli]`.

## Where it lives

The source of truth is `src/olve/` in Olve.Template.Api. A service that has a CLI carries an exact copy
at the same path: its CLI imports `src/olve/src/session/`, and its image builds `olve` beside its own
CLI and serves it from the same download endpoint, so its install scripts install both. Sync a change
by copying the folder; don't edit a copy in a service. `dotnet new` leaves the folder out, since a
new service has no CLI yet.

## Develop

```bash
bun install
bun run typecheck && bun test       # tools/check.sh runs these where src/olve/ exists
bun run build                       # ../../artifacts/cli/olve
```

`test/dex.test.ts` runs against a real Dex when `OLVE_TEST_DEX` is its issuer, e.g.
`docker run -p 5556:5556 -v $PWD/dex.yaml:/etc/dex/config.yaml dexidp/dex:v2.45.1 dex serve /etc/dex/config.yaml`
with this `dex.yaml`:

```yaml
issuer: http://127.0.0.1:5556/dex
storage: { type: sqlite3, config: { file: /tmp/dex.db } }
web: { http: 0.0.0.0:5556 }
oauth2: { skipApprovalScreen: true }
connectors: [{ type: mockCallback, id: mock, name: Mock }]
staticClients:
  - { id: olve-cli, name: olve, public: true, redirectURIs: [http://127.0.0.1:48690/callback, /device/callback] }
  - { id: svc-a, name: A, public: true, redirectURIs: [http://127.0.0.1:9/callback], trustedPeers: [olve-cli] }
  - { id: svc-b, name: B, public: true, redirectURIs: [http://127.0.0.1:9/callback], trustedPeers: [olve-cli] }
  - { id: svc-c, name: C, public: true, redirectURIs: [http://127.0.0.1:9/callback] }
```

then `OLVE_TEST_DEX=http://127.0.0.1:5556/dex bun test`. Dex v2.46.0 and v2.46.1 hang the token endpoint
on the second refresh with sqlite or memory storage (dexidp/dex#5017), so they fail this test.
