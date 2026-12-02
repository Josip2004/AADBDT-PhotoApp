import { useEffect, useState } from 'react'
import { errorText, formatUtc, type AdminRequest, type AdminUserStatistics } from './adminApi.ts'

interface UsageBarProps {
  label: string
  used: number
  limit: number
  remaining: number
}

// A simple CSS progress bar: how much of a package limit is used.
// After a downgrade "used" can be larger than the limit, so the bar stops at 100%.
function UsageBar({ label, used, limit, remaining }: UsageBarProps) {
  const percent = limit > 0 ? Math.min(100, Math.round((used / limit) * 100)) : 100
  const isFull = remaining === 0

  return (
    <div className="usage">
      <div className="usage-label">
        <span>{label}</span>
        <span>
          {used} of {limit}
        </span>
      </div>
      <div
        className="usage-track"
        role="progressbar"
        aria-label={label}
        aria-valuemin={0}
        aria-valuemax={limit}
        aria-valuenow={Math.min(used, limit)}
      >
        <div className={`usage-fill ${isFull ? 'usage-full' : ''}`} style={{ width: `${percent}%` }} />
      </div>
      <p className={`usage-remaining ${isFull ? 'usage-remaining-full' : ''}`}>
        {isFull ? 'No capacity left' : `${remaining} remaining`}
        {used > limit && ' (more than the current package allows, after a package change)'}
      </p>
    </div>
  )
}

interface AdminUserStatisticsProps {
  request: AdminRequest
  userId: string
  // Changes after an admin edit, which loads the statistics again.
  version: number
}

// The statistics of one user, from GET /api/admin/users/{id}/statistics.
function AdminUserStatisticsView({ request, userId, version }: AdminUserStatisticsProps) {
  const [statistics, setStatistics] = useState<AdminUserStatistics | null>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')

  useEffect(() => {
    let isCurrent = true

    async function loadStatistics() {
      setLoading(true)
      setError('')

      try {
        const data = await request<AdminUserStatistics>(`/api/admin/users/${encodeURIComponent(userId)}/statistics`)

        if (isCurrent) {
          setStatistics(data)
        }
      } catch (requestError) {
        if (isCurrent) {
          setError(errorText(requestError))
        }
      } finally {
        if (isCurrent) {
          setLoading(false)
        }
      }
    }

    loadStatistics()

    return () => {
      isCurrent = false
    }
  }, [request, userId, version])

  return (
    <section className="admin-statistics" aria-busy={loading}>
      <h3>
        Statistics {loading && statistics && <span className="admin-muted">(updating...)</span>}
      </h3>

      {error && <p className="error">{error}</p>}
      {loading && !statistics && !error && <p>Loading statistics...</p>}

      {statistics && (
        <>
          <p className="hint">
            "Recorded" totals count only what the app has stored: the upload history (uploads of photos that still existed
            when it was introduced, and every upload since) and the activity log (requests since logging started). They
            are not complete lifetime totals. "Today" means since 00:00 UTC.
          </p>

          <div className="stat-cards">
            <div className="stat-card">
              <h4>Photos</h4>
              <dl>
                <dt>Current photos</dt>
                <dd>{statistics.photos.ownedPhotos}</dd>
                <dt>With image files</dt>
                <dd>{statistics.photos.ownedPhotosWithImageFiles}</dd>
                <dt>Recorded uploads (total)</dt>
                <dd>{statistics.photos.recordedUploadsTotal}</dd>
                <dt>Recorded uploads today</dt>
                <dd>{statistics.photos.recordedUploadsToday}</dd>
              </dl>
              <p className="hint">Deleted photos still count as uploads.</p>
            </div>

            <div className="stat-card">
              <h4>Package {statistics.effectivePackage}</h4>
              <dl>
                <dt>Maximum photo size</dt>
                <dd>{statistics.subscription.maxPhotoSizeBytes / 1_000_000} MB</dd>
              </dl>
              <UsageBar
                label="Uploads today"
                used={statistics.photos.recordedUploadsToday}
                limit={statistics.subscription.maxUploadsPerDay}
                remaining={statistics.subscription.remainingUploadsToday}
              />
              <UsageBar
                label="Total photos"
                used={statistics.photos.ownedPhotos}
                limit={statistics.subscription.maxTotalPhotos}
                remaining={statistics.subscription.remainingTotalPhotos}
              />
              {statistics.pendingPackage && (
                <p className="hint">
                  Pending: {statistics.pendingPackage}
                  {statistics.pendingPackageEffectiveAtUtc && <> from {formatUtc(statistics.pendingPackageEffectiveAtUtc)}</>}.
                  The limits above are for the current package.
                </p>
              )}
            </div>

            <div className="stat-card">
              <h4>Recorded activity</h4>
              <dl>
                <dt>Successful</dt>
                <dd>{statistics.activity.successfulActivities}</dd>
                <dt>Failed</dt>
                <dd>{statistics.activity.failedActivities}</dd>
                <dt>Original downloads</dt>
                <dd>{statistics.activity.successfulOriginalDownloads}</dd>
                <dt>Processed downloads</dt>
                <dd>{statistics.activity.successfulProcessedDownloads}</dd>
                <dt>Searches</dt>
                <dd>{statistics.activity.successfulSearches}</dd>
                <dt>Photo edits</dt>
                <dd>{statistics.activity.successfulPhotoEdits}</dd>
                <dt>Last activity</dt>
                <dd>
                  {statistics.activity.lastActivityAtUtc ? formatUtc(statistics.activity.lastActivityAtUtc) : 'Nothing recorded yet'}
                </dd>
              </dl>
              <p className="hint">Only actions the user did. Administrator actions on this account are not counted here.</p>
            </div>
          </div>
        </>
      )}
    </section>
  )
}

export default AdminUserStatisticsView
