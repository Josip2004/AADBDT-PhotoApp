// Creates synthetic users, photos and activity for the manual browser check (tests/README.md, "Manual browser check").
// Started by browser.sh after the test API runs. Importing ./lib/env.mjs verifies the disposable target first.
// All users get the synthetic password Test1234 and @test.local addresses.
import fs from 'node:fs'
import path from 'node:path'
import { API as B, IMAGES as IMGS, promote } from './lib/env.mjs'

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
async function register(email, pkg) {
  const r = await api('POST', '/api/auth/register', { json: { email, password: 'Test1234', package: pkg } })
  if (r.status !== 201) throw new Error(`register ${email}: ${r.status} ${r.text}`)
  return r.data.id
}
async function login(email) {
  const r = await api('POST', '/api/auth/login', { json: { email, password: 'Test1234' } })
  if (r.status !== 200) throw new Error(`login ${email}: ${r.status}`)
  return r.data.accessToken
}
async function upload(token, file, description, hashtags) {
  const form = new FormData()
  form.append('File', new Blob([fs.readFileSync(path.join(IMGS, file))]), file)
  form.append('Description', description)
  for (const h of hashtags) form.append('Hashtags', h)
  const r = await api('POST', '/api/photos/upload', { token, form })
  if (r.status !== 201) throw new Error(`upload: ${r.status} ${r.text}`)
  return r.data.id
}

await register('admin8e@test.local', 'GOLD')
const promoted = promote('admin8e@test.local')
if (!/is now an Admin/.test(promoted)) throw new Error('promote failed: ' + promoted)

// FREE user who uses all 3 uploads of today: zero remaining.
await register('free8e@test.local', 'FREE')
const freeToken = await login('free8e@test.local')
await upload(freeToken, 'patches.png', 'Free user mountain', ['mountain', 'free8e'])
await upload(freeToken, 'patches.jpg', 'Free user lake', ['lake'])
await upload(freeToken, 'patches.bmp', 'Free user forest', ['forest'])
await api('GET', '/api/photos/search?hashtag=lake', { token: freeToken })
await api('GET', '/api/photos/search?pageSize=0', { token: freeToken })          // failed search
await api('GET', '/api/admin/users', { token: freeToken })                       // 403

// PRO user with a pending change to GOLD and some downloads.
await register('pro8e@test.local', 'PRO')
const proToken = await login('pro8e@test.local')
const proPhoto = await upload(proToken, 'patches.png', 'Pro user city', ['city'])
await upload(proToken, 'patches.jpg', 'Pro user night', ['city', 'night'])
await api('GET', `/api/photos/${proPhoto}/download`, { token: proToken })
await api('GET', `/api/photos/${proPhoto}/download/processed?format=JPG&sepia=true`, { token: proToken })
await api('PUT', `/api/photos/${proPhoto}`, { token: proToken, json: { description: 'Pro user city at dusk', hashtags: ['city', 'dusk'] } })
await api('POST', '/api/subscription/change', { token: proToken, json: { package: 'GOLD' } })

// GOLD user with several photos, so the photo list has more than one page.
await register('gold8e@test.local', 'GOLD')
const goldToken = await login('gold8e@test.local')
for (let i = 1; i <= 6; i++) await upload(goldToken, i % 2 ? 'patches.png' : 'patches.jpg', `Gold user photo ${i}`, ['gold8e'])

// A user who never logs in: no recorded activity.
await register('quiet8e@test.local', 'FREE')

// More users, so the user list has more than one page.
for (let i = 1; i <= 4; i++) await register(`extra${i}-8e@test.local`, 'FREE')

// FREE user with 2 uploads today: one upload left, for the browser upload test.
await register('near8e@test.local', 'FREE')
const nearToken = await login('near8e@test.local')
await upload(nearToken, 'patches.png', 'Near limit one', ['near8e'])
await upload(nearToken, 'patches.jpg', 'Near limit two', ['near8e'])

console.log('seeded: admin8e, free8e, pro8e, gold8e, quiet8e, extra1-4, near8e (password Test1234)')
