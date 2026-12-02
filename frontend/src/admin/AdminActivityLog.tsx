import { useEffect, useState, type SubmitEvent } from 'react'
import { activityActions, actorRoles, getActionLabel } from './activityActions.ts'
import AdminPagination from './AdminPagination.tsx'
import { adminPageSize, errorText, formatUtc, type AdminActivity, type AdminPagedResult, type AdminRequest } from './adminApi.ts'

interface Filters {
  userId: string
  action: string
  actorRole: string
  // 'true', 'false' or '' for all results.
  isSuccessful: string
  // yyyy-mm-dd, a whole day in UTC.
  dateFrom: string
  dateTo: string
}

const emptyFilters: Filters = { userId: '', action: '', actorRole: '', isSuccessful: '', dateFrom: '', dateTo: '' }

// Only filled-in filters are sent, with the original action value (for example "photo.upload").
// Dates are sent without a time. The backend reads them as UTC and includes the whole "to" day.
function toParams(filters: Filters, page: number) {
  const params = new URLSearchParams({ page: String(page), pageSize: String(adminPageSize) })

  for (const [name, value] of Object.entries(filters)) {
    if (value.trim()) {
      params.set(name, value.trim())
    }
  }

  return params
}

// Who did the action. Anonymous visitors and the application itself have no user.
function Actor({ activity }: { activity: AdminActivity }) {
  if (!activity.userId) {
    return <span className="admin-muted">{activity.actorRole === 'System' ? 'The application (System)' : 'Anonymous visitor'}</span>
  }

  return (
    <>
      <span className="admin-break">{activity.actorEmail ?? 'Deleted user'}</span>
      <span className="role-badge">{activity.actorRole}</span>
      <small className="admin-code admin-break">{activity.userId}</small>
    </>
  )
}

interface AdminActivityLogProps {
  request: AdminRequest
  initialUserId: string
}

// The read-only activity log, newest first, with filters.
// "Actor" is who did the action; "Target" is the user or photo it was done to.
function AdminActivityLog({ request, initialUserId }: AdminActivityLogProps) {
  const [form, setForm] = useState<Filters>({ ...emptyFilters, userId: initialUserId })
  // The submitted filters, so Next and Previous ignore unsubmitted changes in the form.
  const [filters, setFilters] = useState<Filters>({ ...emptyFilters, userId: initialUserId })
  const [page, setPage] = useState(1)
  const [result, setResult] = useState<AdminPagedResult<AdminActivity> | null>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')
  const [formError, setFormError] = useState('')

  useEffect(() => {
    let isCurrent = true

    async function loadActivities() {
      setLoading(true)
      setError('')

      try {
        const data = await request<AdminPagedResult<AdminActivity>>(`/api/admin/activities?${toParams(filters, page)}`)

        if (isCurrent) {
          setResult(data)
        }
      } catch (requestError) {
        if (isCurrent) {
          setResult(null)
          setError(errorText(requestError))
        }
      } finally {
        if (isCurrent) {
          setLoading(false)
        }
      }
    }

    loadActivities()

    return () => {
      isCurrent = false
    }
  }, [request, filters, page])

  function updateForm(name: keyof Filters, value: string) {
    setForm((current) => ({ ...current, [name]: value }))
  }

  function handleSubmit(event: SubmitEvent<HTMLFormElement>) {
    event.preventDefault()

    if (form.dateFrom && form.dateTo && form.dateFrom > form.dateTo) {
      setFormError('Date from cannot be after date to.')
      return
    }

    setFormError('')
    setFilters(form)
    setPage(1)
  }

  function handleClear() {
    setForm(emptyFilters)
    setFilters(emptyFilters)
    setFormError('')
    setPage(1)
  }

  return (
    <div>
      <form className="admin-filter-form" onSubmit={handleSubmit} noValidate>
        <label>
          Actor user ID
          <input type="text" placeholder="Any user" value={form.userId} onChange={(event) => updateForm('userId', event.target.value)} />
        </label>
        <label>
          Action
          <select value={form.action} onChange={(event) => updateForm('action', event.target.value)}>
            <option value="">All actions</option>
            {activityActions.map((action) => (
              <option key={action.value} value={action.value}>
                {action.label}
              </option>
            ))}
          </select>
        </label>
        <label>
          Actor role
          <select value={form.actorRole} onChange={(event) => updateForm('actorRole', event.target.value)}>
            <option value="">All roles</option>
            {actorRoles.map((role) => (
              <option key={role} value={role}>
                {role}
              </option>
            ))}
          </select>
        </label>
        <label>
          Result
          <select value={form.isSuccessful} onChange={(event) => updateForm('isSuccessful', event.target.value)}>
            <option value="">Successful and failed</option>
            <option value="true">Successful only</option>
            <option value="false">Failed only</option>
          </select>
        </label>
        <label>
          From (UTC day)
          <input type="date" min="2000-01-01" max="2100-12-31" value={form.dateFrom} onChange={(event) => updateForm('dateFrom', event.target.value)} />
        </label>
        <label>
          To (UTC day)
          <input type="date" min="2000-01-01" max="2100-12-31" value={form.dateTo} onChange={(event) => updateForm('dateTo', event.target.value)} />
        </label>
        <div className="search-actions">
          <button type="submit" disabled={loading}>
            Apply filters
          </button>
          <button type="button" className="secondary-button" disabled={loading} onClick={handleClear}>
            Clear filters
          </button>
        </div>
      </form>

      {formError && <p className="error">{formError}</p>}
      {error && <p className="error">{error}</p>}
      {loading && !result && <p>Loading activity...</p>}
      {result && result.items.length === 0 && <p className="search-message">No activity matches these filters.</p>}

      {result && result.items.length > 0 && (
        <>
          <p className="search-message">
            {result.totalCount} recorded {result.totalCount === 1 ? 'activity' : 'activities'}. All times are UTC.
            {loading && ' (updating...)'}
          </p>

          <div className="admin-table-wrapper">
            <table className="admin-table activity-table">
              <thead>
                <tr>
                  <th scope="col">Time (UTC)</th>
                  <th scope="col">Actor (who did it)</th>
                  <th scope="col">Action</th>
                  <th scope="col">Target (done to)</th>
                  <th scope="col">Result</th>
                </tr>
              </thead>
              <tbody>
                {result.items.map((activity) => (
                  <tr key={activity.id}>
                    <td>{formatUtc(activity.timestampUtc)}</td>
                    <td>
                      <div className="admin-cell-stack">
                        <Actor activity={activity} />
                      </div>
                    </td>
                    <td>
                      <div className="admin-cell-stack">
                        <span>{getActionLabel(activity.action)}</span>
                        <small className="admin-code">{activity.action}</small>
                        {activity.details && <small className="admin-muted admin-break">{activity.details}</small>}
                      </div>
                    </td>
                    <td>
                      {activity.targetType ? (
                        <div className="admin-cell-stack">
                          <span>{activity.targetType}</span>
                          <small className="admin-code admin-break">{activity.targetId}</small>
                        </div>
                      ) : (
                        <span className="admin-muted">None</span>
                      )}
                    </td>
                    <td>
                      <span className={activity.isSuccessful ? 'result-ok' : 'result-failed'}>
                        {activity.isSuccessful ? 'Success' : 'Failed'}
                      </span>
                      <small className="admin-code"> {activity.statusCode}</small>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>

          <AdminPagination page={result.page} totalPages={result.totalPages} disabled={loading} label="Activity log pages" onPageChange={setPage} />
        </>
      )}
    </div>
  )
}

export default AdminActivityLog
