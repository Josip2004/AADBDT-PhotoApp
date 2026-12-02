// Step 8A: admin API (users, packages, photos via the Command pattern, authorization, old text-only photos).
// Runs only against the disposable test environment (see tests/README.md). Importing ./lib/env.mjs
// verifies the recorded container, cluster and database first and stops the process if anything is wrong.
import fs from 'node:fs'
import path from 'node:path'
import crypto from 'node:crypto'
import { API as B, IMAGES as IMGS, UPLOADS, SUITE_DIR, sql, promote, outputPath } from './lib/env.mjs'
const run = crypto.randomBytes(3).toString('hex')
let pass = 0, fail = 0
const results = []

function check(name, cond, detail = '') {
  if (cond) pass++; else fail++
  results.push(`${cond ? 'PASS' : 'FAIL'}  ${name}${!cond && detail ? '  -> ' + detail : ''}`)
}

async function api(method, url, { token, json, form } = {}) {
  const headers = {}
  if (token) headers.Authorization = `Bearer ${token}`
  let body
  if (json !== undefined) { headers['Content-Type'] = 'application/json'; body = JSON.stringify(json) }
  if (form) body = form
  const res = await fetch(B + url, { method, headers, body })
  const text = await res.text()
  let data = text
  try { data = JSON.parse(text) } catch { /* plain text */ }
  return { status: res.status, data, text, headers: res.headers }
}


const sha = f => crypto.createHash('sha256').update(fs.readFileSync(f)).digest('hex')
const snapshot = () => Object.fromEntries(fs.readdirSync(UPLOADS).map(f => [f, sha(path.join(UPLOADS, f))]))

async function register(name, pkg) {
  const email = `${name}-${run}@test.local`
  const r = await api('POST', '/api/auth/register', { json: { email, password: 'Test1234', package: pkg } })
  if (r.status !== 201) throw new Error('register failed ' + r.text)
  return { email, id: r.data.id }
}
async function login(email) {
  const r = await api('POST', '/api/auth/login', { json: { email, password: 'Test1234' } })
  return r.status === 200 ? r.data.accessToken : null
}
async function upload(token, file, description, hashtags) {
  const form = new FormData()
  form.append('File', new Blob([fs.readFileSync(path.join(IMGS, file))]), file)
  form.append('Description', description)
  for (const h of hashtags) form.append('Hashtags', h)
  return api('POST', '/api/photos/upload', { token, form })
}

// ---------- setup ----------
const admin = await register('admin', 'GOLD')
const userA = await register('usera', 'FREE')
const userB = await register('userb', 'PRO')
check('promote-admin CLI still works', /is now an Admin/.test(promote(admin.email)))
const adminToken = await login(admin.email)
let tokenA = await login(userA.email)
const tokenB = await login(userB.email)

// ---------- authorization ----------
const adminEndpoints = [
  ['GET', '/api/admin/users'], ['GET', `/api/admin/users/${userA.id}`], ['PUT', `/api/admin/users/${userA.id}`],
  ['PUT', `/api/admin/users/${userA.id}/package`], ['GET', '/api/admin/photos'], ['PUT', '/api/admin/photos/5'], ['DELETE', '/api/admin/photos/5'],
]
for (const [m, u] of adminEndpoints) {
  const body = m === 'PUT' ? { json: { email: 'x@y.z', package: 'GOLD', description: 'x', hashtags: [] } } : {}
  const anon = await api(m, u, body)
  check(`anonymous ${m} ${u} -> 401`, anon.status === 401, anon.status)
  const reg = await api(m, u, { ...body, token: tokenA })
  check(`regular user ${m} ${u} -> 403`, reg.status === 403, reg.status)
}
check('photo 5 untouched by rejected requests', sql('select count(*) from "Photos" where "Id"=5') === '1')
const me = await api('GET', '/api/auth/me', { token: adminToken })
check('admin /me shows Admin and User roles', me.data.roles?.includes('Admin') && me.data.roles?.includes('User'), JSON.stringify(me.data))
check('admin GET /api/admin/users -> 200', (await api('GET', '/api/admin/users', { token: adminToken })).status === 200)
check('admin can use /api/subscription', (await api('GET', '/api/subscription', { token: adminToken })).status === 200)
const adminUpload = await upload(adminToken, 'patches.png', 'admin own photo', ['adminown'])
check('admin can upload', adminUpload.status === 201, adminUpload.text)
const adminOwnEdit = await api('PUT', `/api/photos/${adminUpload.data.id}`, { token: adminToken, json: { description: 'admin own edited', hashtags: ['adminown'] } })
check('admin can edit own photo through the normal endpoint', adminOwnEdit.status === 200)
check('admin cannot edit another user\'s photo through the normal endpoint', (await api('PUT', '/api/photos/5', { token: adminToken, json: { description: 'x', hashtags: [] } })).status === 403)

