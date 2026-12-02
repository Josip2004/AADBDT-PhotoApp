import { API_BASE_URL } from '../api.ts'

// These interfaces match the admin DTOs in the backend (PhotoApp.Api/DTOs/Admin*.cs).

export interface AdminPagedResult<T> {
  items: T[]
  page: number
  pageSize: number
  totalCount: number
  totalPages: number
}

export interface AdminUser {
  id: string
  userName: string
  email: string
  // The package the user has right now. A pending package whose date has passed is already shown here.
  currentPackage: string
  pendingPackage: string | null
  pendingPackageEffectiveAtUtc: string | null
  roles: string[]
}

export interface AdminPhoto {
  id: number
  description: string
  author: string
  // Null for old text-only photos, which have no owner.
  ownerId: string | null
  ownerEmail: string | null
  uploadedAtUtc: string | null
  hashtags: string[]
  storedFileSizeBytes: number | null
  imageUrl: string | null
  thumbnailUrl: string | null
}

export interface AdminActivity {
  id: number
  timestampUtc: string
  // The actor: who did the action. Null for anonymous visitors and for the application itself.
  userId: string | null
  actorEmail: string | null
  actorRole: string
  action: string
  isSuccessful: boolean
  statusCode: number
  // The target: what the action was done to.
  targetType: string | null
  targetId: string | null
  details: string | null
}

export interface AdminUserStatistics {
  userId: string
  email: string
  roles: string[]
  effectivePackage: string
  pendingPackage: string | null
  pendingPackageEffectiveAtUtc: string | null
  photos: {
    ownedPhotos: number
    ownedPhotosWithImageFiles: number
    recordedUploadsTotal: number
    recordedUploadsToday: number
  }
  subscription: {
    maxPhotoSizeBytes: number
    maxUploadsPerDay: number
    maxTotalPhotos: number
    remainingUploadsToday: number
    remainingTotalPhotos: number
  }
  activity: {
    recordedActivities: number
    successfulActivities: number
    failedActivities: number
    successfulOriginalDownloads: number
    successfulProcessedDownloads: number
    successfulSearches: number
    successfulPhotoEdits: number
    lastActivityAtUtc: string | null
  }
}

// Admin lists show 10 rows per page (the backend allows up to 50).
export const adminPageSize = 10

// An error from an admin request. The status lets the admin page react to an expired login (401).
export class AdminRequestError extends Error {
  status: number

  constructor(status: number, message: string) {
    super(message)
    this.status = status
  }
}

// The admin endpoints answer business rule errors (400, 404, 409) with short plain text.
// Anything else, such as a server error, gets a general message.
async function getErrorMessage(response: Response) {
  if (response.status === 401) {
    return 'Your session has expired. Please log in again.'
  }

  if (response.status === 403) {
    return 'This page needs an administrator account. Please log in again as an administrator.'
  }

  const isPlainText = response.headers.get('content-type')?.includes('text/plain')

  if (isPlainText && [400, 404, 409].includes(response.status)) {
    return await response.text()
  }

  return 'The request failed. Please try again.'
}

// Sends one request to an admin endpoint with the user's token.
// Returns the JSON answer, or null for answers without a body (204 No Content).
// Throws AdminRequestError for every failure, so each screen shows the error the same way.
export async function adminRequest<T>(token: string, path: string, init: RequestInit = {}): Promise<T> {
  let response: Response

  try {
    response = await fetch(`${API_BASE_URL}${path}`, {
      ...init,
      headers: { ...init.headers, Authorization: `Bearer ${token}` },
    })
  } catch {
    throw new AdminRequestError(0, 'Could not reach the server. Is the backend running?')
  }

  if (!response.ok) {
    throw new AdminRequestError(response.status, await getErrorMessage(response))
  }

  return response.status === 204 ? (null as T) : await response.json()
}

// The function every admin screen uses to call the backend. AdminPage creates it,
// so the token and the handling of an expired login are in one place.
export type AdminRequest = <T>(path: string, init?: RequestInit) => Promise<T>

export function jsonBody(value: unknown): RequestInit {
  return { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(value) }
}

export function errorText(error: unknown) {
  return error instanceof Error ? error.message : 'Something went wrong. Please try again.'
}

// The admin area shows every time in UTC, the time zone the backend stores and uses for daily limits.
export function formatUtc(date: string) {
  const formatted = new Date(date).toLocaleString(undefined, {
    dateStyle: 'medium',
    timeStyle: 'medium',
    timeZone: 'UTC',
  })

  return `${formatted} UTC`
}
