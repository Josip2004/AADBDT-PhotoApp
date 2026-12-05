// Safety checks shared by every test script. Nothing here changes data.
// The tests may only ever touch the disposable PostgreSQL container created by tests/scripts/test-env.sh
// and files inside tests/output. Every check fails closed: anything missing or unexpected throws.
import { spawnSync } from 'node:child_process'
import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

export const REPO = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..', '..')
export const OUTPUT = path.join(REPO, 'tests', 'output')
export const FIXTURES = path.join(REPO, 'tests', 'fixtures')

// The only allowed target. These values are fixed on purpose; they are not configurable.
export const EXPECTED = Object.freeze({
  host: '127.0.0.1',
  port: 5435,
  database: 'photoapp_regression_test',
  container: 'photoapp-regression-pg',
  // Dedicated test login. The real database has no such role, so it cannot log in there.
  user: 'photoapp_test',
  password: 'photoapp_test_only_not_real',
})

export class SafetyError extends Error {}
const refuse = reason => { throw new SafetyError(`REFUSED: ${reason}`) }

// Checks the run configuration written by test-env.sh (no Docker or database access).
// cfg: { host, port, database, container, user, password, containerId, sysid, runDir }
export function validateConfig(cfg, realSysid) {
  if (!cfg || typeof cfg !== 'object') refuse('missing run configuration')
  if (cfg.host !== EXPECTED.host) refuse(`host must be exactly ${EXPECTED.host}, got ${cfg.host}`)
  if (Number(cfg.port) !== EXPECTED.port || String(cfg.port) !== String(EXPECTED.port)) refuse(`port must be exactly ${EXPECTED.port}, got ${cfg.port}`)
  if (cfg.database !== EXPECTED.database) refuse(`database must be exactly ${EXPECTED.database}, got ${cfg.database}`)
  if (cfg.container !== EXPECTED.container) refuse(`container must be exactly ${EXPECTED.container}, got ${cfg.container}`)
  if (cfg.user !== EXPECTED.user || cfg.password !== EXPECTED.password) refuse('only the dedicated synthetic test login is allowed')
  if (!/^[0-9a-f]{64}$/.test(cfg.containerId ?? '')) refuse('missing or invalid recorded container id')
  if (!/^\d{10,20}$/.test(cfg.sysid ?? '')) refuse('missing or invalid recorded system identifier')
  if (!/^\d{10,20}$/.test(realSysid ?? '')) refuse('PHOTOAPP_REAL_SYSID (system identifier of the real cluster) is missing or invalid')
  if (cfg.sysid === realSysid) refuse('the recorded system identifier is the real cluster')
  resolveInside(OUTPUT, cfg.runDir ?? '')
  return cfg
}

export function connectionString(cfg) {
  return `Host=${cfg.host};Port=${cfg.port};Database=${cfg.database};Username=${cfg.user};Password=${cfg.password}`
}

// Returns the absolute path of `target` (absolute, or relative to base) only if it is inside base.
// Rejects ".." escapes, other drives, and symbolic links or junctions anywhere below base.
export function resolveInside(base, target) {
  if (typeof target !== 'string' || target === '') refuse('empty path')
  const realBase = fs.realpathSync.native(base)
  const full = path.resolve(base, target)
  const rel = path.relative(base, full)
  if (rel === '' || rel.startsWith('..') || path.isAbsolute(rel)) refuse(`path is outside ${base}: ${target}`)
  // Every existing part of the path must be a plain folder or file, never a link or junction.
  let current = base
  for (const part of rel.split(path.sep)) {
    current = path.join(current, part)
    if (!fs.existsSync(current)) break
    if (fs.lstatSync(current).isSymbolicLink()) refuse(`path contains a symbolic link or junction: ${current}`)
    const real = fs.realpathSync.native(current)
    const realRel = path.relative(realBase, real)
    if (realRel.startsWith('..') || path.isAbsolute(realRel)) refuse(`path resolves outside ${base}: ${current}`)
  }
  return full
}

function run(cmd, args) {
  const r = spawnSync(cmd, args, { encoding: 'utf8' })
  if (r.error) refuse(`${cmd} could not be run: ${r.error.message}`)
  return r
}

