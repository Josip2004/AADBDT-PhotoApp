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
| `e2e/auth-infrastructure.test.mjs` | Steps 9A.2 and 9A.4: password sign-in and authorization unchanged, external sign-in disabled, external cookies ignored, credentialed CORS only for the frontend origin; the external sign-in endpoints refuse wrong Origin, content type and bodies, and answer 401 without a valid external cookie |
| `e2e/safety.test.mjs` | Negative tests: wrong or missing configuration must be refused |
| `e2e/check-api-target.mjs` | Run before every suite: proves the running API uses the disposable database and the run's uploads folder |
| `e2e/lib/safety.mjs`, `e2e/lib/env.mjs` | The shared fail-closed guard and helpers |
| `e2e/seed-browser.mjs`, `e2e/capture-server.mjs` | Manual browser check: seed users and a download capture server |
| `harness/activation-tests.cs` | Activation inside upload transactions and Observer isolation, using the real services. Also applies the migrations (`--migrate-only`) |
| `harness/auth-infrastructure-tests.cs` | Steps 9A.2–9A.3: the real authentication setup in memory with fake Google/GitHub credentials — provider enablement rules, default schemes, cookie and PKCE settings, failing callbacks, the Google and GitHub identity adapters with fake provider answers, external identity claims, the single-use state store and the request guard; from Step 9A.4 the real start endpoint and every check of the external sign-in POST endpoints that happens before the database. No database (its DbContext points to a host that cannot resolve), no files, and every provider request goes to a fake provider inside the process |
| `harness/external-login-tests.cs` | Steps 9A.3–9A.4: `ExternalLoginService` against the disposable database — registration with each package, returning users, linking with password and lockout, refused emails, concurrency and rollback; then the real external sign-in endpoints over HTTP on 127.0.0.1 with a fake Google/GitHub inside the process: bearer tokens, roles, the state reservation under concurrency, expiry, cancellation, failures, activity logs and secrets. Same guard as `activation-tests.cs` |
| `harness/storage-tests.cs` | Step 9B.2: storage keys (`PhotoFileNames`), the `LocalPhotoStorage` contract (byte-equal save/read, missing read = null, missing delete = no-op, invalid keys, never overwrite, stream ownership, cancellation, failure mapping, links and junctions, the upload temp folder) in a folder inside the suite's uploads folder; then the real `PhotoUploadService` against the disposable database with a failing test storage: only the files the upload created are deleted, a cleanup failure never hides the original error, cancellation still cleans up, no row, quota or temporary file is left. Same guard as `activation-tests.cs` |
| `harness/storage-config-tests.cs` | Step 9B.3: `Storage:Provider` (missing = Local, case and spaces, empty, S3 refused until Step 9B.4, unknown values never echoed, no silent fallback), the Factory Method (`PhotoStorageCreator` / `LocalStorageCreator` create one `LocalPhotoStorage` behind all four interfaces, nothing written at startup), `PhotoStorage:RootPath` (default, relative, absolute, precedence appsettings.json < environment < command line, invalid values) and the temp folder rules. Also starts `tests/output/api-build` with wrong storage settings and checks that it stops at startup. No database: Production environment and a connection string to 127.0.0.1 port 1. Files only in its own new folder |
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
bash tests/scripts/run-tests.sh           # all: safety ... storage-config-harness, s3-config-harness, s3-contract-harness
bash tests/scripts/run-tests.sh 8b        # or only some suites
bash tests/scripts/test-env.sh teardown   # stops the container (Docker removes it)
```

`run-tests.sh` gives every API suite a fresh database (drop, migrations, `seed.sql`), its own uploads
folder with the seed files, an empty `uploads-<suite>-temp` folder for temporary upload files
(`PhotoUpload__TempPath`; it must be empty again when the suite ends), and its own test API process, which it stops afterwards. Results are in
`tests/output/<run>/results-<suite>.txt`. Expected result (2026-12-03):

| Suite | Result |
|---|---|
| safety | 64 passed, 0 failed |
| 8a | 119 passed, 0 failed |
| 8b | 145 passed, 0 failed |
| 8c | 80 passed, 0 failed |
| 8e | 114 passed, 0 failed |
| 9a | 67 passed, 0 failed |
| harness | 33 passed, 0 failed |
| auth-harness | 124 passed, 0 failed |
| storage-harness | 217 passed, 0 failed, 1 skipped (symbolic links need Developer Mode or administrator rights) |
| storage-config-harness | 121 passed, 0 failed (Step 9B.3; 6 checks reworded for S3 in Step 9B.4, same count) |
| s3-config-harness | new in Step 9B.4; not run yet (no database, no S3 service) |
| s3-contract-harness | new in Step 9B.4; not run yet (in-memory fake S3 client, no network) |
| s3-harness | new in Step 9B.4; not run yet (needs the S3 test service) |
| s3-api-harness | new in Step 9B.4; not run yet (needs the S3 test service and a fresh database) |

Storage is always Local in tests: the test API is started with `Storage__Provider=Local`, and `run-tests.sh` fails
a suite if the API log does not say `Photo storage provider: Local`.

### S3 (Step 9B.4)

The S3 suites never use AWS. `s3-config-harness` and `s3-contract-harness` need no service at all. `s3-harness`
and `s3-api-harness` use a second disposable container, created for the active run:

```bash
bash tests/scripts/s3-env.sh setup        # photoapp-regression-s3 on 127.0.0.1:5436, bucket photoapp-regression-test
bash tests/scripts/run-tests.sh s3-harness s3-api-harness
bash tests/scripts/s3-env.sh teardown     # before test-env.sh teardown (which refuses while S3 is recorded)
```

- The image is fixed in `lib.sh` (`S3_IMAGE`, pinned by digest). It is empty until an image is approved, and
  `s3-env.sh setup` refuses to run without it.
- Credentials are synthetic and new for every run (`photoapp-test-<random>` and a random secret). They are kept
  only in the active record `tests/output/current-s3.env`. Teardown archives the record as `<run>/s3.env` without
  them.
- The container is attached only to a new bridge network (`photoapp-regression-s3-net`, labelled with the run)
  with IP masquerading disabled, and uses DNS `127.0.0.1`. (Docker Desktop does not publish ports of a container
  whose only network is `--internal`; this was verified in Step 9B.4.) It runs as a non-root user with all
  capabilities dropped and `no-new-privileges`, the MinIO console is off, and it is published only on
  `127.0.0.1:5436`.
  - Setup checks the network options and the container settings directly, and that only `127.0.0.1:5436` exposes
    the service.
  - A `postgres:17` probe on the same network must reach the S3 container, and an external name must not resolve.
    Outbound TCP to public addresses is only recorded.
- **Accepted limitation, not network isolation:**
  - Docker Desktop on this machine permits outbound TCP connections from the test network despite disabled IP
    masquerading (verified in Step 9B.4). External DNS resolution failed in the tested configuration.
  - DNS restrictions are not a complete outbound security boundary.
  - This configuration is for disposable local university testing only, not a production security recommendation.
  - The container has no real AWS credentials, production data or real upload files: only synthetic credentials and
    the run's test objects.
  - If a check fails, setup records sanitized diagnostics, removes only what it created, and stops; there is no
    automatic fallback.
- The application assumes the bucket belongs to it alone: nobody else may write to it or delete from it (see
  `S3PhotoStorage`). Known limits of that model:
  - Third-party replacement of objects is outside the supported ownership model. The clean-up after a failed save is
    a HEAD followed by an unconditional DELETE, which is not atomic.
  - An ETag-based conditional DELETE (`If-Match`) would reduce, but not remove, that window: a replacement with
    identical content can keep the same ETag. The tested MinIO (RELEASE.2026-11-23T00-10-37Z) ignored a wrong
    `If-Match` on DeleteObject and deleted the object (s3-harness probe, Step 9B.4). The application therefore does
    not use conditional DELETE.
  - A delayed PUT that completes after the ownership check, or a failed clean-up, can leave an orphan object.
  - PostgreSQL and S3 do not share an atomic transaction.
- The harnesses accept only `http://127.0.0.1:5436`, the bucket `photoapp-regression-test` and keys of that form.
  They check the S3 client's resolved endpoint and a marker object holding this run's id before the first real
  request. They remove every `AWS_*` variable, point `AWS_CONFIG_FILE` and `AWS_SHARED_CREDENTIALS_FILE` to files
  that do not exist, and disable EC2 instance metadata.
