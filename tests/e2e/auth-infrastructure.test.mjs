// Steps 9A.2 and 9A.4: authentication infrastructure and the external sign-in endpoints, against the real test API started by run-tests.sh with
// ExternalAuth__Enabled=false. Checks that password sign-in, bearer tokens and authorization are unchanged,
// that external sign-in is fully disabled in tests, that the external cookie cannot authorize anything,
// and that only the frontend origin may send credentials (the external sign-in cookie and, since the browser session
// cookie was added, the session cookie). The last section checks the session cookie endpoints of the real pipeline.
// Runs only against the disposable test environment (see tests/README.md).
import fs from 'node:fs'
import path from 'node:path'
import crypto from 'node:crypto'
import { API as B, SUITE_DIR, sql, promote } from './lib/env.mjs'

const FRONTEND = 'http://localhost:5173'
const run = crypto.randomBytes(3).toString('hex')
let pass = 0, fail = 0
const out = []
const check = (name, cond, detail = '') => { cond ? pass++ : fail++; out.push(`${cond ? 'PASS' : 'FAIL'}  ${name}${!cond && detail !== '' ? '  -> ' + String(detail).slice(0, 400) : ''}`) }
const section = name => out.push(`\n== ${name}`)
const sleep = ms => new Promise(r => setTimeout(r, ms))

const setCookies = []
async function api(method, url, { token, json, headers = {} } = {}) {
  const h = { ...headers }
  if (token) h.Authorization = `Bearer ${token}`
  let body
  if (json !== undefined) { h['Content-Type'] = 'application/json'; body = JSON.stringify(json) }
  const res = await fetch(B + url, { method, headers: h, body, redirect: 'manual' })
  const text = await res.text()
  let data = text
  try { data = JSON.parse(text) } catch { }
  if (res.headers.get('set-cookie')) setCookies.push(`${method} ${url}: ${res.headers.get('set-cookie')}`)
  return { status: res.status, headers: res.headers, data, text }
}
const noRedirect = r => r.headers.get('location') === null

const maxLogId = () => Number(sql('select coalesce(max("Id"), 0) from "ActivityLogs"'))
const startLogId = maxLogId()

// =====================================================================================
section('External sign-in is disabled')
const providers = await api('GET', '/api/auth/external/providers')
check('GET /api/auth/external/providers: 200 with an empty list', providers.status === 200 && providers.text === '[]', `${providers.status} ${providers.text}`)
check('the providers response is JSON', (providers.headers.get('content-type') ?? '').startsWith('application/json'))
for (const p of ['signin-google', 'signin-github']) {
  const r = await api('GET', `/api/auth/external/${p}?code=x&state=y`)
  check(`callback ${p} does not exist when providers are disabled: 404, no redirect`, r.status === 404 && noRedirect(r), r.status)
}
for (const p of ['google', 'github', 'Google', 'facebook']) {
  const r = await api('GET', `/api/auth/external/${p}/start`)
  check(`start for ${p}: 404 because the provider is disabled, no redirect`, r.status === 404 && noRedirect(r), r.status)
}

// =====================================================================================
section('Password registration and login are unchanged')
const email = `pw-${run}@test.local`
const reg = await api('POST', '/api/auth/register', { json: { email, password: 'Test1234', package: 'PRO' } })
check('register: 201 with id and email', reg.status === 201 && typeof reg.data.id === 'string' && reg.data.email === email, `${reg.status} ${reg.text}`)
check('register stored the package and the User role',
  sql(`select u."CurrentPackage" || '|' || r."Name" from "AspNetUsers" u join "AspNetUserRoles" ur on ur."UserId"=u."Id" join "AspNetRoles" r on r."Id"=ur."RoleId" where u."Id"='${reg.data.id}'`) === 'PRO|User')
check('register created no external login', sql(`select count(*) from "AspNetUserLogins"`) === '0')
const dup = await api('POST', '/api/auth/register', { json: { email, password: 'Test1234' } })
check('duplicate register: 400', dup.status === 400)
const weak = await api('POST', '/api/auth/register', { json: { email: `weak-${run}@test.local`, password: 'short' } })
check('weak password: 400', weak.status === 400)
const login = await api('POST', '/api/auth/login', { json: { email, password: 'Test1234' } })
check('login: 200 with a bearer token in the body', login.status === 200 && login.data.tokenType === 'Bearer' && typeof login.data.accessToken === 'string', `${login.status} ${login.text}`)
const userToken = login.data.accessToken
const bad = await api('POST', '/api/auth/login', { json: { email, password: 'WrongPass1' } })
check('wrong password: 401 without redirect', bad.status === 401 && noRedirect(bad))
const me = await api('GET', '/api/auth/me', { token: userToken })
check('me with the token: email and User role', me.status === 200 && me.data.email === email && JSON.stringify(me.data.roles) === '["User"]', me.text)