// ---------- user management ----------
const all = await api('GET', '/api/admin/users?pageSize=50', { token: adminToken })
check('list users returns all users', all.status === 200 && all.data.totalCount === Number(sql('select count(*) from "AspNetUsers"')), JSON.stringify(all.data).slice(0, 200))
const p1 = await api('GET', '/api/admin/users?page=1&pageSize=2', { token: adminToken })
const p2 = await api('GET', '/api/admin/users?page=2&pageSize=2', { token: adminToken })
check('pagination: 2 per page, different users, correct totalPages',
  p1.data.items.length === 2 && p2.data.items.length === 2 && p1.data.items[0].id !== p2.data.items[0].id && p1.data.totalPages === Math.ceil(p1.data.totalCount / 2))
const beyond = await api('GET', '/api/admin/users?page=999&pageSize=50', { token: adminToken })
check('page past the end returns empty list', beyond.status === 200 && beyond.data.items.length === 0)
for (const q of ['page=0', 'pageSize=0', 'pageSize=51', 'page=abc', 'page=1000001', 'search=' + encodeURIComponent('a\u0001b'), 'search=' + 'x'.repeat(257)]) {
  const r = await api('GET', '/api/admin/users?' + q, { token: adminToken })
  check(`invalid users query "${q.slice(0, 20)}" -> 400`, r.status === 400, r.status)
}
const search = await api('GET', `/api/admin/users?search=USERA-${run.toUpperCase()}`, { token: adminToken })
check('search by part of email, case-insensitive', search.data.totalCount === 1 && search.data.items[0].id === userA.id, JSON.stringify(search.data))
const detail = await api('GET', `/api/admin/users/${userA.id}`, { token: adminToken })
const keys = Object.keys(detail.data).sort().join(',')
check('user details returned', detail.status === 200 && detail.data.email === userA.email && detail.data.currentPackage === 'FREE' && detail.data.roles.join() === 'User', JSON.stringify(detail.data))
check('only safe fields returned', keys === 'currentPackage,email,id,pendingPackage,pendingPackageEffectiveAtUtc,roles,userName', keys)
check('no sensitive values anywhere in user list', !/passwordhash|securitystamp|concurrencystamp|AQAAAA/i.test(all.text))
check('missing user -> 404', (await api('GET', '/api/admin/users/does-not-exist', { token: adminToken })).status === 404)

