// Matches PhotoResponse in the backend. The nullable fields are null on old text-only photos.
export interface Photo {
  id: number
  description: string
  author: string
  uploadedAtUtc: string | null
  hashtags: string[]
  originalFileSizeBytes: number | null
  imageUrl: string | null
  thumbnailUrl: string | null
  isOwner: boolean
}

// Matches PhotoSearchResponse in the backend.
export interface PhotoSearchResult {
  items: Photo[]
  page: number
  pageSize: number
  totalCount: number
  totalPages: number
}

// Turns "sunset, #beach" into one value for each hashtag. The backend cleans them up further.
export function parseHashtags(text: string) {
  return text
    .split(',')
    .map((hashtag) => hashtag.trim())
    .filter((hashtag) => hashtag !== '')
}

// Decimal units, the same as the package limits: 1 MB = 1,000,000 bytes.
export function formatFileSize(bytes: number) {
  if (bytes < 1_000_000) {
    return `${(bytes / 1000).toFixed(1)} KB`
  }

  return `${(bytes / 1_000_000).toFixed(2)} MB`
}

// The backend sends UTC. The user sees their own local date and time.
export function formatDateTime(date: string) {
  return new Date(date).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' })
}
