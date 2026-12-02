// Step 8C: GET /api/admin/users/{id}/statistics.
// Runs only against the disposable test environment (see tests/README.md). Importing ./lib/env.mjs
// verifies the recorded container, cluster and database first and stops the process if anything is wrong.
import fs from 'node:fs'
import path from 'node:path'
import crypto from 'node:crypto'
import { API as B, IMAGES as IMGS, UPLOADS, SUITE_DIR, sql, promote, outputPath } from './lib/env.mjs'
const run = crypto.randomBytes(3).toString('hex')
let pass = 0, fail = 0
const out = []
const sleep = ms => new Promise(r => setTimeout(r, ms))
const check = (name, cond, detail = '') => { cond ? pass++ : fail++; out.push(`${cond ? 'PASS' : 'FAIL'}  ${name}${!cond && detail !== '' ? '  -> ' + String(detail).slice(0, 400) : ''}`) }
const section = name => out.push(`\n== ${name}`)

const maxLogId = () => Number(sql('select coalesce(max("Id"), 0) from "ActivityLogs"'))
const logsAfter = id => JSON.parse(sql(`select coalesce(json_agg(t order by t."Id"), '[]') from (select * from "ActivityLogs" where "Id" > ${id}) t`))

async function api(method, url, { token, json, form } = {}) {
  const headers = {}
  if (token) headers.Authorization = `Bearer ${token}`
  let body
  if (json !== undefined) { headers['Content-Type'] = 'application/json'; body = JSON.stringify(json) }
  if (form) body = form
  const res = await fetch(B + url, { method, headers, body })
  const text = await res.text()
  let data = text
  try { data = JSON.parse(text) } catch { }
  return { status: res.status, data, text }
}
// The activity row is written when the request ends, which can be just after the response arrives.
async function settle() { await sleep(300) }

async function register(name, pkg) {
  const email = `${name}-${run}@test.local`
  const r = await api('POST', '/api/auth/register', { json: { email, password: 'Test1234', package: pkg } })
  if (r.status !== 201) throw new Error('register failed ' + r.text)
  return { email, id: r.data.id }
}
async function login(email) {
  const r = await api('POST', '/api/auth/login', { json: { email, password: 'Test1234' } })
  if (r.status !== 200) throw new Error('login failed ' + r.text)
  return r.data.accessToken
}
async function upload(token, file, description) {
  const form = new FormData()
  form.append('File', new Blob([fs.readFileSync(path.join(IMGS, file))]), file)
  form.append('Description', description)
  return api('POST', '/api/photos/upload', { token, form })
}
const stats = (token, id) => api('GET', `/api/admin/users/${encodeURIComponent(id)}/statistics`, { token })

// Every table except ActivityLogs, as one fingerprint per table.
const TABLES = ['AspNetUsers', 'AspNetRoles', 'AspNetUserRoles', 'AspNetUserClaims', 'AspNetUserLogins', 'AspNetUserTokens', 'AspNetRoleClaims',
  'Photos', 'Hashtags', 'PhotoHashtags', 'UploadHistories', '__EFMigrationsHistory']
const dbFingerprint = () => TABLES.map(t => `${t}:` + sql(`select count(*) || '/' || coalesce(md5(string_agg(x::text, ',' order by x::text)), '-') from "${t}" x`)).join('\n')
const sha = f => crypto.createHash('sha256').update(fs.readFileSync(f)).digest('hex')
const uploadsFingerprint = () => fs.readdirSync(UPLOADS).sort().map(f => `${f}:${sha(path.join(UPLOADS, f))}`).join('\n')