const adminEmail = `admin-${run}@test.local`
await api('POST', '/api/auth/register', { json: { email: adminEmail, password: 'Test1234' } })
const promoted = promote(adminEmail)
check('promote-admin still works', /is now an Admin/.test(promoted), promoted)
const adminToken = (await api('POST', '/api/auth/login', { json: { email: adminEmail, password: 'Test1234' } })).data.accessToken

// =====================================================================================
section('Authorization boundaries are unchanged (401/403, never a redirect)')
const anonymous = [['GET', '/api/auth/me'], ['GET', '/api/subscription'], ['POST', '/api/subscription/change'], ['GET', '/api/admin/users'], ['GET', '/api/admin/activities'], ['POST', '/api/photos/upload'], ['PUT', '/api/photos/1']]
for (const [m, u] of anonymous) {
  const r = await api(m, u)
  check(`anonymous ${m} ${u}: 401 with the bearer challenge, no redirect`, r.status === 401 && noRedirect(r) && r.headers.get('www-authenticate') === 'Bearer', `${r.status} ${r.headers.get('location')}`)
}
for (const u of ['/api/admin/users', '/api/admin/activities', '/api/admin/photos']) {
  const r = await api('GET', u, { token: userToken })
  check(`user token on ${u}: 403, no redirect`, r.status === 403 && noRedirect(r), r.status)
}
check('admin token on /api/admin/users: 200', (await api('GET', '/api/admin/users', { token: adminToken })).status === 200)
check('user token on /api/subscription: 200', (await api('GET', '/api/subscription', { token: userToken })).status === 200)
check('anonymous public gallery: 200', (await api('GET', '/api/photos')).status === 200)
check('invalid token: 401', (await api('GET', '/api/auth/me', { token: 'not-a-real-token' })).status === 401)

// =====================================================================================
section('External cookies are ignored by the API')
const forged = { Cookie: 'PhotoApp.External=CfDJ8forged; .AspNetCore.Identity.External=CfDJ8forged; Identity.External=forged' }
for (const u of ['/api/auth/me', '/api/subscription', '/api/admin/users']) {
  const r = await api('GET', u, { headers: forged })
  check(`external cookies and no token on ${u}: 401, no redirect`, r.status === 401 && noRedirect(r), r.status)
}
const userWithCookie = await api('GET', '/api/admin/users', { token: userToken, headers: forged })
check('user token plus external cookies on an admin endpoint: still 403', userWithCookie.status === 403)
check('admin token plus external cookies: still 200 (the cookie is not read)', (await api('GET', '/api/admin/users', { token: adminToken, headers: forged })).status === 200)
check('providers endpoint with external cookies: still 200 []', (await api('GET', '/api/auth/external/providers', { headers: forged })).text === '[]')

// =====================================================================================
section('CORS: credentials only from the frontend origin')
const H = (r, n) => r.headers.get(n)
const cors = r => `status ${r.status}; allow-origin ${H(r, 'access-control-allow-origin')}; allow-credentials ${H(r, 'access-control-allow-credentials')}; ` +
  `allow-methods ${H(r, 'access-control-allow-methods')}; allow-headers ${H(r, 'access-control-allow-headers')}; vary ${H(r, 'vary')}`
const corsLog = []
const preflight = async (url, origin, method, requestHeaders) => {
  const headers = { Origin: origin, 'Access-Control-Request-Method': method }
  if (requestHeaders) headers['Access-Control-Request-Headers'] = requestHeaders
  const r = await api('OPTIONS', url, { headers })
  corsLog.push(`OPTIONS ${url} origin=${origin} method=${method} headers=${requestHeaders ?? '-'} -> ${cors(r)}`)
  return r
}
const crossGet = async (url, origin) => {
  const r = await api('GET', url, { headers: { Origin: origin } })
  corsLog.push(`GET ${url} origin=${origin} -> ${cors(r)}`)
  return r
}
const noCors = r => H(r, 'access-control-allow-origin') === null && H(r, 'access-control-allow-credentials') === null
const noCredentials = r => H(r, 'access-control-allow-credentials') === null
// What a browser needs to send a request with this header: the origin echoed AND the header listed.
const browserAllowsHeader = (r, header) => H(r, 'access-control-allow-origin') === FRONTEND &&
  (H(r, 'access-control-allow-headers') ?? '').toLowerCase().split(',').map(x => x.trim()).includes(header)
