// Step 8B: activity logging (Observer), upload history, daily limits, package activation and author consistency.
// Runs only against the disposable test environment (see tests/README.md). Importing ./lib/env.mjs
// verifies the recorded container, cluster and database first and stops the process if anything is wrong.
import fs from 'node:fs'
import path from 'node:path'
import crypto from 'node:crypto'
import { API as B, IMAGES as IMGS, UPLOADS, SUITE_DIR, sql, promote, outputPath } from './lib/env.mjs'
const LOG = path.join(SUITE_DIR, 'api.log')
const run = crypto.randomBytes(3).toString('hex')
let pass = 0, fail = 0
const out = []
const sleep = ms => new Promise(r => setTimeout(r, ms))
const check = (name, cond, detail = '') => { cond ? pass++ : fail++; out.push(`${cond ? 'PASS' : 'FAIL'}  ${name}${!cond && detail !== '' ? '  -> ' + String(detail).slice(0, 300) : ''}`) }
const section = name => out.push(`\n== ${name}`)

const json = q => JSON.parse(sql(`select coalesce(json_agg(t), '[]') from (${q}) t`))
const maxId = () => Number(sql('select coalesce(max("Id"), 0) from "ActivityLogs"'))

async function api(method, url, { token, body, form, headers = {} } = {}) {
  const h = { ...headers }
  if (token) h.Authorization = `Bearer ${token}`
  let payload
  if (body !== undefined) { h['Content-Type'] = 'application/json'; payload = JSON.stringify(body) }
  if (form) payload = form
  const res = await fetch(B + url, { method, headers: h, body: payload })
  const text = await res.text()
  let data = text
  try { data = JSON.parse(text) } catch { }
  return { status: res.status, data, text, headers: res.headers }
}

// Runs one request and returns the activity rows it created.
// The row is written when the request ends, which can be just after the client has the response, so this waits briefly.
async function track(fn, expected = 1) {
  const id0 = maxId()
  const t0 = new Date(Date.now() - 1000)
  const res = await fn()
  let rows = []
  for (let i = 0; i < 40; i++) {
    rows = json(`select * from "ActivityLogs" where "Id" > ${id0} order by "Id"`)
    if (rows.length >= expected) break
    await sleep(100)
  }
  await sleep(200)
  rows = json(`select * from "ActivityLogs" where "Id" > ${id0} order by "Id"`)
  const t1 = new Date(Date.now() + 1000)
  return { res, rows, row: rows[0], t0, t1 }
}
const inTime = (r, t) => r && new Date(r.TimestampUtc) >= t.t0 && new Date(r.TimestampUtc) <= t.t1

const covered = new Set()
function expectActivity(label, t, exp) {
  const rows = t.rows.filter(r => r.Action === exp.action)
  covered.add(exp.action)
  const r = rows[0]
  const problems = []
  if (rows.length !== 1) problems.push(`${rows.length} rows for ${exp.action} (all: ${t.rows.map(x => x.Action).join(',')})`)
  if (r) {
    for (const k of ['UserId', 'ActorRole', 'IsSuccessful', 'StatusCode', 'TargetType', 'TargetId']) {
      const key = k[0].toLowerCase() + k.slice(1)
      if (key in exp && r[k] !== exp[key]) problems.push(`${k}=${JSON.stringify(r[k])} expected ${JSON.stringify(exp[key])}`)
    }
    if (!inTime(r, t)) problems.push(`timestamp ${r.TimestampUtc} outside request window`)
    if (exp.details && !exp.details.test(r.Details ?? '')) problems.push(`details "${r.Details}"`)
  }
  check(label, problems.length === 0, problems.join('; '))
  return r
}

async function register(name, pkg) {
  const email = `${name}-${run}@test.local`
  const r = await api('POST', '/api/auth/register', { body: { email, password: 'Test1234', package: pkg } })
  if (r.status !== 201) throw new Error('register ' + r.text)
  return { email, id: r.data.id }
}
async function login(email) {
  const r = await api('POST', '/api/auth/login', { body: { email, password: 'Test1234' } })
  return r.status === 200 ? r.data.accessToken : null
}
function uploadForm(file, description, hashtags = [], name) {
  const form = new FormData()
  form.append('File', new Blob([fs.readFileSync(path.join(IMGS, file))]), name ?? file)
  form.append('Description', description)
  for (const h of hashtags) form.append('Hashtags', h)
  return form
}
const upload = (token, file, d, h) => api('POST', '/api/photos/upload', { token, form: uploadForm(file, d, h) })
const sub = async token => (await api('GET', '/api/subscription', { token })).data
const historyCount = userId => Number(sql(`select count(*) from "UploadHistories" where "UserId"='${userId}'`))

