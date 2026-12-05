// Run by run-tests.sh after the test API starts and before any suite. Proves that the running API
// really reads the disposable database and the run's uploads folder (not only that it was configured to):
// a marker photo that exists only in the disposable database must be returned by the API, and its
// sentinel file, which exists only in this run's uploads folder, must be served byte for byte.
import fs from 'node:fs'
import path from 'node:path'
import crypto from 'node:crypto'
import { API, IMAGES, UPLOADS, sql, outputPath } from './lib/env.mjs'
import { REPO } from './lib/safety.mjs'

const fail = reason => { console.error(`REFUSED: ${reason}`); process.exit(2) }

// External sign-in must be disabled, so no test can ever send a request to Google or GitHub.
const providersResponse = await fetch(`${API}/api/auth/external/providers`).catch(() => null)
const providers = providersResponse?.ok ? await providersResponse.json().catch(() => null) : null
if (!Array.isArray(providers) || providers.length !== 0) fail(`external sign-in providers must be disabled in tests, got ${JSON.stringify(providers)}`)
console.log('PASS  external sign-in is disabled: the API lists no providers')
const marker = 'apicheck' + crypto.randomBytes(4).toString('hex')
const sentinelName = `sentinel-${marker}.png`
const sentinel = outputPath(UPLOADS, sentinelName)
fs.copyFileSync(path.join(IMAGES, 'patches.png'), sentinel, fs.constants.COPYFILE_EXCL)

const id = sql(`INSERT INTO "Photos" ("Description","Author","StoredFilePath","StoredFormat") VALUES ('api target check','${marker}','${sentinelName}','PNG') RETURNING "Id"`).split('\n')[0].trim()
if (!/^\d+$/.test(id)) fail('marker insert failed')
try {
  const search = await fetch(`${API}/api/photos/search?author=${marker}`).then(r => r.json()).catch(() => null)
  if (!search?.items?.some(p => p.id === Number(id))) fail('the API does not read the disposable database')
  console.log(`PASS  effective database: the API returned marker photo ${id}, which exists only in the disposable database`)
  const download = Buffer.from(await (await fetch(`${API}/api/photos/${id}/download`)).arrayBuffer())
  if (!download.equals(fs.readFileSync(sentinel))) fail('the API storage root is not this run\'s uploads folder')
  if (fs.existsSync(path.join(REPO, 'backend', 'PhotoApp.Api', 'uploads', sentinelName))) fail('sentinel unexpectedly exists in the real uploads folder')
  console.log(`PASS  effective storage root: the API served the sentinel that exists only in ${UPLOADS}`)
} finally {
  // Only the marker row is removed; the sentinel file stays in the run folder (no file deletion).
  sql(`DELETE FROM "Photos" WHERE "Id"=${id} AND "Author"='${marker}'`)
}