- `s3-env.sh verify` and every S3 suite compare the container's full id, name, image and its only port binding
  (`127.0.0.1:5436`) with the run's record.

The application's S3 settings are documented in `backend/PhotoApp.Api/Photos/Storage/S3StorageCreator.cs`. Credentials
come from environment variables (`Storage__S3__AccessKeyId`, `Storage__S3__SecretAccessKey`) or user secrets, and
are refused in appsettings files.

External sign-in is always off in tests: the test API is started with `ExternalAuth__Enabled=false`, and
`check-api-target.mjs` refuses to run a suite unless `GET /api/auth/external/providers` returns `[]`. The
auth harness uses fake credentials and stops every provider request inside the process, so no test ever
contacts Google or GitHub or reads real client secrets.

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

## Google/GitHub frontend checks (Step 9A.5)

| File | What it is |
|---|---|
| `frontend/external-auth.test.mjs` | Offline logic tests of the React modules for external sign-in (status handling, callback address, providers, activity labels, source rules). No browser, server or database. |
| `e2e/mock-external-api.mjs` | A **fake** PhotoApp API for a browser check of the external sign-in screens. Not the real API and no real provider: results show frontend behaviour only. |

```bash
node --experimental-strip-types --test tests/frontend/external-auth.test.mjs
node tests/e2e/mock-external-api.mjs 5198 http://localhost:5173   # only for the manual browser check
```

Neither is part of `run-tests.sh` (the nine automated suites are unchanged). Real Google and GitHub sign-in is
checked only in Step 9A.6.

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
