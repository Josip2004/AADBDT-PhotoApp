// Negative safety tests: wrong, missing or dangerous configuration must be refused before anything happens.
// Nothing here writes to a real database. Configuration and path checks run without Docker. Live checks only
// ever contact the container recorded for this run, and the single write probe is sent to that disposable
// container with a deliberately wrong identity, so PostgreSQL itself refuses it.
import { spawnSync } from 'node:child_process'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import crypto from 'node:crypto'
import { pathToFileURL } from 'node:url'
import { OUTPUT, REPO, SafetyError, apiEnvironment, guardedPsql, readRunFile, resolveInside, validateConfig, verifyLive } from './lib/safety.mjs'

const realSysid = process.env.PHOTOAPP_REAL_SYSID
let pass = 0, fail = 0
const out = []
const check = (name, cond, detail = '') => { cond ? pass++ : fail++; out.push(`${cond ? 'PASS' : 'FAIL'}  ${name}${!cond && detail !== '' ? '  -> ' + String(detail).slice(0, 300) : ''}`) }
const section = name => out.push(`\n== ${name}`)
// Passes only if fn throws a SafetyError whose message matches the expected reason.
function refused(name, fn, reason) {
  try { fn(); check(name, false, 'was NOT refused') } catch (error) {
    check(name, error instanceof SafetyError && reason.test(error.message), error.message)
  }
}

const good = readRunFile()
const SAFETY_DIR = resolveInside(OUTPUT, process.env.SAFETY_DIR ?? '')
const rand = crypto.randomBytes(3).toString('hex')

// =====================================================================================
section('Configuration validation (no Docker or database access)')
check('the recorded run configuration is accepted', (() => { try { return validateConfig(good, realSysid) === good } catch { return false } })())
const bad = changes => ({ ...good, ...changes })
refused('host "localhost" is refused (must be exactly 127.0.0.1)', () => validateConfig(bad({ host: 'localhost' }), realSysid), /host must be exactly/)
refused('host 127.0.0.2 is refused', () => validateConfig(bad({ host: '127.0.0.2' }), realSysid), /host must be exactly/)
refused('port 5434 (the real database) is refused', () => validateConfig(bad({ port: '5434' }), realSysid), /port must be exactly 5435/)
refused('port 54350 is refused (must be exactly 5435)', () => validateConfig(bad({ port: '54350' }), realSysid), /port must be exactly 5435/)
refused('port " 5435" with a space is refused', () => validateConfig(bad({ port: ' 5435' }), realSysid), /port must be exactly 5435/)
refused('database photoapp_db (the real one) is refused', () => validateConfig(bad({ database: 'photoapp_db' }), realSysid), /database must be exactly/)
refused('database photoapp_regression_test2 is refused', () => validateConfig(bad({ database: 'photoapp_regression_test2' }), realSysid), /database must be exactly/)
refused('container photoapp-postgres (the real one) is refused', () => validateConfig(bad({ container: 'photoapp-postgres' }), realSysid), /container must be exactly/)
refused('the real login name "photoapp" is refused', () => validateConfig(bad({ user: 'photoapp' }), realSysid), /dedicated synthetic test login/)
refused('another password is refused', () => validateConfig(bad({ password: 'something-else' }), realSysid), /dedicated synthetic test login/)
refused('a missing container id is refused', () => validateConfig(bad({ containerId: undefined }), realSysid), /container id/)
refused('a short container id is refused', () => validateConfig(bad({ containerId: good.containerId.slice(0, 12) }), realSysid), /container id/)
refused('a missing system identifier is refused', () => validateConfig(bad({ sysid: undefined }), realSysid), /system identifier/)
refused('the real cluster identifier as the recorded one is refused', () => validateConfig(bad({ sysid: realSysid }), realSysid), /is the real cluster/)
refused('missing PHOTOAPP_REAL_SYSID is refused', () => validateConfig(good, undefined), /PHOTOAPP_REAL_SYSID/)
refused('an invalid PHOTOAPP_REAL_SYSID is refused', () => validateConfig(good, 'abc'), /PHOTOAPP_REAL_SYSID/)
refused('a run folder outside tests/output is refused', () => validateConfig(bad({ runDir: path.join(REPO, 'backend') }), realSysid), /outside/)
refused('a missing configuration is refused', () => validateConfig(undefined, realSysid), /missing run configuration/)