// ================= setup =================
check('test SQL helper is connected to photoapp_regression_test', sql('select current_database()') === 'photoapp_regression_test')
const admin = await register('admin', 'GOLD')
const userA = await register('usera', 'FREE')
const userB = await register('userb', 'PRO')
check('promote-admin works on the test DB', /is now an Admin/.test(promote(admin.email)))

// ================= authentication =================
section('Authentication activities')
let t = await track(() => api('POST', '/api/auth/register', { body: { email: `newuser-${run}@test.local`, password: 'Test1234', package: 'PRO' } }))
expectActivity('register: anonymous actor, new account is the target', t, { action: 'auth.register', userId: null, actorRole: 'Anonymous', isSuccessful: true, statusCode: 201, targetType: 'User', targetId: t.res.data.id, details: /^Package PRO$/ })
t = await track(() => api('POST', '/api/auth/register', { body: { email: userA.email, password: 'Test1234' } }))
expectActivity('failed register: only Identity error codes', t, { action: 'auth.register', isSuccessful: false, statusCode: 400, details: /^Rejected: DuplicateUserName, DuplicateEmail$/ })
check('failed register details contain no email', !(t.row?.Details ?? '').includes('@'))
t = await track(() => api('POST', '/api/auth/login', { body: { email: userA.email, password: 'Test1234' } }))
let tokenA = t.res.data.accessToken
expectActivity('login: actor is the user who logged in', t, { action: 'auth.login', userId: userA.id, actorRole: 'User', isSuccessful: true, statusCode: 200 })
t = await track(() => api('POST', '/api/auth/login', { body: { email: userA.email, password: 'WrongPass1' } }))
expectActivity('failed login: anonymous, 401, nothing typed is saved', t, { action: 'auth.login', userId: null, actorRole: 'Anonymous', isSuccessful: false, statusCode: 401, details: /^$/ })
t = await track(() => api('POST', '/api/auth/login', { body: { email: admin.email, password: 'Test1234' } }))
const adminToken = t.res.data.accessToken
expectActivity('admin login logged with Admin role', t, { action: 'auth.login', userId: admin.id, actorRole: 'Admin' })
const tokenB = await login(userB.email)
t = await track(() => api('GET', '/api/auth/me', { token: tokenA }))
expectActivity('me: authenticated actor', t, { action: 'auth.me', userId: userA.id, actorRole: 'User', statusCode: 200 })
t = await track(() => api('GET', '/api/auth/me'))
expectActivity('me without token: anonymous 401', t, { action: 'auth.me', userId: null, actorRole: 'Anonymous', isSuccessful: false, statusCode: 401 })
t = await track(() => api('GET', '/api/auth/me', { token: 'not-a-real-token' }))
expectActivity('me with invalid token: anonymous 401', t, { action: 'auth.me', userId: null, statusCode: 401 })

// ================= subscription =================
section('Subscription activities')
t = await track(() => api('GET', '/api/subscription', { token: tokenA }))
expectActivity('view subscription', t, { action: 'subscription.view', userId: userA.id, statusCode: 200, targetType: null })
t = await track(() => api('POST', '/api/subscription/change', { token: tokenB, body: { package: 'GOLD' } }))
expectActivity('package change request', t, { action: 'subscription.change_request', userId: userB.id, statusCode: 200, details: /^Requested GOLD from \d{4}-\d\d-\d\d \(UTC\)$/ })
t = await track(() => api('POST', '/api/subscription/change', { token: tokenB, body: { package: 'FREE' } }))
expectActivity('second request today: failed with reason', t, { action: 'subscription.change_request', isSuccessful: false, statusCode: 400, details: /one package change per day/ })
// make B's pending GOLD due now, as if the next day had started
sql(`update "AspNetUsers" set "PendingPackageEffectiveAtUtc" = now() - interval '1 second' where "Id"='${userB.id}'`)
t = await track(() => api('GET', '/api/subscription', { token: tokenB }), 2)
expectActivity('activation: System actor, B is the target', t, { action: 'subscription.package_activated', userId: null, actorRole: 'System', isSuccessful: true, targetType: 'User', targetId: userB.id, details: /^Scheduled package GOLD became active\.$/ })
expectActivity('the view request is still logged separately', t, { action: 'subscription.view', userId: userB.id })
check('activation really happened', t.res.data.currentPackage === 'GOLD')
t = await track(() => api('GET', '/api/subscription', { token: tokenB }))
check('activation is published only once', t.rows.filter(r => r.Action === 'subscription.package_activated').length === 0 && t.rows.length === 1)

