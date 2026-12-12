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

export interface PhotoSearchResult {
  items: Photo[]
  page: number
  pageSize: number
  totalCount: number
  totalPages: number
}

export function parseHashtags(text: string) {
  return text
    .split(',')
    .map((hashtag) => hashtag.trim())
    .filter((hashtag) => hashtag !== '')
}

export function formatFileSize(bytes: number) {
  if (bytes < 1_000_000) {
    return `${(bytes / 1000).toFixed(1)} KB`
  }

  return `${(bytes / 1_000_000).toFixed(2)} MB`
}

export function formatDateTime(date: string) {
  return new Date(date).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' })
}