// =====================================================================================
section('Paths (traversal, absolute paths, links and junctions)')
refused('"../" traversal out of tests/output is refused', () => resolveInside(OUTPUT, '../fixtures/seed.sql'), /outside/)
refused('traversal hidden in the middle of a path is refused', () => resolveInside(OUTPUT, path.join(SAFETY_DIR, '..', '..', '..', 'e2e')), /outside/)
refused('the real uploads folder is refused', () => resolveInside(OUTPUT, path.join(REPO, 'backend', 'PhotoApp.Api', 'uploads')), /outside/)
refused('tests/output itself is refused (a subfolder is required)', () => resolveInside(OUTPUT, OUTPUT), /outside/)
refused('an empty path is refused', () => resolveInside(OUTPUT, ''), /empty path/)
// A junction inside tests/output that points to a new, empty folder outside it.
const outsideDir = path.join(os.tmpdir(), `photoapp-safety-target-${rand}`)
fs.mkdirSync(outsideDir)
const junction = path.join(SAFETY_DIR, `junction-${rand}`)
fs.symlinkSync(outsideDir, junction, 'junction')
refused('a junction inside tests/output pointing outside is refused', () => resolveInside(OUTPUT, path.join(junction, 'file.png')), /link or junction/)
refused('the junction itself is refused', () => resolveInside(OUTPUT, junction), /link or junction/)
check('a normal path inside tests/output is accepted', resolveInside(OUTPUT, path.join(SAFETY_DIR, 'ok.txt')) === path.join(SAFETY_DIR, 'ok.txt'))
check('nothing was written through the junction (the outside folder is still empty)', fs.readdirSync(outsideDir).length === 0)

// =====================================================================================
section('Live checks (only the recorded disposable container is contacted)')
check('the recorded container, cluster and database pass the live check', (() => { try { return verifyLive(good, realSysid) } catch (e) { return false } })())
refused('container name photoapp-postgres is refused before Docker is asked about it', () => verifyLive(bad({ container: 'photoapp-postgres' }), realSysid), /container must be exactly/)
refused('a different container id is refused', () => verifyLive(bad({ containerId: 'a'.repeat(64) }), realSysid), /container id differs/)
const wrongSysid = good.sysid.slice(0, -1) + ((Number(good.sysid.at(-1)) + 1) % 10)
refused('a different (valid) system identifier is refused by PostgreSQL', () => verifyLive(bad({ sysid: wrongSysid }), realSysid), /REFUSED: not the recorded disposable database/)
refused('a read query with the wrong identity is refused inside PostgreSQL', () => guardedPsql(bad({ sysid: wrongSysid }), 'SELECT 1'), /REFUSED: not the recorded disposable database/)
const probe = `safety_probe_${rand}`
refused('a write with the wrong identity is refused inside PostgreSQL', () => guardedPsql(bad({ sysid: wrongSysid }), `CREATE TABLE ${probe} (x int)`), /REFUSED: not the recorded disposable database/)
check('the refused write did not happen (no probe table)', guardedPsql(good, `SELECT count(*) FROM pg_tables WHERE tablename = '${probe}'`) === '0')
refused('a query naming the real database is refused', () => guardedPsql(good, 'SELECT 1', 'photoapp_db'), /does not exist|REFUSED/)

// =====================================================================================
section('API process environment (no fallback to the real database)')
const apiEnv = apiEnvironment(good, path.join(SAFETY_DIR, 'uploads'))
check('the API connection string is the disposable database with the test login',
  apiEnv.ConnectionStrings__PhotoApp === 'Host=127.0.0.1;Port=5435;Database=photoapp_regression_test;Username=photoapp_test;Password=photoapp_test_only_not_real')
check('POSTGRES_* are set to values that cannot work, so the .env fallback is never used',
  ['POSTGRES_DB', 'POSTGRES_USER', 'POSTGRES_PASSWORD'].every(k => apiEnv[k] === 'guard_not_real'))
check('the API storage root is inside tests/output', apiEnv.PhotoStorage__RootPath.startsWith(OUTPUT + path.sep))
// Step 9B.2: temporary upload files go to the suite's own folder inside tests/output, never into the storage root.
check('the API upload temp folder is inside tests/output and is not the storage root or inside it',
  apiEnv.PhotoUpload__TempPath.startsWith(OUTPUT + path.sep) && apiEnv.PhotoUpload__TempPath !== apiEnv.PhotoStorage__RootPath &&
  !apiEnv.PhotoUpload__TempPath.startsWith(apiEnv.PhotoStorage__RootPath + path.sep))