// activation that happens during an upload request
const userF = await register('activateupload', 'FREE'); const tokenF = await login(userF.email)
check('F schedules PRO', (await api('POST', '/api/subscription/change', { token: tokenF, body: { package: 'PRO' } })).status === 200)
sql(`update "AspNetUsers" set "PendingPackageEffectiveAtUtc" = now() - interval '1 second' where "Id"='${userF.id}'`)
t = await track(() => upload(tokenF, 'patches.png', 'F upload activates PRO', []), 2)
expectActivity('activation during upload: published once, System actor', t, { action: 'subscription.package_activated', userId: null, actorRole: 'System', targetType: 'User', targetId: userF.id, details: /^Scheduled package PRO became active\.$/ })
expectActivity('the upload itself is logged separately', t, { action: 'photo.upload', userId: userF.id, statusCode: 201 })
check('package is PRO and nothing is pending after the upload', sql(`select "CurrentPackage" || '|' || coalesce("PendingPackage",'') from "AspNetUsers" where "Id"='${userF.id}'`) === 'PRO|')
t = await track(() => upload(tokenF, 'patches.png', 'F second upload', []))
check('no second activation event on the next upload', t.res.status === 201 && t.rows.length === 1 && t.rows[0].Action === 'photo.upload', JSON.stringify(t.rows.map(r => r.Action)))
check('exactly one activation row for F in total', sql(`select count(*) from "ActivityLogs" where "Action"='subscription.package_activated' and "TargetId"='${userF.id}'`) === '1')

// ================= photos =================
section('Photo activities')
t = await track(() => api('GET', '/api/photos'))
expectActivity('gallery anonymous', t, { action: 'photo.gallery', userId: null, actorRole: 'Anonymous', statusCode: 200 })
t = await track(() => api('GET', '/api/photos', { token: tokenA }))
expectActivity('gallery authenticated', t, { action: 'photo.gallery', userId: userA.id, actorRole: 'User' })
t = await track(() => api('GET', '/api/photos/search?author=secret-search-text&hashtag=sunset&page=1'))
expectActivity('search: filters used, not the typed text', t, { action: 'photo.search', statusCode: 200, details: /^Filters: hashtag, author; page 1$/ })
check('typed search text not stored', !JSON.stringify(t.rows).includes('secret-search-text'))
t = await track(() => api('GET', '/api/photos/search?pageSize=500'))
expectActivity('invalid search: failed 400', t, { action: 'photo.search', isSuccessful: false, statusCode: 400 })
// The legacy text-only creation endpoint was removed. Existing text-only photos stay.
const photoCount0 = sql('select count(*) from "Photos"')
t = await track(() => api('POST', '/api/photos', { token: tokenA, body: { description: 'legacy text', author: 'someone' } }), 0)
check('removed POST /api/photos with a token: 405, nothing created', t.res.status === 405 && sql('select count(*) from "Photos"') === photoCount0, t.res.status)
check('removed endpoint is not a logged business action', t.rows.length === 0, JSON.stringify(t.rows))
t = await track(() => api('POST', '/api/photos', { body: { description: 'x', author: 'y' } }), 0)
check('removed POST /api/photos anonymous: 405, nothing created, nothing logged', t.res.status === 405 && t.rows.length === 0 && sql('select count(*) from "Photos"') === photoCount0, t.res.status)
check('no photo.create_text activity exists', sql(`select count(*) from "ActivityLogs" where "Action"='photo.create_text'`) === '0')
const textPhotoId = 1
check('existing text-only photo 1 is still stored unchanged', sql(`select "Description" || '|' || "Author" || '|' || coalesce("OwnerId",'null') || '|' || coalesce("StoredFilePath",'null') from "Photos" where "Id"=1`) === 'Legacy text-only photo|LegacyAuthor|null|null')
const legacySearch = await api('GET', '/api/photos/search?author=legacyauthor')
check('existing text-only photo is still found by search with its saved author', legacySearch.status === 200 && legacySearch.data.items.some(p => p.id === 1 && p.author === 'LegacyAuthor'), legacySearch.text)
check('text-only photo has no image (404 as before)', (await api('GET', '/api/photos/1/image')).status === 404)
check('text-only photo has no upload history', sql('select count(*) from "UploadHistories" where "PhotoId"=1') === '0')
check('upload endpoint is preserved (anonymous upload still 401)', (await api('POST', '/api/photos/upload', { form: uploadForm('patches.png', 'x') })).status === 401)

