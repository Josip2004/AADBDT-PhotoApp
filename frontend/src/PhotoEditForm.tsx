import { useRef, useState, type SubmitEvent } from 'react'
import { parseHashtags } from './photos.ts'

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

export interface PhotoChanges {
  description: string
  hashtags: string[]
}

interface PhotoEditFormProps {
  photo: { description: string; hashtags: string[] }
  save: (changes: PhotoChanges) => Promise<void>
  onSaved: () => void
  onCancel: () => void
}

function PhotoEditForm({ photo, save, onSaved, onCancel }: PhotoEditFormProps) {
  const [description, setDescription] = useState(photo.description)
  const [hashtags, setHashtags] = useState(photo.hashtags.join(', '))
  const [error, setError] = useState('')
  const [saving, setSaving] = useState(false)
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
      await save({ description: cleanDescription, hashtags: hashtagList })
      onSaved()
    } catch (saveError) {
      setError(saveError instanceof Error ? saveError.message : 'The photo could not be saved. Please try again.')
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