const EXT = '/api/auth/external/providers'

// 1. Credentialed external policy: allowed origin, allowed method (GET), allowed header (Content-Type)
let r = await preflight(EXT, FRONTEND, 'GET', 'content-type')
check('external preflight, frontend origin, GET, Content-Type: 204 with the origin and credentials allowed',
  r.status === 204 && H(r, 'access-control-allow-origin') === FRONTEND && H(r, 'access-control-allow-credentials') === 'true'
  && (H(r, 'access-control-allow-methods') ?? '').includes('GET') && browserAllowsHeader(r, 'content-type'), cors(r))
r = await crossGet(EXT, FRONTEND)
check('external GET from the frontend: allow-origin is exactly the frontend, credentials allowed',
  r.status === 200 && H(r, 'access-control-allow-origin') === FRONTEND && H(r, 'access-control-allow-credentials') === 'true', cors(r))
check('allow-origin is never * (with one fixed origin ASP.NET Core sends no Vary: Origin, and none is needed)',
  H(r, 'access-control-allow-origin') !== '*', cors(r))

// 2. Disallowed request header on the credentialed policy (Authorization is not in its header list)
r = await preflight(EXT, FRONTEND, 'GET', 'authorization')
check('external preflight, frontend origin, GET, Authorization header: the browser is not allowed to send it',
  !browserAllowsHeader(r, 'authorization'), cors(r))
r = await preflight(EXT, FRONTEND, 'GET', 'x-custom-header')
check('external preflight, frontend origin, GET, a custom header: the browser is not allowed to send it',
  !browserAllowsHeader(r, 'x-custom-header'), cors(r))

// 3. Disallowed origins: nothing on the external endpoint, nothing on normal endpoints
for (const origin of ['http://evil.example', 'http://localhost:5174', 'https://localhost:5173', 'http://localhost:5173.evil.example', 'http://127.0.0.1:5173', 'null']) {
  const p = await preflight(EXT, origin, 'GET', 'content-type')
  const g = await crossGet(EXT, origin)
  const n = await crossGet('/api/photos', origin)
  const np = await preflight('/api/photos/upload', origin, 'POST', 'authorization')
  check(`origin ${origin}: no CORS permission at all (external preflight and GET, normal GET and preflight)`,
    [p, g, n, np].every(noCors), [p, g, n, np].map(cors).join(' | '))
}

// 4. Methods the external endpoint does not have (POST, DELETE on a GET-only route) and unknown external
//    addresses match no endpoint, so the default Frontend policy answers. Since the browser session cookie it allows
//    credentials too, but still only for the exact frontend origin (section 3 shows other origins get nothing).
const frontendWithCredentials = r => H(r, 'access-control-allow-origin') === FRONTEND && H(r, 'access-control-allow-credentials') === 'true'
for (const method of ['POST', 'DELETE', 'PUT']) {
  r = await preflight(EXT, FRONTEND, method, 'content-type')
  check(`external route, unsupported method ${method}: the default Frontend policy (frontend origin only, credentials)`, frontendWithCredentials(r), cors(r))
}
r = await preflight('/api/auth/external/does-not-exist', FRONTEND, 'POST', 'content-type')
check('unknown external address, frontend origin: the default Frontend policy', frontendWithCredentials(r), cors(r))
r = await crossGet('/api/auth/external/does-not-exist', FRONTEND)
check('unknown external address GET: 404', r.status === 404, cors(r))
r = await preflight('/api/does-not-exist', FRONTEND, 'GET', 'authorization')
check('unknown API address, frontend origin: the default Frontend policy', frontendWithCredentials(r), cors(r))

// 5. The Frontend policy on normal endpoints: the frontend origin, with credentials (the browser session cookie)
r = await crossGet('/api/photos', FRONTEND)
check('normal GET from the frontend: allowed with credentials, origin never *',
  frontendWithCredentials(r) && H(r, 'access-control-allow-origin') !== '*', cors(r))