check('the API process selects local storage explicitly (Storage__Provider=Local)', apiEnv.Storage__Provider === 'Local')
check('external sign-in is disabled for the API process (no Google or GitHub requests)', apiEnv.ExternalAuth__Enabled === 'false')
refused('an API storage root outside tests/output is refused', () => apiEnvironment(good, path.join(REPO, 'backend', 'PhotoApp.Api', 'uploads')), /outside/)

// =====================================================================================
section('Test scripts refuse wrong or missing configuration')
const envWithout = (...keys) => Object.fromEntries(Object.entries(process.env).filter(([k]) => !keys.includes(k)))
const nodeImport = env => spawnSync(process.execPath, ['--input-type=module', '-e', `await import(${JSON.stringify(pathToFileURL(path.join(REPO, 'tests', 'e2e', 'lib', 'env.mjs')).href)})`], { encoding: 'utf8', env })
let r = nodeImport({ ...envWithout('PHOTOAPP_REAL_SYSID'), TEST_SUITE: '8a' })
check('a suite without PHOTOAPP_REAL_SYSID stops with exit code 2', r.status === 2 && /REFUSED: PHOTOAPP_REAL_SYSID/.test(r.stderr), `${r.status} ${r.stderr}`)
r = nodeImport({ ...envWithout('TEST_SUITE') })
check('a suite without TEST_SUITE stops with exit code 2', r.status === 2 && /REFUSED: TEST_SUITE/.test(r.stderr), `${r.status} ${r.stderr}`)

const script = path.join(REPO, 'tests', 'scripts', 'test-env.sh')
const runText = fs.readFileSync(path.join(OUTPUT, 'current-run.env'), 'utf8')
const verifyWith = (env, runFile) => spawnSync('bash', [script, 'verify'], { encoding: 'utf8', env: runFile ? { ...env, TEST_RUN_FILE: runFile } : env })
r = verifyWith(process.env)
check('test-env.sh verify accepts the recorded run', r.status === 0, r.stderr)
r = verifyWith(envWithout('PHOTOAPP_REAL_SYSID'))
check('test-env.sh without PHOTOAPP_REAL_SYSID stops with exit code 2', r.status === 2 && /REFUSED/.test(r.stderr), `${r.status} ${r.stderr}`)
const tampered = [
  ['port 5434', "DB_PORT='5435'", "DB_PORT='5434'", /port must be exactly/],
  ['database photoapp_db', `DB_NAME='photoapp_regression_test'`, `DB_NAME='photoapp_db'`, /database must be exactly/],
  ['container photoapp-postgres', `DB_CONTAINER='photoapp-regression-pg'`, `DB_CONTAINER='photoapp-postgres'`, /container must be exactly/],
  ['host localhost', `DB_HOST='127.0.0.1'`, `DB_HOST='localhost'`, /host must be exactly/],
  ['a different container id', `CONTAINER_ID='${good.containerId}'`, `CONTAINER_ID='${'b'.repeat(64)}'`, /container id differs/],
  ['the real cluster identifier', `DB_SYSID='${good.sysid}'`, `DB_SYSID='${realSysid}'`, /is the real cluster/],
  ['a different cluster identifier', `DB_SYSID='${good.sysid}'`, `DB_SYSID='${wrongSysid}'`, /not the recorded disposable cluster|cluster identity mismatch/],
  ['a run folder with traversal', `RUN_DIR='`, `RUN_DIR='../`, /invalid run folder/],
]
for (const [label, from, to, reason] of tampered) {
  const file = path.join(SAFETY_DIR, `run-${label.replace(/\W+/g, '-')}.env`)
  fs.writeFileSync(file, runText.replace(from, to), { flag: 'wx' })
  r = verifyWith(process.env, file)
  check(`test-env.sh refuses a run file with ${label}`, r.status === 2 && reason.test(r.stderr), `${r.status} ${r.stderr.trim()}`)
}
r = verifyWith(process.env, path.join(os.tmpdir(), 'current-run.env'))
check('test-env.sh refuses a run file outside tests/output', r.status === 2 && /outside tests\/output/.test(r.stderr), `${r.status} ${r.stderr.trim()}`)

