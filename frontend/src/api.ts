export const API_BASE_URL = 'http://localhost:5021'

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