const newEmailA = `usera-renamed-${run}@test.local`
const upd = await api('PUT', `/api/admin/users/${userA.id}`, { token: adminToken, json: { email: `  ${newEmailA}  `, roles: ['Admin'], passwordHash: 'x', currentPackage: 'GOLD' } })
check('update email -> 200, user name follows email', upd.status === 200 && upd.data.email === newEmailA && upd.data.userName === newEmailA, upd.text)
check('extra fields (roles, password, package) ignored', upd.data.roles?.join() === 'User' && upd.data.currentPackage === 'FREE')
check('normalized columns updated', sql(`select "NormalizedEmail" = upper('${newEmailA}') and "NormalizedUserName" = upper('${newEmailA}') from "AspNetUsers" where "Id"='${userA.id}'`) === 't')
check('user logs in with new email', (tokenA = await login(newEmailA)) !== null)
check('old email no longer logs in', (await login(userA.email)) === null)
userA.email = newEmailA
for (const [label, email, code] of [['invalid email', 'not-an-email', 400], ['empty email', '   ', 400], ['missing email', undefined, 400],
  ['too long email', 'a'.repeat(250) + '@test.local', 400], ['email with space', 'a b@test.local', 400],
  ['duplicate email', userB.email, 409], ['duplicate email in other case', userB.email.toUpperCase(), 409]]) {
  const r = await api('PUT', `/api/admin/users/${userA.id}`, { token: adminToken, json: email === undefined ? {} : { email } })
  check(`reject ${label} -> ${code}`, r.status === code, `${r.status} ${r.text}`)
}
check('rejected updates left the email unchanged', sql(`select "Email" from "AspNetUsers" where "Id"='${userA.id}'`) === newEmailA)
check('update missing user -> 404', (await api('PUT', '/api/admin/users/does-not-exist', { token: adminToken, json: { email: `nobody-${run}@test.local` } })).status === 404)

// ---------- packages ----------
const reqPro = await api('POST', '/api/subscription/change', { token: tokenA, json: { package: 'PRO' } })
check('user schedules own change (pending PRO)', reqPro.status === 200 && reqPro.data.pendingPackage === 'PRO')
const toGold = await api('PUT', `/api/admin/users/${userA.id}/package`, { token: adminToken, json: { package: 'GOLD' } })
check('admin sets GOLD: active immediately, pending cleared', toGold.status === 200 && toGold.data.currentPackage === 'GOLD' && toGold.data.pendingPackage === null && toGold.data.pendingPackageEffectiveAtUtc === null, toGold.text)
const subA = await api('GET', '/api/subscription', { token: tokenA })
check('user sees GOLD limits at once', subA.data.currentPackage === 'GOLD' && subA.data.maxUploadsPerDay === 30 && subA.data.pendingPackage === null)
check('admin change does not reset the once-per-day rule', subA.data.canRequestChangeToday === false)
for (const pkg of ['FREE', 'PRO', 'GOLD', 'FREE']) {
  const r = await api('PUT', `/api/admin/users/${userA.id}/package`, { token: adminToken, json: { package: pkg } })
  check(`admin change to ${pkg}`, r.status === 200 && r.data.currentPackage === pkg)
}
for (const bad of ['PLATINUM', 'gold', '']) {
  const r = await api('PUT', `/api/admin/users/${userA.id}/package`, { token: adminToken, json: { package: bad } })
  check(`invalid package "${bad}" -> 400`, r.status === 400, r.status)
}
check('package for missing user -> 404', (await api('PUT', '/api/admin/users/does-not-exist/package', { token: adminToken, json: { package: 'PRO' } })).status === 404)

// user B: once-per-day rule still works
const b1 = await api('POST', '/api/subscription/change', { token: tokenB, json: { package: 'GOLD' } })
const b2 = await api('POST', '/api/subscription/change', { token: tokenB, json: { package: 'FREE' } })
check('normal user change scheduled for tomorrow', b1.status === 200 && b1.data.pendingPackage === 'GOLD' && b1.data.currentPackage === 'PRO')
check('second user change today rejected', b2.status === 400 && /one package change per day/.test(b2.text), b2.text)
check('requesting the active package still rejected', (await api('POST', '/api/subscription/change', { token: tokenA, json: { package: 'FREE' } })).status === 400)