// psql inside the recorded container (by id, never by name). Every call first proves, in the same
// transaction, that it runs on the recorded disposable cluster and database; otherwise nothing runs.
export function guardedPsql(cfg, query, database = cfg.database) {
  const guard = `DO $guard$ BEGIN IF current_database() <> '${database}' OR (SELECT system_identifier FROM pg_control_system())::text <> '${cfg.sysid}' THEN RAISE EXCEPTION 'REFUSED: not the recorded disposable database'; END IF; END $guard$;`
  const r = run('docker', ['exec', cfg.containerId, 'psql', '-X', '-U', cfg.user, '-d', database, '-v', 'ON_ERROR_STOP=1', '-tAc', `${guard} ${query}`])
  if (r.status !== 0) throw new SafetyError(r.stderr.trim() || 'psql failed')
  // psql prints the guard's own "DO" status line first; only the result of the real query is returned.
  return r.stdout.replace(/^DO\r?\n/, '').trim()
}

// Live checks against Docker and PostgreSQL. Runs validateConfig first, so a wrong container name
// (for example the real photoapp-postgres) is rejected before Docker is ever asked about it.
export function verifyLive(cfg, realSysid) {
  validateConfig(cfg, realSysid)
  const inspect = run('docker', ['inspect', '-f', '{{.Id}}|{{.Name}}|{{(index (index .NetworkSettings.Ports "5432/tcp") 0).HostIp}}:{{(index (index .NetworkSettings.Ports "5432/tcp") 0).HostPort}}', cfg.container])
  if (inspect.status !== 0) refuse(`container ${cfg.container} not found`)
  const [id, name, binding] = inspect.stdout.trim().split('|')
  if (id !== cfg.containerId) refuse('container id differs from the container recorded for this run')
  if (name !== `/${cfg.container}`) refuse(`container name mismatch: ${name}`)
  if (binding !== `${EXPECTED.host}:${EXPECTED.port}`) refuse(`container port binding is ${binding}, expected ${EXPECTED.host}:${EXPECTED.port}`)
  const identity = guardedPsql(cfg, `SELECT current_database() || '|' || (SELECT system_identifier FROM pg_control_system())`)
  if (identity !== `${cfg.database}|${cfg.sysid}`) refuse(`database identity mismatch: ${identity}`)
  return true
}

// Environment for every API process (server and promote-admin). The connection string is the
// disposable database; POSTGRES_* are set to values that cannot work, so the API's .env fallback
// (it only fills variables that are not set yet) can never reach the real database.
export function apiEnvironment(cfg, uploadsDir) {
  return {
    ...process.env,
    ASPNETCORE_ENVIRONMENT: 'Development',
    ConnectionStrings__PhotoApp: connectionString(cfg),
    PhotoStorage__RootPath: resolveInside(OUTPUT, uploadsDir),
    // Temporary files of uploads (Step 9B.2): the suite's own folder next to its uploads folder, inside tests/output.
    PhotoUpload__TempPath: resolveInside(OUTPUT, `${uploadsDir}-temp`),
    // Step 9B.3: local storage is selected explicitly, never inherited from the environment.
    Storage__Provider: 'Local',
    POSTGRES_DB: 'guard_not_real',
    POSTGRES_USER: 'guard_not_real',
    POSTGRES_PASSWORD: 'guard_not_real',
    // Google and GitHub sign-in are never registered in tests (no requests to real providers).
    ExternalAuth__Enabled: 'false',
  }
}

// Reads tests/output/current-run.env (KEY='value' lines written by test-env.sh).
export function readRunFile(file = path.join(OUTPUT, 'current-run.env')) {
  resolveInside(OUTPUT, file)
  if (!fs.existsSync(file)) refuse(`no run file ${file}; run tests/scripts/test-env.sh setup first`)
  const values = {}
  for (const line of fs.readFileSync(file, 'utf8').split(/\r?\n/)) {
    const m = /^([A-Z_]+)='([^']*)'$/.exec(line.trim())
    if (m) values[m[1]] = m[2]
  }
  return {
    host: values.DB_HOST, port: values.DB_PORT, database: values.DB_NAME, container: values.DB_CONTAINER,
    user: values.DB_USER, password: values.DB_PASSWORD, containerId: values.CONTAINER_ID, sysid: values.DB_SYSID,
    runDir: values.RUN_DIR ? path.join(OUTPUT, values.RUN_DIR) : undefined,
  }
}