check('normal endpoint still exposes Content-Disposition', (H(r, 'access-control-expose-headers') ?? '').includes('Content-Disposition'), cors(r))
r = await preflight('/api/photos/upload', FRONTEND, 'POST', 'authorization')
check('normal preflight, frontend origin, POST with Authorization: allowed, with credentials',
  r.status === 204 && browserAllowsHeader(r, 'authorization') && frontendWithCredentials(r), cors(r))
r = await preflight('/api/photos/1', FRONTEND, 'PUT', 'authorization,content-type')
check('normal preflight, frontend origin, PUT with Authorization and Content-Type: allowed, with credentials',
  r.status === 204 && browserAllowsHeader(r, 'authorization') && (H(r, 'access-control-allow-methods') ?? '').includes('PUT') && frontendWithCredentials(r), cors(r))
r = await preflight('/api/photos/1', FRONTEND, 'DELETE', 'authorization')
check('normal preflight, frontend origin, DELETE: allowed, with credentials',
  r.status === 204 && (H(r, 'access-control-allow-methods') ?? '').includes('DELETE') && frontendWithCredentials(r), cors(r))
r = await preflight('/api/admin/users', FRONTEND, 'GET', 'authorization')
check('admin preflight, frontend origin: allowed with credentials', frontendWithCredentials(r), cors(r))
r = await preflight('/api/auth/login', FRONTEND, 'POST', 'content-type')
check('login preflight, frontend origin: allowed with credentials', frontendWithCredentials(r), cors(r))
r = await preflight('/api/auth/logout', 'http://evil.example', 'POST', 'content-type')
check('logout preflight from another site: no CORS permission', noCors(r), cors(r))

// =====================================================================================
section('No external state, logging and network')
check('no response up to here set a cookie', setCookies.length === 0, setCookies.join(' | '))
await sleep(300)
check('provider list and CORS requests added no external-sign-in activity',
  sql(`select count(*) from "ActivityLogs" where "Id" > ${startLogId} and "Action" like '%external%'`) === '0')
check('password register and login were still logged',
  sql(`select string_agg(distinct "Action", ',' order by "Action") from "ActivityLogs" where "Id" > ${startLogId} and "Action" in ('auth.register','auth.login')`) === 'auth.login,auth.register')
check('no external logins or tokens exist in the database', sql(`select (select count(*) from "AspNetUserLogins") + (select count(*) from "AspNetUserTokens")`) === '0')