// The C# harness has its own copy of the rules. Each case is refused before any write.
const harnessEnv = {
  ...process.env,
  HARNESS_CS: 'Host=127.0.0.1;Port=5435;Database=photoapp_regression_test;Username=photoapp_test;Password=photoapp_test_only_not_real',
  HARNESS_UPLOADS: SAFETY_DIR, HARNESS_IMAGE: path.join(REPO, 'tests', 'fixtures', 'images', 'patches.png'),
  TEST_EXPECTED_SYSID: good.sysid, TEST_OUTPUT_DIR: OUTPUT,
  POSTGRES_DB: 'guard_not_real', POSTGRES_USER: 'guard_not_real', POSTGRES_PASSWORD: 'guard_not_real',
}
const harness = (env, file = 'activation-tests.cs') => spawnSync('dotnet', ['run', '--file', file, '--', '--migrate-only'], { encoding: 'utf8', cwd: path.join(REPO, 'tests', 'harness'), env })
const harnessCases = [
  ['a missing connection string', { HARNESS_CS: '' }, /HARNESS_CS is missing/],
  ['port 5434', { HARNESS_CS: harnessEnv.HARNESS_CS.replace('5435', '5434') }, /port must be exactly 5435/],
  ['database photoapp_db', { HARNESS_CS: harnessEnv.HARNESS_CS.replace('photoapp_regression_test', 'photoapp_db') }, /database must be exactly/],
  ['host localhost', { HARNESS_CS: harnessEnv.HARNESS_CS.replace('127.0.0.1', 'localhost') }, /host must be exactly/],
  ['the real login name', { HARNESS_CS: harnessEnv.HARNESS_CS.replace('photoapp_test', 'photoapp') }, /synthetic test login/],
  ['the real cluster as expected identifier', { TEST_EXPECTED_SYSID: realSysid }, /is the real cluster/],
  ['an uploads folder outside tests/output', { HARNESS_UPLOADS: path.join(REPO, 'backend', 'PhotoApp.Api', 'uploads') }, /outside/],
  ['an uploads junction pointing outside', { HARNESS_UPLOADS: junction }, /link or junction/],
  ['a different (valid) cluster identifier', { TEST_EXPECTED_SYSID: wrongSysid }, /database identity mismatch/],
]
const tablesBefore = guardedPsql(good, `SELECT count(*) FROM pg_tables WHERE schemaname = 'public'`)
for (const [label, changes, reason] of harnessCases) {
  r = harness({ ...harnessEnv, ...changes })
  check(`harness refuses ${label} (exit 2, nothing migrated)`, r.status === 2 && reason.test(r.stdout), `${r.status} ${(r.stdout + r.stderr).trim().slice(-200)}`)
}
// Step 9A.3: the external-login harness has its own copy of the guard; it must refuse exactly the same cases.
for (const [label, changes, reason] of harnessCases) {
  r = harness({ ...harnessEnv, ...changes }, 'external-login-tests.cs')
  check(`external-login harness refuses ${label} (exit 2, nothing written)`, r.status === 2 && reason.test(r.stdout), `${r.status} ${(r.stdout + r.stderr).trim().slice(-200)}`)
}
// Step 9B.2: the storage harness has its own copy of the guard too; it must refuse exactly the same cases.
for (const [label, changes, reason] of harnessCases) {
  r = harness({ ...harnessEnv, ...changes }, 'storage-tests.cs')
  check(`storage harness refuses ${label} (exit 2, nothing written)`, r.status === 2 && reason.test(r.stdout), `${r.status} ${(r.stdout + r.stderr).trim().slice(-200)}`)
}
// Step 9B.3: the storage configuration harness has no database; its guard is about its work folder.
const configHarnessEnv = { ...process.env, TEST_OUTPUT_DIR: OUTPUT, POSTGRES_DB: 'guard_not_real', POSTGRES_USER: 'guard_not_real', POSTGRES_PASSWORD: 'guard_not_real' }
for (const [label, changes, reason] of [
  ['a missing work folder setting', { HARNESS_WORK: '' }, /HARNESS_WORK is missing/],
  ['a work folder outside tests/output', { HARNESS_WORK: path.join(REPO, 'backend', 'PhotoApp.Api', 'uploads') }, /outside/],
  ['a work folder junction pointing outside', { HARNESS_WORK: junction }, /link or junction/],
]) {
  r = harness({ ...configHarnessEnv, ...changes }, 'storage-config-tests.cs')
  check(`storage configuration harness refuses ${label} (exit 2, nothing written)`, r.status === 2 && reason.test(r.stdout), `${r.status} ${(r.stdout + r.stderr).trim().slice(-200)}`)
}
check('the refused harness runs changed no tables', guardedPsql(good, `SELECT count(*) FROM pg_tables WHERE schemaname = 'public'`) === tablesBefore)

console.log(out.join('\n'))
console.log(`\nStep 8E safety: ${pass} passed, ${fail} failed`)
process.exit(fail ? 1 : 0)
