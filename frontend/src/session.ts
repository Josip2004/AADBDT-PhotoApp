import { fetchSession, logoutRequest, type SessionUser } from './api.ts'

export type SessionPhase = 'checking' | 'unavailable' | 'ready'

export interface SessionSnapshot {
  readonly phase: SessionPhase
  readonly user: SessionUser | null
  readonly identity: number
  readonly unavailableMessage: string
  readonly loggingOut: boolean
  readonly logoutError: string
}

export type CheckOutcome = 'ended' | 'changed' | 'unchanged' | 'ignored'

export type LoadOutcome = 'loaded' | 'failed' | 'superseded'

export type ExternalOutcome = 'signedIn' | 'failed' | 'superseded' | 'conflict' | 'conflictUnresolved'

export const logoutFailedMessage = 'Logout failed: the server did not end your session, and it still reports you as logged in. Please try again.'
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
  private startup: Promise<void> | null = null
  private retryRunning: Promise<void> | null = null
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

  currentGeneration() {
    return this.generation
  }

  start() {
    this.startup ??= this.checkAtStartup()
    return this.startup
  }

  retry() {
    this.retryRunning ??= (this.cleanupPending ? this.retryCleanup() : (this.startup = this.checkAtStartup())).finally(() => {
      this.retryRunning = null
    })
    return this.retryRunning
  }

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

  async finishExternalSignIn(startedIn: number): Promise<ExternalOutcome> {
    if (startedIn === this.generation && !this.cleanupPending) {
      const loaded = await this.loadSignedInUser()
      return loaded === 'loaded' ? 'signedIn' : loaded
    }

    this.setUser(null)
    const generation = ++this.generation
    const ended = await logoutRequest()

    if (generation !== this.generation) return 'superseded'

    if (!ended) {
      this.enterCleanup(lateSignInCleanupMessage)
      return 'conflictUnresolved'
    }

    if (this.cleanupPending) {
      this.cleanupPending = false
      this.update({ phase: 'ready', unavailableMessage: '' })
    }
    return 'conflict'
  }

  logout(): Promise<boolean> {
    if (this.cleanupPending || this.snapshot.phase !== 'ready') return Promise.resolve(false)
    this.logoutRunning ??= this.runLogout().finally(() => {
      this.logoutRunning = null
    })
    return this.logoutRunning
  }

  confirmExpired(): Promise<CheckOutcome> {
    if (this.snapshot.phase !== 'ready' || this.cleanupPending) return Promise.resolve('ignored')
    this.expiryCheck ??= this.checkCurrentSession(true).finally(() => {
      this.expiryCheck = null
    })
    return this.expiryCheck
  }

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
    const generation = ++this.generation
    this.update({ loggingOut: true, logoutError: '' })

    if (await logoutRequest()) {
      this.setUser(null)
      this.update({ loggingOut: false })
      return true
    }

    const result = await fetchSession()
    if (generation !== this.generation) {
      this.update({ loggingOut: false })
      return false
    }

    if (result.kind === 'anonymous') {
      this.setUser(null)
      this.update({ loggingOut: false })
      return true
    }

    if (result.kind === 'user' && sameUser(before, result.user)) {
      this.update({ loggingOut: false, logoutError: logoutFailedMessage })
      return false
    }

    this.update({ loggingOut: false })
    this.enterCleanup(result.kind === 'user' ? logoutOtherAccountMessage : logoutUnconfirmedMessage)
    return false
  }

  private enterCleanup(message: string) {
    this.cleanupPending = true
    this.setUser(null)
    this.update({ phase: 'unavailable', unavailableMessage: message, logoutError: '' })
  }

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
