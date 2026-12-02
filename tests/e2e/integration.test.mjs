// Step 8E: complete anonymous, registered-user and administrator workflows, plus download verification.
// Runs only against the disposable test environment (see tests/README.md). Importing ./lib/env.mjs
// verifies the recorded container, cluster and database first and stops the process if anything is wrong.
import fs from 'node:fs'
import path from 'node:path'
import crypto from 'node:crypto'
import { API as B, IMAGES as IMGS, UPLOADS, SUITE_DIR, sql, promote, outputPath } from './lib/env.mjs'
const run = crypto.randomBytes(3).toString('hex')
// A new folder for every run inside tests/output, so files are never overwritten or deleted.
const DOWNLOADS = outputPath(SUITE_DIR, `downloads-${run}`)
fs.mkdirSync(DOWNLOADS)   // must be new and empty
let pass = 0, fail = 0
const out = []
const sleep = ms => new Promise(r => setTimeout(r, ms))
const check = (name, cond, detail = '') => { cond ? pass++ : fail++; out.push(`${cond ? 'PASS' : 'FAIL'}  ${name}${!cond && detail !== '' ? '  -> ' + String(detail).slice(0, 400) : ''}`) }
const section = name => out.push(`\n== ${name}`)

const maxLogId = () => Number(sql('select coalesce(max("Id"), 0) from "ActivityLogs"'))
const logsAfter = id => JSON.parse(sql(`select coalesce(json_agg(t order by t."Id"), '[]') from (select * from "ActivityLogs" where "Id" > ${id}) t`))
const settle = () => sleep(300)

async function api(method, url, { token, json, form, raw } = {}) {
  const headers = {}
  if (token) headers.Authorization = `Bearer ${token}`
  let body
  if (json !== undefined) { headers['Content-Type'] = 'application/json'; body = JSON.stringify(json) }
  if (form) body = form
  const res = await fetch(B + url, { method, headers, body })
  if (raw) return { status: res.status, headers: res.headers, bytes: Buffer.from(await res.arrayBuffer()) }
  const text = await res.text()
  let data = text
  try { data = JSON.parse(text) } catch { }
  return { status: res.status, data, text, headers: res.headers }
}
async function register(name, pkg) {
  const email = `${name}-${run}@test.local`
  const r = await api('POST', '/api/auth/register', { json: { email, password: 'Test1234', package: pkg } })
  return { email, id: r.data?.id, status: r.status }
}
async function login(email, password = 'Test1234') {
  const r = await api('POST', '/api/auth/login', { json: { email, password } })
  return r.status === 200 ? r.data.accessToken : null
}
async function upload(token, file, description, { hashtags = [], width, height, format } = {}) {
  const form = new FormData()
  form.append('File', new Blob([fs.readFileSync(path.join(IMGS, file))]), file)
  form.append('Description', description)
  for (const h of hashtags) form.append('Hashtags', h)
  if (width) form.append('Width', String(width))
  if (height) form.append('Height', String(height))
  if (format) form.append('Format', format)
  return api('POST', '/api/photos/upload', { token, form })
}
const sub = token => api('GET', '/api/subscription', { token }).then(r => r.data)
const stats = (token, id) => api('GET', `/api/admin/users/${encodeURIComponent(id)}/statistics`, { token }).then(r => r.data)
const sha = b => crypto.createHash('sha256').update(b).digest('hex')
// Every stored file (including thumbnails), as name:hash lines.
function uploadsFingerprint() {
  const lines = []
  const walk = dir => { for (const e of fs.readdirSync(dir, { withFileTypes: true }).sort((a, b) => a.name.localeCompare(b.name))) { const p = path.join(dir, e.name); e.isDirectory() ? walk(p) : lines.push(`${path.relative(UPLOADS, p)}:${sha(fs.readFileSync(p))}`) } }
  walk(UPLOADS); return lines.join('\n')
}
const photosFingerprint = () => sql(`select count(*) || '/' || md5(string_agg(x::text, ',' order by x."Id")) from "Photos" x`)
const uploadHistoryCount = () => Number(sql('select count(*) from "UploadHistories"'))

