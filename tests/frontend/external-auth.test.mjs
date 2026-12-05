// Step 9A.5: frontend logic of Google/GitHub sign-in, without a browser, a server or a database.
// Runs the real frontend modules with Node's built-in test runner and TypeScript type stripping (no extra package):
//   node --experimental-strip-types --test tests/frontend/external-auth.test.mjs
// These are MOCKED checks of frontend logic only; they do not show that the backend or a real provider works.
import assert from 'node:assert/strict'
import fs from 'node:fs'
import path from 'node:path'
import { test } from 'node:test'
import { fileURLToPath } from 'node:url'
import {
  addressWithoutExternalCallback,
  externalMessages,
  externalStatuses,
  isRetryableOnForm,
  parseExternalAnswer,
  parseProviders,
  readExternalCallback,
} from '../../frontend/src/externalAuthStatus.ts'
import { activityActions, getActionLabel, getResultLabel } from '../../frontend/src/admin/activityActions.ts'
import {
  CompletingState,
  EndedState,
  LinkState,
  RegisterState,
} from '../../frontend/src/externalSignInStates.ts'

const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..')
const read = (file) => fs.readFileSync(path.join(repo, file), 'utf8')

test('every status the backend can answer is known to the frontend, and nothing else', () => {
  const controller = read('backend/PhotoApp.Api/Controllers/ExternalAuthController.cs')
  const codeFor = controller.slice(controller.indexOf('private static string CodeFor'), controller.indexOf('// Short text for the activity log'))
  const fromCodeFor = [...codeFor.matchAll(/=> "([a-zA-Z]+)"/g)].map((m) => m[1])
  const fromAnswers = [...controller.matchAll(/Answer\([^;]*?"([a-zA-Z]+)"\)/g)].map((m) => m[1])
  const backend = [...new Set([...fromCodeFor, ...fromAnswers])].sort()
  assert.ok(fromCodeFor.length >= 14 && fromAnswers.includes('inProgress') && fromAnswers.includes('signInExpired'))
  assert.deepEqual([...externalStatuses].sort(), backend)
})

test('session cookie mode: only 204 means signed in; a token answer is an error and the token is never kept', () => {
  assert.deepEqual(parseExternalAnswer(204, null), { kind: 'signedIn' })
  // A bearer token answer would mean the browser has no session cookie: refused, and nothing of it is passed on.
  const tokenAnswer = parseExternalAnswer(200, { tokenType: 'Bearer', accessToken: 'abc', expiresIn: 3600, refreshToken: 'r' })
  assert.deepEqual(tokenAnswer, { kind: 'status', status: 'error' })
  assert.doesNotMatch(JSON.stringify(tokenAnswer), /abc|accessToken|refresh/)
  assert.deepEqual(parseExternalAnswer(200, { accessToken: '' }), { kind: 'status', status: 'error' })
  assert.deepEqual(parseExternalAnswer(500, { accessToken: 'abc' }), { kind: 'status', status: 'error' })
  for (const status of [200, 201, 202, 205]) assert.deepEqual(parseExternalAnswer(status, null), { kind: 'status', status: 'error' }, String(status))
})

test('every known status is passed on; unknown, malformed or raw answers become "error"', () => {
  for (const status of externalStatuses) {
    assert.deepEqual(parseExternalAnswer(409, { status }), { kind: 'status', status })
  }
  for (const body of [null, 'An unexpected error occurred', { status: 'System.Exception: boom' }, { status: 42 }, [], {}]) {
    assert.deepEqual(parseExternalAnswer(500, body), { kind: 'status', status: 'error' })
  }
})

test('every status and the network case have a short English message without technical details', () => {
  for (const key of [...externalStatuses, 'network']) {
    const message = externalMessages[key]
    assert.ok(typeof message === 'string' && message.length > 10 && message.length < 200, key)
    assert.doesNotMatch(message, /exception|stack|token|state|cookie|http/i, key)
  }
  assert.match(externalMessages.network, /may already have been completed/)
})

test('only wrong input and a running request keep the form; everything else ends the sign-in', () => {
  assert.deepEqual(externalStatuses.filter(isRetryableOnForm).sort(), ['inProgress', 'invalidPackage', 'wrongPassword'])
})