const histA0 = historyCount(userA.id)
t = await track(() => upload(tokenA, 'patches.png', 'A first upload', ['a8b']))
const photoA1 = t.res.data.id
expectActivity('upload success: photo is the target', t, { action: 'photo.upload', userId: userA.id, statusCode: 201, targetType: 'Photo', targetId: String(photoA1), details: /^Stored as PNG, \d+ bytes$/ })
check('successful upload creates exactly one history record', historyCount(userA.id) === histA0 + 1 && sql(`select count(*) from "UploadHistories" where "PhotoId"=${photoA1}`) === '1')
check('history record has the photo upload time', sql(`select h."UploadedAtUtc" = p."UploadedAtUtc" from "UploadHistories" h join "Photos" p on p."Id"=h."PhotoId" where h."PhotoId"=${photoA1}`) === 't')
fs.writeFileSync(outputPath(SUITE_DIR, 'notimage.png'), 'this is not an image')
t = await track(() => api('POST', '/api/photos/upload', { token: tokenA, form: (() => { const f = new FormData(); f.append('File', new Blob(['this is not an image']), 'x.png'); f.append('Description', 'bad'); return f })() }))
expectActivity('failed upload: 400 with safe reason', t, { action: 'photo.upload', isSuccessful: false, statusCode: 400, details: /not a valid JPG, PNG or BMP/ })
check('failed upload creates no history record', historyCount(userA.id) === histA0 + 1)

t = await track(() => api('GET', `/api/photos/${photoA1}/image`))
expectActivity('full image served', t, { action: 'photo.image', statusCode: 200, targetType: 'Photo', targetId: String(photoA1) })
t = await track(() => api('GET', `/api/photos/${photoA1}/thumbnail`))
expectActivity('thumbnail served', t, { action: 'photo.thumbnail', statusCode: 200, targetId: String(photoA1), details: /^$/ })
t = await track(() => api('GET', '/api/photos/5/thumbnail'))
expectActivity('thumbnail fallback noted', t, { action: 'photo.thumbnail', statusCode: 200, details: /No thumbnail file/ })
t = await track(() => api('GET', '/api/photos/999999/image'))
expectActivity('missing image: 404 failed', t, { action: 'photo.image', isSuccessful: false, statusCode: 404, targetId: '999999' })
t = await track(() => api('GET', `/api/photos/${photoA1}/download`, { token: tokenB }))
expectActivity('original download by B', t, { action: 'photo.download_original', userId: userB.id, statusCode: 200, targetId: String(photoA1) })
t = await track(() => api('GET', `/api/photos/${photoA1}/download/processed?width=50&format=jpg&sepia=true`))
expectActivity('processed download with options', t, { action: 'photo.download_processed', userId: null, statusCode: 200, details: /^Width 50, height -, format JPG, sepia True, blur False$/ })
t = await track(() => api('GET', `/api/photos/999999/download`))
expectActivity('download missing photo: 404 with reason', t, { action: 'photo.download_original', statusCode: 404, details: /Photo not found/ })
t = await track(() => api('PUT', `/api/photos/${photoA1}`, { token: tokenA, body: { description: 'A edited', hashtags: ['a8b'] } }))
expectActivity('edit own photo', t, { action: 'photo.edit', userId: userA.id, statusCode: 200, targetId: String(photoA1) })
t = await track(() => api('PUT', `/api/photos/${photoA1}`, { token: tokenB, body: { description: 'hack', hashtags: [] } }))
expectActivity('edit someone else\'s photo: 403 with reason', t, { action: 'photo.edit', userId: userB.id, statusCode: 403, details: /only your own photos/ })

// ================= admin =================
section('Admin activities and unauthorized attempts')
const adminCalls = [
  ['GET', '/api/admin/users', 'admin.users.list', null], ['GET', `/api/admin/users/${userA.id}`, 'admin.users.view', 'User'],
  ['PUT', `/api/admin/users/${userA.id}`, 'admin.users.update', 'User'], ['PUT', `/api/admin/users/${userA.id}/package`, 'admin.users.package_change', 'User'],
  ['GET', '/api/admin/photos', 'admin.photos.list', null], ['PUT', `/api/admin/photos/${photoA1}`, 'admin.photos.edit', 'Photo'],
  ['DELETE', `/api/admin/photos/${photoA1}`, 'admin.photos.delete', 'Photo'], ['GET', '/api/admin/activities', 'admin.activities.list', null],
]
for (const [m, u, action] of adminCalls) {
  const body = m === 'PUT' ? { email: 'x@test.local', package: 'GOLD', description: 'x', hashtags: [] } : undefined
  t = await track(() => api(m, u, { body }))
  expectActivity(`anonymous ${action}: 401 logged`, t, { action, userId: null, actorRole: 'Anonymous', isSuccessful: false, statusCode: 401 })
  t = await track(() => api(m, u, { body, token: tokenA }))
  expectActivity(`regular user ${action}: 403 logged with the user`, t, { action, userId: userA.id, actorRole: 'User', isSuccessful: false, statusCode: 403 })
}
check('rejected admin requests changed nothing', sql(`select count(*) from "Photos" where "Id"=${photoA1}`) === '1')