// ---- image helpers (no extra packages): format and size from the file header, pixels from uncompressed BMP.
function imageInfo(buf) {
  if (buf.length > 24 && buf.subarray(0, 8).equals(Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]))) return { format: 'PNG', width: buf.readUInt32BE(16), height: buf.readUInt32BE(20) }
  if (buf.length > 26 && buf[0] === 0x42 && buf[1] === 0x4d) return { format: 'BMP', width: buf.readInt32LE(18), height: Math.abs(buf.readInt32LE(22)) }
  if (buf.length > 4 && buf[0] === 0xff && buf[1] === 0xd8) {
    let i = 2
    while (i + 9 < buf.length) {
      if (buf[i] !== 0xff) { i++; continue }
      const m = buf[i + 1]
      if (m === 0xff) { i++; continue }
      if (m === 0xd8 || m === 0x01 || (m >= 0xd0 && m <= 0xd7)) { i += 2; continue }
      if (m >= 0xc0 && m <= 0xcf && m !== 0xc4 && m !== 0xc8 && m !== 0xcc) return { format: 'JPG', height: buf.readUInt16BE(i + 5), width: buf.readUInt16BE(i + 7) }
      i += 2 + buf.readUInt16BE(i + 2)
    }
    return { format: 'JPG' }
  }
  return { format: 'unknown' }
}
// Returns [[r,g,b], ...] for 24- or 32-bit uncompressed BMP files, or null.
function bmpPixels(buf) {
  const offset = buf.readUInt32LE(10), w = buf.readInt32LE(18), h = buf.readInt32LE(22), bpp = buf.readUInt16LE(28), comp = buf.readUInt32LE(30)
  const rowSize = Math.ceil(bpp * w / 32) * 4, px = []
  if (comp === 0 && (bpp === 1 || bpp === 4 || bpp === 8)) {
    // Palette image (ImageMagick uses one when there are few colours): look each index up in the colour table.
    const headerSize = buf.readUInt32LE(14), colours = buf.readUInt32LE(46) || 2 ** bpp, table = 14 + headerSize
    const palette = Array.from({ length: colours }, (_, k) => [buf[table + k * 4 + 2], buf[table + k * 4 + 1], buf[table + k * 4]])
    for (let y = 0; y < Math.abs(h); y++) for (let x = 0; x < w; x++) {
      const bit = x * bpp, byte = buf[offset + y * rowSize + (bit >> 3)]
      px.push(palette[(byte >> (8 - bpp - (bit & 7))) & (2 ** bpp - 1)])
    }
    return { w, h: Math.abs(h), px, bpp }
  }
  if (!(bpp === 24 && comp === 0) && !(bpp === 32 && (comp === 0 || comp === 3))) return null
  for (let y = 0; y < Math.abs(h); y++) for (let x = 0; x < w; x++) {
    const i = offset + y * rowSize + x * (bpp / 8)
    px.push([buf[i + 2], buf[i + 1], buf[i]])
  }
  return { w, h: Math.abs(h), px, bpp }
}
// Sepia tones have red >= green >= blue (the sepia matrix rows are ordered that way).
const sepiaShare = img => img.px.filter(([r, g, b]) => r + 1 >= g && g + 1 >= b).length / img.px.length
// The largest colour step between two neighbouring pixels. A hard edge is one big step; blurring spreads it
// over several pixels, so the largest step gets much smaller. (A plain sum of steps would not change, because
// a smooth ramp adds up to the same total as one jump.)
function sharpness(img) {
  let max = 0
  for (let y = 0; y < img.h; y++) for (let x = 1; x < img.w; x++) {
    const a = img.px[y * img.w + x], b = img.px[y * img.w + x - 1]
    max = Math.max(max, Math.abs(a[0] - b[0]) + Math.abs(a[1] - b[1]) + Math.abs(a[2] - b[2]))
  }
  return max
}
const fileNameOf = h => /filename\*=UTF-8''([^;]+)/i.exec(h ?? '')?.[1] ?? /filename="?([^";]+)"?/i.exec(h ?? '')?.[1] ?? ''
const savedFiles = []
// Downloads and saves the file into the isolated folder only.
async function download(url, saveAs) {
  const r = await api('GET', url, { raw: true })
  const name = fileNameOf(r.headers.get('content-disposition'))
  if (r.status === 200) {
    const target = path.join(DOWNLOADS, saveAs)
    if (path.dirname(target) !== DOWNLOADS) throw new Error('bad save name')
    fs.writeFileSync(target, r.bytes, { flag: 'wx' })
    savedFiles.push(saveAs)
  }
  return { status: r.status, type: r.headers.get('content-type'), name, bytes: r.bytes, info: r.status === 200 ? imageInfo(r.bytes) : null, disposition: r.headers.get('content-disposition') }
}

// =====================================================================================
section('Setup')
const LIMITS = { FREE: [5_000_000, 3, 20], PRO: [15_000_000, 10, 100], GOLD: [30_000_000, 30, 500] }
const free = await register('free', 'FREE'), pro = await register('pro', 'PRO'), gold = await register('gold', 'GOLD')
const admin = await register('admin', 'GOLD')
check('register FREE, PRO and GOLD users (201 each)', [free, pro, gold, admin].every(u => u.status === 201), [free, pro, gold].map(u => u.status))
check('promote the disposable test admin', /is now an Admin/.test(promote(admin.email)))
const tFree = await login(free.email), tPro = await login(pro.email), tGold = await login(gold.email), tAdmin = await login(admin.email)
check('log in every user (200 with a token)', [tFree, tPro, tGold, tAdmin].every(Boolean))

// The test photos used throughout. Owner: GOLD user. The PNG is stored as PNG (no upload processing).
const goldPng = await upload(tGold, 'patches.png', `Integration colour patches ${run}`, { hashtags: [`int${run}`, 'Patches'] })
const goldJpg = await upload(tGold, 'patches.jpg', `Integration jpg ${run}`, { hashtags: [`int${run}`] })
const goldBmp = await upload(tGold, 'patches.bmp', `Integration bmp ${run}`, { hashtags: [`intbmp${run}`] })
check('owner uploads PNG, JPG and BMP test photos (201)', [goldPng, goldJpg, goldBmp].every(r => r.status === 201), [goldPng, goldJpg, goldBmp].map(r => r.status + ' ' + r.text))
const pngId = goldPng.data.id, jpgId = goldJpg.data.id, bmpId = goldBmp.data.id
const legacyId = Number(sql(`select coalesce(min("Id"), 0) from "Photos" where "StoredFilePath" is null`))

