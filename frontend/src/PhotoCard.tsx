import { useState } from 'react'
import { API_BASE_URL, authHeaders, readErrorMessage, SessionExpiredError } from './api.ts'
import PhotoEditForm, { type PhotoChanges } from './PhotoEditForm.tsx'
import { formatDateTime, formatFileSize, type Photo } from './photos.ts'

interface PhotoCardProps {
  photo: Photo
  token: string
  onOpen: (photo: Photo) => void
  onEdited: () => void
  onSessionExpired: () => void
}

function PhotoCard({ photo, token, onOpen, onEdited, onSessionExpired }: PhotoCardProps) {
  const [imageFailed, setImageFailed] = useState(false)
  const [editing, setEditing] = useState(false)

  // The owner saves through the normal photo endpoint. A 401 logs the user out, like on every other page.
  async function saveOwnPhoto(changes: PhotoChanges) {
    let response: Response

    try {
      response = await fetch(`${API_BASE_URL}/api/photos/${photo.id}`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json', ...authHeaders(token) },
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
    onEdited()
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

          {photo.isOwner && (
            <button type="button" className="secondary-button photo-edit-button" onClick={() => setEditing(true)}>
              Edit
            </button>
          )}
        </div>
      )}
    </article>
  )
}

export default PhotoCard