// Ground truth straight from the database, to compare with the API.
function truth(userId) {
  const q = s => Number(sql(s))
  return {
    owned: q(`select count(*) from "Photos" where "OwnerId"='${userId}'`),
    withFiles: q(`select count(*) from "Photos" where "OwnerId"='${userId}' and "StoredFilePath" is not null`),
    uploadsTotal: q(`select count(*) from "UploadHistories" where "UserId"='${userId}'`),
    uploadsToday: q(`select count(*) from "UploadHistories" where "UserId"='${userId}' and "UploadedAtUtc" >= date_trunc('day', now() at time zone 'utc')`),
    acts: q(`select count(*) from "ActivityLogs" where "UserId"='${userId}'`),
    ok: q(`select count(*) from "ActivityLogs" where "UserId"='${userId}' and "IsSuccessful"`),
    failed: q(`select count(*) from "ActivityLogs" where "UserId"='${userId}' and not "IsSuccessful"`),
    last: sql(`select coalesce(to_char(max("TimestampUtc"), 'YYYY-MM-DD"T"HH24:MI:SS.US'), '') from "ActivityLogs" where "UserId"='${userId}'`)
  }
}
// API timestamps have up to 7 fraction digits; PostgreSQL keeps microseconds.
const isoMicros = s => s ? s.replace(/Z$/, '').replace(/(\.\d{1,6})\d*$/, m => m.slice(0, 7).padEnd(7, '0')).replace(/:(\d\d)$/, ':$1.000000') : ''

function matchesTruth(label, data, userId) {
  const t = truth(userId)
  const p = data.photos, a = data.activity
  const problems = []
  const cmp = (name, got, exp) => { if (got !== exp) problems.push(`${name}=${got} expected ${exp}`) }
  cmp('ownedPhotos', p.ownedPhotos, t.owned); cmp('withFiles', p.ownedPhotosWithImageFiles, t.withFiles)
  cmp('uploadsTotal', p.recordedUploadsTotal, t.uploadsTotal); cmp('uploadsToday', p.recordedUploadsToday, t.uploadsToday)
  cmp('recordedActivities', a.recordedActivities, t.acts); cmp('successful', a.successfulActivities, t.ok); cmp('failed', a.failedActivities, t.failed)
  cmp('lastActivity', isoMicros(a.lastActivityAtUtc), t.last)
  check(`${label}: every count equals the database`, problems.length === 0, problems.join('; '))
}

const LIMITS = { FREE: [5_000_000, 3, 20], PRO: [15_000_000, 10, 100], GOLD: [30_000_000, 30, 500] }

// ---------------- setup ----------------
const admin = await register('statadmin', 'GOLD')
check('promote-admin works on the disposable database', /is now an Admin/.test(promote(admin.email)))
const adminToken = await login(admin.email)
const free = await register('statfree', 'FREE'); const freeToken = await login(free.email)
const pro = await register('statpro', 'PRO'); const proToken = await login(pro.email)
const gold = await register('statgold', 'GOLD')
const quiet = await register('statquiet', 'FREE')   // never logs in, so nothing is recorded under this user

// ================= authorization =================
section('Authorization and logging of the request')
let id0 = maxLogId()
let r = await stats(null, free.id); await settle()
let rows = logsAfter(id0)
check('anonymous request returns 401', r.status === 401, r.status)
check('anonymous request logged once as failed, actor Anonymous', rows.length === 1 && rows[0].Action === 'admin.users.statistics' && rows[0].UserId === null
  && rows[0].ActorRole === 'Anonymous' && rows[0].StatusCode === 401 && rows[0].IsSuccessful === false, JSON.stringify(rows))

id0 = maxLogId()
r = await stats(freeToken, free.id); await settle()
rows = logsAfter(id0)
check('regular user (even about themselves) returns 403', r.status === 403, r.status)
check('403 logged under the regular user who tried', rows.length === 1 && rows[0].UserId === free.id && rows[0].ActorRole === 'User' && rows[0].StatusCode === 403
  && rows[0].TargetType === 'User' && rows[0].TargetId === free.id, JSON.stringify(rows))

id0 = maxLogId()
r = await stats(adminToken, 'no-such-user-' + run); await settle()
rows = logsAfter(id0)
check('unknown user ID returns 404', r.status === 404 && /User not found/.test(r.text), `${r.status} ${r.text}`)
check('404 logged under the admin as failed', rows.length === 1 && rows[0].UserId === admin.id && rows[0].StatusCode === 404 && rows[0].IsSuccessful === false, JSON.stringify(rows))

