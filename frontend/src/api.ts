import { API_BASE_URL } from './config.ts'

export { API_BASE_URL }

// Every request to the PhotoApp API goes through here.
// The login is an HttpOnly session cookie (PhotoApp.Session) that JavaScript can never read. credentials: 'include'
// tells the browser to send it to the API, which runs on another port. Only paths of the PhotoApp API are accepted,
// so the cookie can never be sent to another address.
// redirect: 'error': the PhotoApp API never redirects these requests, so a redirect is refused (the request fails like
// a network error) instead of being followed. Browsers send localhost cookies to every localhost port, so following a
// redirect could carry the session cookie to another program. Both settings are applied AFTER the caller's options, so
// no caller can change them. This covers requests made with apiFetch only, not browser navigation (the Google/GitHub
// start address is opened as a normal page) or <img> requests.
// Nothing else is changed: the caller sets the method, the headers (never a multipart Content-Type: the browser sets
// it with the boundary) and the body.
export function apiFetch(path: string, init: RequestInit = {}): Promise<Response> {
  if (!path.startsWith('/api/')) {
    return Promise.reject(new TypeError('Only PhotoApp API paths can be requested.'))
  }

  return fetch(`${API_BASE_URL}${path}`, { ...init, credentials: 'include', redirect: 'error' })
}

// The signed-in user, from GET /api/auth/me.
export type SessionUser = { email: string; roles: string[] }

// The answer of GET /api/auth/me:
//   user       the session cookie is valid
//   anonymous  401: no session, or it expired or was ended
//   failed     the server could not be reached or answered with an error: we do not know whether a session exists
export type SessionCheck = { kind: 'user'; user: SessionUser } | { kind: 'anonymous' } | { kind: 'failed'; message: string }

export const networkErrorMessage = 'Could not reach the server. Is the backend running?'
export const sessionCheckFailedMessage = 'The server could not check your login. Please try again.'

export async function fetchSession(): Promise<SessionCheck> {
  let response: Response

  try {
    response = await apiFetch('/api/auth/me', { cache: 'no-store' })
  } catch {
    return { kind: 'failed', message: networkErrorMessage }
  }

  if (response.status === 401) {
    return { kind: 'anonymous' }
  }

  const data = response.ok ? await response.json().catch(() => null) : null

  if (typeof data?.email !== 'string' || !Array.isArray(data.roles)) {
    return { kind: 'failed', message: sessionCheckFailedMessage }
  }

  return { kind: 'user', user: { email: data.email, roles: data.roles.filter((role: unknown) => typeof role === 'string') } }
}

// POST /api/auth/login?useCookies=true. On success the backend answers 204 with an empty body and sets the session
// cookie; no token is ever sent to JavaScript. 401: wrong email or password (or a locked account).
export type LoginResult = 'signedIn' | 'invalid' | 'failed' | 'network'

export async function loginWithPassword(email: string, password: string): Promise<LoginResult> {
  try {
    const response = await apiFetch('/api/auth/login?useCookies=true', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ email, password }),
    })

    if (response.status === 204) {
      return 'signedIn'
    }

    return response.status === 401 ? 'invalid' : 'failed'
  } catch {
    return 'network'
  }
}

// POST /api/auth/logout: the backend deletes the session cookie of this browser and answers 204.
// Anything else (no answer, an error) means the logout is not confirmed.
export async function logoutRequest(): Promise<boolean> {
  try {
    const response = await apiFetch('/api/auth/logout', { method: 'POST' })
    return response.status === 204
  } catch {
    return false
  }
}

// Validation and business rule errors from the backend are short plain text.
// Anything else, such as a server error with a Development stack trace, is replaced by the fallback.
export async function readErrorMessage(response: Response, fallback: string) {
  const isReadable =
    (response.status === 400 || response.status === 403) &&
    response.headers.get('content-type')?.includes('text/plain')

  return isReadable ? await response.text() : fallback
}

// Thrown when the backend answers 401 to a request that needs a login: the session expired or is no longer valid.
// The page that catches it calls onSessionExpired, which checks the session once more and then logs the user out
// with a message. A wrong password on the login page is a normal 401 too, but it is handled there and never uses this.
export class SessionExpiredError extends Error {
  constructor() {
    super('Your session has expired. Please log in again.')
  }
}
