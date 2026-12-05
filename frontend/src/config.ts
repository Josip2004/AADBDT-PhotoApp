// The backend address used by every API request and image URL.
// It can be changed with VITE_API_BASE_URL (for example in frontend/.env.local).
// Without it, the local development API is used.
// (import.meta.env exists only in Vite; the ?. lets the offline Node tests import this file.)
const DEFAULT_API_BASE_URL = 'http://localhost:5021'

export const API_BASE_URL = (import.meta.env?.VITE_API_BASE_URL || DEFAULT_API_BASE_URL).replace(/\/+$/, '')
