import { fetchSession, logoutRequest, type SessionUser } from './api.ts'

// The browser session as the React app sees it. The real login is the HttpOnly session cookie, which JavaScript
// cannot read; this class only remembers WHO the cookie belongs to (from GET /api/auth/me). No token is kept anywhere.
// It has no React code, so its rules can be tested with plain Node (tests/frontend/session.test.mjs).
// App.tsx reads it with React's useSyncExternalStore (subscribe + getSnapshot).
//
// Older answers never win: every operation that may change the session (startup check, login, logout, external
// sign-in) and every change of the user increase `generation`. An answer that arrives after the generation changed
// is ignored, so for example a slow /me answer can never bring back the user after logout.
//
// The safe "unavailable" state: when the browser may hold a session cookie that nobody could verify (a late
// Google/GitHub success whose removal failed, or a logout that could not be confirmed), NOBODY is shown as logged in
// and only a message with Retry is shown. Retry first tries the logout again; only after the server confirmed it is
// the session checked normally. Nothing else (tab visible again, a 401, a late answer, a login) can leave this state.
// The browser applies a Set-Cookie header whatever the JavaScript does with the answer, so this state is about what
// the app SHOWS: it never presents an identity the server has not confirmed for this browser.

export type SessionPhase = 'checking' | 'unavailable' | 'ready'

export interface SessionSnapshot {
  readonly phase: SessionPhase
  readonly user: SessionUser | null
  // Goes up every time the signed-in identity changes (login, logout, expiry, another account, other roles).
  // Pages use it as their React key, so nothing from the previous user stays on the screen.
  readonly identity: number
  // Shown with a Retry button when the startup check failed.
  readonly unavailableMessage: string
  readonly loggingOut: boolean
  readonly logoutError: string
}

// What a check of the current session found.
//   ended      the user was logged in, the server says no session anymore
//   changed    the server knows another user (for example after a login in another tab), or other roles
//   unchanged  nothing to do
//   ignored    another operation changed the session meanwhile, or the server could not be reached
export type CheckOutcome = 'ended' | 'changed' | 'unchanged' | 'ignored'

// What finishing a login found: loaded (the user is shown), failed (the account could not be loaded),
// superseded (another operation started meanwhile, so this answer was not used).
export type LoadOutcome = 'loaded' | 'failed' | 'superseded'

// signedIn, failed, superseded: as above. conflict: see finishExternalSignIn. conflictUnresolved: the same, but the
// server could not be reached to remove the session again, so the app is in the safe unavailable state.
export type ExternalOutcome = 'signedIn' | 'failed' | 'superseded' | 'conflict' | 'conflictUnresolved'

// The logout failed and /api/auth/me confirmed that the same user is still logged in.
export const logoutFailedMessage = 'Logout failed: the server did not end your session, and it still reports you as logged in. Please try again.'
// Messages of the safe unavailable state (Retry tries the logout again).
export const logoutUnconfirmedMessage =
  'Logout could not be confirmed because the server could not be reached. You may still be logged in. Select Retry to log out again.'
export const logoutOtherAccountMessage =
  'Logout could not be confirmed, and the server now reports a different account for this browser. For your safety nobody is shown as logged in. Select Retry to log out again.'
export const lateSignInCleanupMessage =
  'A Google or GitHub sign-in finished after you had already logged in or out on this page, and its session could not be removed because the server could not be reached. For your safety nobody is shown as logged in. Select Retry to remove it.'
export const cleanupStillFailingMessage =
  'The session still could not be removed: the server could not be reached or did not confirm it. Nobody is shown as logged in. Select Retry to try again.'

function sameUser(a: SessionUser | null, b: SessionUser | null) {
  if (a === null || b === null) return a === b
  return a.email === b.email && a.roles.join(',') === b.roles.join(',')
}

