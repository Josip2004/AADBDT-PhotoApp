import { useEffect, useRef, useState, type MouseEvent } from 'react'
import { API_BASE_URL } from './api.ts'
import PhotoDownload from './PhotoDownload.tsx'
import type { Photo } from './photos.ts'

function PhotoModal({ photo, onClose }: { photo: Photo; onClose: () => void }) {
  const [imageFailed, setImageFailed] = useState(false)
  const closeButton = useRef<HTMLButtonElement>(null)
  const dialog = useRef<HTMLDivElement>(null)

  useEffect(() => {
    // Remember the thumbnail first, so the keyboard focus can return to it after closing.
    const previouslyFocused = document.activeElement as HTMLElement | null
    closeButton.current?.focus()

    function handleKeyDown(event: KeyboardEvent) {
      if (event.key === 'Escape') {
        onClose()
      }

      // Tab moves only between the controls of this window: after the last one it goes back to the first.
      if (event.key === 'Tab') {
        const controls = Array.from(
          dialog.current?.querySelectorAll<HTMLElement>('button, input, select') ?? [],
        ).filter((control) => !control.matches(':disabled'))
        const first = controls[0]
        const last = controls[controls.length - 1]
        const focusIsInside = dialog.current?.contains(document.activeElement)

        if (event.shiftKey && (document.activeElement === first || !focusIsInside)) {
          event.preventDefault()
          last?.focus()
        } else if (!event.shiftKey && (document.activeElement === last || !focusIsInside)) {
          event.preventDefault()
          first?.focus()
        }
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

  // A click anywhere except on the image or the download panel closes the photo.
  function handleOverlayClick(event: MouseEvent<HTMLDivElement>) {
    const target = event.target as HTMLElement

    if (!(target instanceof HTMLImageElement) && !target.closest('.photo-download')) {
      onClose()
    }
  }

  return (
    <div ref={dialog} className="photo-modal" role="dialog" aria-modal="true" aria-label={photo.description} onClick={handleOverlayClick}>
      <button type="button" ref={closeButton} className="photo-modal-close" onClick={onClose}>
        Close
      </button>

      {imageFailed || !photo.imageUrl ? (
        <p className="error">The image could not be loaded.</p>
      ) : (
        <img src={`${API_BASE_URL}${photo.imageUrl}`} alt={photo.description} onError={() => setImageFailed(true)} />
      )}

      <p className="photo-modal-caption">{photo.description}</p>

      {/* Old text-only photos have no image file, so there is nothing to download. */}
      {photo.imageUrl && <PhotoDownload photo={photo} />}
    </div>
  )
}

export default PhotoModal
