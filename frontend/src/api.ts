import { API_BASE_URL } from './config.ts'

export { API_BASE_URL }

export function apiFetch(path: string, init: RequestInit = {}): Promise<Response> {
  if (!path.startsWith('/api/')) {
    return Promise.reject(new TypeError('Only PhotoApp API paths can be requested.'))
  }

  return fetch(`${API_BASE_URL}${path}`, { ...init, credentials: 'include', redirect: 'error' })
}

export type SessionUser = { email: string; roles: string[] }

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

export async function logoutRequest(): Promise<boolean> {
  try {
    const response = await apiFetch('/api/auth/logout', { method: 'POST' })
    return response.status === 204
  } catch {
    return false
  }
}

export async function readErrorMessage(response: Response, fallback: string) {
  const isReadable =
    (response.status === 400 || response.status === 403) &&
    response.headers.get('content-type')?.includes('text/plain')

  return isReadable ? await response.text() : fallback
}

export class SessionExpiredError extends Error {
  constructor() {
    super('Your session has expired. Please log in again.')
  }
}
