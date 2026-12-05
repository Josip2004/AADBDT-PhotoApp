import { useEffect, useState } from 'react'
import { apiFetch } from './api.ts'
import PhotoCard from './PhotoCard.tsx'
import type { Photo } from './photos.ts'

interface LatestPhotosProps {
  refreshVersion: number
  onOpenPhoto: (photo: Photo) => void
  onChanged: () => void
  onSessionExpired: () => void
}

function LatestPhotos({ refreshVersion, onOpenPhoto, onChanged, onSessionExpired }: LatestPhotosProps) {
  const [photos, setPhotos] = useState<Photo[]>([])
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')

  useEffect(() => {
    // An older request must not overwrite the result of a newer one.
    let isCurrent = true

    // Public, but with the session cookie: the backend then marks the user's own photos (isOwner).
    apiFetch('/api/photos')
      .then((response) => {
        if (!response.ok) {
          throw new Error('Request failed')
        }
        return response.json()
      })
      .then((data: Photo[]) => {
        if (isCurrent) {
          setPhotos(data)
          setError('')
        }
      })
      .catch(() => {
        if (isCurrent) {
          setError('Could not load photos. Is the backend running?')
        }
      })
      .finally(() => {
        if (isCurrent) {
          setLoading(false)
        }
      })

    return () => {
      isCurrent = false
    }
  }, [refreshVersion])

  return (
    <section>
      <h2 className="page-title">Latest photos</h2>

      {loading && <p>Loading photos...</p>}
      {error && <p className="error">{error}</p>}
      {!loading && !error && photos.length === 0 && <p>No photos yet.</p>}

      <div className="photo-list">
        {photos.map((photo) => (
          <PhotoCard key={photo.id} photo={photo} onOpen={onOpenPhoto} onChanged={onChanged} onSessionExpired={onSessionExpired} />
        ))}
      </div>
    </section>
  )
}

export default LatestPhotos