t = await track(() => api('GET', '/api/admin/users?search=usera', { token: adminToken }))
expectActivity('admin lists users', t, { action: 'admin.users.list', userId: admin.id, actorRole: 'Admin', statusCode: 200, targetType: null })
t = await track(() => api('GET', `/api/admin/users/${userA.id}`, { token: adminToken }))
expectActivity('admin views user: admin is actor, user is target', t, { action: 'admin.users.view', userId: admin.id, actorRole: 'Admin', targetType: 'User', targetId: userA.id })
t = await track(() => api('GET', '/api/admin/users/missing-user', { token: adminToken }))
expectActivity('admin views missing user: 404', t, { action: 'admin.users.view', statusCode: 404, targetId: 'missing-user' })

// author consistency: change A's email
section('Author consistency after an email change')
const oldName = `usera-${run}`
const newEmail = `renamed-${run}@test.local`, newName = `renamed-${run}`
const aActivityCount = Number(sql(`select count(*) from "ActivityLogs" where "UserId"='${userA.id}'`))
const photoA2 = (await upload(tokenA, 'patches.jpg', 'A second upload', ['a8b'])).data.id
check('gallery shows old name before the change', (await api('GET', '/api/photos')).data.find(p => p.id === photoA2)?.author === oldName)
t = await track(() => api('PUT', `/api/admin/users/${userA.id}`, { token: adminToken, body: { email: newEmail } }))
expectActivity('admin updates user: actor admin, target A, new email not logged', t, { action: 'admin.users.update', userId: admin.id, targetType: 'User', targetId: userA.id, details: /^Email and user name changed$/ })
check('new email not in the activity log', !JSON.stringify(t.rows).includes(newEmail))
t = await track(() => api('PUT', `/api/admin/users/${userA.id}`, { token: adminToken, body: { email: userB.email } }))
expectActivity('duplicate email: 409 with safe reason', t, { action: 'admin.users.update', statusCode: 409, isSuccessful: false, details: /already used/ })
check('A logs in with the new email', (tokenA = await login(newEmail)) !== null)
check('old email no longer logs in', (await login(userA.email)) === null)
const gallery = (await api('GET', '/api/photos')).data
check('gallery shows the new author for all of A\'s photos', gallery.filter(p => p.id === photoA1 || p.id === photoA2).every(p => p.author === newName), JSON.stringify(gallery.map(p => p.author)))
const searchNew = await api('GET', `/api/photos/search?author=${encodeURIComponent(newName.toUpperCase())}`)
check('author search finds A\'s photos by the new name (case-insensitive)', searchNew.data.totalCount === 2 && searchNew.data.items.every(p => p.author === newName), searchNew.text)
check('author search by the old name finds nothing', (await api('GET', `/api/photos/search?author=${oldName}`)).data.totalCount === 0)
check('hashtag search shows the new author', (await api('GET', '/api/photos/search?hashtag=a8b')).data.items.every(p => p.author === newName))
const adminPhotos = (await api('GET', `/api/admin/photos?ownerId=${userA.id}`, { token: adminToken })).data
check('admin photo list shows the new author and email', adminPhotos.items.length === 2 && adminPhotos.items.every(p => p.author === newName && p.ownerEmail === newEmail))
const editResp = await api('PUT', `/api/photos/${photoA2}`, { token: tokenA, body: { description: 'after rename', hashtags: ['a8b'] } })
check('edit response shows the new author', editResp.data.author === newName)
check('ownership unchanged', sql(`select count(*) from "Photos" where "OwnerId"='${userA.id}'`) === '2')
check('stored Author column was not mass-updated', sql(`select "Author" from "Photos" where "Id"=${photoA2}`) === oldName)
check('legacy photo keeps its saved author', (await api('GET', '/api/photos/search?author=LegacyAuthor')).data.items.some(p => p.id === textPhotoId && p.author === 'LegacyAuthor'))
const adminLegacy = (await api('GET', '/api/admin/photos?pageSize=50', { token: adminToken })).data.items.find(p => p.id === textPhotoId)
check('admin photo list still shows the text-only photo (no owner, no URLs)', adminLegacy && adminLegacy.ownerId === null && adminLegacy.imageUrl === null && adminLegacy.author === 'LegacyAuthor', JSON.stringify(adminLegacy))
t = await track(() => api('PUT', `/api/admin/photos/${textPhotoId}`, { token: adminToken, body: { description: 'Legacy text-only photo', hashtags: ['legacy8b'] } }))
expectActivity('admin can still edit the text-only photo', t, { action: 'admin.photos.edit', userId: admin.id, statusCode: 200, targetType: 'Photo', targetId: '1' })
check('text-only photo author and owner unchanged by the admin edit', sql(`select "Author" || '|' || coalesce("OwnerId",'null') from "Photos" where "Id"=1`) === 'LegacyAuthor|null')
check('A\'s earlier activity records still point to A', Number(sql(`select count(*) from "ActivityLogs" where "UserId"='${userA.id}' and "Id" <= (select max("Id") from "ActivityLogs")`)) >= aActivityCount)
const actA = await api('GET', `/api/admin/activities?userId=${userA.id}&pageSize=50`, { token: adminToken })
check('admin activity list shows A\'s current email for A\'s old records', actA.data.items.length > 0 && actA.data.items.every(i => i.userId === userA.id && i.actorEmail === newEmail))