id0 = maxLogId()
r = await stats(adminToken, free.id); await settle()
rows = logsAfter(id0)
check('admin request returns 200', r.status === 200, `${r.status} ${r.text}`)
check('200 logged once: actor = admin, target = the viewed user', rows.length === 1 && rows[0].Action === 'admin.users.statistics' && rows[0].UserId === admin.id
  && rows[0].ActorRole === 'Admin' && rows[0].IsSuccessful === true && rows[0].TargetType === 'User' && rows[0].TargetId === free.id, JSON.stringify(rows))
check('activity filter accepts the new action name', (await api('GET', '/api/admin/activities?action=admin.users.statistics', { token: adminToken })).status === 200)

// ================= response shape and secrets =================
section('Response shape and sensitive data')
const d = r.data
check('top-level fields are exactly the documented ones', Object.keys(d).sort().join() === 'activity,effectivePackage,email,pendingPackage,pendingPackageEffectiveAtUtc,photos,roles,subscription,userId', Object.keys(d).sort().join())
check('photo fields', Object.keys(d.photos).sort().join() === 'ownedPhotos,ownedPhotosWithImageFiles,recordedUploadsToday,recordedUploadsTotal', Object.keys(d.photos).sort().join())
check('subscription fields', Object.keys(d.subscription).sort().join() === 'maxPhotoSizeBytes,maxTotalPhotos,maxUploadsPerDay,remainingTotalPhotos,remainingUploadsToday', Object.keys(d.subscription).sort().join())
check('activity fields', Object.keys(d.activity).sort().join() === 'failedActivities,lastActivityAtUtc,recordedActivities,successfulActivities,successfulOriginalDownloads,successfulPhotoEdits,successfulProcessedDownloads,successfulSearches', Object.keys(d.activity).sort().join())
const secrets = sql(`select "PasswordHash" || '|' || "SecurityStamp" || '|' || "ConcurrencyStamp" from "AspNetUsers" where "Id"='${free.id}'`).split('|')
check('no password hash, security stamp or concurrency stamp values in the response', secrets.every(s => s && !r.text.includes(s)))
check('no sensitive field names in the response', !/password|securitystamp|concurrencystamp|token|lockout|phonenumber|normalized/i.test(r.text), r.text)
check('user info: id, email, roles', d.userId === free.id && d.email === free.email && JSON.stringify(d.roles) === '["User"]', JSON.stringify(d))

// ================= no recorded activity =================
section('User with no recorded activity')
r = await stats(adminToken, quiet.id)
check('registered user who never logged in: all activity counts 0', r.status === 200 && Object.entries(r.data.activity).every(([k, v]) => k === 'lastActivityAtUtc' || v === 0), JSON.stringify(r.data.activity))
check('last activity is null', r.data.activity.lastActivityAtUtc === null, JSON.stringify(r.data.activity))
check('registration itself is anonymous, so it is not counted', Number(sql(`select count(*) from "ActivityLogs" where "Action"='auth.register' and "UserId" is null`)) >= 5)
check('no photos and no uploads', JSON.stringify(r.data.photos) === '{"ownedPhotos":0,"ownedPhotosWithImageFiles":0,"recordedUploadsTotal":0,"recordedUploadsToday":0}', JSON.stringify(r.data.photos))

// ================= existing (backfilled) data =================
section('Existing user with photos and backfilled uploads')
const existing = sql(`select "UserId" from "UploadHistories" h join "AspNetUsers" u on u."Id"=h."UserId" where u."Email" not like '%@test.local' group by "UserId" order by count(*) desc, "UserId" limit 1`)
r = await stats(adminToken, existing)
check('existing user found', r.status === 200 && existing.length > 0, `${r.status} ${existing}`)
matchesTruth('existing user', r.data, existing)
check('existing user has backfilled uploads and owned photos', r.data.photos.recordedUploadsTotal > 0 && r.data.photos.ownedPhotos > 0, JSON.stringify(r.data.photos))
const existingPkg = sql(`select "CurrentPackage" from "AspNetUsers" where "Id"='${existing}'`)
check('existing user limits come from their package', JSON.stringify([r.data.subscription.maxPhotoSizeBytes, r.data.subscription.maxUploadsPerDay, r.data.subscription.maxTotalPhotos]) === JSON.stringify(LIMITS[existingPkg]), existingPkg)
check('text-only photos (no owner) are not counted for anyone', Number(sql(`select count(*) from "Photos" where "OwnerId" is null`)) >= 1)

