// S2: frontend session cookie logic, without a browser, a server or a database.
// Runs the real frontend modules (api.ts, session.ts, externalAuth.ts, adminApi.ts) with Node's built-in test runner
// and TypeScript type stripping (no extra package):
//   node --experimental-strip-types --test tests/frontend/session.test.mjs
// fetch is replaced by a scripted fake. These are MOCKED checks of frontend logic only; the backend behaviour
// (cookie attributes, CSRF, expiry, logout) is verified by the backend suites (session-harness, auth-harness).
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import { beforeEach, test } from 'node:test'
import { fileURLToPath } from 'node:url'
import { apiFetch, fetchSession, loginWithPassword, logoutRequest, networkErrorMessage, sessionCheckFailedMessage } from '../../frontend/src/api.ts'
import {
  BrowserSession,
  cleanupStillFailingMessage,
  lateSignInCleanupMessage,
  logoutFailedMessage,
  logoutOtherAccountMessage,
  logoutUnconfirmedMessage,
} from '../../frontend/src/session.ts'
import { postExternal, fetchProviders } from '../../frontend/src/externalAuth.ts'
import { adminRequest, AdminRequestError } from '../../frontend/src/admin/adminApi.ts'
import { getActionLabel } from '../../frontend/src/admin/activityActions.ts'

const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..')
const read = (file) => fs.readFileSync(path.join(repo, file), 'utf8')
const API = 'http://localhost:5021'

// ---- fake fetch -------------------------------------------------------------------------------------------------
let calls = []
let handler = () => Promise.reject(new TypeError('no handler'))
globalThis.fetch = (url, init = {}) => {
  calls.push({ url, init, method: init.method ?? 'GET', path: String(url).replace(API, '') })
  return handler(String(url).replace(API, ''), init)
}
beforeEach(() => {
  calls = []
  handler = () => Promise.reject(new TypeError('no handler'))
})

const json = (status, body) => new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } })
const empty = (status) => new Response(null, { status })
const offline = () => Promise.reject(new TypeError('Failed to fetch'))
const userA = { id: '1', email: 'a@test.local', roles: ['User'] }
const adminB = { id: '2', email: 'b@test.local', roles: ['User', 'Admin'] }
function deferred() {
  let resolve
  const promise = new Promise((r) => (resolve = r))
  return { promise, resolve }
}
// A server with one session cookie: me answers the current user, login/logout/external change it.
function fakeServer(initial = null) {
  const server = { user: initial }
  handler = async (p, init) => {
    if (p === '/api/auth/me') return server.user ? json(200, server.user) : empty(401)
    if (p === '/api/auth/logout' && init.method === 'POST') { server.user = null; return empty(204) }
    return empty(404)
  }
  return server
}
async function readySession(initial = null) {
  const server = fakeServer(initial)
  const session = new BrowserSession()
  await session.start()
  calls = []
  return { server, session }
}

// ---- the shared API helper ---------------------------------------------------------------------------------------
test('apiFetch: every API request includes credentials; method, headers and body are passed unchanged', async () => {
  handler = () => Promise.resolve(empty(204))
  await apiFetch('/api/photos/5', { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: '{"a":1}' })
  assert.equal(calls[0].url, `${API}/api/photos/5`)
  assert.deepEqual(calls[0].init, { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: '{"a":1}', credentials: 'include', redirect: 'error' })
  // A caller cannot switch credentials off or follow redirects.
  await apiFetch('/api/photos', { credentials: 'omit', redirect: 'follow' })
  assert.equal(calls[1].init.credentials, 'include')
  assert.equal(calls[1].init.redirect, 'error')
  assert.equal(calls[1].init.headers, undefined, 'no Authorization or other header is added')
})

test('apiFetch: multipart uploads keep the FormData body and get no manual Content-Type', async () => {
  handler = () => Promise.resolve(json(200, {}))
  const form = new FormData()
  form.append('description', 'x')
  await apiFetch('/api/photos/upload', { method: 'POST', body: form })
  assert.equal(calls[0].init.body, form)
  assert.equal(calls[0].init.headers, undefined)
  const upload = read('frontend/src/PhotoUpload.tsx')
  const request = upload.slice(upload.indexOf("apiFetch('/api/photos/upload'"), upload.indexOf('body: formData'))
  assert.doesNotMatch(request, /headers|Content-Type/)
})