// =====================================================================================
// Step 9A.4: the external sign-in POST endpoints of the real API, with providers disabled. Without a provider no valid
// external cookie can exist, so every request must end before any business operation; the full flow is tested in the
// login harness with a fake provider.
section('External sign-in endpoints with providers disabled (Step 9A.4)')
const usersBefore = sql('select count(*) from "AspNetUsers"')
const afterLogId = maxLogId()
const forgedCookie = `PhotoApp.External=CfDJ8forged-${run}`
async function externalPost(endpoint, { origin = FRONTEND, contentType = 'application/json', body = '{}', cookie } = {}) {
  const headers = {}
  if (origin !== null) headers.Origin = origin
  if (contentType !== null) headers['Content-Type'] = contentType
  if (cookie) headers.Cookie = cookie
  // A string body makes fetch add text/plain itself, so without a Content-Type the body is sent as raw bytes.
  const payload = contentType === null ? new TextEncoder().encode(body) : body
  const res = await fetch(B + `/api/auth/external/${endpoint}`, { method: 'POST', headers, body: payload, redirect: 'manual' })
  const text = await res.text()
  let status = ''
  try { status = JSON.parse(text).status ?? '' } catch { }
  return { status: res.status, body: status, text, headers: res.headers, setCookie: res.headers.get('set-cookie') ?? '' }
}
const deletesCookie = r => /PhotoApp\.External=;/.test(r.setCookie) && /expires=Thu, 01 Jan 1970/i.test(r.setCookie) && /path=\/api\/auth\/external/i.test(r.setCookie)
for (const endpoint of ['complete', 'register', 'link']) {
  const valid = endpoint === 'register' ? '{"package":"PRO"}' : endpoint === 'link' ? '{"password":"Test1234"}' : '{}'
  let r = await externalPost(endpoint, { body: valid })
  check(`${endpoint}, no external cookie: 401 signInExpired, the cookie is deleted`, r.status === 401 && r.body === 'signInExpired' && deletesCookie(r), `${r.status} ${r.text} ${r.setCookie}`)
  check(`${endpoint}: not cacheable, and CORS lets only the frontend read it with credentials`,
    /no-store/.test(r.headers.get('cache-control') ?? '') && r.headers.get('access-control-allow-origin') === FRONTEND && r.headers.get('access-control-allow-credentials') === 'true',
    `${r.headers.get('cache-control')} ${r.headers.get('access-control-allow-origin')} ${r.headers.get('access-control-allow-credentials')}`)
  r = await externalPost(endpoint, { body: valid, cookie: forgedCookie })
  check(`${endpoint}, forged external cookie: 401 signInExpired, deleted`, r.status === 401 && r.body === 'signInExpired' && deletesCookie(r), `${r.status} ${r.text}`)
  for (const [name, options, expected] of [
    ['no Origin', { origin: null, body: valid, cookie: forgedCookie }, 403],
    ['another site\'s Origin', { origin: 'http://evil.example', body: valid, cookie: forgedCookie }, 403],
    ['text/plain', { contentType: 'text/plain', body: valid, cookie: forgedCookie }, 415],
    ['no Content-Type', { contentType: null, body: valid, cookie: forgedCookie }, 415],
    ['malformed JSON', { body: '{"package":', cookie: forgedCookie }, 400],
    ['an unknown property', { body: '{"email":"attacker@example.com"}', cookie: forgedCookie }, 400],
  ]) {
    r = await externalPost(endpoint, options)
    check(`${endpoint}, ${name}: ${expected} invalidRequest, refused before the cookie is read (no Set-Cookie)`, r.status === expected && r.body === 'invalidRequest' && r.setCookie === '', `${r.status} ${r.text} ${r.setCookie}`)
  }
  let p = await preflight(`/api/auth/external/${endpoint}`, FRONTEND, 'POST', 'content-type')
  check(`${endpoint} preflight from the frontend: POST with Content-Type and credentials allowed`,
    H(p, 'access-control-allow-origin') === FRONTEND && H(p, 'access-control-allow-credentials') === 'true' && (H(p, 'access-control-allow-methods') ?? '').includes('POST'), cors(p))
  p = await preflight(`/api/auth/external/${endpoint}`, 'http://evil.example', 'POST', 'content-type')
  check(`${endpoint} preflight from another site: no CORS permission`, H(p, 'access-control-allow-origin') === null && H(p, 'access-control-allow-credentials') === null, cors(p))
}
check('no account and no external login were created', sql('select count(*) from "AspNetUsers"') === usersBefore && sql('select count(*) from "AspNetUserLogins"') === '0')
await sleep(500)
const rows = sql(`select coalesce(string_agg("Action" || '|' || coalesce("UserId", '-') || '|' || "IsSuccessful"::text || '|' || "StatusCode"::text || '|' || coalesce("Details", ''), E'\\n' order by "Id"), '') from "ActivityLogs" where "Id" > ${afterLogId} and "Action" like 'auth.external%'`).split('\n').filter(Boolean)
check('each POST was logged under its own action, anonymous and not successful',
  rows.length === 24 && rows.every(x => /^auth\.external_(login|register|link)\|-\|false\|(400|401|403|415)\|/.test(x)), `${rows.length} ${rows.slice(0, 3).join(' / ')}`)
check('activity details are only fixed texts (no email, no cookie value)',
  rows.every(x => /\|(No valid external sign-in|Refused request: (WrongOrigin|WrongContentType|invalid body))$/.test(x)) && !rows.some(x => x.includes('@') || x.includes(run)), rows.find(x => !/\|(No valid external sign-in|Refused request: (WrongOrigin|WrongContentType|invalid body))$/.test(x)) ?? '')
check('activity filter accepts the new action names', (await api('GET', '/api/admin/activities?action=auth.external_login', { token: adminToken })).status === 200)

