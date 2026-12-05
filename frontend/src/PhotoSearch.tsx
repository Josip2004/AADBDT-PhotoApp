import { useEffect, useState, type SubmitEvent } from 'react'
import { apiFetch, readErrorMessage } from './api.ts'
import PhotoCard from './PhotoCard.tsx'
import type { Photo, PhotoSearchResult } from './photos.ts'

const emptyFilters = {
  hashtag: '',
  author: '',
  minSizeMb: '',
  maxSizeMb: '',
  dateFrom: '',
  dateTo: '',
}

type Filters = typeof emptyFilters

interface SearchRequest {
  params: URLSearchParams
  page: number
}

// The form asks for megabytes, but the backend expects bytes.
function megabytesToBytes(value: string) {
  return Math.round(Number(value) * 1_000_000)
}

function isValidSize(value: string) {
  return value === '' || (/^\d+(\.\d+)?$/.test(value) && Number.isSafeInteger(megabytesToBytes(value)))
}

function getFilterError(filters: Filters) {
  if (!isValidSize(filters.minSizeMb) || !isValidSize(filters.maxSizeMb)) {
    return 'File sizes must be positive numbers, for example 1.5.'
  }

  if (filters.minSizeMb && filters.maxSizeMb && Number(filters.minSizeMb) > Number(filters.maxSizeMb)) {
    return 'Minimum size cannot be larger than maximum size.'
  }

  if (filters.dateFrom && filters.dateTo && filters.dateFrom > filters.dateTo) {
    return 'Date from cannot be after date to.'
  }

  return ''
}

// Only filled-in filters are sent. Dates cover whole days in the user's own time zone,
// so they match the local dates shown on the photo cards.
function toSearchParams(filters: Filters) {
  const params = new URLSearchParams()

  if (filters.hashtag.trim()) {
    params.set('hashtag', filters.hashtag.trim())
  }

  if (filters.author.trim()) {
    params.set('author', filters.author.trim())
  }

  if (filters.minSizeMb) {
    params.set('minSize', String(megabytesToBytes(filters.minSizeMb)))
  }

  if (filters.maxSizeMb) {
    params.set('maxSize', String(megabytesToBytes(filters.maxSizeMb)))
  }

  if (filters.dateFrom) {
    params.set('dateFrom', new Date(`${filters.dateFrom}T00:00:00`).toISOString())
  }

  if (filters.dateTo) {
    params.set('dateTo', new Date(`${filters.dateTo}T23:59:59.999`).toISOString())
  }

  return params
}

interface PhotoSearchProps {
  refreshVersion: number
  onOpenPhoto: (photo: Photo) => void
  onChanged: () => void
  onSessionExpired: () => void
}