// downgrade when over the new limits: B (PRO) uploads 4 photos, admin downgrades to FREE (3 per day)
const bPhotos = []
for (let i = 0; i < 4; i++) {
  const r = await upload(tokenB, ['patches.jpg', 'patches.png', 'patches.bmp', 'patches.png'][i], `userb photo ${i}`, i < 2 ? ['shared8a', `b${i}`] : [`b${i}`])
  check(`user B upload ${i + 1} on PRO`, r.status === 201, r.text)
  bPhotos.push(r.data.id)
}
const beforeDown = await api('GET', '/api/subscription', { token: tokenB })
const down = await api('PUT', `/api/admin/users/${userB.id}/package`, { token: adminToken, json: { package: 'FREE' } })
const afterDown = await api('GET', '/api/subscription', { token: tokenB })
check('downgrade to FREE: pending GOLD cleared', down.data.currentPackage === 'FREE' && down.data.pendingPackage === null)
check('photos kept and upload history preserved', afterDown.data.totalPhotosUploaded === beforeDown.data.totalPhotosUploaded && afterDown.data.photosUploadedToday === 4
  && Number(sql(`select count(*) from "Photos" where "OwnerId"='${userB.id}'`)) === 4)
check('remaining uploads today is 0, not negative', afterDown.data.remainingUploadsToday === 0)
const blocked = await upload(tokenB, 'patches.png', 'over limit', [])
check('further upload blocked by FREE limit -> 403', blocked.status === 403 && /3 uploads per day/.test(blocked.text), blocked.text)
for (const id of bPhotos) check(`B photo ${id} still downloadable`, (await api('GET', `/api/photos/${id}/download`)).status === 200)

// concurrency 1: user's own request races the admin change (fresh users, one request each)
let consistent = true
for (let i = 0; i < 6; i++) {
  const u = await register(`race${i}`, 'FREE')
  const t = await login(u.email)
  await Promise.all([
    api('POST', '/api/subscription/change', { token: t, json: { package: 'GOLD' } }),
    api('PUT', `/api/admin/users/${u.id}/package`, { token: adminToken, json: { package: 'GOLD' } }),
  ])
  const row = sql(`select "CurrentPackage" || '|' || coalesce("PendingPackage", '') || '|' || coalesce("PendingPackageEffectiveAtUtc"::text, '') from "AspNetUsers" where "Id"='${u.id}'`)
  const [cur, pend, eff] = row.split('|')
  if (cur !== 'GOLD' || pend === cur || (pend === '') !== (eff === '')) { consistent = false; results.push('   race state: ' + row) }
}
check('user request vs admin change: never pending == current, never half-set pending', consistent)

// concurrency 2: email update (UserManager writes the whole row) races a package change
let noLostUpdate = true
for (let i = 0; i < 8; i++) {
  await api('PUT', `/api/admin/users/${userA.id}/package`, { token: adminToken, json: { package: 'FREE' } })
  const [e, p] = await Promise.all([
    api('PUT', `/api/admin/users/${userA.id}`, { token: adminToken, json: { email: `usera-race${i}-${run}@test.local` } }),
    api('PUT', `/api/admin/users/${userA.id}/package`, { token: adminToken, json: { package: 'GOLD' } }),
  ])
  const pkg = sql(`select "CurrentPackage" from "AspNetUsers" where "Id"='${userA.id}'`)
  if (e.status !== 200 || p.status !== 200 || pkg !== 'GOLD') { noLostUpdate = false; results.push(`   iteration ${i}: email ${e.status}, package ${p.status}, final ${pkg}`) }
}
check('email update never overwrites a simultaneous package change', noLostUpdate)
userA.email = `usera-race7-${run}@test.local`
tokenA = await login(userA.email)

