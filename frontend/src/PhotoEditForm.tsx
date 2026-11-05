import { useRef, useState, type SubmitEvent } from 'react'
import { API_BASE_URL, authHeaders, readErrorMessage } from './api.ts'
import { parseHashtags, type Photo } from './photos.ts'

// The same limits as PhotoMetadataRules in the backend, which makes the final decision.
const maxDescriptionLength = 1000
const maxHashtags = 20
const maxHashtagLength = 50

function getValidationError(description: string, hashtags: string[]) {
  if (!description) {
    return 'Please enter a description.'
  }

  if (description.length > maxDescriptionLength) {
    return `Description can have at most ${maxDescriptionLength} characters.`
  }

  if (hashtags.length > maxHashtags) {
    return `A photo can have at most ${maxHashtags} hashtags.`
  }

  const isValidHashtag = (hashtag: string) => /^#*[\p{L}\p{Nd}_]+$/u.test(hashtag) && hashtag.length <= maxHashtagLength

  if (!hashtags.every(isValidHashtag)) {
    return `Hashtags can contain only letters, digits and underscores, up to ${maxHashtagLength} characters each.`
  }

  return ''
}

interface PhotoEditFormProps {
  photo: Photo
  token: string
  onSaved: () => void
  onCancel: () => void
}

// Only the description and hashtags can be changed. The image, owner and upload date are not part of the form.
function PhotoEditForm({ photo, token, onSaved, onCancel }: PhotoEditFormProps) {
  const [description, setDescription] = useState(photo.description)
  const [hashtags, setHashtags] = useState(photo.hashtags.join(', '))
  const [error, setError] = useState('')
  const [saving, setSaving] = useState(false)
  // A ref changes immediately, so a second click cannot send the form again before the next render.
  const requestRunning = useRef(false)

  async function handleSubmit(event: SubmitEvent<HTMLFormElement>) {
    event.preventDefault()

    if (requestRunning.current) {
      return
    }

    const cleanDescription = description.trim()
    const hashtagList = parseHashtags(hashtags)
    const validationError = getValidationError(cleanDescription, hashtagList)

    if (validationError) {
      setError(validationError)
      return
    }

    requestRunning.current = true
    setError('')
    setSaving(true)

    try {
      const response = await fetch(`${API_BASE_URL}/api/photos/${photo.id}`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json', ...authHeaders(token) },
        body: JSON.stringify({ description: cleanDescription, hashtags: hashtagList }),
      })

      if (response.status === 401) {
        setError('Your session has expired. Please log in again.')
        return
      }

      if (!response.ok) {
        setError(await readErrorMessage(response, 'The photo could not be saved. Please try again.'))
        return
      }

      onSaved()
    } catch {
      setError('Could not reach the server. Please try again.')
    } finally {
      requestRunning.current = false
      setSaving(false)
    }
  }

  return (
    <form className="photo-edit-form" onSubmit={handleSubmit} noValidate>
      <fieldset disabled={saving}>
        <label>
          Description
          <textarea rows={3} value={description} onChange={(event) => setDescription(event.target.value)} />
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
      </fieldset>

      {error && <p className="error">{error}</p>}

      <div className="photo-edit-actions">
        <button type="submit" disabled={saving}>
          {saving ? 'Saving...' : 'Save'}
        </button>
        <button type="button" className="secondary-button" disabled={saving} onClick={onCancel}>
          Cancel
        </button>
      </div>
    </form>
  )
}

export default PhotoEditForm
