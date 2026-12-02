import { useCallback, useState } from 'react'
import './admin.css'
import AdminActivityLog from './AdminActivityLog.tsx'
import { AdminRequestError, adminRequest, type AdminRequest } from './adminApi.ts'
import AdminPhotos from './AdminPhotos.tsx'
import AdminUserDetail from './AdminUserDetail.tsx'
import AdminUsers from './AdminUsers.tsx'

type Section = 'users' | 'photos' | 'activity'

interface AdminPageProps {
  token: string
  onSessionExpired: () => void
}

// The administration area: Users, Photos and Activity log.
// It is only shown to administrators, but the backend checks the Admin role on every request,
// so this page is a convenience and not the security boundary.
function AdminPage({ token, onSessionExpired }: AdminPageProps) {
  const [section, setSection] = useState<Section>('users')
  // The user list remembers its search and page while a user's details are open.
  const [userSearch, setUserSearch] = useState('')
  const [userPage, setUserPage] = useState(1)
  const [selectedUserId, setSelectedUserId] = useState<string | null>(null)
  // Filters set by the "Show photos" and "Show activity" buttons of a user.
  const [photoOwnerId, setPhotoOwnerId] = useState('')
  const [activityUserId, setActivityUserId] = useState('')

  // Every admin request goes through here. An expired or invalid login (401) logs the user out once, in one place.
  const request: AdminRequest = useCallback(
    async <T,>(path: string, init?: RequestInit) => {
      try {
        return await adminRequest<T>(token, path, init)
      } catch (error) {
        if (error instanceof AdminRequestError && error.status === 401) {
          onSessionExpired()
        }
        throw error
      }
    },
    [token, onSessionExpired],
  )

  function openSection(next: Section) {
    setSection(next)
    setSelectedUserId(null)
  }

  function showPhotosOf(userId: string) {
    setPhotoOwnerId(userId)
    openSection('photos')
  }

  function showActivityOf(userId: string) {
    setActivityUserId(userId)
    openSection('activity')
  }

  return (
    <section className="admin-page">
      <h2 className="page-title">Administration</h2>

      <nav className="admin-tabs" aria-label="Administration sections">
        <button type="button" className={section === 'users' ? 'active' : ''} onClick={() => openSection('users')}>
          Users
        </button>
        <button type="button" className={section === 'photos' ? 'active' : ''} onClick={() => openSection('photos')}>
          Photos
        </button>
        <button type="button" className={section === 'activity' ? 'active' : ''} onClick={() => openSection('activity')}>
          Activity log
        </button>
      </nav>

      {section === 'users' && selectedUserId === null && (
        <AdminUsers
          request={request}
          search={userSearch}
          page={userPage}
          onSearchChange={setUserSearch}
          onPageChange={setUserPage}
          onOpenUser={setSelectedUserId}
        />
      )}

      {section === 'users' && selectedUserId !== null && (
        <AdminUserDetail
          key={selectedUserId}
          request={request}
          userId={selectedUserId}
          onBack={() => setSelectedUserId(null)}
          onShowPhotos={showPhotosOf}
          onShowActivity={showActivityOf}
        />
      )}

      {/* The key starts the list again with the new filter when a user's button sets it. */}
      {section === 'photos' && <AdminPhotos key={photoOwnerId} request={request} initialOwnerId={photoOwnerId} />}
      {section === 'activity' && <AdminActivityLog key={activityUserId} request={request} initialUserId={activityUserId} />}
    </section>
  )
}

export default AdminPage