// =====================================================================================
section('Anonymous visitor')
{
  const latest = await api('GET', '/api/photos')
  check('browse latest photos (200, list)', latest.status === 200 && Array.isArray(latest.data))
  check('newest uploads appear first in the latest list', latest.data[0]?.id === bmpId, latest.data[0]?.id)
  check('anonymous visitor owns nothing (isOwner false everywhere)', latest.data.every(p => p.isOwner === false))
  const byTag = await api('GET', `/api/photos/search?hashtag=int${run}`)
  check('search by hashtag finds exactly the 2 tagged photos', byTag.status === 200 && byTag.data.totalCount === 2, byTag.text)
  const tagCase = await api('GET', `/api/photos/search?hashtag=%23PATCHES`)
  check('hashtag search ignores # and letter case', tagCase.status === 200 && tagCase.data.items.some(p => p.id === pngId))
  const author = gold.email.split('@')[0]
  const byAuthor = await api('GET', `/api/photos/search?author=${encodeURIComponent(author)}`)
  check('search by author finds the owner\'s 3 photos', byAuthor.status === 200 && byAuthor.data.totalCount === 3, byAuthor.text)
  const pngSize = goldPng.data.originalFileSizeBytes
  const bySize = await api('GET', `/api/photos/search?author=${encodeURIComponent(author)}&minSize=${pngSize}&maxSize=${pngSize}`)
  check('search by size range finds the PNG only', bySize.status === 200 && bySize.data.totalCount === 1 && bySize.data.items[0].id === pngId, bySize.text)
  const today = new Date().toISOString().slice(0, 10)
  const byDate = await api('GET', `/api/photos/search?author=${encodeURIComponent(author)}&dateFrom=${today}&dateTo=${today}`)
  check('search by date range (today) finds the 3 photos', byDate.status === 200 && byDate.data.totalCount === 3, byDate.text)
  const future = await api('GET', `/api/photos/search?author=${encodeURIComponent(author)}&dateFrom=2099-01-01`)
  check('search with a future date finds nothing', future.status === 200 && future.data.totalCount === 0)
  const paged = await api('GET', `/api/photos/search?author=${encodeURIComponent(author)}&pageSize=2&page=2`)
  check('search pagination: page 2 of 2 has 1 photo', paged.status === 200 && paged.data.totalPages === 2 && paged.data.items.length === 1, paged.text)
  const bad = await api('GET', '/api/photos/search?minSize=10&maxSize=1')
  check('invalid search (min > max) is rejected with 400', bad.status === 400)
  const img = await api('GET', `/api/photos/${pngId}/image`, { raw: true })
  check('open full-size photo (200 image/png, 300x60)', img.status === 200 && img.headers.get('content-type') === 'image/png' && imageInfo(img.bytes).width === 300)
  const thumb = await api('GET', `/api/photos/${pngId}/thumbnail`, { raw: true })
  check('thumbnail is a JPG (200 image/jpeg)', thumb.status === 200 && thumb.headers.get('content-type') === 'image/jpeg')
  const o = await api('GET', `/api/photos/${pngId}/download`, { raw: true }), p = await api('GET', `/api/photos/${pngId}/download/processed?format=JPG`, { raw: true })
  check('anonymous original and processed downloads work (200, 200)', o.status === 200 && p.status === 200)
  const restricted = [
    await upload(null, 'patches.png', 'anon'),
    await api('PUT', `/api/photos/${pngId}`, { json: { description: 'x', hashtags: [] } }),
    await api('GET', '/api/subscription'),
    await api('POST', '/api/subscription/change', { json: { package: 'PRO' } }),
    await api('GET', '/api/admin/users'),
    await api('GET', '/api/auth/me')]
  check('restricted operations answer 401 (upload, edit, subscription, change, admin, me)', restricted.every(r => r.status === 401), restricted.map(r => r.status))
  const invalidToken = 'invalid-or-expired-token'
  const pub = await api('GET', '/api/photos', { token: invalidToken }), pubSearch = await api('GET', `/api/photos/search?hashtag=int${run}`, { token: invalidToken })
  check('an invalid token still gets the public gallery and search (200), as an anonymous visitor', pub.status === 200 && pubSearch.status === 200 && pub.data.every(x => !x.isOwner), [pub.status, pubSearch.status])
  const priv = await api('GET', '/api/subscription', { token: invalidToken })
  check('an invalid token on a logged-in endpoint answers 401 (the frontend then logs out)', priv.status === 401)
}

