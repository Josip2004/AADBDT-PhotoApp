// Step 9A.5 browser check of the Google/GitHub frontend with FAKE backend answers (no database, no real provider,
// no real PhotoApp API). It plays the PhotoApp API on localhost (127.0.0.1 and ::1) so the React app can be driven
// through every external sign-in answer. Results from it show FRONTEND behaviour only, never that the backend or a
// provider works.
//
// S3: it follows the browser session cookie contract of the real API (S1): sign-in answers 204 and sets an HttpOnly,
// SameSite=Strict PhotoApp.Session cookie (never a token); requests that create or end a session need the exact
// frontend Origin; /api/auth/me reads the cookie; Authorization headers are not allowed by CORS (and are logged).
//
//   node tests/e2e/mock-external-api.mjs <port> <frontend origin>
//   e.g. node tests/e2e/mock-external-api.mjs 5198 http://localhost:5173   (frontend built with
//        VITE_API_BASE_URL=http://localhost:5198: the cookie needs the same site, so always "localhost")
//
// Scenario control (from the test operator, not from the app):
//   GET /__mock/set?providers=both|google|github|none|fail|network   (fail = HTTP 500, network = connection closed)
//                  &start=done|failed|cancelled       where "start" sends the browser back to
//                  &complete=a,b,c  &register=a,b  &link=a,b   answers in order; the last one repeats
//                  &role=User|Admin  &delayMs=0      delay of POST complete/register/link
//                  &meDelayMs=0                       delay of GET /api/auth/me (late-session checks)
//                  &me=ok|network|fail                GET /api/auth/me: normal, connection closed, or HTTP 500
//                  &loginDelayMs=0                    delay of POST /api/auth/login
//                  &logout=ok|fail|network|lost       lost = the session is ended, then the connection is closed
//                  &logoutDelayMs=0
//     Answer names: signedIn (204 + session cookie; "token" is accepted as an old name for it), network (connection
//     closed), or any backend status such as registrationRequired.
//   GET /__mock/log     every request seen: method, path, query, whether the external or session cookie came,
//                       whether an Authorization header came, the Origin, body property names
//   GET /__mock/sessions  the e-mail of every live session (never the cookie value)
//   GET /__mock/expire  ends every session (the next request with an old cookie gets 401)
//   GET /__mock/reset   clears the log, the scenario and all sessions
import crypto from 'node:crypto'
import http from 'node:http'

const port = Number(process.argv[2] ?? 5198)
const frontend = process.argv[3] ?? 'http://localhost:5173'
if (!Number.isInteger(port) || port < 1024) throw new Error('usage: mock-external-api.mjs <port> <frontend origin>')

// The same HTTP status for each status as ExternalAuthController.StatusFor.
const httpStatus = {
  registrationRequired: 200, linkRequired: 200, invalidPackage: 400, wrongPassword: 400, invalidRequest: 400,
  signInExpired: 401, emailNotVerified: 403, emailNotAllowed: 403, emailUnavailable: 403, lockedOut: 403,
  notAllowed: 403, inProgress: 409, alreadyLinked: 409, providerAlreadyLinked: 409, accountChanged: 409,
  useOtherProvider: 409, conflict: 409, error: 500,
}

let scenario
let log = []
// Session cookie value -> the signed-in user. The values are random and never logged or returned.
let sessions = new Map()
function reset() {
  scenario = {
    providers: 'both', start: 'done', complete: ['signedIn'], register: ['signedIn'], link: ['signedIn'], role: 'User',
    delayMs: 0, meDelayMs: 0, me: 'ok', loginDelayMs: 0, logout: 'ok', logoutDelayMs: 0,
  }
  sessions = new Map()
}
reset()

const providerAnswers = { both: ['Google', 'GitHub'], google: ['Google'], github: ['GitHub'], none: [] }

function next(name) {
  const queue = scenario[name]
  return queue.length > 1 ? queue.shift() : queue[0]
}

function cors(req, res) {
  if (req.headers.origin === frontend) {
    res.setHeader('Access-Control-Allow-Origin', frontend)
    res.setHeader('Vary', 'Origin')
    // Like the real API since S1: credentials for the frontend origin only. No Authorization header is allowed.
    res.setHeader('Access-Control-Allow-Credentials', 'true')
    res.setHeader('Access-Control-Allow-Headers', 'content-type')
    res.setHeader('Access-Control-Allow-Methods', 'GET, POST, PUT, DELETE')
  }
}