test('callback values: only done, failed and cancelled are recognised', () => {
  assert.equal(readExternalCallback('?externalLogin=done'), 'done')
  assert.equal(readExternalCallback('?a=1&externalLogin=failed'), 'failed')
  assert.equal(readExternalCallback('?externalLogin=cancelled&b=2'), 'cancelled')
  for (const search of ['', '?externalLogin=', '?externalLogin=DONE', '?externalLogin=token', '?other=done']) {
    assert.equal(readExternalCallback(search), null, search)
  }
})

test('removing the callback parameter keeps every other parameter and the hash', () => {
  assert.equal(addressWithoutExternalCallback('http://localhost:5173/?externalLogin=done'), '/')
  assert.equal(addressWithoutExternalCallback('http://localhost:5173/path?a=1&externalLogin=failed&b=x%20y#top'), '/path?a=1&b=x+y#top')
  assert.equal(addressWithoutExternalCallback('http://localhost:5173/?a=1'), '/?a=1')
})

test('providers: only Google and GitHub, in a fixed order; anything else means none', () => {
  assert.deepEqual(parseProviders(['GitHub', 'Google']), ['Google', 'GitHub'])
  assert.deepEqual(parseProviders(['Google']), ['Google'])
  assert.deepEqual(parseProviders(['GitHub']), ['GitHub'])
  assert.deepEqual(parseProviders([]), [])
  assert.deepEqual(parseProviders(['Facebook', 'google', '<script>']), [])
  for (const body of [null, 'Google', { Google: true }, 42]) assert.deepEqual(parseProviders(body), [])
})

test('activity labels: the four external actions have readable labels; intermediate steps are "Not completed"', () => {
  const backend = read('backend/PhotoApp.Api/Activity/ActivityActions.cs')
  for (const action of ['auth.external_login', 'auth.external_register', 'auth.external_link', 'auth.external_failed']) {
    assert.ok(backend.includes(`"${action}"`), action)
    assert.notEqual(getActionLabel(action), action)
  }
  assert.equal(new Set(activityActions.map((a) => a.value)).size, activityActions.length)
  const row = (action, isSuccessful, statusCode) => getResultLabel({ action, isSuccessful, statusCode })
  assert.equal(row('auth.external_login', true, 200), 'Success')
  assert.equal(row('auth.external_login', false, 200), 'Not completed')
  assert.equal(row('auth.external_register', false, 200), 'Not completed')
  assert.equal(row('auth.external_login', false, 401), 'Failed')
  assert.equal(row('auth.external_failed', false, 302), 'Failed')
  assert.equal(row('auth.login', false, 401), 'Failed')
  assert.equal(row('photo.upload', false, 200), 'Failed')
})