// =====================================================================================
section('Registered user')
{
  const badPkg = await register('badpkg', 'PLATINUM')
  check('registering with an unknown package is rejected (400)', badPkg.status === 400)
  check('wrong password gives 401 (an ordinary failed login)', (await api('POST', '/api/auth/login', { json: { email: free.email, password: 'Wrong1234' } })).status === 401)
  const me = await api('GET', '/api/auth/me', { token: tFree })
  check('me returns the email and the User role', me.status === 200 && me.data.email === free.email && JSON.stringify(me.data.roles) === '["User"]', me.text)
  for (const [u, t, pkg] of [[free, tFree, 'FREE'], [pro, tPro, 'PRO'], [gold, tGold, 'GOLD']]) {
    const s = await sub(t)
    const [size, day, total] = LIMITS[pkg]
    check(`${pkg} user sees the ${pkg} limits (${size / 1e6} MB, ${day}/day, ${total} total)`, s.currentPackage === pkg && s.maxPhotoSizeBytes === size && s.maxUploadsPerDay === day && s.maxTotalPhotos === total, JSON.stringify(s))
  }
  const sGold = await sub(tGold)
  check('usage counts the 3 uploads of today', sGold.photosUploadedToday === 3 && sGold.totalPhotosUploaded === 3 && sGold.remainingUploadsToday === 27 && sGold.remainingTotalPhotos === 497, JSON.stringify(sGold))

  // subscription change request
  const change = await api('POST', '/api/subscription/change', { token: tPro, json: { package: 'GOLD' } })
  const sPro = await sub(tPro)
  check('request a package change (200; PRO stays active, GOLD pending from next 00:00 UTC)', change.status === 200 && sPro.currentPackage === 'PRO' && sPro.pendingPackage === 'GOLD' && sPro.canRequestChangeToday === false, JSON.stringify(sPro))
  const tomorrow = new Date(); tomorrow.setUTCHours(24, 0, 0, 0)
  check('pending change starts at the next 00:00 UTC', new Date(sPro.pendingPackageEffectiveAtUtc).getTime() === tomorrow.getTime(), sPro.pendingPackageEffectiveAtUtc)
  const again = await api('POST', '/api/subscription/change', { token: tPro, json: { package: 'FREE' } })
  check('a second change on the same day is rejected (400)', again.status === 400, again.status + ' ' + again.text)

  // upload with hashtags and processing
  const proc = await upload(tPro, 'patches.png', 'Processed upload', { hashtags: ['#Sunset', 'sunset', 'beach'], width: 150, format: 'BMP' })
  check('upload with hashtags, resize and format conversion (201, BMP 150x30)', proc.status === 201 && proc.data.storedFormat === 'BMP' && proc.data.width === 150 && proc.data.height === 30, proc.text)
  check('hashtags are cleaned and de-duplicated', JSON.stringify([...proc.data.hashtags].sort()) === '["beach","sunset"]', JSON.stringify(proc.data.hashtags))
  const storedPath = sql(`select "StoredFilePath" from "Photos" where "Id"=${proc.data.id}`)
  const storedInfo = imageInfo(fs.readFileSync(path.join(UPLOADS, storedPath)))
  check('the stored file really is a 150x30 BMP', storedInfo.format === 'BMP' && storedInfo.width === 150 && storedInfo.height === 30, JSON.stringify(storedInfo))
  const badFormat = await upload(tPro, 'patches.png', 'bad', { format: 'GIF' })
  check('upload with an unsupported output format is rejected (400)', badFormat.status === 400)

  // browse and search as the owner
  const mine = await api('GET', `/api/photos/search?hashtag=sunset`, { token: tPro })
  check('the owner finds the upload by hashtag and sees isOwner true', mine.data.items.some(p => p.id === proc.data.id && p.isOwner === true))
  const othersView = await api('GET', `/api/photos/search?hashtag=sunset`, { token: tFree })
  check('another user sees the same photo with isOwner false', othersView.data.items.some(p => p.id === proc.data.id && p.isOwner === false))

  // edit own / other
  const edit = await api('PUT', `/api/photos/${proc.data.id}`, { token: tPro, json: { description: 'Edited by owner', hashtags: ['dusk'] } })
  check('edit an owned photo (200, saved values returned)', edit.status === 200 && edit.data.description === 'Edited by owner' && JSON.stringify(edit.data.hashtags) === '["dusk"]', edit.text)
  const forbidden = await api('PUT', `/api/photos/${pngId}`, { token: tPro, json: { description: 'Hijack', hashtags: [] } })
  check('editing another user\'s photo is forbidden (403) and changes nothing', forbidden.status === 403 && sql(`select "Description" from "Photos" where "Id"=${pngId}`) === `Integration colour patches ${run}`, forbidden.status)
  const invalidEdit = await api('PUT', `/api/photos/${proc.data.id}`, { token: tPro, json: { description: '', hashtags: [] } })
  check('editing with an empty description is rejected (400)', invalidEdit.status === 400)

  // daily quota (FREE: 3 per day)
  const f1 = await upload(tFree, 'patches.png', 'free 1'), f2 = await upload(tFree, 'patches.jpg', 'free 2'), f3 = await upload(tFree, 'patches.bmp', 'free 3')
  const f4 = await upload(tFree, 'patches.png', 'free 4')
  check('FREE user: 3 uploads succeed', [f1, f2, f3].every(r => r.status === 201))
  check('FREE user: the 4th upload of the day is refused (403, daily limit message)', f4.status === 403 && /3 uploads per day/.test(f4.text), f4.status + ' ' + f4.text)
  const sFree = await sub(tFree)
  check('FREE usage shows 0 remaining today, 17 remaining in total', sFree.remainingUploadsToday === 0 && sFree.remainingTotalPhotos === 17, JSON.stringify(sFree))

  // total quota: a FREE user who already owns 20 photos (older rows created directly in the disposable database)
  const full = await register('fulltotal', 'FREE'), tFull = await login(full.email)
  sql(`insert into "Photos" ("Description","Author","OwnerId","UploadedAtUtc") select 'old photo ' || g, 'fulltotal', '${full.id}', now() - interval '30 days' from generate_series(1,20) g`)
  const sFull = await sub(tFull)
  check('user with 20 photos: 3 uploads left today but 0 left in total', sFull.remainingUploadsToday === 3 && sFull.remainingTotalPhotos === 0, JSON.stringify(sFull))
  const overTotal = await upload(tFull, 'patches.png', 'over total')
  check('the total photo limit is enforced (403, total limit message)', overTotal.status === 403 && /20 photos in total/.test(overTotal.text), overTotal.status + ' ' + overTotal.text)
  const big = Buffer.alloc(5_100_000, 1)
  const bigForm = new FormData(); bigForm.append('File', new Blob([big]), 'big.png'); bigForm.append('Description', 'too big')
  const tooBig = await api('POST', '/api/photos/upload', { token: tPro, form: bigForm })
  check('PRO allows a 5.1 MB file by size (refused only because it is not a real image: 400)', tooBig.status === 400 && !/too large/.test(tooBig.text), tooBig.status + ' ' + tooBig.text)
  const sizeUser = await register('sizecheck', 'FREE'), tSize = await login(sizeUser.email)
  const sizeForm = new FormData(); sizeForm.append('File', new Blob([big]), 'big.png'); sizeForm.append('Description', 'too big')
  const sizeRes = await api('POST', '/api/photos/upload', { token: tSize, form: sizeForm })
  check('FREE refuses a 5.1 MB file with the package size message', sizeRes.status >= 400 && /5 MB/.test(sizeRes.text), sizeRes.status + ' ' + sizeRes.text)
}