function json(res, status, body) {
  res.writeHead(status, { 'Content-Type': 'application/json', 'Cache-Control': 'no-store' })
  res.end(JSON.stringify(body))
}

const paged = (items) => ({ items, page: 1, pageSize: 20, totalCount: items.length, totalPages: items.length ? 1 : 0 })
const activity = (id, action, isSuccessful, statusCode, details) => ({
  id, timestampUtc: '2026-12-03T12:00:00Z', userId: null, actorEmail: null, actorRole: 'Anonymous',
  action, isSuccessful, statusCode, targetType: null, targetId: null, details,
})

const cookieValue = (req, name) => (req.headers.cookie ?? '').split(/;\s*/).find((c) => c.startsWith(`${name}=`))?.slice(name.length + 1) ?? ''
const sessionUser = (req) => sessions.get(cookieValue(req, 'PhotoApp.Session')) ?? null
const delay = (ms) => (ms ? new Promise((resolve) => setTimeout(resolve, ms)) : Promise.resolve())
const refuseWrongOrigin = (req, res) => {
  if (req.headers.origin === frontend) return false
  res.writeHead(403, { 'Content-Type': 'text/plain; charset=utf-8' })
  res.end('This request must come from the PhotoApp website.')
  return true
}
function startSession(res, user) {
  const value = crypto.randomBytes(24).toString('hex')
  sessions.set(value, user)
  res.writeHead(204, { 'Set-Cookie': `PhotoApp.Session=${value}; Path=/; HttpOnly; SameSite=Strict`, 'Cache-Control': 'no-store' })
  res.end()
}
const externalUser = () => ({ id: 'mock-user-id', email: 'mock-user@test.local', roles: scenario.role === 'Admin' ? ['Admin', 'User'] : ['User'] })

