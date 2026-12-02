import { useState } from 'react'
import { API_BASE_URL } from '../api.ts'
import PhotoEditForm, { type PhotoChanges } from '../PhotoEditForm.tsx'
import { formatFileSize } from '../photos.ts'
import { errorText, formatUtc, jsonBody, type AdminPhoto, type AdminRequest } from './adminApi.ts'

interface AdminPhotoCardProps {
  photo: AdminPhoto
  request: AdminRequest
  onOpen: (photo: AdminPhoto) => void
  onFilterByOwner: (ownerId: string) => void
  // The error of the last failed delete of this photo, or ''.
  error: string
  // Edit or Delete was clicked: the list clears its old messages.
  onActionStart: () => void
  onFailed: (error: string) => void
  onChanged: (deleted: boolean) => void
}

// One photo in the admin list, with Edit and Delete.
// Editing reuses the normal PhotoEditForm, but saves through the admin endpoint.
function AdminPhotoCard({ photo, request, onOpen, onFilterByOwner, error, onActionStart, onFailed, onChanged }: AdminPhotoCardProps) {
  const [imageFailed, setImageFailed] = useState(false)
  const [editing, setEditing] = useState(false)
  const [confirmingDelete, setConfirmingDelete] = useState(false)
  const [deleting, setDeleting] = useState(false)

  async function saveAsAdmin(changes: PhotoChanges) {
    await request(`/api/admin/photos/${photo.id}`, { method: 'PUT', ...jsonBody(changes) })
  }

  async function handleDelete() {
    setDeleting(true)
    onActionStart()

    try {
      await request(`/api/admin/photos/${photo.id}`, { method: 'DELETE' })
      onChanged(true)
    } catch (deleteError) {
      onFailed(errorText(deleteError))
      setDeleting(false)
      setConfirmingDelete(false)
    }
  }

  return (
    <article className="photo-card">
      {photo.thumbnailUrl && !imageFailed ? (
        <button type="button" className="photo-thumbnail" aria-label={`Preview photo: ${photo.description}`} onClick={() => onOpen(photo)}>
          <img src={`${API_BASE_URL}${photo.thumbnailUrl}`} alt={photo.description} loading="lazy" onError={() => setImageFailed(true)} />
        </button>
      ) : (
        <div className="photo-placeholder">{imageFailed ? 'Image unavailable' : 'Text-only photo (no image)'}</div>
      )}

      <div className="photo-details">
        {editing ? (
          <PhotoEditForm
            photo={photo}
            save={saveAsAdmin}
            onSaved={() => {
              setEditing(false)
              onChanged(false)
            }}
            onCancel={() => setEditing(false)}
          />
        ) : (
          <>
            <p className="description">{photo.description}</p>
            <p className="author">by {photo.author}</p>
            <p className="photo-info admin-break">
              Owner:{' '}
              {photo.ownerId ? (
                <button type="button" className="admin-link-button" onClick={() => photo.ownerId && onFilterByOwner(photo.ownerId)}>
                  {photo.ownerEmail ?? photo.ownerId}
                </button>
              ) : (
                'none (old text-only photo)'
              )}
            </p>
            <p className="photo-info">Uploaded: {photo.uploadedAtUtc ? formatUtc(photo.uploadedAtUtc) : 'unknown'}</p>
            {photo.storedFileSizeBytes !== null && <p className="photo-info">Stored size: {formatFileSize(photo.storedFileSizeBytes)}</p>}

            {photo.hashtags.length > 0 && (
              <ul className="hashtags">
                {photo.hashtags.map((hashtag) => (
                  <li key={hashtag}>#{hashtag}</li>
                ))}
              </ul>
            )}

            {error && <p className="error">{error}</p>}

            {confirmingDelete ? (
              <div className="admin-confirm" role="alert">
                <p>Delete this photo permanently? Its image file is removed too. This cannot be undone.</p>
                <div className="admin-actions">
                  <button type="button" className="danger-button" disabled={deleting} onClick={handleDelete}>
                    {deleting ? 'Deleting...' : 'Yes, delete'}
                  </button>
                  <button type="button" className="secondary-button" disabled={deleting} onClick={() => setConfirmingDelete(false)}>
                    Cancel
                  </button>
                </div>
              </div>
            ) : (
              <div className="admin-actions">
                <button
                  type="button"
                  className="admin-small-button"
                  onClick={() => {
                    onActionStart()
                    setEditing(true)
                  }}
                >
                  Edit
                </button>
                <button
                  type="button"
                  className="admin-small-button danger-outline"
                  onClick={() => {
                    onActionStart()
                    setConfirmingDelete(true)
                  }}
                >
                  Delete
                </button>
              </div>
            )}
          </>
        )}
      </div>
    </article>
  )
}

export default AdminPhotoCard
