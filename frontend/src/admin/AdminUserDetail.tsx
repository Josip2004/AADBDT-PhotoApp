import { useEffect, useState, type SubmitEvent } from 'react'
import { packages } from '../packages.ts'
import { errorText, formatUtc, jsonBody, type AdminRequest, type AdminUser } from './adminApi.ts'
import AdminUserStatisticsView from './AdminUserStatistics.tsx'
import PackageBadge from './PackageBadge.tsx'

const noMessage = { error: '', success: '' }

interface AdminUserDetailProps {
  request: AdminRequest
  userId: string
  onBack: () => void
  onShowPhotos: (userId: string) => void
  onShowActivity: (userId: string) => void
}

// One user's details: change the email, change the package, and see the statistics.
// Roles, passwords and deleting users are deliberately not offered.
function AdminUserDetail({ request, userId, onBack, onShowPhotos, onShowActivity }: AdminUserDetailProps) {
  const [user, setUser] = useState<AdminUser | null>(null)
  const [loadError, setLoadError] = useState('')
  // Goes up after each successful change, so the statistics are loaded again.
  const [statisticsVersion, setStatisticsVersion] = useState(0)

  const [email, setEmail] = useState('')
  const [emailMessage, setEmailMessage] = useState(noMessage)
  const [savingEmail, setSavingEmail] = useState(false)

  const [selectedPackage, setSelectedPackage] = useState('')
  const [confirmingPackage, setConfirmingPackage] = useState(false)
  const [packageMessage, setPackageMessage] = useState(noMessage)
  const [savingPackage, setSavingPackage] = useState(false)

  useEffect(() => {
    let isCurrent = true

    request<AdminUser>(`/api/admin/users/${encodeURIComponent(userId)}`)
      .then((data) => {
        if (isCurrent) {
          setUser(data)
          setEmail(data.email)
        }
      })
      .catch((error) => isCurrent && setLoadError(errorText(error)))

    return () => {
      isCurrent = false
    }
  }, [request, userId])

  // Called when the admin starts something new (types, chooses, saves or confirms), so a message
  // about an earlier change in either panel is never shown next to the new operation.
  function clearMessages() {
    setEmailMessage(noMessage)
    setPackageMessage(noMessage)
  }

  // Both admin changes answer with the updated user, so the page shows the saved values.
  function applyChange(updated: AdminUser) {
    setUser(updated)
    setEmail(updated.email)
    setStatisticsVersion((version) => version + 1)
  }

  async function handleEmailSubmit(event: SubmitEvent<HTMLFormElement>) {
    event.preventDefault()
    const newEmail = email.trim()
    clearMessages()

    if (!newEmail) {
      setEmailMessage({ error: 'Please enter an email address.', success: '' })
      return
    }

    // The backend checks the format and whether the email is free.
    setSavingEmail(true)

    try {
      const updated = await request<AdminUser>(`/api/admin/users/${encodeURIComponent(userId)}`, {
        method: 'PUT',
        ...jsonBody({ email: newEmail }),
      })
      applyChange(updated)
      setEmailMessage({ error: '', success: 'Email saved. The user now logs in with the new email.' })
    } catch (error) {
      setEmailMessage({ error: errorText(error), success: '' })
    } finally {
      setSavingEmail(false)
    }
  }

  async function handlePackageConfirm() {
    setSavingPackage(true)
    clearMessages()

    try {
      const updated = await request<AdminUser>(`/api/admin/users/${encodeURIComponent(userId)}/package`, {
        method: 'PUT',
        ...jsonBody({ package: selectedPackage }),
      })
      applyChange(updated)
      setPackageMessage({ error: '', success: `The package is now ${updated.currentPackage}.` })
      setSelectedPackage('')
    } catch (error) {
      setPackageMessage({ error: errorText(error), success: '' })
    } finally {
      setSavingPackage(false)
      setConfirmingPackage(false)
    }
  }

  if (!user) {
    return (
      <div>
        <button type="button" className="admin-back-button" onClick={onBack}>
          Back to users
        </button>
        {loadError ? <p className="error">{loadError}</p> : <p>Loading user...</p>}
      </div>
    )
  }

  return (
    <div className="admin-detail">
      <button type="button" className="admin-back-button" onClick={onBack}>
        Back to users
      </button>

      <section className="admin-panel">
        <h3 className="admin-break">{user.email}</h3>
        <dl className="admin-facts">
          <dt>User ID</dt>
          <dd className="admin-code">{user.id}</dd>
          <dt>Roles</dt>
          <dd>{user.roles.join(', ') || 'None'}</dd>
          <dt>Package</dt>
          <dd>
            <PackageBadge name={user.currentPackage} />
          </dd>
          <dt>Pending change</dt>
          <dd>
            {user.pendingPackage ? (
              <>
                <PackageBadge name={user.pendingPackage} />
                {user.pendingPackageEffectiveAtUtc && <> from {formatUtc(user.pendingPackageEffectiveAtUtc)}</>}
              </>
            ) : (
              'None'
            )}
          </dd>
        </dl>
        <div className="admin-actions">
          <button type="button" className="admin-small-button" onClick={() => onShowPhotos(user.id)}>
            Show photos
          </button>
          <button type="button" className="admin-small-button" onClick={() => onShowActivity(user.id)}>
            Show activity
          </button>
        </div>
      </section>

      <div className="admin-two-columns">
        <section className="admin-panel">
          <h3>Email</h3>
          <form className="admin-form" onSubmit={handleEmailSubmit} noValidate>
            <label>
              New email
              <input
                type="email"
                value={email}
                disabled={savingEmail}
                onChange={(event) => {
                  clearMessages()
                  setEmail(event.target.value)
                }}
              />
            </label>
            <p className="hint">The user name always stays the same as the email.</p>
            {emailMessage.error && <p className="error">{emailMessage.error}</p>}
            {emailMessage.success && <p className="success">{emailMessage.success}</p>}
            <button type="submit" disabled={savingEmail || email.trim() === user.email}>
              {savingEmail ? 'Saving...' : 'Save email'}
            </button>
          </form>
        </section>

        <section className="admin-panel">
          <h3>Package</h3>
          <div className="admin-form">
            <label>
              New package
              <select
                value={selectedPackage}
                disabled={savingPackage || confirmingPackage}
                onChange={(event) => {
                  clearMessages()
                  setSelectedPackage(event.target.value)
                }}
              >
                <option value="">Choose a package</option>
                {packages
                  .filter((item) => item.name !== user.currentPackage)
                  .map((item) => (
                    <option key={item.name} value={item.name}>
                      {item.name}: {item.description}
                    </option>
                  ))}
              </select>
            </label>

            {confirmingPackage ? (
              <div className="admin-confirm" role="alert">
                <p>
                  Change the package of <strong className="admin-break">{user.email}</strong> from {user.currentPackage} to{' '}
                  {selectedPackage} <strong>now</strong>?
                </p>
                <p className="hint">
                  This is active immediately and cancels any pending change. Existing photos and today's uploads are kept,
                  so after a downgrade the user may have no uploads left.
                </p>
                <div className="admin-actions">
                  <button type="button" disabled={savingPackage} onClick={handlePackageConfirm}>
                    {savingPackage ? 'Changing...' : `Yes, change to ${selectedPackage}`}
                  </button>
                  <button
                    type="button"
                    className="secondary-button"
                    disabled={savingPackage}
                    onClick={() => {
                      setConfirmingPackage(false)
                      setSelectedPackage('')
                    }}
                  >
                    Cancel
                  </button>
                </div>
              </div>
            ) : (
              <button
                type="button"
                disabled={!selectedPackage}
                onClick={() => {
                  clearMessages()
                  setConfirmingPackage(true)
                }}
              >
                Change package...
              </button>
            )}

            {packageMessage.error && <p className="error">{packageMessage.error}</p>}
            {packageMessage.success && <p className="success">{packageMessage.success}</p>}
          </div>
        </section>
      </div>

      <AdminUserStatisticsView request={request} userId={user.id} version={statisticsVersion} />
    </div>
  )
}

export default AdminUserDetail