// ================= three packages =================
section('All three packages')
for (const [u, pkg] of [[free, 'FREE'], [pro, 'PRO'], [gold, 'GOLD']]) {
  r = await stats(adminToken, u.id)
  const s = r.data.subscription
  check(`${pkg}: limits ${LIMITS[pkg].join('/')}`, r.data.effectivePackage === pkg && s.maxPhotoSizeBytes === LIMITS[pkg][0] && s.maxUploadsPerDay === LIMITS[pkg][1] && s.maxTotalPhotos === LIMITS[pkg][2], JSON.stringify(r.data))
  check(`${pkg}: nothing used yet, so remaining equals the limits`, s.remainingUploadsToday === LIMITS[pkg][1] && s.remainingTotalPhotos === LIMITS[pkg][2], JSON.stringify(s))
}
// Same numbers as the user's own subscription endpoint (the same calculation is reused).
const subFree = await api('GET', '/api/subscription', { token: freeToken })
r = await stats(adminToken, free.id)
check('limits and remaining match the user\'s own /api/subscription', subFree.data.maxPhotoSizeBytes === r.data.subscription.maxPhotoSizeBytes && subFree.data.maxUploadsPerDay === r.data.subscription.maxUploadsPerDay
  && subFree.data.maxTotalPhotos === r.data.subscription.maxTotalPhotos && subFree.data.remainingUploadsToday === r.data.subscription.remainingUploadsToday
  && subFree.data.remainingTotalPhotos === r.data.subscription.remainingTotalPhotos, JSON.stringify([subFree.data, r.data.subscription]))

// ================= uploads, deletion =================
section('Uploads and deletion')
const up1 = await upload(freeToken, 'patches.png', 'stat photo 1')
const up2 = await upload(freeToken, 'patches.jpg', 'stat photo 2')
check('two uploads succeed', up1.status === 201 && up2.status === 201, `${up1.status} ${up2.status}`)
r = await stats(adminToken, free.id)
check('after 2 uploads: owned 2, with files 2, recorded 2, today 2', JSON.stringify(r.data.photos) === '{"ownedPhotos":2,"ownedPhotosWithImageFiles":2,"recordedUploadsTotal":2,"recordedUploadsToday":2}', JSON.stringify(r.data.photos))
check('FREE remaining: 1 upload today, 18 photos', r.data.subscription.remainingUploadsToday === 1 && r.data.subscription.remainingTotalPhotos === 18, JSON.stringify(r.data.subscription))
const del = await api('DELETE', `/api/admin/photos/${up1.data.id}`, { token: adminToken })
check('admin deletes one of the photos', del.status === 204, del.status)
r = await stats(adminToken, free.id)
check('after deletion: owned 1, but upload history still 2 total and 2 today', JSON.stringify(r.data.photos) === '{"ownedPhotos":1,"ownedPhotosWithImageFiles":1,"recordedUploadsTotal":2,"recordedUploadsToday":2}', JSON.stringify(r.data.photos))
check('deleting does not give back a daily upload (remaining 1), but frees capacity (19)', r.data.subscription.remainingUploadsToday === 1 && r.data.subscription.remainingTotalPhotos === 19, JSON.stringify(r.data.subscription))
matchesTruth('FREE user after uploads', r.data, free.id)

// ================= UTC day boundary =================
section('UTC daily boundary')
const boundary = await register('statboundary', 'FREE')
// Disposable database only: history rows just before and exactly at 00:00 UTC today. Negative photo IDs never clash with real photos.
const base = -Number(sql('select coalesce(max(abs(least("PhotoId", 0))), 0) from "UploadHistories"')) - 10
sql(`insert into "UploadHistories" ("UserId","PhotoId","UploadedAtUtc") values
  ('${boundary.id}', ${base - 1}, date_trunc('day', now() at time zone 'utc') - interval '1 microsecond'),
  ('${boundary.id}', ${base - 2}, date_trunc('day', now() at time zone 'utc') - interval '1 day'),
  ('${boundary.id}', ${base - 3}, date_trunc('day', now() at time zone 'utc')),
  ('${boundary.id}', ${base - 4}, date_trunc('day', now() at time zone 'utc') + interval '1 microsecond')`)
