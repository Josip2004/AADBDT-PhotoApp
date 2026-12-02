export { API_BASE_URL } from './config.ts'

// Public requests send the token only when the user is logged in.
export function authHeaders(token: string): Record<string, string> {
  return token ? { Authorization: `Bearer ${token}` } : {}
}

// Validation and business rule errors from the backend are short plain text.
// Anything else, such as a server error with a Development stack trace, is replaced by the fallback.
export async function readErrorMessage(response: Response, fallback: string) {
  const isReadable =
    (response.status === 400 || response.status === 403) &&
    response.headers.get('content-type')?.includes('text/plain')

  return isReadable ? await response.text() : fallback
}

// Thrown when the backend answers 401 to a request that sent the token: the login expired or is no longer valid.
// The page that catches it calls onSessionExpired, which logs the user out and opens the login page with a message.
// A wrong password on the login page is a normal 401 too, but it is handled there and never uses this.
export class SessionExpiredError extends Error {
  constructor() {
    super('Your session has expired. Please log in again.')
  }
}
