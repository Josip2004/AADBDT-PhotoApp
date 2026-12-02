import { useCallback, useEffect, useState, type SubmitEvent } from 'react'
import PhotoModal from '../PhotoModal.tsx'
import type { Photo } from '../photos.ts'
import AdminPagination from './AdminPagination.tsx'
import AdminPhotoCard from './AdminPhotoCard.tsx'
import { adminPageSize, errorText, type AdminPagedResult, type AdminPhoto, type AdminRequest } from './adminApi.ts'

// The full-size view of the gallery is reused for the preview. It expects the gallery's photo format.
function toGalleryPhoto(photo: AdminPhoto): Photo {
  return {
    id: photo.id,
    description: photo.description,
    author: photo.author,
    uploadedAtUtc: photo.uploadedAtUtc,
    hashtags: photo.hashtags,
    originalFileSizeBytes: null,
    imageUrl: photo.imageUrl,
    thumbnailUrl: photo.thumbnailUrl,
    isOwner: false,
  }
}

// The result of the last edit or delete. Only one is shown at a time, and it is cleared when the next
// operation starts, so an old message never appears next to a new action.
// A failed delete is shown on the card it belongs to (photoId); a success is shown above the list.
interface Feedback {
  type: 'success' | 'error'
  text: string
  photoId: number | null
}

interface AdminPhotosProps {
  request: AdminRequest
  initialOwnerId: string
}

// All photos, newest first, with an optional owner filter.
function AdminPhotos({ request, initialOwnerId }: AdminPhotosProps) {
  const [ownerText, setOwnerText] = useState(initialOwnerId)
  const [ownerId, setOwnerId] = useState(initialOwnerId)
  const [page, setPage] = useState(1)
  // Goes up after an edit or delete, so the list is loaded again.
  const [reloadVersion, setReloadVersion] = useState(0)
  const [result, setResult] = useState<AdminPagedResult<AdminPhoto> | null>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const [feedback, setFeedback] = useState<Feedback | null>(null)
  const [preview, setPreview] = useState<Photo | null>(null)
  const closePreview = useCallback(() => setPreview(null), [])

  useEffect(() => {
    let isCurrent = true
    const params = new URLSearchParams({ page: String(page), pageSize: String(adminPageSize) })

    if (ownerId) {
      params.set('ownerId', ownerId)
    }

    async function loadPhotos() {
      setLoading(true)
      setError('')

      try {
        const data = await request<AdminPagedResult<AdminPhoto>>(`/api/admin/photos?${params}`)

        if (!isCurrent) {
          return
        }

        // Deleting the only photo on the last page: show the page that is now the last.
        if (data.items.length === 0 && page > 1 && data.totalPages > 0) {
          setPage(data.totalPages)
          return
        }

        setResult(data)
      } catch (requestError) {
        if (isCurrent) {
          setResult(null)
          setError(errorText(requestError))
        }
      } finally {
        if (isCurrent) {
          setLoading(false)
        }
      }
    }

    loadPhotos()

    return () => {
      isCurrent = false
    }
  }, [request, ownerId, page, reloadVersion])

  function applyOwnerFilter(value: string) {
    setOwnerText(value)
    setOwnerId(value.trim())
    setPage(1)
    setFeedback(null)
  }

  function changePage(next: number) {
    setPage(next)
    setFeedback(null)
  }

  function handleSubmit(event: SubmitEvent<HTMLFormElement>) {
    event.preventDefault()
    applyOwnerFilter(ownerText)
  }

  function handleChanged(deleted: boolean) {
    setFeedback({ type: 'success', text: deleted ? 'The photo was deleted.' : 'The photo was saved.', photoId: null })
    setReloadVersion((version) => version + 1)
  }

  return (
    <div>
      <form className="admin-filter-form" onSubmit={handleSubmit}>
        <label>
          Owner ID
          <input
            type="text"
            placeholder="All owners"
            value={ownerText}
            onChange={(event) => setOwnerText(event.target.value)}
          />
        </label>
        <div className="search-actions">
          <button type="submit" disabled={loading}>
            Filter
          </button>
          <button type="button" className="secondary-button" disabled={loading} onClick={() => applyOwnerFilter('')}>
            Show all
          </button>
        </div>
        <p className="hint admin-form-hint">Tip: click an owner's email on a photo, or use "Show photos" on a user, to fill this in.</p>
      </form>

      {feedback?.type === 'success' && <p className="success">{feedback.text}</p>}
      {error && <p className="error">{error}</p>}
      {loading && !result && <p>Loading photos...</p>}
      {result && result.items.length === 0 && (
        <p className="search-message">{ownerId ? 'This owner has no photos.' : 'There are no photos yet.'}</p>
      )}

      {result && result.items.length > 0 && (
        <>
          <p className="search-message">
            {result.totalCount} {result.totalCount === 1 ? 'photo' : 'photos'}
            {ownerId && ' for this owner'}
            {loading && ' (updating...)'}
          </p>
          <div className="photo-list">
            {result.items.map((photo) => (
              <AdminPhotoCard
                key={photo.id}
                photo={photo}
                request={request}
                onOpen={(item) => setPreview(toGalleryPhoto(item))}
                onFilterByOwner={applyOwnerFilter}
                error={feedback?.type === 'error' && feedback.photoId === photo.id ? feedback.text : ''}
                onActionStart={() => setFeedback(null)}
                onFailed={(text) => setFeedback({ type: 'error', text, photoId: photo.id })}
                onChanged={handleChanged}
              />
            ))}
          </div>
          <AdminPagination page={result.page} totalPages={result.totalPages} disabled={loading} label="Photo list pages" onPageChange={changePage} />
        </>
      )}

      {preview && <PhotoModal photo={preview} onClose={closePreview} />}
    </div>
  )
}

export default AdminPhotos