test('apiFetch: anything but a PhotoApp API path is refused and never fetched (cookies go nowhere else)', async () => {
  for (const target of ['https://evil.example/api/x', '//evil.example/api/x', 'http://localhost:5021/api/photos', 'api/photos', '/apix', '']) {
    await assert.rejects(apiFetch(target), TypeError, target)
  }
  assert.equal(calls.length, 0)
})

test('apiFetch: unusual /api/ paths can never change the host, port or scheme the cookie is sent to', async () => {
  handler = () => Promise.resolve(empty(204))
  const tricky = ['/api/../../evil', '/api/%2e%2e/%2e%2e/x', '/api/@evil.example/x', '/api//evil.example/x', '/api/\evil.example',
    '/api/x?next=https://evil.example', '/api/x#@evil.example', '/api/	//evil.example', '/api/:9999/x', '/api/%40evil.example']
  for (const p of tricky) {
    calls = []
    await apiFetch(p)
    assert.equal(new URL(calls[0].url).origin, API, p)
    assert.equal(calls[0].init.credentials, 'include')
  }
})

test('apiFetch: an unexpected redirect fails safely; it is never followed', async () => {
  // Real fetch semantics are emulated: with redirect 'error' a 3xx answer rejects with a TypeError.
  handler = (p, init) => (init.redirect === 'error' ? Promise.reject(new TypeError('unexpected redirect')) : Promise.resolve(empty(302)))
  await assert.rejects(apiFetch('/api/photos'), TypeError)
  assert.equal(calls.length, 1, 'no second request to a redirect target')
  // Every caller turns that into its normal "could not reach the server" path.
  assert.deepEqual(await fetchSession(), { kind: 'failed', message: networkErrorMessage })
  assert.equal(await loginWithPassword('a', 'b'), 'network')
  assert.equal(await logoutRequest(), false)
  assert.deepEqual(await postExternal('complete', {}), { kind: 'network' })
  await assert.rejects(adminRequest('/api/admin/users'), (e) => e instanceof AdminRequestError && e.status === 0)
})

