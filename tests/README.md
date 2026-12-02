# PhotoApp tests

Automated API regression tests, a C# harness for the activation and Observer logic, and helpers for a
manual browser check. Everything runs against a **disposable** PostgreSQL container and writes only into
`tests/output/` (ignored by Git). The real database (`photoapp_db` in `photoapp-postgres` on port 5434)
and the real `backend/PhotoApp.Api/uploads` folder are never used.

## What is here

| Path | What it is |
|---|---|
| `e2e/admin.test.mjs` | Step 8A: admin API — users, packages, photos (Command pattern), authorization, old text-only photos |
| `e2e/activity.test.mjs` | Step 8B: activity logging (Observer), upload history, daily limits, package activation, author consistency |
| `e2e/statistics.test.mjs` | Step 8C: user statistics endpoint |
| `e2e/integration.test.mjs` | Step 8E: anonymous, registered-user and admin workflows; downloads checked byte for byte and pixel by pixel |
| `e2e/safety.test.mjs` | Negative tests: wrong or missing configuration must be refused |
| `e2e/check-api-target.mjs` | Run before every suite: proves the running API uses the disposable database and the run's uploads folder |
| `e2e/lib/safety.mjs`, `e2e/lib/env.mjs` | The shared fail-closed guard and helpers |
| `e2e/seed-browser.mjs`, `e2e/capture-server.mjs` | Manual browser check: seed users and a download capture server |
| `harness/activation-tests.cs` | Activation inside upload transactions and Observer isolation, using the real services. Also applies the migrations (`--migrate-only`) |
| `fixtures/images/` | Synthetic 300x60 colour-patch images (PNG, JPG, BMP) generated for testing — not real photos |
| `fixtures/seed.sql` | Synthetic "existing data" loaded after the migrations (see below) |
| `scripts/` | `test-env.sh` (container), `run-tests.sh` (automated tests), `browser.sh` (manual check), `lib.sh` (shared checks) |

The API suites, the harness and the browser check are different things: the suites and the harness are
automated; the browser check is **manual** (a person uses the app in a browser). There are no automated
frontend unit tests.

## Requirements

**Platform: Windows with Git Bash only.** The shell scripts use `cygpath`, `netstat` and PowerShell
(`Start-Process`, `Stop-Process`) and have not been made to work on Linux or macOS.

Also needed: Docker Desktop, .NET 10 SDK, Node.js 22 (no npm packages are needed by the tests), and free
ports 5435 (test database), 5021 (test API) and, for the browser check, 5173 and 5199.

## Running

The scripts need the **system identifier of the real cluster**, so that they can prove they are not talking
to it. Read it once (read-only) and keep it in your shell only — it is machine-specific and is not stored
in the repository:

```bash
docker exec photoapp-postgres psql -U <your POSTGRES_USER> -d postgres -tAc "select system_identifier from pg_control_system()"
export PHOTOAPP_REAL_SYSID=<that number>
```

Then, from the repository root:

```bash
bash tests/scripts/test-env.sh setup      # new container photoapp-regression-pg on 127.0.0.1:5435 + API build
bash tests/scripts/run-tests.sh           # all: safety, 8a, 8b, 8c, 8e, harness  (about 6 minutes)
bash tests/scripts/run-tests.sh 8b        # or only some suites
bash tests/scripts/test-env.sh teardown   # stops the container (Docker removes it)
```

`run-tests.sh` gives every API suite a fresh database (drop, migrations, `seed.sql`), its own uploads
folder with the seed files, and its own test API process, which it stops afterwards. Results are in
`tests/output/<run>/results-<suite>.txt`. Expected result (2026-12-02):

| Suite | Result |
|---|---|
| safety | 63 passed, 0 failed |
| 8a | 119 passed, 0 failed |
| 8b | 145 passed, 0 failed |
| 8c | 80 passed, 0 failed |
| 8e | 114 passed, 0 failed |
| harness | 33 passed, 0 failed |

## Safety model

Nothing is trusted because of a name alone. Before every destructive database or file operation:

- **Fixed target.** Host exactly `127.0.0.1`, port exactly `5435`, database exactly `photoapp_regression_test`,
  container exactly `photoapp-regression-pg`. These are constants, not settings.
- **Recorded identity.** `test-env.sh setup` records the new container's ID and PostgreSQL system identifier in
  `tests/output/current-run.env`. Every check compares the live container ID, its port binding and the
  cluster's system identifier with the recorded values, and requires the identifier to differ from
  `PHOTOAPP_REAL_SYSID`.
- **Checked inside PostgreSQL.** Every SQL statement from the tests runs through the container ID (never the
  name) and is preceded, in the same transaction, by a check of `current_database()` and the system
  identifier; on a mismatch PostgreSQL raises an error and nothing runs. `DROP DATABASE` (which cannot run
  in a transaction) is preceded by the same check in the same `psql` call with `ON_ERROR_STOP`.
- **Synthetic login.** The container uses the login `photoapp_test` with a test-only password. The real
  database has no such role, so these credentials cannot authenticate there.