// =====================================================================================
section('Downloads (files saved only into the isolated downloads-8e-<run id> folder)')
{
  const beforeUploads = uploadsFingerprint(), beforePhotos = photosFingerprint(), beforeHistory = uploadHistoryCount(), beforeSub = await sub(tGold)
  // originals: byte-for-byte equal to the stored file
  for (const [id, fmt, mime, orig] of [[pngId, 'PNG', 'image/png', 'patches.png'], [jpgId, 'JPG', 'image/jpeg', 'patches.jpg'], [bmpId, 'BMP', 'image/bmp', 'patches.bmp']]) {
    const stored = fs.readFileSync(path.join(UPLOADS, sql(`select "StoredFilePath" from "Photos" where "Id"=${id}`)))
    const d = await download(`/api/photos/${id}/download`, `original-${id}.${fmt.toLowerCase()}`)
    check(`original ${fmt}: 200, ${mime}, attachment named ${orig}`, d.status === 200 && d.type === mime && /^attachment/.test(d.disposition) && d.name === orig, `${d.status} ${d.type} ${d.disposition}`)
    check(`original ${fmt}: saved file is byte-for-byte the stored file (sha256 ${sha(stored).slice(0, 12)})`, d.bytes.equals(stored) && fs.readFileSync(path.join(DOWNLOADS, `original-${id}.${fmt.toLowerCase()}`)).equals(stored))
    check(`original ${fmt}: real ${fmt} content, 300x60`, d.info.format === fmt && d.info.width === 300 && d.info.height === 60, JSON.stringify(d.info))
  }
  // format conversion from the stored PNG
  for (const [fmt, mime, ext] of [['JPG', 'image/jpeg', 'jpg'], ['PNG', 'image/png', 'png'], ['BMP', 'image/bmp', 'bmp']]) {
    const d = await download(`/api/photos/${pngId}/download/processed?format=${fmt}`, `convert-${pngId}-to.${ext}`)
    check(`processed ${fmt}: 200, ${mime}, named patches-processed.${ext}, real ${fmt} 300x60`, d.status === 200 && d.type === mime && d.name === `patches-processed.${ext}` && d.info.format === fmt && d.info.width === 300 && d.info.height === 60, `${d.status} ${d.type} ${d.name} ${JSON.stringify(d.info)}`)
  }
  const lower = await download(`/api/photos/${pngId}/download/processed?format=jpg`, `convert-lowercase.jpg`)
  check('format name is not case-sensitive (format=jpg gives a JPG)', lower.status === 200 && lower.info.format === 'JPG')
  const keep = await download(`/api/photos/${jpgId}/download/processed`, `processed-noopts-${jpgId}.jpg`)
  check('processed without options keeps the stored format and size (JPG 300x60)', keep.status === 200 && keep.type === 'image/jpeg' && keep.info.format === 'JPG' && keep.info.width === 300 && keep.info.height === 60)
  // resize
  for (const [q, w, h] of [['width=150', 150, 30], ['height=20', 100, 20], ['width=150&height=10', 50, 10], ['width=1000', 300, 60], ['width=1&height=1', 1, 1]]) {
    const d = await download(`/api/photos/${pngId}/download/processed?${q}&format=BMP`, `resize-${q.replace(/[&=]/g, '_')}.bmp`)
    check(`resize ${q}: ${w}x${h} (aspect ratio kept, never enlarged)`, d.status === 200 && d.info.width === w && d.info.height === h, JSON.stringify(d.info))
  }
  // sepia and blur, checked on the pixels of BMP output
  const plain = await download(`/api/photos/${pngId}/download/processed?format=BMP`, `filter-none.bmp`)
  const sepia = await download(`/api/photos/${pngId}/download/processed?format=BMP&sepia=true`, `filter-sepia.bmp`)
  const blur = await download(`/api/photos/${pngId}/download/processed?format=BMP&blur=true`, `filter-blur.bmp`)
  const P = bmpPixels(plain.bytes), Sp = bmpPixels(sepia.bytes), Bl = bmpPixels(blur.bytes)
  check('BMP output can be read as pixels', P && Sp && Bl, [P?.bpp, Sp?.bpp, Bl?.bpp])
  if (P && Sp && Bl) {
    check(`sepia: every pixel has red >= green >= blue (plain ${(sepiaShare(P) * 100).toFixed(0)}%, sepia ${(sepiaShare(Sp) * 100).toFixed(0)}%)`, sepiaShare(Sp) === 1 && sepiaShare(P) < 1)
    check(`blur: edges are softer (largest neighbour step: plain ${sharpness(P)}, blurred ${sharpness(Bl)})`, sharpness(Bl) < sharpness(P) * 0.5)
    check('blur keeps the image size (300x60)', Bl.w === 300 && Bl.h === 60)
  }
  const combo = await download(`/api/photos/${bmpId}/download/processed?width=120&sepia=true&blur=true&format=PNG`, `combo-${bmpId}.png`)
  check('resize + sepia + blur + BMP->PNG in one download (image/png, patches-processed.png, 120x24)', combo.status === 200 && combo.type === 'image/png' && combo.name === 'patches-processed.png' && combo.info.format === 'PNG' && combo.info.width === 120 && combo.info.height === 24, `${combo.type} ${combo.name} ${JSON.stringify(combo.info)}`)
  const comboJpg = await download(`/api/photos/${pngId}/download/processed?height=30&sepia=true&format=JPG`, `combo-${pngId}.jpg`)
  check('resize + sepia + PNG->JPG (image/jpeg, 150x30)', comboJpg.status === 200 && comboJpg.type === 'image/jpeg' && comboJpg.info.width === 150 && comboJpg.info.height === 30)
  // logged-in downloads behave the same
  const loggedIn = await api('GET', `/api/photos/${pngId}/download`, { token: tFree, raw: true })
  check('a logged-in user gets the same original bytes', loggedIn.status === 200 && loggedIn.bytes.equals(fs.readFileSync(path.join(DOWNLOADS, `original-${pngId}.png`))))
  // invalid requests
  const errs = [await api('GET', `/api/photos/${pngId}/download/processed?width=0`), await api('GET', `/api/photos/${pngId}/download/processed?width=10001`),
    await api('GET', `/api/photos/${pngId}/download/processed?format=GIF`), await api('GET', `/api/photos/${pngId}/download/processed?sepia=maybe`)]
  check('invalid options are rejected with 400 (width 0, width 10001, GIF, sepia=maybe)', errs.every(r => r.status === 400), errs.map(r => r.status))
  check('missing photo gives 404 for both downloads', (await api('GET', '/api/photos/99999999/download')).status === 404 && (await api('GET', '/api/photos/99999999/download/processed')).status === 404)
  if (legacyId) check('old text-only photo has no file to download (404)', (await api('GET', `/api/photos/${legacyId}/download`)).status === 404)
  // nothing changed
  await settle()
  check('downloads did not change any stored file or thumbnail', uploadsFingerprint() === beforeUploads)
  check('downloads did not change any photo row', photosFingerprint() === beforePhotos)
  check('downloads created no upload history', uploadHistoryCount() === beforeHistory)
  const afterSub = await sub(tGold)
  check('downloads did not use the owner\'s upload allowance', afterSub.remainingUploadsToday === beforeSub.remainingUploadsToday && afterSub.remainingTotalPhotos === beforeSub.remainingTotalPhotos, JSON.stringify([beforeSub.remainingUploadsToday, afterSub.remainingUploadsToday]))
  check(`${savedFiles.length} downloaded files saved, all inside ${path.basename(DOWNLOADS)}`, fs.readdirSync(DOWNLOADS).length === savedFiles.length && savedFiles.length > 0)
}