// ---------- photos ----------
const photosAll = await api('GET', '/api/admin/photos?pageSize=50', { token: adminToken })
check('admin photo list shows all photos', photosAll.status === 200 && photosAll.data.totalCount === Number(sql('select count(*) from "Photos"')))
const p5 = photosAll.data.items.find(p => p.id === 5)
check('admin photo fields present, no storage path', p5 && 'ownerId' in p5 && 'ownerEmail' in p5 && p5.storedFileSizeBytes > 0 && p5.imageUrl === '/api/photos/5/image' && !/StoredFilePath|uploads|\.png"/i.test(photosAll.text), JSON.stringify(p5))
const legacy = photosAll.data.items.find(p => p.id === 1)
check('legacy photo listed with null owner and no URLs', legacy && legacy.ownerId === null && legacy.imageUrl === null && legacy.storedFileSizeBytes === null)
check('legacy photo sorted last', photosAll.data.items.at(-1).id === 1)
const byOwner = await api('GET', `/api/admin/photos?ownerId=${userB.id}`, { token: adminToken })
check('filter by owner', byOwner.data.totalCount === 4 && byOwner.data.items.every(p => p.ownerId === userB.id && p.ownerEmail === userB.email))
check('unknown owner -> empty list', (await api('GET', '/api/admin/photos?ownerId=nobody', { token: adminToken })).data.totalCount === 0)
check('invalid photo paging -> 400', (await api('GET', '/api/admin/photos?pageSize=100', { token: adminToken })).status === 400)

const aUpload = await upload(tokenA, 'patches.jpg', 'user A photo', ['apic'])
const aId = aUpload.data.id
const adminEdit = await api('PUT', `/api/admin/photos/${aId}`, { token: adminToken, json: { description: '  edited by admin  ', hashtags: ['#Moderated', 'apic', 'apic'] } })
check('admin edits another user\'s photo', adminEdit.status === 200 && adminEdit.data.description === 'edited by admin' && adminEdit.data.hashtags.join() === 'apic,moderated', adminEdit.text)
check('owner and author unchanged after admin edit', adminEdit.data.ownerId === userA.id && sql(`select "OwnerId" from "Photos" where "Id"=${aId}`) === userA.id)
const s0 = await api('GET', '/api/photos/search?hashtag=moderated')
check('search finds admin-edited hashtag', s0.data.totalCount === 1 && s0.data.items[0].id === aId, s0.text)
const legacyEdit = await api('PUT', '/api/admin/photos/1', { token: adminToken, json: { description: 'legacy edited by admin', hashtags: ['legacy'] } })
check('admin edits legacy text-only photo', legacyEdit.status === 200 && legacyEdit.data.hashtags.join() === 'legacy')
check('admin edit without hashtags -> 400', (await api('PUT', `/api/admin/photos/${aId}`, { token: adminToken, json: { description: 'x' } })).status === 400)
check('admin edit empty description -> 400', (await api('PUT', `/api/admin/photos/${aId}`, { token: adminToken, json: { description: ' ', hashtags: [] } })).status === 400)
check('admin edit missing photo -> 404', (await api('PUT', '/api/admin/photos/999999', { token: adminToken, json: { description: 'x', hashtags: [] } })).status === 404)
check('user A still cannot edit B\'s photo', (await api('PUT', `/api/photos/${bPhotos[0]}`, { token: tokenA, json: { description: 'hack', hashtags: [] } })).status === 403)
check('user A still cannot edit legacy photo', (await api('PUT', '/api/photos/1', { token: tokenA, json: { description: 'hack', hashtags: [] } })).status === 403)
check('user A can still edit own photo', (await api('PUT', `/api/photos/${aId}`, { token: tokenA, json: { description: 'mine again', hashtags: ['apic'] } })).status === 200)

// delete a photo with image and thumbnail (B's first photo, hashtags shared8a + b0)
const delId = bPhotos[0]
const delPath = sql(`select "StoredFilePath" from "Photos" where "Id"=${delId}`)
const delThumb = delPath.replace(/\.[a-z]+$/, '_thumb.jpg')
const sharedId = sql(`select "Id" from "Hashtags" where "Name"='shared8a'`)
const uniqueId = sql(`select "Id" from "Hashtags" where "Name"='b0'`)
const before = snapshot()
check('image and thumbnail exist before delete', fs.existsSync(path.join(UPLOADS, delPath)) && fs.existsSync(path.join(UPLOADS, delThumb)))
const del = await api('DELETE', `/api/admin/photos/${delId}`, { token: adminToken })
check('delete -> 204', del.status === 204, del.status)
check('photo row deleted', sql(`select count(*) from "Photos" where "Id"=${delId}`) === '0')
check('its hashtag links deleted', sql(`select count(*) from "PhotoHashtags" where "PhotoId"=${delId}`) === '0')
check('shared hashtag still exists and still linked to the other photo', sql(`select count(*) from "PhotoHashtags" where "HashtagId"=${sharedId}`) === '1' && sql(`select count(*) from "Hashtags" where "Id"=${sharedId}`) === '1')
check('hashtag rows are never deleted', sql(`select count(*) from "Hashtags" where "Id"=${uniqueId}`) === '1')
check('image and thumbnail files deleted', !fs.existsSync(path.join(UPLOADS, delPath)) && !fs.existsSync(path.join(UPLOADS, delThumb)))
const after = snapshot()
const changed = Object.keys(before).filter(f => f !== delPath && f !== delThumb && before[f] !== after[f])
check('all other files unchanged', changed.length === 0 && Object.keys(after).length === Object.keys(before).length - 2, changed.join())
check('user account not deleted', sql(`select count(*) from "AspNetUsers" where "Id"='${userB.id}'`) === '1')
const afterDelSub = await api('GET', '/api/subscription', { token: tokenB })
results.push(`   note: B photosUploadedToday after deleting one photo = ${afterDelSub.data.photosUploadedToday} (was 4)`)
check('deleted photo image -> 404', (await api('GET', `/api/photos/${delId}/image`)).status === 404)
check('delete again -> 404', (await api('DELETE', `/api/admin/photos/${delId}`, { token: adminToken })).status === 404)
check('delete missing photo -> 404', (await api('DELETE', '/api/admin/photos/999999', { token: adminToken })).status === 404)

// legacy text-only photo
const before2 = snapshot()
const delLegacy = await api('DELETE', '/api/admin/photos/1', { token: adminToken })
check('delete legacy text-only photo -> 204', delLegacy.status === 204 && sql('select count(*) from "Photos" where "Id"=1') === '0' && sql('select count(*) from "PhotoHashtags" where "PhotoId"=1') === '0')
check('legacy delete touched no files', JSON.stringify(snapshot()) === JSON.stringify(before2))

// photo whose files are missing: photo 6 has no thumbnail; remove its image copy too
const p6 = sql('select "StoredFilePath" from "Photos" where "Id"=6')
fs.unlinkSync(outputPath(UPLOADS, p6))
const before3 = snapshot()
const del6 = await api('DELETE', '/api/admin/photos/6', { token: adminToken })
check('delete photo with missing image and thumbnail -> 204', del6.status === 204 && sql('select count(*) from "Photos" where "Id"=6') === '0', del6.text)
check('missing-file delete touched no other files', JSON.stringify(snapshot()) === JSON.stringify(before3))

// ---------- normal features still work ----------
const gallery = await api('GET', '/api/photos')
check('gallery works', gallery.status === 200 && !gallery.data.some(p => p.id === delId || p.id === 1 || p.id === 6))
const s1 = await api('GET', '/api/photos/search?hashtag=moderated')
const s2 = await api('GET', '/api/photos/search?hashtag=apic')
check('search follows the owner\'s later edit (moderated removed, apic kept)', s1.data.totalCount === 0 && s2.data.totalCount === 1 && s2.data.items[0].id === aId, s1.text + ' / ' + s2.text)
check('search by deleted photo hashtag finds nothing', (await api('GET', '/api/photos/search?hashtag=b0')).data.totalCount === 0)
const orig = await fetch(`${B}/api/photos/5/download`)
check('original download still byte-identical', Buffer.from(await orig.arrayBuffer()).equals(fs.readFileSync(path.join(UPLOADS, sql('select "StoredFilePath" from "Photos" where "Id"=5')))))
check('processed download works', (await fetch(`${B}/api/photos/${aId}/download/processed?sepia=true&width=100`)).status === 200)
check('upload still works', (await upload(tokenA, 'patches.bmp', 'after admin tests', ['done'])).status === 201)

fs.writeFileSync(outputPath(SUITE_DIR, 'ids.json'), JSON.stringify({ adminToken, bPhotos, run, adminEmail: admin.email }))
console.log(results.join('\n'))
console.log(`\n${pass} passed, ${fail} failed`)
