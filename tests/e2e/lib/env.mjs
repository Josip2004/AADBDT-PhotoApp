// Loaded by every test suite. Importing it verifies the disposable target first and stops the
// process (exit code 2) if anything is wrong, before the suite can send a single request.
import { spawnSync } from 'node:child_process'
import fs from 'node:fs'
import path from 'node:path'
import { FIXTURES, OUTPUT, SafetyError, apiEnvironment, guardedPsql, readRunFile, resolveInside, verifyLive } from './safety.mjs'

const realSysid = process.env.PHOTOAPP_REAL_SYSID
let cfg
try {
  cfg = readRunFile()
  verifyLive(cfg, realSysid)
} catch (error) {
  console.error(error instanceof SafetyError ? error.message : `REFUSED: ${error.message}`)
  process.exit(2)
}

const suite = process.env.TEST_SUITE ?? ''
if (!/^[a-z0-9-]+$/.test(suite)) { console.error('REFUSED: TEST_SUITE is missing or invalid'); process.exit(2) }

export const API = 'http://localhost:5021'
export const RUN_DIR = cfg.runDir
// The uploads folder the test API was started with for this suite (created by run-tests.sh).
export const UPLOADS = resolveInside(OUTPUT, path.join(cfg.runDir, `uploads-${suite}`))
export const SUITE_DIR = resolveInside(OUTPUT, path.join(cfg.runDir, `suite-${suite}`))
export const IMAGES = path.join(FIXTURES, 'images')
export const API_BUILD = resolveInside(OUTPUT, 'api-build')
if (!fs.existsSync(UPLOADS) || !fs.existsSync(SUITE_DIR)) { console.error('REFUSED: the run folders for this suite do not exist'); process.exit(2) }

// Every query runs on the recorded container and is refused inside PostgreSQL unless the
// database and cluster identity match the ones recorded for this run.
export function sql(query) {
  return guardedPsql(cfg, query)
}

// Paths the tests write to or delete from must stay inside tests/output (no links or junctions).
export function outputPath(...parts) {
  return resolveInside(OUTPUT, path.join(...parts))
}

// Development-only CLI command of the API, run against the disposable database.
export function promote(email) {
  const r = spawnSync('dotnet', [path.join(API_BUILD, 'PhotoApp.Api.dll'), 'promote-admin', email],
    { encoding: 'utf8', cwd: SUITE_DIR, env: apiEnvironment(cfg, UPLOADS) })
  return r.stdout + r.stderr
}