r = await stats(adminToken, boundary.id)
check('23:59:59.999999 yesterday is not today; 00:00:00 today is', r.data.photos.recordedUploadsTotal === 4 && r.data.photos.recordedUploadsToday === 2, JSON.stringify(r.data.photos))
check('remaining today uses only today\'s uploads (3 - 2 = 1)', r.data.subscription.remainingUploadsToday === 1, JSON.stringify(r.data.subscription))
check('history rows for deleted photos count, but they are not owned photos', r.data.photos.ownedPhotos === 0 && r.data.subscription.remainingTotalPhotos === 20, JSON.stringify(r.data))
const subB = await api('GET', '/api/subscription', { token: await login(boundary.email) })
check('same day boundary as the user\'s own subscription endpoint', subB.data.photosUploadedToday === 2 && subB.data.remainingUploadsToday === 1, JSON.stringify(subB.data))

// ================= effective and pending =================
section('Effective and pending packages')
const req = await api('POST', '/api/subscription/change', { token: proToken, json: { package: 'GOLD' } })
check('PRO user requests GOLD (scheduled for tomorrow)', req.status === 200 || req.status === 204, `${req.status} ${req.text}`)
r = await stats(adminToken, pro.id)
check('future pending: effective PRO, pending GOLD with its date', r.data.effectivePackage === 'PRO' && r.data.pendingPackage === 'GOLD' && r.data.pendingPackageEffectiveAtUtc !== null, JSON.stringify(r.data))
check('future pending: limits are still PRO', r.data.subscription.maxUploadsPerDay === 10 && r.data.subscription.maxTotalPhotos === 100, JSON.stringify(r.data.subscription))
// Disposable database only: move the pending date into the past, as if midnight had passed.
sql(`update "AspNetUsers" set "PendingPackageEffectiveAtUtc" = now() at time zone 'utc' - interval '1 minute' where "Id"='${pro.id}'`)
const beforeDue = sql(`select "CurrentPackage" || '|' || coalesce("PendingPackage",'') || '|' || coalesce("PendingPackageEffectiveAtUtc"::text,'') from "AspNetUsers" where "Id"='${pro.id}'`)
id0 = maxLogId()
r = await stats(adminToken, pro.id); await settle()
check('due pending: effective GOLD, nothing pending (what the user would see)', r.data.effectivePackage === 'GOLD' && r.data.pendingPackage === null && r.data.pendingPackageEffectiveAtUtc === null, JSON.stringify(r.data))
check('due pending: GOLD limits and remaining', r.data.subscription.maxUploadsPerDay === 30 && r.data.subscription.remainingTotalPhotos === 500, JSON.stringify(r.data.subscription))
check('statistics did NOT activate the package in the database', sql(`select "CurrentPackage" || '|' || coalesce("PendingPackage",'') || '|' || coalesce("PendingPackageEffectiveAtUtc"::text,'') from "AspNetUsers" where "Id"='${pro.id}'`) === beforeDue, beforeDue)
check('no package_activated event was published by statistics', logsAfter(id0).every(x => x.Action === 'admin.users.statistics'), JSON.stringify(logsAfter(id0).map(x => x.Action)))
await api('GET', '/api/subscription', { token: proToken }); await settle()
check('the user\'s own next request activates it as before', sql(`select "CurrentPackage" || '|' || coalesce("PendingPackage",'') from "AspNetUsers" where "Id"='${pro.id}'`) === 'GOLD|')

// ================= downgrade =================
section('Remaining capacity after a downgrade')
const dg = await register('statdown', 'GOLD'); const dgToken = await login(dg.email)
for (let i = 0; i < 4; i++) { const u = await upload(dgToken, 'patches.png', `down ${i}`); if (u.status !== 201) throw new Error('upload failed ' + u.text) }
// Disposable database only: 18 more owned photos without files, so the user owns 22 photos (more than FREE allows).
sql(`insert into "Photos" ("Description","Author","OwnerId") select 'owned text ' || g, '${dg.email}', '${dg.id}' from generate_series(1, 18) g`)
r = await stats(adminToken, dg.id)
check('GOLD before downgrade: 22 owned, 4 with files, 26 today remaining, 478 capacity', r.data.photos.ownedPhotos === 22 && r.data.photos.ownedPhotosWithImageFiles === 4
  && r.data.subscription.remainingUploadsToday === 26 && r.data.subscription.remainingTotalPhotos === 478, JSON.stringify(r.data))
