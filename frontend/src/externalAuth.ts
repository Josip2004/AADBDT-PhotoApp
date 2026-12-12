import { API_BASE_URL, apiFetch } from './api.ts'
import { parseExternalAnswer, parseProviders, type ExternalResult, type Provider } from './externalAuthStatus.ts'

export async function fetchProviders(): Promise<Provider[]> {
  try {
    const response = await apiFetch('/api/auth/external/providers')
    return response.ok ? parseProviders(await response.json()) : []
  } catch {
    return []
  }
}

export function startAddress(provider: Provider) {
  return `${API_BASE_URL}/api/auth/external/${provider.toLowerCase()}/start`
}

export async function postExternal(endpoint: 'complete' | 'register' | 'link', body: object): Promise<ExternalResult> {
  try {
    const response = await apiFetch(`/api/auth/external/${endpoint}?useCookies=true`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body),
    })
    const data = response.status === 204 ? null : await response.json().catch(() => null)
    return parseExternalAnswer(response.status, data)
  } catch {
    return { kind: 'network' }
  }
}