async function handle(req, res) {
  const url = new URL(req.url, `http://127.0.0.1:${port}`)
  let body = ''
  for await (const chunk of req) body += chunk
  let bodyKeys = []
  try { bodyKeys = Object.keys(JSON.parse(body || 'null') ?? {}) } catch { bodyKeys = ['(not JSON)'] }
  if (!url.pathname.startsWith('/__mock/')) {
    log.push({
      method: req.method, path: url.pathname, query: url.search, externalCookie: /PhotoApp\.External=/.test(req.headers.cookie ?? ''),
      sessionCookie: /PhotoApp\.Session=/.test(req.headers.cookie ?? ''), authorization: req.headers.authorization !== undefined,
      origin: req.headers.origin ?? null, bodyKeys,
    })
  }

  cors(req, res)
  if (req.method === 'OPTIONS') { res.writeHead(204); res.end(); return }

  if (url.pathname === '/__mock/set') {
    for (const [key, value] of url.searchParams) {
      scenario[key] = ['complete', 'register', 'link'].includes(key) ? value.split(',') : key.endsWith('DelayMs') || key === 'delayMs' ? Number(value) : value
    }
    return json(res, 200, scenario)
  }
  if (url.pathname === '/__mock/log') return json(res, 200, log)
  if (url.pathname === '/__mock/reset') { log = []; reset(); return json(res, 200, { ok: true }) }
  if (url.pathname === '/__mock/sessions') return json(res, 200, [...sessions.values()].map((user) => user.email))
  if (url.pathname === '/__mock/expire') { sessions = new Map(); return json(res, 200, { ok: true }) }

  if (url.pathname === '/api/auth/external/providers') {
    if (scenario.providers === 'network') { req.socket.destroy(); return }
    return scenario.providers === 'fail' ? json(res, 500, { status: 'error' }) : json(res, 200, providerAnswers[scenario.providers])
  }

  const start = url.pathname.match(/^\/api\/auth\/external\/(google|github)\/start$/)
  if (start && req.method === 'GET') {
    // Plays both the backend and the provider: straight back to the frontend with the fixed value.
    res.setHeader('Set-Cookie', 'PhotoApp.External=mock-external-cookie; Path=/api/auth/external; HttpOnly; SameSite=Lax')
    res.writeHead(302, { Location: `${frontend}/?keep=1&externalLogin=${scenario.start}#section`, 'Cache-Control': 'no-store' })
    res.end()
    return
  }

  const post = url.pathname.match(/^\/api\/auth\/external\/(complete|register|link)$/)
  if (post && req.method === 'POST') {
    // Only the session cookie mode exists for the browser; a request without it is a frontend regression.
    if (url.searchParams.get('useCookies') !== 'true') return json(res, 400, { status: 'invalidRequest' })
    if (refuseWrongOrigin(req, res)) return
    const answer = next(post[1])
    await delay(scenario.delayMs)
    if (answer === 'network') { req.socket.destroy(); return }
    if (answer === 'signedIn' || answer === 'token') return startSession(res, externalUser())
    return json(res, httpStatus[answer] ?? 500, { status: answer })
  }

  // Password login, only so the late-answer checks can log in locally while an external answer is still pending.
  // Any email and password are accepted; neither is stored or logged (the log keeps body property names only).
  if (url.pathname === '/api/auth/login' && req.method === 'POST') {
    if (url.searchParams.get('useCookies') !== 'true') return json(res, 400, {})
    if (refuseWrongOrigin(req, res)) return
    await delay(scenario.loginDelayMs)
    return startSession(res, { id: 'mock-local-id', email: 'local-user@test.local', roles: ['User'] })
  }

  if (url.pathname === '/api/auth/logout' && req.method === 'POST') {
    if (refuseWrongOrigin(req, res)) return
    await delay(scenario.logoutDelayMs)
    if (scenario.logout === 'network') { req.socket.destroy(); return }
    if (scenario.logout === 'fail') return json(res, 500, {})
    sessions.delete(cookieValue(req, 'PhotoApp.Session'))
    // lost: the server ended the session, but the answer (and its Set-Cookie) never reaches the browser.
    if (scenario.logout === 'lost') { req.socket.destroy(); return }
    res.writeHead(204, { 'Set-Cookie': 'PhotoApp.Session=; Path=/; HttpOnly; SameSite=Strict; Expires=Thu, 01 Jan 1970 00:00:00 GMT', 'Cache-Control': 'no-store' })
    res.end()
    return
  }

  if (url.pathname === '/api/auth/me') {
    await delay(scenario.meDelayMs)
    if (scenario.me === 'network') { req.socket.destroy(); return }
    if (scenario.me === 'fail') return json(res, 500, {})
    const user = sessionUser(req)
    return user ? json(res, 200, user) : json(res, 401, {})
  }
  if (url.pathname === '/api/photos' && req.method === 'GET') return json(res, 200, [])
  // A protected endpoint (needs the session cookie), for the session-expiry checks.
  if (url.pathname === '/api/subscription' && req.method === 'GET') {
    return sessionUser(req)
      ? json(res, 200, { currentPackage: 'PRO', maxPhotoSizeMb: 10, maxPhotoSizeBytes: 10485760, maxUploadsPerDay: 10, maxTotalPhotos: 100, photosUploadedToday: 0, totalPhotosUploaded: 0, remainingUploadsToday: 10, remainingTotalPhotos: 100, pendingPackage: null, pendingPackageEffectiveAtUtc: null, canRequestChangeToday: true })
      : json(res, 401, {})
  }
  if (url.pathname === '/api/admin/activities') {
    return json(res, 200, paged([
      activity(4, 'auth.external_failed', false, 302, 'Provider GitHub; cancelled on the provider\'s page'),
      activity(3, 'auth.external_link', true, 200, 'Provider Google; linked to the existing account'),
      activity(2, 'auth.external_register', true, 200, 'Provider GitHub; registered with package PRO'),
      activity(1, 'auth.external_login', false, 200, 'Provider Google; registration required, not signed in'),
    ]))
  }
  if (url.pathname.startsWith('/api/admin/')) return json(res, 200, paged([]))
  json(res, 404, {})
}

// "localhost" can mean 127.0.0.1 or ::1 in the browser, so both are served (loopback only).
http.createServer(handle).listen(port, '127.0.0.1', () => console.log(`mock PhotoApp API on http://localhost:${port} (127.0.0.1) for ${frontend}`))
http.createServer(handle).listen(port, '::1', () => console.log(`mock PhotoApp API on http://localhost:${port} (::1) for ${frontend}`))
