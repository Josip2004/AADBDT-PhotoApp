import { useEffect, useState, type SubmitEvent } from 'react'
import { apiFetch, readErrorMessage, SessionExpiredError } from './api.ts'
import PackagePicker from './PackagePicker.tsx'

interface SubscriptionInfo {
  currentPackage: string
  maxPhotoSizeMb: number
  maxUploadsPerDay: number
  maxTotalPhotos: number
  photosUploadedToday: number
  totalPhotosUploaded: number
  remainingUploadsToday: number
  remainingTotalPhotos: number
  pendingPackage: string | null
  pendingPackageEffectiveAtUtc: string | null
  canRequestChangeToday: boolean
}

async function fetchSubscription(): Promise<SubscriptionInfo> {
  const response = await apiFetch('/api/subscription')

  if (response.status === 401) {
    throw new SessionExpiredError()
  }

  if (!response.ok) {
    throw new Error('Request failed')
  }

  return response.json()
}

function formatUtcDate(date: string) {
  const formatted = new Date(date).toLocaleString(undefined, {
    dateStyle: 'long',
    timeStyle: 'short',
    timeZone: 'UTC',
  })

  return `${formatted} UTC`
}

interface SubscriptionProps {
  // Called on 401: the login expired or is no longer valid.
  onSessionExpired: () => void
}

function Subscription({ onSessionExpired }: SubscriptionProps) {
  const [subscription, setSubscription] = useState<SubscriptionInfo | null>(null)
  const [selectedPackage, setSelectedPackage] = useState('')
  const [error, setError] = useState('')
  const [success, setSuccess] = useState('')
  const [submitting, setSubmitting] = useState(false)

  useEffect(() => {
    fetchSubscription()
      .then(setSubscription)
      .catch((error) => {
        if (error instanceof SessionExpiredError) {
          onSessionExpired()
        } else {
          setError('Could not load your subscription. Please try again.')
        }
      })
  }, [onSessionExpired])

  async function handleSubmit(event: SubmitEvent<HTMLFormElement>) {
    event.preventDefault()
    setError('')
    setSuccess('')
    setSubmitting(true)

    try {
      const response = await apiFetch('/api/subscription/change', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ package: selectedPackage }),
      })

      if (response.status === 401) {
        onSessionExpired()
        return
      }

      if (!response.ok) {
        setError(await readErrorMessage(response, 'Could not change the package. Please try again.'))
        setSubscription(await fetchSubscription())
        return
      }

      setSuccess(`Change to ${selectedPackage} requested. The new package becomes active the following day at 00:00 UTC.`)
      setSelectedPackage('')
      setSubscription(await fetchSubscription())
    } catch (error) {
      if (error instanceof SessionExpiredError) {
        onSessionExpired()
      } else {
        setError('Could not reach the server. Please try again.')
      }
    } finally {
      setSubmitting(false)
    }
  }

  if (!subscription) {
    return (
      <>
        <h2 className="page-title">Subscription</h2>
        {error ? <p className="error">{error}</p> : <p>Loading subscription...</p>}
      </>
    )
  }

  const canChange = subscription.canRequestChangeToday && !submitting

  return (
    <>
      <h2 className="page-title">Subscription</h2>

      <div className="subscription-grid">
        <section className="subscription-card">
          <h3>Current package</h3>
          <p>
            <span className={`package-badge package-${subscription.currentPackage.toLowerCase()}`}>
              {subscription.currentPackage}
            </span>
          </p>
          <dl>
            <dt>Maximum photo size</dt>
            <dd>{subscription.maxPhotoSizeMb} MB</dd>
            <dt>Uploads per day</dt>
            <dd>{subscription.maxUploadsPerDay}</dd>
            <dt>Total photos</dt>
            <dd>{subscription.maxTotalPhotos}</dd>
          </dl>
        </section>

        <section className="subscription-card">
          <h3>Usage</h3>
          <dl>
            <dt>Uploaded today</dt>
            <dd>{subscription.photosUploadedToday}</dd>
            <dt>Remaining today</dt>
            <dd>{subscription.remainingUploadsToday}</dd>
            <dt>Total uploaded</dt>
            <dd>{subscription.totalPhotosUploaded}</dd>
            <dt>Remaining total</dt>
            <dd>{subscription.remainingTotalPhotos}</dd>
          </dl>
          <p className="hint">Usage starts counting when photo upload becomes available.</p>
        </section>

        <section className="subscription-card">
          <h3>Package change</h3>
          <dl>
            <dt>Pending package</dt>
            <dd>
              {subscription.pendingPackage ? (
                <span className={`package-badge package-${subscription.pendingPackage.toLowerCase()}`}>
                  {subscription.pendingPackage}
                </span>
              ) : (
                'None'
              )}
            </dd>
            {subscription.pendingPackageEffectiveAtUtc && (
              <>
                <dt>Becomes active</dt>
                <dd>{formatUtcDate(subscription.pendingPackageEffectiveAtUtc)}</dd>
              </>
            )}
            <dt>Can request a change today</dt>
            <dd>{subscription.canRequestChangeToday ? 'Yes' : 'No'}</dd>
          </dl>

          <form className="change-form" onSubmit={handleSubmit}>
            <PackagePicker
              legend="Change to"
              name="newPackage"
              selected={selectedPackage}
              onChange={setSelectedPackage}
              exclude={subscription.currentPackage}
              disabled={!canChange}
            />

            {!subscription.canRequestChangeToday && (
              <p className="hint">You can request another change after 00:00 UTC.</p>
            )}
            {error && <p className="error">{error}</p>}
            {success && <p className="success">{success}</p>}

            <button type="submit" disabled={!canChange || !selectedPackage}>
              {submitting ? 'Requesting...' : 'Request change'}
            </button>
          </form>
        </section>
      </div>
    </>
  )
}

export default Subscription
