import { useEffect, useRef, useState, type MouseEvent } from 'react'
import { API_BASE_URL } from './api.ts'
import type { Photo } from './photos.ts'

function PhotoModal({ photo, onClose }: { photo: Photo; onClose: () => void }) {
  const [imageFailed, setImageFailed] = useState(false)
  const closeButton = useRef<HTMLButtonElement>(null)

  useEffect(() => {
    // Remember the thumbnail first, so the keyboard focus can return to it after closing.
    const previouslyFocused = document.activeElement as HTMLElement | null
    closeButton.current?.focus()

    function handleKeyDown(event: KeyboardEvent) {
      if (event.key === 'Escape') {
        onClose()
      }

      // The Close button is the only control here, so the keyboard focus stays on it.
      if (event.key === 'Tab') {
        event.preventDefault()
        closeButton.current?.focus()
      }
    }

    document.addEventListener('keydown', handleKeyDown)
    document.body.style.overflow = 'hidden'

    return () => {
      document.removeEventListener('keydown', handleKeyDown)
      document.body.style.overflow = ''
      previouslyFocused?.focus()
    }
  }, [onClose])

  // A click anywhere except on the image closes the photo.
  function handleOverlayClick(event: MouseEvent<HTMLDivElement>) {
    if (!(event.target instanceof HTMLImageElement)) {
      onClose()
    }
  }

  return (
    <div className="photo-modal" role="dialog" aria-modal="true" aria-label={photo.description} onClick={handleOverlayClick}>
      <button type="button" ref={closeButton} className="photo-modal-close" onClick={onClose}>
        Close
      </button>

      {imageFailed || !photo.imageUrl ? (
        <p className="error">The image could not be loaded.</p>
      ) : (
        <img src={`${API_BASE_URL}${photo.imageUrl}`} alt={photo.description} onError={() => setImageFailed(true)} />
      )}

      <p className="photo-modal-caption">{photo.description}</p>
    </div>
  )
}

export default PhotoModal