export class BrowserSession {
  private snapshot: SessionSnapshot = {
    phase: 'checking',
    user: null,
    identity: 0,
    unavailableMessage: '',
    loggingOut: false,
    logoutError: '',
  }
  private readonly listeners = new Set<() => void>()
  private generation = 0
  // Shared by everyone who asks at the same time (React StrictMode starts effects twice; several requests can get
  // 401 together; a double click on Logout), so each of these is sent only once.
  private startup: Promise<void> | null = null
  private retryRunning: Promise<void> | null = null
  // True while the browser may hold a session cookie that must be removed before anything else (see above).
  private cleanupPending = false
  private expiryCheck: Promise<CheckOutcome> | null = null
  private logoutRunning: Promise<boolean> | null = null

  subscribe = (listener: () => void) => {
    this.listeners.add(listener)
    return () => {
      this.listeners.delete(listener)
    }
  }

  getSnapshot = () => this.snapshot

  // The current generation, remembered by a request that may set a new session cookie (Google/GitHub sign-in).
  currentGeneration() {
    return this.generation
  }

  // At startup (and on Retry): ask the server who the session cookie belongs to.
  start() {
    this.startup ??= this.checkAtStartup()
    return this.startup
  }

  // Retry on the unavailable screen. With a pending cleanup it first repeats the logout; a double click sends one request.
  retry() {
    this.retryRunning ??= (this.cleanupPending ? this.retryCleanup() : (this.startup = this.checkAtStartup())).finally(() => {
      this.retryRunning = null
    })
    return this.retryRunning
  }

  // After the server accepted a login (password, Google or GitHub) and set the cookie: load the user.
  async loadSignedInUser(): Promise<LoadOutcome> {
    if (this.cleanupPending) return 'superseded'
    const generation = ++this.generation
    const result = await fetchSession()

    if (generation !== this.generation || this.cleanupPending) return 'superseded'
    if (result.kind !== 'user') return 'failed'

    this.setUser(result.user)
    this.update({ logoutError: '' })
    return 'loaded'
  }

  // A Google/GitHub request answered with success, so the browser has ALREADY stored the new session cookie
  // (ignoring the answer would not undo that). `startedIn` is the generation when the request was sent.
  // If nothing happened meanwhile, the new user is loaded. If the user logged in or out on this page meanwhile, the
  // cookie does not match what the user did: it is removed again on the server, the user is logged out and the app
  // shows why. The user is never silently signed in to the account of the late answer.
  async finishExternalSignIn(startedIn: number): Promise<ExternalOutcome> {
    if (startedIn === this.generation && !this.cleanupPending) {
      const loaded = await this.loadSignedInUser()
      return loaded === 'loaded' ? 'signedIn' : loaded
    }

    // Nobody is shown while the removal runs, so the previous user is never presented with someone else's cookie.
    this.setUser(null)
    const generation = ++this.generation
    const ended = await logoutRequest()

    if (generation !== this.generation) return 'superseded'

    if (!ended) {
      this.enterCleanup(lateSignInCleanupMessage)
      return 'conflictUnresolved'
    }

    if (this.cleanupPending) {
      // An earlier cleanup was still pending: this confirmed logout removed the cookie as well.
      this.cleanupPending = false
      this.update({ phase: 'ready', unavailableMessage: '' })
    }
    return 'conflict'
  }

  // POST /api/auth/logout. The user is logged out here only after the server confirmed it (204, or a later /me 401).
  // true: logged out. false: still logged in (confirmed by /me), or the safe unavailable state.
  logout(): Promise<boolean> {
    if (this.cleanupPending || this.snapshot.phase !== 'ready') return Promise.resolve(false)
    this.logoutRunning ??= this.runLogout().finally(() => {
      this.logoutRunning = null
    })
    return this.logoutRunning
  }

  // A request that needs a login got 401. Before logging out, ask the server once more: the 401 may belong to an
  // older request of a previous session while a newer login is valid. Requests that fail together share one check,
  // so the expiry message appears only once. If the check cannot reach the server, the 401 counts.
  confirmExpired(): Promise<CheckOutcome> {
    if (this.snapshot.phase !== 'ready' || this.cleanupPending) return Promise.resolve('ignored')
    this.expiryCheck ??= this.checkCurrentSession(true).finally(() => {
      this.expiryCheck = null
    })
    return this.expiryCheck
  }