- **No fallback in the API.** The test API gets the disposable connection string and
  `POSTGRES_DB/USER/PASSWORD=guard_not_real`. The API's `.env` loader only fills variables that are not set,
  so the real `.env` can never be used. `check-api-target.mjs` then proves it: a marker row that exists
  only in the disposable database must come back from the API, and a sentinel file that exists only in
  the run's uploads folder must be downloaded byte for byte.
- **Migrations without the real .env.** `dotnet ef database update` is not used, because the API's
  design-time factory reads the real `.env`. The guarded harness applies the migrations instead.
- **Paths.** Upload, download and output paths must resolve inside `tests/output`; `..` escapes, absolute
  paths elsewhere, and symbolic links or junctions are refused.
- **Fail closed.** A missing or invalid value stops the script with exit code 2 before anything happens.
- **Processes.** Only processes started by the scripts are stopped, after checking their command line.

`e2e/safety.test.mjs` demonstrates the refusals (wrong host, port, database, container, login, container ID,
system identifier, traversal, junctions, missing settings) for the Node guard, the shell scripts and the
C# harness. It never attempts a destructive operation against the real database: configuration errors are
refused before Docker is contacted, and the only write probe is sent to the disposable container with a
deliberately wrong identity, so PostgreSQL refuses it.

## Synthetic fixtures

The original tests ran on a copy of a real database backup. They now use `fixtures/seed.sql` instead, which
recreates the same *kinds* of existing data with invented values:

| Seed data | Replaces | Used by |
|---|---|---|
| Photo 1: text-only, no owner, no file, no upload time, author `LegacyAuthor`, hashtag `legacy-seed` | the real old text-only photo | 8A (listing, sorting last, admin edit and delete), 8B (unchanged, search by author, no upload history), 8E (404 download) |
| Photos 2–6 of `seed.owner@example.invalid` (PRO, no password hash), with files; 2–4 have thumbnails, 5–6 do not | real uploaded photos 5 and 6 and their owner | 8A (fields, rejected requests leave photo 5 untouched, missing-file delete of photo 6, byte-identical download), 8B (thumbnail fallback for photo 5) |
| Upload history for photos 2–6, 30–26 days old | the Step 8B migration backfill | 8C ("existing user with backfilled uploads") |

All test users are created by the suites with `@test.local` addresses and the synthetic password `Test1234`.

### Changed assertions

Only values that came from the real backup were changed; the checks stay equally strict:

- 8B compared photo 1 with its real description and author. It now compares it with the seed values
  (`Legacy text-only photo|LegacyAuthor|null|null`), and the author searches use `legacyauthor` (lower case,
  still checking that the search ignores case) and `LegacyAuthor`.
- 8A, 8B and 8E refer to photos 1, 5 and 6 by ID as before; the seed gives these IDs the same properties the
  real rows had (text-only; stored file without thumbnail).
- 8C selects the existing user the same way (a user outside `@test.local` with upload history); the seed
  user now plays that role.
- The old suites accepted a connection string and folder names by text; they now import the shared guard
  (`lib/env.mjs`) instead. No behavioural assertion was removed or loosened, and the pass counts are unchanged.

## Manual browser check

> **Status:** `browser.sh`, `seed-browser.mjs` and `capture-server.mjs` were adapted from the Step 8D/8E
> browser-test helpers and syntax-checked (`bash -n`, `node --check`), but `browser.sh` itself has **not been
> executed** in this repository layout yet.

```bash
bash tests/scripts/browser.sh start   # fresh DB, test API, seed users, production build on http://localhost:5173
# ... check the app in a browser (users from e2e/seed-browser.mjs, password Test1234) ...
bash tests/scripts/browser.sh stop
```

To keep browser downloads out of your Downloads folder, run this in the browser console before downloading;
files then go to `tests/output/<run>/suite-browser/downloads-browser`:

```js
const click = HTMLAnchorElement.prototype.click
HTMLAnchorElement.prototype.click = function () {
  if (!this.download || !this.href.startsWith('blob:')) return click.call(this)
  fetch(this.href).then(r => r.blob()).then(b => fetch('http://127.0.0.1:5199/save?name=' + encodeURIComponent(this.download),
    { method: 'POST', headers: { 'X-Content-Type-Seen': b.type }, body: b }))
}
```

## Known limitations

- The Step 8B **migration backfill rehearsal** (migrating a copy of the real pre-8B database) is not part
  of this folder, because it needs the real backup. It stays with the backup kit outside the repository.
  These tests apply all migrations to an empty database instead.
- The browser check is manual. The Step 8D/8E browser results were recorded in the step reports.
- The scripts are written for Windows with Git Bash (they use `cygpath`, `netstat` and PowerShell to start
  and stop processes).
- Each run of the safety suite leaves one junction in its `tests/output/<run>/suite-safety-*` folder,
  pointing to a new, empty `%TEMP%\photoapp-safety-target-*` folder (the scripts never delete files).
  It is ignored by Git and harmless; remove it with `cmd /c rmdir <junction path>`, which removes only the
  link, not the folder it points to.
- `promote-admin` only works in the Development environment, so the test API runs as Development.