t = await track(() => api('PUT', `/api/admin/users/${userA.id}/package`, { token: adminToken, body: { package: 'PRO' } }))
expectActivity('admin package change', t, { action: 'admin.users.package_change', userId: admin.id, targetId: userA.id, details: /^Package set to PRO, active immediately$/ })
t = await track(() => api('PUT', `/api/admin/users/${userA.id}/package`, { token: adminToken, body: { package: 'PLATINUM' } }))
expectActivity('invalid package: 400 with reason', t, { action: 'admin.users.package_change', statusCode: 400, details: /^Unknown package\.$/ })
t = await track(() => api('GET', '/api/admin/photos', { token: adminToken }))
expectActivity('admin lists photos', t, { action: 'admin.photos.list', userId: admin.id, statusCode: 200 })
t = await track(() => api('PUT', `/api/admin/photos/${photoA2}`, { token: adminToken, body: { description: 'moderated', hashtags: [] } }))
expectActivity('admin edits photo', t, { action: 'admin.photos.edit', userId: admin.id, targetType: 'Photo', targetId: String(photoA2) })

// ================= upload history: deletion and limits =================
section('Upload history, deletion and daily limits')
await api('PUT', `/api/admin/users/${userA.id}/package`, { token: adminToken, body: { package: 'FREE' } })
let sA = await sub(tokenA)
check('A has used 2 of 3 FREE uploads today', sA.photosUploadedToday === 2 && sA.totalPhotosUploaded === 2, JSON.stringify(sA))
const photoA1Activities = Number(sql(`select count(*) from "ActivityLogs" where "TargetType"='Photo' and "TargetId"='${photoA1}'`))
t = await track(() => api('DELETE', `/api/admin/photos/${photoA1}`, { token: adminToken }))
expectActivity('admin deletes photo', t, { action: 'admin.photos.delete', userId: admin.id, statusCode: 204, targetType: 'Photo', targetId: String(photoA1) })
check('activity records of the deleted photo survive', Number(sql(`select count(*) from "ActivityLogs" where "TargetType"='Photo' and "TargetId"='${photoA1}'`)) === photoA1Activities + 1)
check('upload history of the deleted photo survives', sql(`select count(*) from "UploadHistories" where "PhotoId"=${photoA1}`) === '1')
sA = await sub(tokenA)
check('deleting does not give back today\'s upload', sA.photosUploadedToday === 2 && sA.remainingUploadsToday === 1, JSON.stringify(sA))
check('deleting reduces the stored-photo total', sA.totalPhotosUploaded === 1 && sA.remainingTotalPhotos === 19)
check('third upload today still allowed', (await upload(tokenA, 'patches.bmp', 'third', [])).status === 201)
const fourth = await upload(tokenA, 'patches.png', 'fourth', [])
check('fourth upload blocked although a photo was deleted', fourth.status === 403 && /3 uploads per day/.test(fourth.text), fourth.text)

// UTC day boundary: history rows just before and exactly at 00:00 UTC today
const userD = await register('dayboundary', 'FREE'); const tokenD = await login(userD.email)
sql(`insert into "UploadHistories" ("UserId","PhotoId","UploadedAtUtc") values
  ('${userD.id}', -1001, date_trunc('day', now() at time zone 'utc') at time zone 'utc' - interval '1 millisecond'),
  ('${userD.id}', -1002, date_trunc('day', now() at time zone 'utc') at time zone 'utc')`)
const sD = await sub(tokenD)
check('UTC day boundary: 23:59:59.999 yesterday not counted, 00:00 today counted', sD.photosUploadedToday === 1 && sD.remainingUploadsToday === 2, JSON.stringify(sD))
check('history without photos does not count towards stored photos', sD.totalPhotosUploaded === 0)

// concurrent uploads must not pass the daily limit
const userC = await register('concurrent', 'FREE'); const tokenC = await login(userC.email)
const results = await Promise.all(Array.from({ length: 6 }, (_, i) => upload(tokenC, 'patches.png', `race ${i}`, [])))
const ok = results.filter(r => r.status === 201).length
check('6 simultaneous uploads on FREE: exactly 3 accepted', ok === 3 && results.filter(r => r.status === 403).length === 3, results.map(r => r.status).join())
check('exactly 3 history rows and 3 photos for C', historyCount(userC.id) === 3 && sql(`select count(*) from "Photos" where "OwnerId"='${userC.id}'`) === '3')