// =====================================================================================
// The browser session cookie through the real Program.cs pipeline (this test API runs as Development on plain HTTP,
// so the cookie is not Secure here; outside Development it always is).
section('Browser session cookie (real API)')
const sessionHeader = r => (r.headers.getSetCookie?.() ?? []).find(c => c.startsWith('PhotoApp.Session=')) ?? ''
async function raw(method, url, { cookie, origin, json } = {}) {
  const headers = {}
  if (cookie) headers.Cookie = cookie
  if (origin) headers.Origin = origin
  let body
  if (json !== undefined) { headers['Content-Type'] = 'application/json'; body = JSON.stringify(json) }
  const res = await fetch(B + url, { method, headers, body, redirect: 'manual' })
  return { status: res.status, text: await res.text(), setCookie: sessionHeader(res), cacheControl: res.headers.get('cache-control') ?? '' }
}
let s = await raw('POST', '/api/auth/login?useCookies=true', { json: { email, password: 'Test1234' } })
check('cookie-mode login without Origin: 403, no session cookie', s.status === 403 && s.setCookie === '', `${s.status} ${s.text}`)
s = await raw('POST', '/api/auth/login?useCookies=true', { origin: 'http://evil.example', json: { email, password: 'Test1234' } })
check('cookie-mode login from another site: 403, no session cookie', s.status === 403 && s.setCookie === '', `${s.status}`)
s = await raw('POST', '/api/auth/login?useCookies=true', { origin: FRONTEND, json: { email, password: 'Test1234' } })
const sc = s.setCookie.toLowerCase()
check('cookie-mode login from the frontend: 204, empty body, no token', s.status === 204 && s.text === '' && !s.text.includes('accessToken'), `${s.status} ${s.text}`)
check('session cookie: HttpOnly, SameSite=Strict, path=/, host-only, no expiry date',
  sc.includes('httponly') && sc.includes('samesite=strict') && sc.includes('path=/') && !sc.includes('domain=') && !sc.includes('expires='), s.setCookie)
const session = s.setCookie.split(';')[0]
const sessionMe = await raw('GET', '/api/auth/me', { cookie: session })
check('/api/auth/me with only the session cookie: the user', sessionMe.status === 200 && sessionMe.text.includes(email), `${sessionMe.status}`)
s = await raw('POST', '/api/subscription/change', { cookie: session, json: { package: 'GOLD' } })
check('change request with the session cookie and no Origin: 403', s.status === 403, `${s.status} ${s.text}`)
check('... nothing changed', sql(`select coalesce("PendingPackage", '') from "AspNetUsers" where "NormalizedEmail" = upper('${email}')`) === '')
s = await raw('POST', '/api/auth/logout', { cookie: session })
check('logout without Origin: 403, the cookie is kept', s.status === 403 && s.setCookie === '', `${s.status}`)
s = await raw('POST', '/api/auth/logout', { cookie: session, origin: FRONTEND })
check('logout from the frontend: 204, the cookie is deleted, not cacheable',
  s.status === 204 && s.setCookie.startsWith('PhotoApp.Session=;') && /expires=Thu, 01 Jan 1970/i.test(s.setCookie) && s.cacheControl.includes('no-store'), `${s.status} ${s.setCookie}`)
check('the bearer token of the same user still works after logout', (await api('GET', '/api/auth/me', { token: userToken })).status === 200)
await sleep(300)
check('logout was logged as auth.logout 204 by the user',
  sql(`select "StatusCode" || '|' || "ActorRole" from "ActivityLogs" where "Action" = 'auth.logout' order by "Id" desc limit 1`) === '204|User')

const log = fs.readFileSync(path.join(SUITE_DIR, 'api.log'), 'utf8') + (fs.existsSync(path.join(SUITE_DIR, 'api.log.err')) ? fs.readFileSync(path.join(SUITE_DIR, 'api.log.err'), 'utf8') : '')
check('the API log says external authentication is disabled', log.includes('External authentication is disabled'))
check('the API log does not say any provider is enabled', !/sign-in is enabled/.test(log))
check('the API log shows no outgoing HTTP request and no provider address',
  !/Sending HTTP request|Start processing HTTP request|googleapis|accounts\.google\.com|github\.com/i.test(log))
check('the API log contains no session cookie value', !log.includes(session.split('=')[1]))
check('the API log contains no bearer token and no password', !log.includes(userToken) && !log.includes(adminToken) && !log.includes('Test1234') && !log.includes('WrongPass1'))
check('the API log contains no external cookie value and no email sent in a refused body', !log.includes(forgedCookie.split('=')[1]) && !log.includes('attacker@example.com'))

console.log(out.join('\n'))
console.log('\n== CORS responses (actual status and headers)\n' + corsLog.join('\n'))
console.log(`\n${pass} passed, ${fail} failed`)
process.exit(fail === 0 ? 0 : 1)