test('apiFetch: RequestInit cannot override redirect or credentials, whatever the caller passes', async () => {
  handler = () => Promise.resolve(empty(204))
  for (const init of [{ redirect: 'follow' }, { redirect: 'manual' }, { credentials: 'omit' }, { credentials: 'same-origin', redirect: 'follow' }]) {
    calls = []
    await apiFetch('/api/photos', init)
    assert.equal(calls[0].init.redirect, 'error', JSON.stringify(init))
    assert.equal(calls[0].init.credentials, 'include', JSON.stringify(init))
  }
  const api = read('frontend/src/api.ts').replace(/^\s*\/\/.*$/gm, '')
  assert.match(api, /fetch\(`\$\{API_BASE_URL\}\$\{path\}`, \{ \.\.\.init, credentials: 'include', redirect: 'error' \}\)/)
  // The Google/GitHub start is a normal page navigation (not apiFetch), so its redirects keep working.
  assert.match(read('frontend/src/externalAuth.ts'), /return `\$\{API_BASE_URL\}\/api\/auth\/external\/\$\{provider\.toLowerCase\(\)\}\/start`/)
  assert.match(read('frontend/src/ExternalProviderButtons.tsx'), /startAddress\(/)
})

test('fetchSession: 200 user, 401 anonymous, network and server failures are not "anonymous"', async () => {
  handler = () => Promise.resolve(json(200, { ...userA, extra: 'x', roles: ['User', 7] }))
  assert.deepEqual(await fetchSession(), { kind: 'user', user: { email: userA.email, roles: ['User'] } })
  assert.equal(calls[0].path, '/api/auth/me')
  assert.equal(calls[0].init.credentials, 'include')
  assert.equal(calls[0].init.cache, 'no-store')
  handler = () => Promise.resolve(empty(401))
  assert.deepEqual(await fetchSession(), { kind: 'anonymous' })
  handler = offline
  assert.deepEqual(await fetchSession(), { kind: 'failed', message: networkErrorMessage })
  for (const response of [empty(500), json(503, {}), json(200, { email: 5 }), new Response('<html>', { status: 200 }), empty(403)]) {
    handler = () => Promise.resolve(response)
    assert.deepEqual(await fetchSession(), { kind: 'failed', message: sessionCheckFailedMessage })
  }
})

// ---- startup restoration -----------------------------------------------------------------------------------------
test('startup: nothing is decided while checking; a valid cookie restores the user', async () => {
  const me = deferred()
  handler = () => me.promise
  const session = new BrowserSession()
  let notified = 0
  session.subscribe(() => notified++)
  const started = session.start()
  assert.equal(session.getSnapshot().phase, 'checking')
  assert.equal(session.getSnapshot().user, null)
  me.resolve(json(200, userA))
  await started
  assert.deepEqual(session.getSnapshot().user, { email: userA.email, roles: ['User'] })
  assert.equal(session.getSnapshot().phase, 'ready')
  assert.equal(session.getSnapshot().identity, 1)
  assert.ok(notified >= 2)
})

test('startup: 401 is an ordinary anonymous session', async () => {
  const { session } = await readySession(null)
  assert.equal(session.getSnapshot().phase, 'ready')
  assert.equal(session.getSnapshot().user, null)
  assert.equal(session.getSnapshot().identity, 0)
})

test('startup: a network or server failure is shown as unavailable (not anonymous), and Retry works', async () => {
  handler = offline
  const session = new BrowserSession()
  await session.start()
  assert.equal(session.getSnapshot().phase, 'unavailable')
  assert.equal(session.getSnapshot().unavailableMessage, networkErrorMessage)
  assert.equal(session.getSnapshot().user, null)
  handler = () => Promise.resolve(empty(500))
  const retried = session.retry()
  assert.equal(session.getSnapshot().phase, 'checking')
  await retried
  assert.equal(session.getSnapshot().unavailableMessage, sessionCheckFailedMessage)
  fakeServer(userA)
  await session.retry()
  assert.equal(session.getSnapshot().phase, 'ready')
  assert.equal(session.getSnapshot().user.email, userA.email)
})

test('startup: StrictMode starts it twice, but only one /me request is sent', async () => {
  fakeServer(userA)
  const session = new BrowserSession()
  const first = session.start()
  const second = session.start()
  assert.equal(first, second)
  await first
  assert.equal(calls.filter((c) => c.path === '/api/auth/me').length, 1)
})

// ---- local login ---------------------------------------------------------------------------------------------------
test('password login: cookie mode request, 204 = signed in; no token is expected or accepted', async () => {
  handler = () => Promise.resolve(empty(204))
  assert.equal(await loginWithPassword('a@test.local', 'Test1234'), 'signedIn')
  assert.equal(calls[0].path, '/api/auth/login?useCookies=true')
  assert.equal(calls[0].init.method, 'POST')
  assert.equal(calls[0].init.credentials, 'include')
  assert.deepEqual(JSON.parse(calls[0].init.body), { email: 'a@test.local', password: 'Test1234' })
  handler = () => Promise.resolve(empty(401))
  assert.equal(await loginWithPassword('a', 'b'), 'invalid')
  // A bearer token answer (as without ?useCookies) is not a browser login.
  handler = () => Promise.resolve(json(200, { tokenType: 'Bearer', accessToken: 'abc' }))
  assert.equal(await loginWithPassword('a', 'b'), 'failed')
  for (const status of [400, 403, 500]) {
    handler = () => Promise.resolve(empty(status))
    assert.equal(await loginWithPassword('a', 'b'), 'failed')
  }
  handler = offline
  assert.equal(await loginWithPassword('a', 'b'), 'network')
})

test('password login: the user is shown only after /api/auth/me confirmed the session', async () => {
  const { server, session } = await readySession(null)
  // The cookie did not arrive (for example blocked): /me is still 401, so nobody is shown as logged in.
  assert.equal(await session.loadSignedInUser(), 'failed')
  assert.equal(session.getSnapshot().user, null)
  server.user = userA
  assert.equal(await session.loadSignedInUser(), 'loaded')
  assert.equal(session.getSnapshot().user.email, userA.email)
  assert.equal(session.getSnapshot().identity, 1)
})

test('a failed login never runs the session-expired flow (Login.tsx has no onSessionExpired)', () => {
  const login = read('frontend/src/Login.tsx')
  assert.doesNotMatch(login, /onSessionExpired|SessionExpiredError/)
  assert.match(login, /setError\('Invalid email or password\.'\)/)
  assert.match(login, /setError\('Login failed\. Please try again\.'\)/)
  assert.match(login, /setError\('Could not load your account\. Please try again\.'\)/)
  assert.match(login, /setError\('Please enter your email and password\.'\)/)
})

// ---- Google and GitHub ---------------------------------------------------------------------------------------------
test('external complete, register and link use cookie mode; 204 = signed in; statuses unchanged', async () => {
  for (const endpoint of ['complete', 'register', 'link']) {
    calls = []
    handler = () => Promise.resolve(empty(204))
    assert.deepEqual(await postExternal(endpoint, { package: 'PRO' }), { kind: 'signedIn' })
    assert.equal(calls[0].path, `/api/auth/external/${endpoint}?useCookies=true`)
    assert.equal(calls[0].init.method, 'POST')
    assert.equal(calls[0].init.credentials, 'include')
    assert.deepEqual(calls[0].init.headers, { 'Content-Type': 'application/json' })
    handler = () => Promise.resolve(json(200, { status: 'registrationRequired' }))
    assert.deepEqual(await postExternal(endpoint, {}), { kind: 'status', status: 'registrationRequired' })
    handler = () => Promise.resolve(json(409, { status: 'wrongPassword' }))
    assert.deepEqual(await postExternal(endpoint, {}), { kind: 'status', status: 'wrongPassword' })
    handler = offline
    assert.deepEqual(await postExternal(endpoint, {}), { kind: 'network' })
  }
  handler = () => Promise.resolve(json(200, ['GitHub', 'Google']))
  assert.deepEqual(await fetchProviders(), ['Google', 'GitHub'])
  assert.equal(calls.at(-1).init.credentials, 'include')
})

test('external success with nothing changed meanwhile: the user is loaded', async () => {
  const { server, session } = await readySession(null)
  const startedIn = session.currentGeneration()
  server.user = adminB // the 204 answer set the cookie
  assert.equal(await session.finishExternalSignIn(startedIn), 'signedIn')
  assert.equal(session.getSnapshot().user.email, adminB.email)
  assert.equal(calls.filter((c) => c.path === '/api/auth/logout').length, 0)
})

test('late external success after a password login: the cookie is removed again, nobody is silently signed in', async () => {
  const { server, session } = await readySession(null)
  const startedIn = session.currentGeneration()
  server.user = userA
  await session.loadSignedInUser() // password login while the Google request was on its way
  server.user = adminB // the late Google answer replaced the cookie in the browser
  assert.equal(await session.finishExternalSignIn(startedIn), 'conflict')
  assert.equal(calls.filter((c) => c.path === '/api/auth/logout' && c.init.credentials === 'include').length, 1)
  assert.equal(session.getSnapshot().user, null)
  assert.equal(server.user, null)
})

test('late external success after logout: removed again on the server, the user stays logged out', async () => {
  const { server, session } = await readySession(null)
  const startedIn = session.currentGeneration()
  server.user = userA
  await session.loadSignedInUser()
  assert.equal(await session.logout(), true)
  server.user = adminB // late answer
  assert.equal(await session.finishExternalSignIn(startedIn), 'conflict')
  assert.equal(session.getSnapshot().user, null)
  assert.equal(server.user, null, 'a refresh would not restore it')
  // The server cannot be reached to remove it: reported, never shown as logged in to the late account.
  server.user = adminB
  handler = (p) => (p === '/api/auth/logout' ? offline() : Promise.resolve(json(200, adminB)))
  assert.equal(await session.finishExternalSignIn(startedIn), 'conflictUnresolved')
  assert.equal(session.getSnapshot().user, null)
})

test('external sign-in page: success is reported once per request, even after leaving; StrictMode-safe completion', () => {
  const view = read('frontend/src/ExternalSignIn.tsx')
  assert.match(view, /if \(result\.kind === 'signedIn'\) onSignedIn\(startedIn\)/)
  assert.match(view, /const startedIn = currentGeneration\(\)/)
  // A success shows the "Signing in" step (State pattern) until the app opens the gallery.
  assert.match(view, /if \(result\.kind === 'signedIn'\) \{\s*setState\(new CompletingState\(\)\)/)
  assert.doesNotMatch(view, /fetchCurrentUser|onLogin|accessToken/)
  const app = read('frontend/src/App.tsx')
  // The completion is never sent while someone is logged in (it would replace their cookie).
  assert.match(app, /\{page === 'external' && !user && \(/)
  assert.match(app, /You are already logged in, so the Google or GitHub sign-in was not used\./)
  // Callback URL cleanup is unchanged.
  assert.match(app, /window\.history\.replaceState\(window\.history\.state, '', addressWithoutExternalCallback\(window\.location\.href\)\)/)
})

// ---- logout --------------------------------------------------------------------------------------------------------
test('logout: POST with credentials; the user is cleared only after 204', async () => {
  const { server, session } = await readySession(userA)
  const identityBefore = session.getSnapshot().identity
  const running = session.logout()
  assert.equal(session.getSnapshot().loggingOut, true)
  assert.equal(session.getSnapshot().user.email, userA.email, 'still logged in while the request runs')
  assert.equal(await running, true)
  assert.equal(calls[0].path, '/api/auth/logout')
  assert.equal(calls[0].init.method, 'POST')
  assert.equal(calls[0].init.credentials, 'include')
  assert.equal(session.getSnapshot().user, null)
  assert.equal(session.getSnapshot().loggingOut, false)
  assert.ok(session.getSnapshot().identity > identityBefore, 'pages restart without the previous user')
  // A refresh (a new page load) asks the server again and finds no session.
  const reloaded = new BrowserSession()
  await reloaded.start()
  assert.equal(reloaded.getSnapshot().user, null)
  assert.equal(server.user, null)
})

// A fake server for logout recovery: logout answers as chosen; /me answers as chosen afterwards.
function logoutScenario({ logout, me }) {
  handler = (p) => (p === '/api/auth/logout' ? logout() : me())
}

test('logout answer lost after the server ended the session: /me 401 -> logged out, no error', async () => {
  const { session } = await readySession(userA)
  logoutScenario({ logout: offline, me: () => Promise.resolve(empty(401)) })
  assert.equal(await session.logout(), true)
  assert.equal(session.getSnapshot().user, null)
  assert.equal(session.getSnapshot().phase, 'ready')
  assert.equal(session.getSnapshot().logoutError, '')
  assert.deepEqual(calls.map((c) => c.path), ['/api/auth/logout', '/api/auth/me'])
})

test('logout failed and /me confirms the same user: still logged in (verified), a retryable error', async () => {
  for (const failure of [offline, () => Promise.resolve(empty(500)), () => Promise.resolve(empty(403)), () => Promise.resolve(json(200, {}))]) {
    const { session } = await readySession(userA)
    logoutScenario({ logout: failure, me: () => Promise.resolve(json(200, userA)) })
    assert.equal(await session.logout(), false)
    assert.equal(session.getSnapshot().user.email, userA.email)
    assert.equal(session.getSnapshot().phase, 'ready')
    assert.equal(session.getSnapshot().logoutError, logoutFailedMessage)
    assert.match(logoutFailedMessage, /still reports you as logged in/)
    handler = () => Promise.resolve(empty(204))
    assert.equal(await session.logout(), true)
    assert.equal(session.getSnapshot().user, null)
    assert.equal(session.getSnapshot().logoutError, '')
  }
  handler = offline
  assert.equal(await logoutRequest(), false)
})

test('logout failed and /me reports another account: not adopted; safe unavailable state', async () => {
  const { session } = await readySession(userA)
  logoutScenario({ logout: offline, me: () => Promise.resolve(json(200, adminB)) })
  assert.equal(await session.logout(), false)
  assert.equal(session.getSnapshot().user, null, 'neither A nor B is shown')
  assert.equal(session.getSnapshot().phase, 'unavailable')
  assert.equal(session.getSnapshot().unavailableMessage, logoutOtherAccountMessage)
})

test('logout failed and /me cannot be reached: "could not be confirmed", nobody shown, Retry logs out again', async () => {
  const { server, session } = await readySession(userA)
  logoutScenario({ logout: offline, me: offline })
  assert.equal(await session.logout(), false)
  const snapshot = session.getSnapshot()
  assert.equal(snapshot.user, null)
  assert.equal(snapshot.phase, 'unavailable')
  assert.equal(snapshot.unavailableMessage, logoutUnconfirmedMessage)
  assert.match(logoutUnconfirmedMessage, /could not be confirmed[\s\S]*You may still be logged in/)
  // Retry: the logout first, then the normal check.
  fakeServer(userA)
  calls = []
  await session.retry()
  assert.deepEqual(calls.map((c) => c.path), ['/api/auth/logout', '/api/auth/me'])
  assert.equal(session.getSnapshot().phase, 'ready')
  assert.equal(session.getSnapshot().user, null)
  void server
})

test('no message ever claims a definite state without confirmation', () => {
  for (const message of [logoutUnconfirmedMessage, logoutOtherAccountMessage, lateSignInCleanupMessage, cleanupStillFailingMessage]) {
    assert.doesNotMatch(message, /You are (still )?logged (in|out)\./, message)
  }
  assert.doesNotMatch(read('frontend/src/session.ts'), /You are still logged in\./)
})

// ---- late Google/GitHub success whose cleanup fails ----------------------------------------------------------------
async function cleanupPendingSession() {
  const { server, session } = await readySession(null)
  const startedIn = session.currentGeneration()
  server.user = userA
  await session.loadSignedInUser() // password login while the Google request was on its way
  server.user = adminB // the late Google answer replaced the cookie in the browser
  handler = (p) => (p === '/api/auth/logout' ? offline() : Promise.resolve(json(200, adminB)))
  assert.equal(await session.finishExternalSignIn(startedIn), 'conflictUnresolved')
  return { server, session }
}

test('late OAuth success, cleanup fails: the previous user is cleared, the late account is not adopted', async () => {
  const { session } = await cleanupPendingSession()
  const snapshot = session.getSnapshot()
  assert.equal(snapshot.user, null)
  assert.equal(snapshot.phase, 'unavailable')
  assert.equal(snapshot.unavailableMessage, lateSignInCleanupMessage)
  // App.tsx renders only the message and Retry outside "ready": no navigation, admin or owner controls, no pages.
  const app = read('frontend/src/App.tsx')
  const unavailable = app.slice(app.indexOf("if (phase !== 'ready') {"), app.indexOf('  return (\n    <div className="app">\n      <header className="header">\n        <div className="header-content">\n          <h1 className="brand">PhotoApp</h1>\n\n          <nav'))
  assert.doesNotMatch(unavailable, /<nav|GalleryPage|AdminPage|PhotoUpload|Subscription|Logged in as/)
  assert.match(unavailable, /session\.retry\(\)\.then\(afterRetry\)/)
})

test('cleanup pending: visibility checks, 401 checks, logins, logout and late /me answers cannot leave the safe state', async () => {
  const { session } = await cleanupPendingSession()
  calls = []
  handler = () => Promise.resolve(json(200, adminB))
  assert.equal(await session.recheck(), 'ignored')
  assert.equal(await session.confirmExpired(), 'ignored')
  assert.equal(await session.loadSignedInUser(), 'superseded')
  assert.equal(await session.logout(), false)
  assert.equal(calls.length, 0, 'no request was sent')
  assert.equal(session.getSnapshot().user, null)
  assert.equal(session.getSnapshot().phase, 'unavailable')
})

test('cleanup pending: a /me answer that started before the cleanup is ignored', async () => {
  const { server, session } = await readySession(null)
  const startedIn = session.currentGeneration()
  server.user = userA
  await session.loadSignedInUser()
  const slowMe = deferred()
  handler = (p) => (p === '/api/auth/me' ? slowMe.promise : offline())
  const check = session.recheck() // started while A was shown
  assert.equal(await session.finishExternalSignIn(startedIn), 'conflictUnresolved')
  slowMe.resolve(json(200, adminB))
  assert.equal(await check, 'ignored')
  assert.equal(session.getSnapshot().user, null)
  assert.equal(session.getSnapshot().phase, 'unavailable')
})

test('cleanup fails again on Retry: stays in the safe state; a double click sends one request', async () => {
  const { session } = await cleanupPendingSession()
  const answer = deferred()
  calls = []
  handler = () => answer.promise
  const first = session.retry()
  const second = session.retry()
  assert.equal(first, second)
  assert.equal(session.getSnapshot().user, null)
  answer.resolve(empty(500))
  await first
  assert.deepEqual(calls.map((c) => c.path), ['/api/auth/logout'], 'no /me before the logout is confirmed')
  assert.equal(session.getSnapshot().phase, 'unavailable')
  assert.equal(session.getSnapshot().unavailableMessage, cleanupStillFailingMessage)
  assert.equal(session.getSnapshot().user, null)
  handler = offline
  await session.retry()
  assert.equal(session.getSnapshot().phase, 'unavailable')
  assert.equal(session.getSnapshot().user, null)
})

test('cleanup succeeds on Retry: back to the normal anonymous app', async () => {
  const { server, session } = await cleanupPendingSession()
  fakeServer(adminB) // the late cookie is still in the browser until the logout works
  calls = []
  await session.retry()
  assert.deepEqual(calls.map((c) => c.path), ['/api/auth/logout', '/api/auth/me'])
  assert.equal(session.getSnapshot().phase, 'ready')
  assert.equal(session.getSnapshot().user, null)
  // Normal checks work again.
  assert.equal(await session.recheck(), 'unchanged')
  void server
})

test('a second late OAuth success during a pending cleanup: a confirmed logout clears both', async () => {
  const { session } = await cleanupPendingSession()
  fakeServer(adminB)
  assert.equal(await session.finishExternalSignIn(session.currentGeneration()), 'conflict')
  assert.equal(session.getSnapshot().phase, 'ready')
  assert.equal(session.getSnapshot().user, null)
})

test('logout: a double click sends one request', async () => {
  const { session } = await readySession(userA)
  const answer = deferred()
  handler = () => answer.promise
  const first = session.logout()
  const second = session.logout()
  assert.equal(first, second)
  answer.resolve(empty(204))
  await first
  assert.equal(calls.length, 1)
})

// ---- session expiration --------------------------------------------------------------------------------------------
test('401 on a protected request: checked once more, then logged out; concurrent 401s share one check', async () => {
  const { server, session } = await readySession(userA)
  server.user = null // expired on the server
  const outcomes = await Promise.all([session.confirmExpired(), session.confirmExpired(), session.confirmExpired()])
  assert.deepEqual(outcomes, ['ended', 'ended', 'ended'])
  assert.equal(calls.filter((c) => c.path === '/api/auth/me').length, 1)
  assert.equal(session.getSnapshot().user, null)
  // A slower request that also failed: no second "expired" outcome, so no repeated message.
  assert.equal(await session.confirmExpired(), 'unchanged')
})

test('401 that belongs to an older session: a valid newer login is kept; another user is switched to', async () => {
  const { server, session } = await readySession(userA)
  assert.equal(await session.confirmExpired(), 'unchanged')
  assert.equal(session.getSnapshot().user.email, userA.email)
  server.user = adminB
  const identity = session.getSnapshot().identity
  assert.equal(await session.confirmExpired(), 'changed')
  assert.equal(session.getSnapshot().user.email, adminB.email)
  assert.ok(session.getSnapshot().identity > identity)
})

test('401 and the server cannot be reached for the check: the 401 counts', async () => {
  const { session } = await readySession(userA)
  handler = offline
  assert.equal(await session.confirmExpired(), 'ended')
  assert.equal(session.getSnapshot().user, null)
})

test('403 never logs out: the pages call onSessionExpired only for 401', () => {
  const admin = read('frontend/src/admin/AdminPage.tsx')
  assert.match(admin, /error instanceof AdminRequestError && error\.status === 401\) \{\s*onSessionExpired\(\)/)
  for (const file of ['PhotoCard.tsx', 'PhotoUpload.tsx', 'Subscription.tsx']) {
    const text = read(`frontend/src/${file}`)
    assert.doesNotMatch(text, /status === 403[^\n]*\n[^\n]*onSessionExpired/, file)
  }
  assert.match(read('frontend/src/photoDelete.ts'), /if \(status === 401\) \{\s*return 'sessionExpired'/)
})

test('visible again: an expired session is noticed on public pages; an unreachable server changes nothing', async () => {
  const { server, session } = await readySession(userA)
  handler = offline
  assert.equal(await session.recheck(), 'ignored')
  assert.equal(session.getSnapshot().user.email, userA.email)
  fakeServer(null)
  assert.equal(await session.recheck(), 'ended')
  assert.equal(session.getSnapshot().user, null)
  void server
})

test('visible again: role removal resets the pages (new identity) and hides Admin', async () => {
  const { server, session } = await readySession(adminB)
  const identity = session.getSnapshot().identity
  server.user = { ...adminB, roles: ['User'] }
  assert.equal(await session.recheck(), 'changed')
  assert.deepEqual(session.getSnapshot().user.roles, ['User'])
  assert.ok(session.getSnapshot().identity > identity)
  assert.match(read('frontend/src/App.tsx'), /const isAdmin = user\?\.roles\.includes\('Admin'\) \?\? false/)
  assert.match(read('frontend/src/App.tsx'), /page === 'admin' && user && isAdmin && <AdminPage key=\{identity\}/)
})

// ---- stale asynchronous answers ------------------------------------------------------------------------------------
test('a slow /me answer can never bring the user back after logout', async () => {
  const { session } = await readySession(userA)
  const slowMe = deferred()
  handler = (p) => (p === '/api/auth/me' ? slowMe.promise : Promise.resolve(empty(204)))
  const check = session.recheck()
  const expiry = session.confirmExpired()
  await session.logout()
  slowMe.resolve(json(200, userA))
  assert.equal(await check, 'ignored')
  assert.equal(await expiry, 'ignored')
  assert.equal(session.getSnapshot().user, null)
})

test('an older login answer is not used after a newer operation started', async () => {
  const { session } = await readySession(null)
  const slowMe = deferred()
  handler = (p) => (p === '/api/auth/me' ? slowMe.promise : Promise.resolve(empty(204)))
  const older = session.loadSignedInUser()
  handler = () => Promise.resolve(json(200, adminB))
  assert.equal(await session.loadSignedInUser(), 'loaded')
  slowMe.resolve(json(200, userA))
  assert.equal(await older, 'superseded')
  assert.equal(session.getSnapshot().user.email, adminB.email)
})

test('no recheck while logging out or before startup finished', async () => {
  const pending = deferred()
  handler = () => pending.promise
  const session = new BrowserSession()
  void session.start()
  assert.equal(await session.recheck(), 'ignored')
  pending.resolve(json(200, userA))
  await session.start()
  const logoutAnswer = deferred()
  handler = () => logoutAnswer.promise
  calls = []
  const out = session.logout()
  assert.equal(await session.recheck(), 'ignored')
  assert.equal(calls.length, 1)
  logoutAnswer.resolve(empty(204))
  await out
})

// ---- admin requests, 204, labels -----------------------------------------------------------------------------------
test('admin requests: credentials, JSON, empty 204 answers, 401 and 403 as errors', async () => {
  handler = () => Promise.resolve(empty(204))
  assert.equal(await adminRequest('/api/admin/photos/1', { method: 'DELETE' }), null)
  assert.equal(calls[0].init.credentials, 'include')
  handler = () => Promise.resolve(json(200, { items: [] }))
  assert.deepEqual(await adminRequest('/api/admin/users'), { items: [] })
  for (const status of [401, 403]) {
    handler = () => Promise.resolve(empty(status))
    await assert.rejects(adminRequest('/api/admin/users'), (e) => e instanceof AdminRequestError && e.status === status)
  }
  handler = offline
  await assert.rejects(adminRequest('/api/admin/users'), (e) => e instanceof AdminRequestError && e.status === 0)
})

test('activity log label for auth.logout', () => {
  assert.equal(getActionLabel('auth.logout'), 'Log out')
})

// ---- no tokens, user-specific state --------------------------------------------------------------------------------
test('no token anywhere: the session keeps only email and roles; no persistent browser storage', async () => {
  const { session } = await readySession(userA)
  const snapshot = JSON.stringify(session.getSnapshot())
  assert.doesNotMatch(snapshot, /token|Bearer|password|"id"/i)
  assert.deepEqual(Object.keys(session.getSnapshot().user).sort(), ['email', 'roles'])
  const app = read('frontend/src/App.tsx')
  assert.doesNotMatch(app, /\btoken\b|tokenRef|setToken|accessToken/)
  for (const file of fs.readdirSync(path.join(repo, 'frontend/src'), { recursive: true }).filter((f) => /\.(ts|tsx)$/.test(f))) {
    const code = read(`frontend/src/${file}`).replace(/^\s*\/\/.*$/gm, '')
    assert.doesNotMatch(code, /localStorage|sessionStorage|document\.cookie|indexedDB|caches\.open/, file)
    assert.doesNotMatch(code, /token: string|token=\{token\}/, file)
  }
})

test('user-specific pages restart when the identity changes; nothing is rendered before the startup check', () => {
  const app = read('frontend/src/App.tsx')
  for (const page of ['Subscription', 'PhotoUpload', 'AdminPage', 'GalleryPage']) {
    assert.match(app, new RegExp(`<${page} key=\\{identity\\} onSessionExpired=\\{handleSessionExpired\\} />`), page)
  }
  assert.match(app, /if \(phase !== 'ready'\) \{/)
  assert.match(app, /Checking your login\.\.\./)
  assert.match(app, /session\.retry\(\)/)
  assert.match(app, /disabled=\{loggingOut\}/)
  assert.match(app, /if \(await session\.logout\(\)\) \{\s*setPage\('gallery'\)/)
})