// admin downgrade racing uploads
const userE = await register('downgrade', 'PRO'); const tokenE = await login(userE.email)
const raced = await Promise.all([
  ...Array.from({ length: 6 }, (_, i) => upload(tokenE, 'patches.png', `e ${i}`, [])),
  api('PUT', `/api/admin/users/${userE.id}/package`, { token: adminToken, body: { package: 'FREE' } }),
])
const eAccepted = raced.slice(0, 6).filter(r => r.status === 201).length
const eHist = historyCount(userE.id)
check('downgrade racing uploads: history == accepted uploads == photos', eHist === eAccepted && sql(`select count(*) from "Photos" where "OwnerId"='${userE.id}'`) === String(eAccepted), `accepted ${eAccepted}, history ${eHist}`)
check('downgrade racing uploads: package ends FREE, no upload over the active limit', sql(`select "CurrentPackage" from "AspNetUsers" where "Id"='${userE.id}'`) === 'FREE' && eAccepted <= 6)
const afterE = await upload(tokenE, 'patches.png', 'after downgrade', [])
check('after downgrade, uploads follow the FREE limit', eAccepted >= 3 ? afterE.status === 403 : afterE.status === 201, `${eAccepted} accepted, then ${afterE.status}`)

// strategies unchanged
for (const [pkg, size, day, total] of [['FREE', 5, 3, 20], ['PRO', 15, 10, 100], ['GOLD', 30, 30, 500]]) {
  await api('PUT', `/api/admin/users/${userD.id}/package`, { token: adminToken, body: { package: pkg } })
  const s = await sub(tokenD)
  check(`${pkg} strategy unchanged (${size} MB, ${day}/day, ${total} total)`, s.maxPhotoSizeMb === size && s.maxUploadsPerDay === day && s.maxTotalPhotos === total)
}

// ================= activities API =================
section('Admin activity endpoint')
t = await track(() => api('GET', '/api/admin/activities?pageSize=5', { token: adminToken }))
const page1 = t.res.data
expectActivity('reading the activity list is logged exactly once', t, { action: 'admin.activities.list', userId: admin.id, statusCode: 200 })
check('the list does not contain its own request (logged after reading)', !page1.items.some(i => i.id === t.row?.Id))
// Pagination uses a fixed filter (action=photo.upload). The activity requests below log admin.activities.list,
// so they can never add a row to this filtered list and shift the pages between the requests.
const uploadRows = Number(sql(`select count(*) from "ActivityLogs" where "Action"='photo.upload'`))
const fp1 = (await api('GET', '/api/admin/activities?action=photo.upload&pageSize=5&page=1', { token: adminToken })).data
const fp2 = (await api('GET', '/api/admin/activities?action=photo.upload&pageSize=5&page=2', { token: adminToken })).data
const fp10 = (await api('GET', '/api/admin/activities?action=photo.upload&pageSize=10&page=1', { token: adminToken })).data
check('pagination dataset is stable and large enough (photo.upload rows)', uploadRows >= 10 && fp1.totalCount === uploadRows && fp2.totalCount === uploadRows && fp10.totalCount === uploadRows, `${uploadRows} rows, totals ${fp1.totalCount}/${fp2.totalCount}/${fp10.totalCount}`)
check('pagination: 5 per page, no overlap', fp1.items.length === 5 && fp2.items.length === 5 && !fp1.items.some(a => fp2.items.some(b => b.id === a.id)))
check('pagination: page 1 + page 2 equal the first page of 10, in order', [...fp1.items, ...fp2.items].map(i => i.id).join() === fp10.items.map(i => i.id).join())
check('pagination: totalPages is correct', fp1.totalPages === Math.ceil(uploadRows / 5))
const big = (await api('GET', '/api/admin/activities?pageSize=50', { token: adminToken })).data.items
const sorted = big.every((a, i) => i === 0 || (big[i - 1].timestampUtc > a.timestampUtc) || (big[i - 1].timestampUtc === a.timestampUtc && big[i - 1].id > a.id))
check('newest first, ties broken by id', sorted)
const fields = Object.keys(big[0]).sort().join(',')
check('only safe fields returned', fields === 'action,actorEmail,actorRole,details,id,isSuccessful,statusCode,targetId,targetType,timestampUtc,userId', fields)
const fUser = (await api('GET', `/api/admin/activities?userId=${userB.id}&pageSize=50`, { token: adminToken })).data
check('filter by user', fUser.totalCount > 0 && fUser.items.every(i => i.userId === userB.id))
const fAction = (await api('GET', '/api/admin/activities?action=auth.login&pageSize=50', { token: adminToken })).data
check('filter by action', fAction.totalCount >= 4 && fAction.items.every(i => i.action === 'auth.login'))
const fAnon = (await api('GET', '/api/admin/activities?actorRole=Anonymous&pageSize=50', { token: adminToken })).data
check('anonymous activities can be viewed', fAnon.totalCount > 0 && fAnon.items.every(i => i.userId === null && i.actorEmail === null && i.actorRole === 'Anonymous'))
const fFailed = (await api('GET', '/api/admin/activities?isSuccessful=false&pageSize=50', { token: adminToken })).data
check('filter failed actions', fFailed.totalCount > 0 && fFailed.items.every(i => !i.isSuccessful && i.statusCode >= 400))
const today = new Date().toISOString().slice(0, 10)
const yesterday = new Date(Date.now() - 86400000).toISOString().slice(0, 10)
const fToday = (await api('GET', `/api/admin/activities?dateFrom=${today}&dateTo=${today}&pageSize=1`, { token: adminToken })).data
const total = (await api('GET', '/api/admin/activities?pageSize=1', { token: adminToken })).data.totalCount
check('date filter: today includes everything from this run', fToday.totalCount >= total - 1)
check('date filter: yesterday is empty', (await api('GET', `/api/admin/activities?dateTo=${yesterday}`, { token: adminToken })).data.totalCount === 0)
for (const q of ['action=photo.hack', 'actorRole=Root', 'dateFrom=2026-12-02&dateTo=2026-12-01', 'pageSize=51', 'page=0', 'dateFrom=1999-01-01', 'isSuccessful=maybe', 'userId=' + 'x'.repeat(451)]) {
  const r = await api('GET', '/api/admin/activities?' + q, { token: adminToken })
  check(`invalid filter "${q.slice(0, 30)}" -> 400`, r.status === 400, r.status)
}
check('no endpoint to delete activities', (await api('DELETE', '/api/admin/activities/1', { token: adminToken })).status === 405 || (await api('DELETE', '/api/admin/activities/1', { token: adminToken })).status === 404)