const down = await api('PUT', `/api/admin/users/${dg.id}/package`, { token: adminToken, json: { package: 'FREE' } })
check('admin downgrades to FREE', down.status === 200, down.status)
r = await stats(adminToken, dg.id)
check('after downgrade: FREE limits, remaining never negative (0 today, 0 capacity)', r.data.effectivePackage === 'FREE' && r.data.subscription.maxTotalPhotos === 20
  && r.data.subscription.remainingUploadsToday === 0 && r.data.subscription.remainingTotalPhotos === 0, JSON.stringify(r.data))
check('photos and history are untouched by the downgrade', r.data.photos.ownedPhotos === 22 && r.data.photos.recordedUploadsTotal === 4, JSON.stringify(r.data.photos))
const blocked = await upload(dgToken, 'patches.png', 'over the limit')
check('consistent with enforcement: the next upload is refused', blocked.status === 400 || blocked.status === 403 || blocked.status === 409, `${blocked.status} ${blocked.text}`)

// ================= activity counts =================
section('Activity counts')
const act = await register('statactor', 'PRO'); const actToken = await login(act.email)
const myPhoto = (await upload(actToken, 'patches.png', 'actor photo')).data.id
const otherPhoto = (await upload(proToken, 'patches.png', 'someone else')).data.id
const expect = { search: 0, orig: 0, proc: 0, edit: 0 }
const okReq = async (label, p, key) => { const x = await p; check(`request ${label} returns ${x.status}`, x.status === 200, x.text); if (key) expect[key]++ }
await okReq('search 1', api('GET', '/api/photos/search?hashtag=none' + run, { token: actToken }), 'search')
await okReq('search 2', api('GET', '/api/photos/search?author=x', { token: actToken }), 'search')
await okReq('original download 1', api('GET', `/api/photos/${myPhoto}/download`, { token: actToken }), 'orig')
await okReq('original download 2', api('GET', `/api/photos/${otherPhoto}/download`, { token: actToken }), 'orig')
await okReq('processed download', api('GET', `/api/photos/${myPhoto}/download/processed?format=JPG&sepia=true`, { token: actToken }), 'proc')
await okReq('own edit', api('PUT', `/api/photos/${myPhoto}`, { token: actToken, json: { description: 'edited by owner', hashtags: ['mine'] } }), 'edit')
const f1 = await api('GET', '/api/photos/search?pageSize=0', { token: actToken })
const f2 = await api('GET', '/api/photos/999999999/download', { token: actToken })
const f3 = await api('GET', `/api/photos/${myPhoto}/download/processed?format=GIF`, { token: actToken })
const f4 = await api('PUT', `/api/photos/${otherPhoto}`, { token: actToken, json: { description: 'not mine', hashtags: [] } })
const f5 = await api('GET', '/api/admin/users', { token: actToken })
check('failing requests fail (400/404/400/403/403)', [f1, f2, f3, f4, f5].map(x => x.status).join() === '400,404,400,403,403', [f1, f2, f3, f4, f5].map(x => x.status).join())
// Anonymous requests are never anyone's activity.
await api('GET', '/api/photos/search?author=anon')
await api('GET', `/api/photos/${myPhoto}/download`)
await settle()
r = await stats(adminToken, act.id)
const a = r.data.activity
check(`successful searches = ${expect.search}`, a.successfulSearches === expect.search, a.successfulSearches)
check(`successful original downloads = ${expect.orig}`, a.successfulOriginalDownloads === expect.orig, a.successfulOriginalDownloads)
check(`successful processed downloads = ${expect.proc}`, a.successfulProcessedDownloads === expect.proc, a.successfulProcessedDownloads)
check(`successful photo edits = ${expect.edit}`, a.successfulPhotoEdits === expect.edit, a.successfulPhotoEdits)
// login + upload + 6 successful requests = 8 successful; 5 failed.
check('successful 8 (login, upload, 6 requests), failed 5, total 13', a.successfulActivities === 8 && a.failedActivities === 5 && a.recordedActivities === 13, JSON.stringify(a))
check('successful + failed = total', a.successfulActivities + a.failedActivities === a.recordedActivities)
matchesTruth('actor', r.data, act.id)
const lastRow = sql(`select to_char(max("TimestampUtc"), 'YYYY-MM-DD"T"HH24:MI:SS.US') from "ActivityLogs" where "UserId"='${act.id}'`)
check('last activity = newest row of this user', isoMicros(a.lastActivityAtUtc) === lastRow, `${a.lastActivityAtUtc} vs ${lastRow}`)

