import { useRef, useState, type SubmitEvent } from 'react'
import { apiFetch, readErrorMessage } from './api.ts'
import type { Photo } from './photos.ts'

// The same limit as ImageProcessor.MaxSideLength in the backend, which makes the final decision.
const maxSideLength = 10000
const formats = ['JPG', 'PNG', 'BMP']

// Returns an error message, or '' if the size is empty (not used) or a whole number from 1 to 10000.
function getSizeError(label: string, value: string) {
  if (value === '') {
    return ''
  }

  if (!/^\d+$/.test(value) || Number(value) < 1 || Number(value) > maxSideLength) {
    return `${label} must be a whole number from 1 to ${maxSideLength}.`
  }

  return ''
}

// Reads the file name from a header like: attachment; filename=sunset.jpg; filename*=UTF-8''sunset.jpg
// Returns '' if the header is missing. The cross-origin browser rules can hide this header.
function getFileNameFromHeader(header: string | null) {
  if (!header) {
    return ''
  }

  let name = ''
  const encodedName = /filename\*=UTF-8''([^;]+)/i.exec(header)
  const plainName = /filename="?([^";]+)"?/i.exec(header)

  try {
    name = encodedName ? decodeURIComponent(encodedName[1]) : (plainName?.[1] ?? '')
  } catch {
    name = plainName?.[1] ?? ''
  }

  // Keep only the name, never a folder path.
  return name.replace(/[\\/:*?"<>|]/g, '_').trim()
}

// Used when the header cannot be read. The extension comes from the image type the backend sent.
function getFallbackFileName(photoId: number, contentType: string, processed: boolean) {
  const extension = contentType === 'image/png' ? 'png' : contentType === 'image/bmp' ? 'bmp' : 'jpg'
  return `photo-${photoId}${processed ? '-processed' : ''}.${extension}`
}

// Saves the downloaded image through a temporary link, which the browser treats as a normal download.
function saveBlob(blob: Blob, fileName: string) {
  const objectUrl = URL.createObjectURL(blob)
  const link = document.createElement('a')
  link.href = objectUrl
  link.download = fileName
  document.body.appendChild(link)
  link.click()
  link.remove()

  // Freed a moment later, so the browser has time to start the download first.
  setTimeout(() => URL.revokeObjectURL(objectUrl), 1000)
}

// Download buttons for the full-size photo view. Downloads are public; apiFetch sends the session cookie
// (if any) only so the backend can record who downloaded.
function PhotoDownload({ photo }: { photo: Photo }) {
  const [width, setWidth] = useState('')
  const [height, setHeight] = useState('')
  const [format, setFormat] = useState('')
  const [sepia, setSepia] = useState(false)
  const [blur, setBlur] = useState(false)
  const [error, setError] = useState('')
  // Which download is running: '', 'original' or 'processed'.
  const [downloading, setDownloading] = useState('')
  // A ref changes immediately, so a second click cannot start another download before the next render.
  const requestRunning = useRef(false)

  async function download(path: string, kind: 'original' | 'processed') {
    if (requestRunning.current) {
      return
    }

    requestRunning.current = true
    setError('')
    setDownloading(kind)

    try {
      const response = await apiFetch(path)

      if (response.status === 404) {
        setError('This photo or its image file no longer exists.')
        return
      }

      if (!response.ok) {
        setError(await readErrorMessage(response, 'The download failed. Please try again.'))
        return
      }

      const contentType = response.headers.get('content-type') ?? ''

      // Only images are saved, never an unexpected page such as an error page.
      if (!contentType.startsWith('image/')) {
        setError('The download failed. Please try again.')
        return
      }

      const blob = await response.blob()
      const fileName =
        getFileNameFromHeader(response.headers.get('content-disposition')) ||
        getFallbackFileName(photo.id, contentType, kind === 'processed')

      saveBlob(blob, fileName)
    } catch {
      setError('Could not reach the server. Please try again.')
    } finally {
      requestRunning.current = false
      setDownloading('')
    }
  }

  function handleProcessedSubmit(event: SubmitEvent<HTMLFormElement>) {
    event.preventDefault()

    const cleanWidth = width.trim()
    const cleanHeight = height.trim()
    const validationError =
      getSizeError('Width', cleanWidth) ||
      getSizeError('Height', cleanHeight) ||
      (format !== '' && !formats.includes(format) ? 'Please choose JPG, PNG or BMP.' : '')

    if (validationError) {
      setError(validationError)
      return
    }

    // Only the chosen options are sent. Everything left out keeps the stored image as it is.
    const params = new URLSearchParams()

    if (cleanWidth) {
      params.set('width', cleanWidth)
    }

    if (cleanHeight) {
      params.set('height', cleanHeight)
    }

    if (format) {
      params.set('format', format)
    }

    if (sepia) {
      params.set('sepia', 'true')
    }

    if (blur) {
      params.set('blur', 'true')
    }

    const query = params.toString()
    const path = `/api/photos/${photo.id}/download/processed${query ? `?${query}` : ''}`

    void download(path, 'processed')
  }

  const busy = downloading !== ''

  return (
    <section className="photo-download" aria-label="Download photo">
      <div className="photo-download-header">
        <h3>Download</h3>
        <button
          type="button"
          disabled={busy}
          onClick={() => void download(`/api/photos/${photo.id}/download`, 'original')}
        >
          {downloading === 'original' ? 'Downloading...' : 'Download original'}
        </button>
      </div>

      <form className="photo-download-form" onSubmit={handleProcessedSubmit} noValidate>
        <fieldset disabled={busy}>
          <legend>Download with changes</legend>

          <label>
            Width (px)
            <input
              type="text"
              inputMode="numeric"
              placeholder="Any"
              value={width}
              onChange={(event) => setWidth(event.target.value)}
            />
          </label>

          <label>
            Height (px)
            <input
              type="text"
              inputMode="numeric"
              placeholder="Any"
              value={height}
              onChange={(event) => setHeight(event.target.value)}
            />
          </label>

          <label>
            Format
            <select value={format} onChange={(event) => setFormat(event.target.value)}>
              <option value="">Original</option>
              {formats.map((name) => (
                <option key={name} value={name}>
                  {name}
                </option>
              ))}
            </select>
          </label>

          <div className="photo-download-filters">
            <label className="checkbox-label">
              <input type="checkbox" checked={sepia} onChange={(event) => setSepia(event.target.checked)} />
              Sepia
            </label>
            <label className="checkbox-label">
              <input type="checkbox" checked={blur} onChange={(event) => setBlur(event.target.checked)} />
              Blur
            </label>
          </div>

          <p className="photo-download-hint">The image keeps its proportions and is never made larger.</p>

          <button type="submit">{downloading === 'processed' ? 'Downloading...' : 'Download with changes'}</button>
        </fieldset>
      </form>

      {error && (
        <p className="error" role="alert">
          {error}
        </p>
      )}
    </section>
  )
}

export default PhotoDownload