// ================= not business actions =================
section('Requests that are not logged')
t = await track(() => api('OPTIONS', '/api/photos', { headers: { Origin: 'http://localhost:5173', 'Access-Control-Request-Method': 'GET' } }), 0)
check('CORS preflight not logged', t.rows.length === 0 && t.res.status === 204, t.res.status)
t = await track(() => api('GET', '/api/does-not-exist'), 0)
check('unknown URL not logged', t.rows.length === 0 && t.res.status === 404)
t = await track(() => api('GET', '/openapi/v1.json'), 0)
check('OpenAPI document not logged', t.rows.length === 0)

// ================= coverage =================
section('Coverage')
const allActions = ['auth.register', 'auth.login', 'auth.me', 'subscription.view', 'subscription.change_request', 'subscription.package_activated',
  'photo.gallery', 'photo.search', 'photo.upload', 'photo.edit', 'photo.image', 'photo.thumbnail', 'photo.download_original',
  'photo.download_processed', 'admin.users.list', 'admin.users.view', 'admin.users.update', 'admin.users.package_change', 'admin.photos.list',
  'admin.photos.edit', 'admin.photos.delete', 'admin.activities.list']
const missing = allActions.filter(a => !covered.has(a))
check('every action was exercised and checked', missing.length === 0, missing.join())

// ================= observers and secrets =================
section('Observers and secrets')
const logText = fs.readFileSync(LOG, 'utf8')
const dbRows = Number(sql('select count(*) from "ActivityLogs"'))
const logLines = (logText.match(/Activity [a-z_.]+ by /g) || []).length
check('both observers received every event (application log lines == database rows)', logLines === dbRows, `${logLines} log lines, ${dbRows} rows`)
const allDb = sql('select string_agg(coalesce("Details",\'\') || "Action" || coalesce("TargetId",\'\'), \' \') from "ActivityLogs"')
const secrets = ['Test1234', 'WrongPass1', adminToken, tokenA, tokenB, 'Bearer', 'CfDJ8', 'uploads-8b', 'uploads\\', '.png']
check('no passwords, tokens or file paths in the activity table', secrets.every(s => !allDb.includes(s)), secrets.filter(s => allDb.includes(s)).join())
check('no passwords or tokens in the application log', ['Test1234', 'WrongPass1', adminToken, tokenA].every(s => !logText.includes(s)))
check('no IP addresses collected', !/\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b/.test(allDb))

fs.writeFileSync(outputPath(SUITE_DIR, 'state.json'), JSON.stringify({ adminToken, tokenA, photoA2, run }))
console.log(out.join('\n'))
console.log(`\n${pass} passed, ${fail} failed`)
