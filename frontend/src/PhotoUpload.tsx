import { useEffect, useState, type SubmitEvent } from 'react'
import { API_BASE_URL, readErrorMessage, SessionExpiredError } from './api.ts'
import { formatFileSize, parseHashtags } from './photos.ts'

interface SubscriptionInfo {
  currentPackage: string
  maxPhotoSizeBytes: number
  maxPhotoSizeMb: number
  remainingUploadsToday: number
  remainingTotalPhotos: number
}

interface UploadedPhoto {
  id: number
  storedFormat: string
  storedFileSizeBytes: number
  width: number
  height: number
  hashtags: string[]
}

async function fetchSubscription(token: string): Promise<SubscriptionInfo> {
  const response = await fetch(`${API_BASE_URL}/api/subscription`, {
    headers: { Authorization: `Bearer ${token}` },
  })

  if (response.status === 401) {
    throw new SessionExpiredError()
  }

  if (!response.ok) {
    throw new Error('Request failed')
  }

  return response.json()
}

function isPositiveInteger(value: string) {
  return /^[1-9][0-9]*$/.test(value)
}

interface PhotoUploadProps {
  token: string
  // Called on 401: the login expired or is no longer valid.
  onSessionExpired: () => void
}

function PhotoUpload({ token, onSessionExpired }: PhotoUploadProps) {
  const [subscription, setSubscription] = useState<SubscriptionInfo | null>(null)
  const [subscriptionError, setSubscriptionError] = useState('')
  const [file, setFile] = useState<File | null>(null)
  const [previewUrl, setPreviewUrl] = useState('')
  const [fileInputKey, setFileInputKey] = useState(0)
  const [description, setDescription] = useState('')
  const [hashtags, setHashtags] = useState('')
  const [width, setWidth] = useState('')
  const [height, setHeight] = useState('')
  const [format, setFormat] = useState('')
  const [error, setError] = useState('')
  const [success, setSuccess] = useState('')
  const [uploading, setUploading] = useState(false)

  useEffect(() => {
    fetchSubscription(token)
      .then(setSubscription)
      .catch((error) => {
        if (error instanceof SessionExpiredError) {
          onSessionExpired()
        } else {
          setSubscriptionError('Could not load your package limits. Please try again.')
        }
      })
  }, [token, onSessionExpired])

  // Releases the old preview address when it changes or when the page closes.
  useEffect(() => {
    return () => {
      if (previewUrl) {
        URL.revokeObjectURL(previewUrl)
      }
    }
  }, [previewUrl])

  function selectFile(selectedFile: File | null) {
    setFile(selectedFile)
    setPreviewUrl(selectedFile ? URL.createObjectURL(selectedFile) : '')
  }

  function getFileError(selectedFile: File) {
    if (!/\.(jpe?g|png|bmp)$/i.test(selectedFile.name)) {
      return 'Please choose a JPG, PNG or BMP image.'
    }

    if (subscription && selectedFile.size > subscription.maxPhotoSizeBytes) {
      return `This file is too large. Your ${subscription.currentPackage} package allows up to ${subscription.maxPhotoSizeMb} MB per photo.`
    }

    return ''
  }

  function handleFileChange(selectedFile: File | null) {
    setError('')
    setSuccess('')

    if (selectedFile && getFileError(selectedFile)) {
      setError(getFileError(selectedFile))
      selectFile(null)
      return
    }

    selectFile(selectedFile)
  }

  async function handleSubmit(event: SubmitEvent<HTMLFormElement>) {
    event.preventDefault()
    setError('')
    setSuccess('')

    if (!file) {
      setError('Please choose an image.')
      return
    }

    const fileError = getFileError(file)

    if (fileError) {
      setError(fileError)
      return
    }

    if (!description.trim()) {
      setError('Please enter a description.')
      return
    }

    if ((width && !isPositiveInteger(width)) || (height && !isPositiveInteger(height))) {
      setError('Width and height must be positive whole numbers.')
      return
    }

    const formData = new FormData()
    formData.append('file', file)
    formData.append('description', description.trim())

    // The backend expects one "hashtags" field for each hashtag.
    parseHashtags(hashtags).forEach((hashtag) => formData.append('hashtags', hashtag))

    if (width) {
      formData.append('width', width)
    }

    if (height) {
      formData.append('height', height)
    }

    if (format) {
      formData.append('format', format)
    }

    setUploading(true)

    try {
      // The browser sets the multipart Content-Type itself.
      const response = await fetch(`${API_BASE_URL}/api/photos/upload`, {
        method: 'POST',
        headers: { Authorization: `Bearer ${token}` },
        body: formData,
      })

      if (response.status === 401) {
        onSessionExpired()
        return
      }

      if (!response.ok) {
        setError(await readErrorMessage(response, 'The photo could not be uploaded. Please try again.'))
        setSubscription(await fetchSubscription(token))
        return
      }

      const photo: UploadedPhoto = await response.json()
      const savedHashtags = photo.hashtags.length > 0 ? `, hashtags: ${photo.hashtags.join(', ')}` : ''

      setSuccess(
        `Photo uploaded: ${photo.storedFormat}, ${photo.width} x ${photo.height}, ${formatFileSize(photo.storedFileSizeBytes)}${savedHashtags}.`,
      )
      selectFile(null)
      setFileInputKey((key) => key + 1)
      setDescription('')
      setHashtags('')
      setWidth('')
      setHeight('')
      setFormat('')
      setSubscription(await fetchSubscription(token))
    } catch (error) {
      if (error instanceof SessionExpiredError) {
        onSessionExpired()
      } else {
        setError('Could not reach the server. Please try again.')
      }
    } finally {
      setUploading(false)
    }
  }

  const dailyLimitReached = subscription?.remainingUploadsToday === 0
  const totalLimitReached = subscription?.remainingTotalPhotos === 0

  return (
    <>
      <h2 className="page-title">Upload photo</h2>

      <div className="subscription-grid">
        <section className="subscription-card">
          <h3>Your package</h3>
          {subscriptionError && <p className="error">{subscriptionError}</p>}
          {!subscription && !subscriptionError && <p>Loading package limits...</p>}
          {subscription && (
            <>
              <p>
                <span className={`package-badge package-${subscription.currentPackage.toLowerCase()}`}>
                  {subscription.currentPackage}
                </span>
              </p>
              <dl>
                <dt>Maximum photo size</dt>
                <dd>{subscription.maxPhotoSizeMb} MB</dd>
                <dt>Remaining uploads today</dt>
                <dd>{subscription.remainingUploadsToday}</dd>
                <dt>Remaining total photos</dt>
                <dd>{subscription.remainingTotalPhotos}</dd>
              </dl>
              {dailyLimitReached && (
                <p className="error">You have reached today's upload limit. You can upload again after 00:00 UTC.</p>
              )}
              {totalLimitReached && (
                <p className="error">You have reached your total photo limit. A larger package allows more photos.</p>
              )}
            </>
          )}
        </section>

        <section className="subscription-card">
          <h3>Photo</h3>
          <form className="upload-form" onSubmit={handleSubmit} noValidate>
            <fieldset disabled={uploading}>
              <label>
                Image (JPG, PNG or BMP)
                <input
                  key={fileInputKey}
                  type="file"
                  accept=".jpg,.jpeg,.png,.bmp"
                  onChange={(event) => handleFileChange(event.target.files?.[0] ?? null)}
                />
              </label>

              {file && previewUrl && (
                <div className="upload-preview">
                  <img src={previewUrl} alt="Selected photo preview" />
                  <p>
                    {file.name} ({formatFileSize(file.size)})
                  </p>
                </div>
              )}

              <label>
                Description
                <input type="text" value={description} onChange={(event) => setDescription(event.target.value)} />
              </label>

              <label>
                Hashtags (separated by commas)
                <input
                  type="text"
                  placeholder="sunset, beach"
                  value={hashtags}
                  onChange={(event) => setHashtags(event.target.value)}
                />
              </label>

              <div className="upload-row">
                <label>
                  Resize width
                  <input
                    type="text"
                    inputMode="numeric"
                    placeholder="Optional"
                    value={width}
                    onChange={(event) => setWidth(event.target.value)}
                  />
                </label>

                <label>
                  Resize height
                  <input
                    type="text"
                    inputMode="numeric"
                    placeholder="Optional"
                    value={height}
                    onChange={(event) => setHeight(event.target.value)}
                  />
                </label>
              </div>

              <label>
                Output format
                <select value={format} onChange={(event) => setFormat(event.target.value)}>
                  <option value="">Original</option>
                  <option value="JPG">JPG</option>
                  <option value="PNG">PNG</option>
                  <option value="BMP">BMP</option>
                </select>
              </label>
            </fieldset>

            {error && <p className="error">{error}</p>}
            {success && <p className="success">{success}</p>}

            <button type="submit" disabled={uploading || dailyLimitReached || totalLimitReached}>
              {uploading ? 'Uploading...' : 'Upload'}
            </button>
          </form>
        </section>
      </div>
    </>
  )
}

export default PhotoUpload
