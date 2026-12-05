import { useRef, useState } from 'react'
import { API_BASE_URL, apiFetch, readErrorMessage, SessionExpiredError } from './api.ts'
import PhotoEditForm, { type PhotoChanges } from './PhotoEditForm.tsx'
import {
  canDeletePhoto,
  canSendDelete,
  deleteConfirmText,
  deleteFailedText,
  deleteNetworkText,
  deleteOutcome,
  type DeleteStep,
} from './photoDelete.ts'
import { formatDateTime, formatFileSize, type Photo } from './photos.ts'

interface PhotoCardProps {
  photo: Photo
  onOpen: (photo: Photo) => void
  // Called after the owner edited or deleted the photo, so the photo lists load again.
  onChanged: () => void
  onSessionExpired: () => void
}

function PhotoCard({ photo, onOpen, onChanged, onSessionExpired }: PhotoCardProps) {
  const [imageFailed, setImageFailed] = useState(false)
  const [editing, setEditing] = useState(false)
  const [deleteStep, setDeleteStep] = useState<DeleteStep>('idle')
  const [deleteError, setDeleteError] = useState('')
  const [deleted, setDeleted] = useState(false)
  // Blocks a second click before React has shown the disabled button.
  const deleteRunning = useRef(false)

  // The owner saves through the normal photo endpoint. A 401 logs the user out, like on every other page.
  async function saveOwnPhoto(changes: PhotoChanges) {
    let response: Response

    try {
      response = await apiFetch(`/api/photos/${photo.id}`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(changes),
      })
    } catch {
      throw new Error('Could not reach the server. Please try again.')
    }

    if (response.status === 401) {
      onSessionExpired()
      throw new SessionExpiredError()
    }

    if (!response.ok) {
      throw new Error(await readErrorMessage(response, 'The photo could not be saved. Please try again.'))
    }
  }

  function handleSaved() {
    setEditing(false)
    onChanged()
  }

  // Only the photo id is sent. The backend finds the owner in the database and the user from the session cookie.
  async function deleteOwnPhoto() {
    if (!canSendDelete(deleteStep) || deleteRunning.current) {
      return
    }

    deleteRunning.current = true
    setDeleteStep('deleting')
    setDeleteError('')

    let response: Response

    try {
      response = await apiFetch(`/api/photos/${photo.id}`, { method: 'DELETE' })
    } catch {
      deleteRunning.current = false
      setDeleteError(deleteNetworkText)
      setDeleteStep('idle')
      return
    }

    const outcome = deleteOutcome(response.status)

    if (outcome === 'sessionExpired') {
      onSessionExpired()
      return
    }

    if (outcome === 'failed') {
      deleteRunning.current = false
      setDeleteError(await readErrorMessage(response, deleteFailedText))
      setDeleteStep('idle')
      return
    }

    // The card disappears at once; the lists then load again, so page numbers and counts stay correct.
    setDeleted(true)
    onChanged()
  }

  if (deleted) {
    return null
  }

  return (
    <article className="photo-card">
      {photo.thumbnailUrl && !imageFailed ? (
        <button
          type="button"
          className="photo-thumbnail"
          aria-label={`View full-size photo: ${photo.description}`}
          onClick={() => onOpen(photo)}
        >
          <img
            src={`${API_BASE_URL}${photo.thumbnailUrl}`}
            alt={photo.description}
            loading="lazy"
            onError={() => setImageFailed(true)}
          />
        </button>
      ) : (
        <div className="photo-placeholder">{imageFailed ? 'Image unavailable' : 'No image'}</div>
      )}

      {editing ? (
        <div className="photo-details">
          <PhotoEditForm photo={photo} save={saveOwnPhoto} onSaved={handleSaved} onCancel={() => setEditing(false)} />
        </div>
      ) : (
        <div className="photo-details">
          <p className="description">{photo.description}</p>
          <p className="author">by {photo.author}</p>

          {photo.uploadedAtUtc && <p className="photo-info">{formatDateTime(photo.uploadedAtUtc)}</p>}
          {photo.originalFileSizeBytes !== null && (
            <p className="photo-info">Original size: {formatFileSize(photo.originalFileSizeBytes)}</p>
          )}

          {photo.hashtags.length > 0 && (
            <ul className="hashtags">
              {photo.hashtags.map((hashtag) => (
                <li key={hashtag}>#{hashtag}</li>
              ))}
            </ul>
          )}

          {deleteError && <p className="error">{deleteError}</p>}

          {/* Edit and Delete are only for the owner. */}
          {canDeletePhoto(photo) &&
            (deleteStep === 'idle' ? (
              <div className="photo-owner-actions">
                <button
                  type="button"
                  className="secondary-button photo-edit-button"
                  onClick={() => {
                    setDeleteError('')
                    setEditing(true)
                  }}
                >
                  Edit
                </button>
                <button
                  type="button"
                  className="secondary-button photo-edit-button photo-delete-button"
                  onClick={() => {
                    setDeleteError('')
                    setDeleteStep('confirming')
                  }}
                >
                  Delete
                </button>
              </div>
            ) : (
              <div className="photo-delete-confirm" role="alert">
                <p>{deleteConfirmText}</p>
                <div className="photo-edit-actions">
                  <button type="button" className="photo-danger-button" disabled={deleteStep === 'deleting'} onClick={deleteOwnPhoto}>
                    {deleteStep === 'deleting' ? 'Deleting...' : 'Yes, delete'}
                  </button>
                  <button
                    type="button"
                    className="secondary-button"
                    disabled={deleteStep === 'deleting'}
                    onClick={() => setDeleteStep('idle')}
                  >
                    Cancel
                  </button>
                </div>
              </div>
            ))}
        </div>
      )}
    </article>
  )
}

export default PhotoCard