  // When the page becomes visible again: the session may have expired, or another tab logged in or out.
  // Public pages (gallery, search) work without a login, so without this check they could keep showing
  // "Logged in as" after the session ended. A server that cannot be reached changes nothing.
  recheck(): Promise<CheckOutcome> {
    if (this.snapshot.phase !== 'ready' || this.snapshot.loggingOut || this.cleanupPending) return Promise.resolve('ignored')
    return this.checkCurrentSession(false)
  }

  private async checkAtStartup() {
    const generation = ++this.generation
    this.update({ phase: 'checking', unavailableMessage: '' })
    const result = await fetchSession()

    if (generation !== this.generation) return

    if (result.kind === 'failed') {
      // Not the same as "not logged in": the server did not answer, so nothing is shown until Retry works.
      this.update({ phase: 'unavailable', unavailableMessage: result.message })
      return
    }

    this.setUser(result.kind === 'user' ? result.user : null)
    this.update({ phase: 'ready' })
  }

  private async checkCurrentSession(endWhenUnreachable: boolean): Promise<CheckOutcome> {
    const generation = this.generation
    const result = await fetchSession()

    if (generation !== this.generation || this.cleanupPending) return 'ignored'
    if (result.kind === 'user') return this.setUser(result.user) ? 'changed' : 'unchanged'
    if (result.kind === 'failed' && !endWhenUnreachable) return 'ignored'

    const hadUser = this.snapshot.user !== null
    this.setUser(null)
    return hadUser ? 'ended' : 'unchanged'
  }

  private async runLogout() {
    const before = this.snapshot.user
    // Any check still on its way must not bring the user back after this.
    const generation = ++this.generation
    this.update({ loggingOut: true, logoutError: '' })

    if (await logoutRequest()) {
      this.setUser(null)
      this.update({ loggingOut: false })
      return true
    }

    // No confirmation. The server may still have ended the session (for example the answer was lost), so ask it.
    const result = await fetchSession()
    if (generation !== this.generation) {
      this.update({ loggingOut: false })
      return false
    }

    if (result.kind === 'anonymous') {
      // The server has no session for this browser: the logout did happen.
      this.setUser(null)
      this.update({ loggingOut: false })
      return true
    }

    if (result.kind === 'user' && sameUser(before, result.user)) {
      this.update({ loggingOut: false, logoutError: logoutFailedMessage })
      return false
    }

    // Another account (never adopted here), or no answer: nothing can be confirmed.
    this.update({ loggingOut: false })
    this.enterCleanup(result.kind === 'user' ? logoutOtherAccountMessage : logoutUnconfirmedMessage)
    return false
  }

  // The safe unavailable state (see the top of this file).
  private enterCleanup(message: string) {
    this.cleanupPending = true
    this.setUser(null)
    this.update({ phase: 'unavailable', unavailableMessage: message, logoutError: '' })
  }

  // Retry with a pending cleanup: the logout again; only after the server confirmed it, the normal startup check.
  private async retryCleanup() {
    const generation = ++this.generation
    this.update({ phase: 'checking', unavailableMessage: '' })
    const ended = await logoutRequest()

    if (generation !== this.generation) return

    if (!ended) {
      this.update({ phase: 'unavailable', unavailableMessage: cleanupStillFailingMessage })
      return
    }

    this.cleanupPending = false
    this.startup = this.checkAtStartup()
    await this.startup
  }

  // Returns true when the identity changed.
  private setUser(user: SessionUser | null) {
    if (sameUser(this.snapshot.user, user)) return false

    this.generation++
    this.update({ user, identity: this.snapshot.identity + 1 })
    return true
  }

  private update(changes: Partial<SessionSnapshot>) {
    this.snapshot = { ...this.snapshot, ...changes }
    for (const listener of this.listeners) listener()
  }
}
