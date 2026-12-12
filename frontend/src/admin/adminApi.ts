import { apiFetch } from '../api.ts'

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
  currentPackage: string
  pendingPackage: string | null
  pendingPackageEffectiveAtUtc: string | null
  roles: string[]
}

export interface AdminPhoto {
  id: number
  description: string
  author: string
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
  userId: string | null
  actorEmail: string | null
  actorRole: string
  action: string
  isSuccessful: boolean
  statusCode: number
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

export const adminPageSize = 10

export class AdminRequestError extends Error {
  status: number

  constructor(status: number, message: string) {
    super(message)
    this.status = status
  }
}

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

export async function adminRequest<T>(path: string, init: RequestInit = {}): Promise<T> {
  let response: Response

  try {
    response = await apiFetch(path, init)
  } catch {
    throw new AdminRequestError(0, 'Could not reach the server. Is the backend running?')
  }

  if (!response.ok) {
    throw new AdminRequestError(response.status, await getErrorMessage(response))
  }

  return response.status === 204 ? (null as T) : await response.json()
}

export type AdminRequest = <T>(path: string, init?: RequestInit) => Promise<T>

export function jsonBody(value: unknown): RequestInit {
  return { headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(value) }
}

export function errorText(error: unknown) {
  return error instanceof Error ? error.message : 'Something went wrong. Please try again.'
}

export function formatUtc(date: string) {
  const formatted = new Date(date).toLocaleString(undefined, {
    dateStyle: 'medium',
    timeStyle: 'medium',
    timeZone: 'UTC',
  })

  return `${formatted} UTC`
}