// =====================================================================================
section('Administrator')
{
  const me = await api('GET', '/api/auth/me', { token: tAdmin })
  check('admin has the Admin and User roles', JSON.stringify([...me.data.roles].sort()) === '["Admin","User"]', me.text)
  const adminUpload = await upload(tAdmin, 'patches.jpg', 'Admin own photo', { hashtags: ['adminown'] })
  check('admin keeps normal user functions: upload (201)', adminUpload.status === 201)
  check('admin keeps normal user functions: own subscription (GOLD)', (await sub(tAdmin)).currentPackage === 'GOLD')
  check('admin keeps normal user functions: edit own photo (200)', (await api('PUT', `/api/photos/${adminUpload.data.id}`, { token: tAdmin, json: { description: 'Admin own photo edited', hashtags: [] } })).status === 200)
  check('regular users cannot use admin endpoints (403, not logged out)', (await api('GET', '/api/admin/users', { token: tFree })).status === 403)

  // users: browse, search, paginate
  const search = await api('GET', `/api/admin/users?search=${run}&pageSize=3&page=1`, { token: tAdmin })
  const total = search.data.totalCount
  check('user search by run id finds exactly the 6 registered test users (the rejected PLATINUM one is not there)', search.status === 200 && total === 6, search.text)
  const lastPage = await api('GET', `/api/admin/users?search=${run}&pageSize=3&page=${search.data.totalPages}`, { token: tAdmin })
  check('user pagination: the last page has the remaining users', lastPage.data.items.length === total - 3 * (search.data.totalPages - 1))
  const upper = await api('GET', `/api/admin/users?search=FREE-${run.toUpperCase()}`, { token: tAdmin })
  check('user search ignores letter case', upper.data.items.some(u => u.id === free.id))

  // target: the FREE user (3 uploads today, limit reached). Snapshot of the user's own activity counters.
  const before = await stats(tAdmin, free.id)
  const beforeLogId = maxLogId()
  check('statistics before: FREE, 3 uploads today, 0 remaining', before.effectivePackage === 'FREE' && before.photos.recordedUploadsToday === 3 && before.subscription.remainingUploadsToday === 0, JSON.stringify(before.subscription))

  // change email
  const newEmail = `free-renamed-${run}@test.local`
  const emailRes = await api('PUT', `/api/admin/users/${free.id}`, { token: tAdmin, json: { email: newEmail } })
  check('admin changes the email (200)', emailRes.status === 200 && emailRes.data.email === newEmail && emailRes.data.userName === newEmail)
  check('the user logs in with the new email; the old one fails', Boolean(await login(newEmail)) && !(await login(free.email)))
  const taken = await api('PUT', `/api/admin/users/${free.id}`, { token: tAdmin, json: { email: pro.email } })
  check('an email that is already used is refused (409)', taken.status === 409)

  // change package: FREE -> PRO immediately; statistics and the user's own subscription agree
  const pkg = await api('PUT', `/api/admin/users/${free.id}/package`, { token: tAdmin, json: { package: 'PRO' } })
  check('admin changes the package to PRO (200, active now)', pkg.status === 200 && pkg.data.currentPackage === 'PRO' && pkg.data.pendingPackage === null)
  const afterPkg = await stats(tAdmin, free.id), userSub = await sub(tFree)
  check('statistics refresh: PRO limits, 3 of 10 used today, 7 remaining', afterPkg.effectivePackage === 'PRO' && afterPkg.subscription.maxUploadsPerDay === 10 && afterPkg.subscription.remainingUploadsToday === 7, JSON.stringify(afterPkg.subscription))
  check('quota consistency: statistics equal the user\'s own subscription page', afterPkg.subscription.remainingUploadsToday === userSub.remainingUploadsToday && afterPkg.subscription.remainingTotalPhotos === userSub.remainingTotalPhotos && userSub.currentPackage === 'PRO', JSON.stringify(userSub))
  const back = await api('PUT', `/api/admin/users/${free.id}/package`, { token: tAdmin, json: { package: 'FREE' } })
  check('admin changes the package back to FREE (200)', back.status === 200 && back.data.currentPackage === 'FREE')

  // photos: browse, filter, preview, edit, delete
  const all = await api('GET', '/api/admin/photos?pageSize=5', { token: tAdmin })
  check('admin browses all photos (paged, newest first)', all.status === 200 && all.data.items.length === 5 && all.data.totalCount > 5)
  const owned = await api('GET', `/api/admin/photos?ownerId=${free.id}`, { token: tAdmin })
  check('admin filters photos by owner (the 3 FREE photos)', owned.data.totalCount === 3 && owned.data.items.every(p => p.ownerId === free.id && p.ownerEmail === newEmail), owned.text)
  const victim = owned.data.items[0]
  const preview = await api('GET', victim.imageUrl, { raw: true })
  check('admin previews another user\'s photo (200 image)', preview.status === 200 && /^image\//.test(preview.headers.get('content-type')))
  const aEdit = await api('PUT', `/api/admin/photos/${victim.id}`, { token: tAdmin, json: { description: 'Edited by admin', hashtags: ['moderated'] } })
  check('admin edits another user\'s photo (200, saved in the database)', aEdit.status === 200 && sql(`select "Description" from "Photos" where "Id"=${victim.id}`) === 'Edited by admin', aEdit.text)
  const victimFile = sql(`select "StoredFilePath" from "Photos" where "Id"=${victim.id}`)
  const delId = maxLogId()
  const del = await api('DELETE', `/api/admin/photos/${victim.id}`, { token: tAdmin })
  check('admin deletes another user\'s photo (204)', del.status === 204)
  check('the photo row and its image file are gone', sql(`select count(*) from "Photos" where "Id"=${victim.id}`) === '0' && !fs.existsSync(path.join(UPLOADS, victimFile)))
  const afterDel = await stats(tAdmin, free.id), subDel = await sub(tFree)
  check('deleting does not restore today\'s allowance (still 3 uploads today, 0 remaining)', afterDel.photos.recordedUploadsToday === 3 && afterDel.subscription.remainingUploadsToday === 0 && subDel.remainingUploadsToday === 0, JSON.stringify(afterDel.subscription))
  check('deleting frees one place in the total limit (2 owned, 18 remaining)', afterDel.photos.ownedPhotos === 2 && afterDel.subscription.remainingTotalPhotos === 18)
  const retry = await upload(tFree, 'patches.png', 'after delete')
  check('the user still cannot upload today after the delete (403)', retry.status === 403, retry.status)

  // activity log: actor and target attribution
  await settle()
  const delLogs = logsAfter(delId).filter(l => l.Action === 'admin.photos.delete')
  check('the delete is logged once, actor = admin, target = the photo', delLogs.length === 1 && delLogs[0].UserId === admin.id && delLogs[0].ActorRole === 'Admin' && delLogs[0].TargetType === 'Photo' && delLogs[0].TargetId === String(victim.id), JSON.stringify(delLogs))
  const byAction = await api('GET', `/api/admin/activities?action=admin.users.package_change&userId=${admin.id}`, { token: tAdmin })
  check('activity filter (action + actor): 2 package changes, target = the FREE user', byAction.data.totalCount === 2 && byAction.data.items.every(a => a.targetType === 'User' && a.targetId === free.id && a.actorEmail === admin.email), byAction.text)
  const targetRows = await api('GET', `/api/admin/activities?userId=${free.id}`, { token: tAdmin })
  const adminRowsOfUser = targetRows.data.items.filter(a => a.action.startsWith('admin.'))
  check('the FREE user\'s only admin row is the user\'s own refused attempt (403), never an admin action done to the user',
    adminRowsOfUser.length === 1 && adminRowsOfUser[0].statusCode === 403 && !adminRowsOfUser[0].isSuccessful && adminRowsOfUser[0].actorRole === 'User', JSON.stringify(adminRowsOfUser))
  const failedOnly = await api('GET', `/api/admin/activities?userId=${free.id}&isSuccessful=false`, { token: tAdmin })
  const failedActions = failedOnly.data.items.map(a => `${a.action}:${a.statusCode}`).sort().join(',')
  check('activity filter (failed only): the 2 refused uploads and the refused admin attempt of the FREE user',
    failedOnly.data.totalCount === 3 && failedActions === 'admin.users.list:403,photo.upload:403,photo.upload:403', failedActions)
  const today = new Date().toISOString().slice(0, 10)
  const dated = await api('GET', `/api/admin/activities?userId=${admin.id}&actorRole=Admin&dateFrom=${today}&dateTo=${today}`, { token: tAdmin })
  check('activity filter (role + today, UTC): admin rows found', dated.status === 200 && dated.data.totalCount > 5)

  // the target's personal counters: only the user's own failed upload after the delete was added
  // In this window the user did 4 things: logged in with the new email, viewed the subscription twice and tried one upload.
  // (The failed login with the old email has no known user, so it is anonymous.) The admin did email, 2x package, edit and delete.
  const final = await stats(tAdmin, free.id)
  const a0 = before.activity, a1 = final.activity
  const ownRows = logsAfter(beforeLogId).filter(l => l.UserId === free.id).map(l => `${l.Action}:${l.StatusCode}`).sort().join(',')
  check('rows recorded for the FREE user in this window are exactly the user\'s own 4 actions',
    ownRows === 'auth.login:200,photo.upload:403,subscription.view:200,subscription.view:200', ownRows)
  const adminRows = logsAfter(beforeLogId).filter(l => l.UserId === admin.id && l.TargetId === free.id).map(l => l.Action).sort().join(',')
  check('the admin\'s changes to the user are recorded under the admin (actor) with the user as target',
    ['admin.users.package_change', 'admin.users.update'].every(a => adminRows.includes(a)), adminRows)
  check('statistics counters grew only by those 4 own actions (+4 total, +3 successful, +1 failed, edits unchanged)',
    a1.recordedActivities === a0.recordedActivities + 4 && a1.successfulActivities === a0.successfulActivities + 3 && a1.failedActivities === a0.failedActivities + 1 && a1.successfulPhotoEdits === a0.successfulPhotoEdits, JSON.stringify([a0, a1]))
}

// =====================================================================================
console.log(out.join('\n'))
console.log(`\nStep 8E integration: ${pass} passed, ${fail} failed`)
process.exit(fail ? 1 : 0)
