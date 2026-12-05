import { API_BASE_URL, apiFetch } from './api.ts'
import { parseExternalAnswer, parseProviders, type ExternalResult, type Provider } from './externalAuthStatus.ts'

// The enabled providers, for example ["Google", "GitHub"]. A failed request means none: the normal
// password login and registration keep working.
export async function fetchProviders(): Promise<Provider[]> {
  try {
    const response = await apiFetch('/api/auth/external/providers')
    return response.ok ? parseProviders(await response.json()) : []
  } catch {
    return []
  }
}

// The browser goes to this backend address, which redirects to Google or GitHub. The provider's address,
// client ID and everything else of OAuth stay on the server.
export function startAddress(provider: Provider) {
  return `${API_BASE_URL}/api/auth/external/${provider.toLowerCase()}/start`
}

// POST complete, register or link. apiFetch sends the temporary external sign-in cookie; ?useCookies=true asks
// for the browser session cookie on success (204, empty body) instead of a bearer token. Otherwise: a status.
export async function postExternal(endpoint: 'complete' | 'register' | 'link', body: object): Promise<ExternalResult> {
  try {
    const response = await apiFetch(`/api/auth/external/${endpoint}?useCookies=true`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body),
    })
    // 204 has no body to read.
    const data = response.status === 204 ? null : await response.json().catch(() => null)
    return parseExternalAnswer(response.status, data)
  } catch {
    return { kind: 'network' }
  }
}
