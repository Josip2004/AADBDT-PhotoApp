import { useState } from 'react'
import { API_BASE_URL } from './api.ts'
import PhotoEditForm from './PhotoEditForm.tsx'
import { formatDateTime, formatFileSize, type Photo } from './photos.ts'

interface PhotoCardProps {
  photo: Photo
  token: string
  onOpen: (photo: Photo) => void
  onEdited: () => void
}

function PhotoCard({ photo, token, onOpen, onEdited }: PhotoCardProps) {
  const [imageFailed, setImageFailed] = useState(false)
  const [editing, setEditing] = useState(false)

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
          <PhotoEditForm photo={photo} token={token} onSaved={handleSaved} onCancel={() => setEditing(false)} />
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
