// Pure helpers for Google and GitHub sign-in: no React, no fetch and no Vite settings, so they can be
// tested with plain Node (tests/frontend/external-auth.test.mjs).

// Every "status" value the backend's external sign-in endpoints can answer (ExternalAuthController.cs).
export const externalStatuses = [
  'registrationRequired',
  'linkRequired',
  'invalidPackage',
  'wrongPassword',
  'invalidRequest',
  'signInExpired',
  'emailNotVerified',
  'emailNotAllowed',
  'emailUnavailable',
  'lockedOut',
  'notAllowed',
  'inProgress',
  'alreadyLinked',
  'providerAlreadyLinked',
  'accountChanged',
  'useOtherProvider',
  'conflict',
  'error',
] as const

export type ExternalStatus = (typeof externalStatuses)[number]

// The answer of POST complete, register or link (sent with ?useCookies=true), as the React app needs it.
export type ExternalResult =
  // 204: the backend set the browser session cookie. No token is part of the answer.
  | { kind: 'signedIn' }
  | { kind: 'status'; status: ExternalStatus }
  // The request did not reach the server or no answer came back. The server may have finished it anyway.
  | { kind: 'network' }

// Turns an answer into an ExternalResult. Anything unexpected becomes "error"; no raw server text is ever shown.
export function parseExternalAnswer(httpStatus: number, body: unknown): ExternalResult {
  const data = typeof body === 'object' && body !== null ? (body as Record<string, unknown>) : {}

  // Only 204 means success in session cookie mode. A token answer (200 with accessToken) would mean the browser has
  // no session cookie; it is treated as an error and the token is never used or kept.
  if (httpStatus === 204) {
    return { kind: 'signedIn' }
  }

  const status = externalStatuses.find((value) => value === data.status)
  return { kind: 'status', status: status ?? 'error' }
}

// Short messages for the user. Never the server's own text.
export const externalMessages: Record<ExternalStatus | 'network', string> = {
  registrationRequired: 'Choose a package to finish creating your PhotoApp account.',
  linkRequired: 'Enter the password of your existing PhotoApp account to connect it.',
  invalidPackage: 'Please choose FREE, PRO or GOLD.',
  wrongPassword: 'The password is not correct. Please try again.',
  invalidRequest: 'The request could not be processed. Please start the sign-in again.',
  signInExpired: 'Your sign-in has expired or was already used. Please sign in again.',
  emailNotVerified: 'Your email address is not verified with the provider. Verify it there, or use another way to sign in.',
  emailNotAllowed: 'This email address cannot be used for PhotoApp (for example a GitHub "noreply" address). Please use another way to sign in.',
  emailUnavailable: 'The provider did not share an email address, so no PhotoApp account can be created or connected.',
  lockedOut: 'This account is temporarily locked after too many failed attempts. Please try again later.',
  notAllowed: 'This account is not allowed to sign in.',
  inProgress: 'This sign-in is already being processed. Please wait a moment before trying again.',
  alreadyLinked: 'This Google or GitHub account is already connected to a PhotoApp account. Please sign in with it again.',
  providerAlreadyLinked: 'Your PhotoApp account is already connected to a different account from this provider.',
  accountChanged: 'Your PhotoApp account changed while connecting, so nothing was connected. Please sign in again.',
  useOtherProvider: 'A PhotoApp account with this email already exists without a password. Please sign in the way you did before.',
  conflict: 'The sign-in could not be completed. Please sign in again.',
  error: 'Something went wrong. Please try again later.',
  network:
    'Could not reach the server. Your sign-in may already have been completed, including any account creation or connection you asked for. Please sign in again to check.',
}

// Wrong input on the registration or linking form: the same sign-in can be used again with corrected input.
// inProgress means another request is running right now; the form stays, but nothing is repeated automatically.
export function isRetryableOnForm(status: ExternalStatus) {
  return status === 'invalidPackage' || status === 'wrongPassword' || status === 'inProgress'
}

// The fixed values the backend adds to the frontend address after Google or GitHub (?externalLogin=...).
export type ExternalCallback = 'done' | 'failed' | 'cancelled'

export function readExternalCallback(search: string): ExternalCallback | null {
  const value = new URLSearchParams(search).get('externalLogin')
  return value === 'done' || value === 'failed' || value === 'cancelled' ? value : null
}

// The same address without the externalLogin parameter; every other parameter and the #hash are kept.
export function addressWithoutExternalCallback(href: string) {
  const url = new URL(href)
  url.searchParams.delete('externalLogin')
  return url.pathname + url.search + url.hash
}

// Only the two known providers, in a fixed order, whatever else the answer contains.
export const knownProviders = ['Google', 'GitHub'] as const
export type Provider = (typeof knownProviders)[number]

export function parseProviders(body: unknown): Provider[] {
  return Array.isArray(body) ? knownProviders.filter((provider) => body.includes(provider)) : []
}