test('source rules: no browser storage, no console output, no tokens, credentials only in the shared API helper', () => {
  const src = path.join(repo, 'frontend/src')
  const files = fs.readdirSync(src, { recursive: true }).filter((f) => /\.(ts|tsx)$/.test(f))
  for (const file of files) {
    // Code only: comments may name what is NOT used (for example "no localStorage").
    const text = fs.readFileSync(path.join(src, file), 'utf8').replace(/\/\*[\s\S]*?\*\//g, '').replace(/^\s*\/\/.*$/gm, '').replace(/\{\/\*[\s\S]*?\*\/\}/g, '')
    assert.doesNotMatch(text, /localStorage|sessionStorage|document\.cookie|indexedDB/, file)
    assert.doesNotMatch(text, /console\.(log|info|debug|warn|error)/, file)
    // No browser-side bearer authentication: no Authorization header and no token handling at all.
    assert.doesNotMatch(text, /Authorization|Bearer|accessToken|refreshToken/, file)
    // Every request goes through apiFetch (api.ts): the only fetch( and the only credentials: 'include'.
    if (file !== 'api.ts') {
      assert.doesNotMatch(text, /credentials:\s*'include'/, file)
      assert.doesNotMatch(text, /(?<![A-Za-z])fetch\(/, file)
    }
  }
  const api = read('frontend/src/api.ts').replace(/^\s*\/\/.*$/gm, '')
  assert.equal((api.match(/credentials: 'include'/g) ?? []).length, 1)
  assert.equal((api.match(/(?<![A-Za-z])fetch\(/g) ?? []).length, 1)
  const external = read('frontend/src/externalAuth.ts')
  assert.match(external, /apiFetch\(`\/api\/auth\/external\/\$\{endpoint\}\?useCookies=true`/)
  assert.match(external, /'Content-Type': 'application\/json'/)
  assert.doesNotMatch(read('frontend/src/ExternalProviderButtons.tsx'), /accounts\.google\.com|github\.com\/login|client_id/)
})

test('leaving hints never promise that a request already sent created or connected nothing', () => {
  // Since Step 9C.2 the hint texts belong to the form states; the component decides which one is shown.
  const view = read('frontend/src/ExternalSignIn.tsx')
  const states = read('frontend/src/externalSignInStates.ts')
  // The old unconditional promises are gone.
  assert.doesNotMatch(view + states, /'?Going back does not (create an account|connect anything)\./)
  // Before submitting: the promise is limited to "before you select ...".
  assert.match(new RegisterState().form.idleHint, /^Going back before you select Create account does not create an account\./)
  assert.match(new LinkState().form.idleHint, /^Going back before you select Connect and log in does not connect anything\./)
  // While a request is pending (sent here, or the one an inProgress answer is about): leaving does not cancel it.
  assert.match(view, /const requestPending = submitting \|\| message === externalMessages\.inProgress/)
  assert.match(view, /requestPending \? form\.pendingHint : form\.idleHint/)
  assert.equal((states.match(/Leaving does not cancel it/g) ?? []).length, 2)
  assert.match(new RegisterState().form.pendingHint, /Leaving does not cancel it, so the account may still be created\./)
  assert.match(new LinkState().form.pendingHint, /Leaving does not cancel it, so the accounts may still be connected\./)
  // After a network failure the outcome is uncertain, including registration and linking.
  assert.match(externalMessages.network, /may already have been completed, including any account creation or connection/)
})

// --- Step 9C.2: State pattern for the sign-in steps (externalSignInStates.ts)

// The status handling of ExternalSignIn.tsx before Step 9C.2 (showStatus), kept here as the reference.
function originalShowStatus(stepName, status) {
  if (status === 'registrationRequired') return { step: 'register', message: '' }
  if (status === 'linkRequired') return { step: 'link', message: '' }
  if (isRetryableOnForm(status) && stepName !== 'completing') return { step: stepName, message: externalMessages[status] }
  return { step: 'ended', endedMessage: externalMessages[status] }
}

function describe(transition) {
  const { state, message } = transition
  if (state instanceof RegisterState) return { step: 'register', message }
  if (state instanceof LinkState) return { step: 'link', message }
  if (state instanceof EndedState) return { step: 'ended', endedMessage: state.text }
  return { step: 'other' }
}

for (const [stepName, makeState] of [
  ['completing', () => new CompletingState()],
  ['register', () => new RegisterState()],
  ['link', () => new LinkState()],
]) {
  test(`${stepName} state: every known status leads to the same step and message as before Step 9C.2`, () => {
    for (const status of externalStatuses) {
      assert.deepEqual(describe(makeState().onStatus(status)), originalShowStatus(stepName, status), status)
    }
  })
}

test('completing state: even retryable statuses end the sign-in, because there is no form yet', () => {
  for (const status of ['invalidPackage', 'wrongPassword', 'inProgress']) {
    const { state, message } = new CompletingState().onStatus(status)
    assert.ok(state instanceof EndedState, status)
    assert.equal(state.text, externalMessages[status])
    assert.equal(message, '')
  }
})

test('form states: a retryable status keeps the same form (the same state object) with its message', () => {
  for (const makeState of [() => new RegisterState(), () => new LinkState()]) {
    for (const status of ['invalidPackage', 'wrongPassword', 'inProgress']) {
      const current = makeState()
      const { state, message } = current.onStatus(status)
      assert.equal(state, current, status)
      assert.equal(message, externalMessages[status])
    }
  }
})

test('registration and linking transitions: each form can move to the other step, with no message', () => {
  for (const current of [new CompletingState(), new RegisterState(), new LinkState()]) {
    const toRegister = current.onStatus('registrationRequired')
    const toLink = current.onStatus('linkRequired')
    assert.ok(toRegister.state instanceof RegisterState)
    assert.ok(toLink.state instanceof LinkState)
    assert.equal(toRegister.message, '')
    assert.equal(toLink.message, '')
  }
})

test('ended state is terminal: every status keeps the same ended state and its message', () => {
  const ended = new EndedState(externalMessages.network)
  for (const status of externalStatuses) {
    const { state, message } = ended.onStatus(status)
    assert.equal(state, ended, status)
    assert.equal(message, '')
  }
  assert.equal(ended.text, externalMessages.network)
  assert.equal(ended.form, null)
})

test('form submission: missing input gives the existing message and no request', () => {
  assert.deepEqual(new RegisterState().submit({ package: '', password: 'ignored' }), { error: 'Please choose a package.' })
  assert.deepEqual(new LinkState().submit({ package: 'GOLD', password: '' }), { error: 'Please enter your PhotoApp password.' })
})

test('form submission: the right endpoint and only the field that belongs to it', () => {
  assert.deepEqual(new RegisterState().submit({ package: 'PRO', password: 'secret-not-sent' }), {
    endpoint: 'register',
    body: { package: 'PRO' },
  })
  assert.deepEqual(new LinkState().submit({ package: 'PRO', password: 'Secret-1' }), {
    endpoint: 'link',
    body: { password: 'Secret-1' },
  })
})

test('completing and ended states have no form and never produce a request', () => {
  const input = { package: 'GOLD', password: 'Secret-1' }
  for (const state of [new CompletingState(), new EndedState('x')]) {
    assert.equal(state.form, null)
    assert.equal(state.submit(input), null)
  }
})

test('the texts shown are the same as before Step 9C.2', () => {
  const completing = new CompletingState()
  assert.equal(completing.title, 'Signing in')
  assert.equal(completing.text, 'Finishing your sign-in...')
  assert.equal(new EndedState('x').title, 'Sign-in not completed')

  const register = new RegisterState()
  assert.equal(register.title, 'Complete registration')
  assert.equal(register.text, 'There is no PhotoApp account for this email yet. Choose a package to create one.')
  assert.deepEqual([register.form.input, register.form.submitLabel, register.form.busyLabel], ['package', 'Create account', 'Creating account...'])

  const link = new LinkState()
  assert.equal(link.title, 'Connect your account')
  assert.equal(
    link.text,
    'A PhotoApp account already uses the verified email address from your provider. To connect them, enter the password of that PhotoApp account. Your roles and package stay as they are.',
  )
  assert.deepEqual([link.form.input, link.form.submitLabel, link.form.busyLabel], ['password', 'Connect and log in', 'Connecting...'])
})

test('the sign-in page delegates to its state: no status checks or request bodies in the component', () => {
  const view = read('frontend/src/ExternalSignIn.tsx')
  assert.match(view, /state\.onStatus\(status\)/)
  assert.match(view, /state\.submit\(\{ package: selectedPackage, password \}\)/)
  assert.doesNotMatch(view, /registrationRequired|linkRequired|isRetryableOnForm/)
  assert.doesNotMatch(view, /postExternal\('(register|link)'/)
  // Every request goes through one helper that reports a success to the app (the session cookie is already set).
  assert.equal((view.match(/postExternal\(/g) ?? []).length, 1)
  assert.match(view, /return postExternal\(endpoint, body\)\.then\(\(result\) => \{\s*if \(result\.kind === 'signedIn'\) onSignedIn\(startedIn\)/)
  // Still exactly one completion request per page load, kept outside the component.
  assert.match(view, /^let completion: Promise<ExternalResult> \| null = null$/m)
  assert.match(view, /completion \?\?= startCompletion\(\)/)
  assert.match(view, /const startCompletion = useEffectEvent\(\(\) => postAndReport\('complete', \{\}\)\)/)
  assert.match(view, /const result = await postAndReport\(request\.endpoint, request\.body\)/)
})