// ================= admin vs target attribution =================
section('Administrator actions are not the target user\'s activity')
const beforeTarget = (await stats(adminToken, act.id)).data.activity
await settle()
const adminBefore = (await stats(adminToken, admin.id)).data.activity
await settle()
await api('GET', `/api/admin/users/${act.id}`, { token: adminToken })
await api('PUT', `/api/admin/photos/${myPhoto}`, { token: adminToken, json: { description: 'moderated', hashtags: [] } })
await api('PUT', `/api/admin/users/${act.id}/package`, { token: adminToken, json: { package: 'GOLD' } })
await api('GET', `/api/photos/${myPhoto}/download`, { token: adminToken })
await api('GET', `/api/admin/users/${act.id}/statistics`, { token: adminToken })
await api('GET', `/api/admin/users/${act.id}/statistics`, { token: adminToken })
await settle()
const afterTarget = (await stats(adminToken, act.id)).data.activity
check('target user\'s counts unchanged after admin view, edit, package change, download and 2 stats views', JSON.stringify(afterTarget) === JSON.stringify(beforeTarget), JSON.stringify([beforeTarget, afterTarget]))
await settle()
const adminAfter = (await stats(adminToken, admin.id)).data
// A request is logged after it is answered, so it never counts itself. Between the two snapshots the admin made:
// the stats request that read adminBefore (1) + the 6 requests above + the afterTarget stats request (1) = 8.
check('the admin\'s own count grew by exactly the 8 requests the admin made', adminAfter.activity.recordedActivities === adminBefore.recordedActivities + 8, `${adminBefore.recordedActivities} -> ${adminAfter.activity.recordedActivities}`)
check('the admin\'s download is counted for the admin', adminAfter.activity.successfulOriginalDownloads === adminBefore.successfulOriginalDownloads + 1)
check('admin roles listed (sorted)', JSON.stringify(adminAfter.roles) === '["Admin","User"]', JSON.stringify(adminAfter.roles))
const sysRows = Number(sql(`select count(*) from "ActivityLogs" where "UserId" is null and "ActorRole"='System' and "TargetId"='${pro.id}'`))
r = await stats(adminToken, pro.id)
check('System package activation (target = user) is not counted as the user\'s activity', sysRows === 1 && r.data.activity.recordedActivities === Number(sql(`select count(*) from "ActivityLogs" where "UserId"='${pro.id}'`)), `${sysRows}`)

// ================= no unintended changes =================
section('Statistics change nothing except one log row')
const dbBefore = dbFingerprint(), upBefore = uploadsFingerprint()
id0 = maxLogId()
for (const u of [free, pro, gold, quiet, dg, act, boundary, admin]) { const x = await stats(adminToken, u.id); if (x.status !== 200) throw new Error('stats failed') }
await stats(adminToken, existing)
await settle()
check('all tables except ActivityLogs are identical after 9 statistics requests', dbFingerprint() === dbBefore)
check('uploads folder identical', uploadsFingerprint() === upBefore)
rows = logsAfter(id0)
check('exactly 9 new log rows, all admin.users.statistics by the admin', rows.length === 9 && rows.every(x => x.Action === 'admin.users.statistics' && x.UserId === admin.id && x.TargetType === 'User'), JSON.stringify(rows.map(x => x.Action)))

console.log(out.join('\n'))
console.log(`\nStep 8C statistics: ${pass} passed, ${fail} failed`)
process.exit(fail === 0 ? 0 : 1)