function PhotoSearch({ refreshVersion, onOpenPhoto, onChanged, onSessionExpired }: PhotoSearchProps) {
  const [filters, setFilters] = useState(emptyFilters)
  // The submitted search, so Next and Previous ignore unsubmitted changes in the form.
  const [searchRequest, setSearchRequest] = useState<SearchRequest | null>(null)
  const [result, setResult] = useState<PhotoSearchResult | null>(null)
  const [error, setError] = useState('')
  const [loading, setLoading] = useState(false)

  // Runs for each new search or page, and after each edit or delete, because an edited photo may no longer match
  // and a deleted photo is gone (the total count and the number of pages change).
  useEffect(() => {
    if (!searchRequest) {
      return
    }

    const { params, page } = searchRequest
    // An older request must not overwrite the result of a newer one.
    let isCurrent = true

    async function loadResults() {
      const pageParams = new URLSearchParams(params)
      pageParams.set('page', String(page))

      setError('')
      setLoading(true)

      try {
        const response = await apiFetch(`/api/photos/search?${pageParams}`)

        if (!response.ok) {
          const message = await readErrorMessage(response, 'Could not search photos. Please check the filters and try again.')

          if (isCurrent) {
            setResult(null)
            setError(message)
          }
          return
        }

        const data: PhotoSearchResult = await response.json()

        if (!isCurrent) {
          return
        }

        // An edit or a delete can remove the only photo on the last page, so go to the page that is now the last.
        if (data.items.length === 0 && page > data.totalPages && data.totalPages > 0) {
          setSearchRequest({ params, page: data.totalPages })
          return
        }

        setResult(data)
      } catch {
        if (isCurrent) {
          setResult(null)
          setError('Could not reach the server. Please try again.')
        }
      } finally {
        if (isCurrent) {
          setLoading(false)
        }
      }
    }

    loadResults()

    return () => {
      isCurrent = false
    }
  }, [searchRequest, refreshVersion])

  function updateFilter(name: keyof Filters, value: string) {
    setFilters((current) => ({ ...current, [name]: value }))
  }

  function handleSubmit(event: SubmitEvent<HTMLFormElement>) {
    event.preventDefault()

    const filterError = getFilterError(filters)

    if (filterError) {
      setSearchRequest(null)
      setResult(null)
      setError(filterError)
      return
    }

    setSearchRequest({ params: toSearchParams(filters), page: 1 })
  }

  function handleClear() {
    setFilters(emptyFilters)
    setSearchRequest(null)
    setResult(null)
    setError('')
    setLoading(false)
  }

  function goToPage(page: number) {
    if (searchRequest) {
      setSearchRequest({ params: searchRequest.params, page })
    }
  }

  return (
    <section className="search-section">
      <h2 className="page-title">Search photos</h2>

      <form className="search-form" onSubmit={handleSubmit}>
        <label>
          Hashtag
          <input
            type="text"
            placeholder="sunset"
            value={filters.hashtag}
            onChange={(event) => updateFilter('hashtag', event.target.value)}
          />
        </label>

        <label>
          Author
          <input type="text" value={filters.author} onChange={(event) => updateFilter('author', event.target.value)} />
        </label>

        <label>
          Minimum size (MB)
          <input
            type="text"
            inputMode="decimal"
            placeholder="Optional"
            value={filters.minSizeMb}
            onChange={(event) => updateFilter('minSizeMb', event.target.value)}
          />
        </label>

        <label>
          Maximum size (MB)
          <input
            type="text"
            inputMode="decimal"
            placeholder="Optional"
            value={filters.maxSizeMb}
            onChange={(event) => updateFilter('maxSizeMb', event.target.value)}
          />
        </label>

        <label>
          Date from
          <input
            type="date"
            min="2000-01-01"
            max="2100-12-31"
            value={filters.dateFrom}
            onChange={(event) => updateFilter('dateFrom', event.target.value)}
          />
        </label>

        <label>
          Date to
          <input
            type="date"
            min="2000-01-01"
            max="2100-12-31"
            value={filters.dateTo}
            onChange={(event) => updateFilter('dateTo', event.target.value)}
          />
        </label>

        <div className="search-actions">
          <button type="submit" disabled={loading}>
            {loading ? 'Searching...' : 'Search'}
          </button>
          <button type="button" className="secondary-button" disabled={loading} onClick={handleClear}>
            Clear filters
          </button>
        </div>
      </form>

      {error && <p className="error">{error}</p>}

      {result && result.items.length === 0 && <p className="search-message">No photos match your search.</p>}

      {result && result.items.length > 0 && (
        <>
          <p className="search-message">
            Found {result.totalCount} {result.totalCount === 1 ? 'photo' : 'photos'}
          </p>

          <div className="photo-list">
            {result.items.map((photo) => (
              <PhotoCard key={photo.id} photo={photo} onOpen={onOpenPhoto} onChanged={onChanged} onSessionExpired={onSessionExpired} />
            ))}
          </div>

          <nav className="pagination" aria-label="Search result pages">
            <button
              type="button"
              className="secondary-button"
              disabled={loading || result.page <= 1}
              onClick={() => goToPage(result.page - 1)}
            >
              Previous
            </button>
            <span>
              Page {result.page} of {result.totalPages}
            </span>
            <button
              type="button"
              className="secondary-button"
              disabled={loading || result.page >= result.totalPages}
              onClick={() => goToPage(result.page + 1)}
            >
              Next
            </button>
          </nav>
        </>
      )}
    </section>
  )
}

export default PhotoSearch
