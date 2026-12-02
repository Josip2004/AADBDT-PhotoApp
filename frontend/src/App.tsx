import { useCallback, useState } from 'react'
import './App.css'
import AdminPage from './admin/AdminPage.tsx'
import GalleryPage from './GalleryPage.tsx'
import Login from './Login.tsx'
import PhotoUpload from './PhotoUpload.tsx'
import Register from './Register.tsx'
import Subscription from './Subscription.tsx'

function App() {
  const [page, setPage] = useState('gallery')
  const [token, setToken] = useState('')
  const [user, setUser] = useState<{ email: string; roles: string[] } | null>(null)
  // Shown on the login page after the session ended, for example because the token expired.
  const [sessionMessage, setSessionMessage] = useState('')

  // The roles come from /api/auth/me after login. They only decide what is shown here;
  // the backend checks the Admin role again on every admin request.
  const isAdmin = user?.roles.includes('Admin') ?? false

  function handleLogin(accessToken: string, email: string, roles: string[]) {
    setToken(accessToken)
    setUser({ email, roles })
    setSessionMessage('')
    setPage('gallery')
  }

  function handleLogout() {
    setToken('')
    setUser(null)
    setPage('gallery')
  }

  // Called by every logged-in page when the backend answers 401 to a request with the token:
  // the token expired or is no longer valid. A 403 (logged in, but not allowed) never logs out.
  const handleSessionExpired = useCallback(() => {
    setToken('')
    setUser(null)
    setSessionMessage('Your session has expired or is no longer valid. Please log in again.')
    setPage('login')
  }, [])

  return (
    <div className="app">
      <header className="header">
        <div className="header-content">
          <h1 className="brand">PhotoApp</h1>

          <nav className="nav">
            <button className={page === 'gallery' ? 'active' : ''} onClick={() => setPage('gallery')}>
              Gallery
            </button>
            {token ? (
              <>
                <button className={page === 'upload' ? 'active' : ''} onClick={() => setPage('upload')}>
                  Upload
                </button>
                <button className={page === 'subscription' ? 'active' : ''} onClick={() => setPage('subscription')}>
                  Subscription
                </button>
                {isAdmin && (
                  <button className={page === 'admin' ? 'active' : ''} onClick={() => setPage('admin')}>
                    Admin
                  </button>
                )}
                <button onClick={handleLogout}>Logout</button>
              </>
            ) : (
              <>
                <button className={page === 'login' ? 'active' : ''} onClick={() => setPage('login')}>
                  Login
                </button>
                <button className={page === 'register' ? 'active' : ''} onClick={() => setPage('register')}>
                  Register
                </button>
              </>
            )}
          </nav>
        </div>
      </header>

      <main className="content">
        {user && (
          <p className="user-info">
            Logged in as <strong>{user.email}</strong> (Roles: {user.roles.join(', ')})
          </p>
        )}

        {page === 'login' && sessionMessage && <p className="error session-message">{sessionMessage}</p>}
        {page === 'login' && <Login onLogin={handleLogin} />}
        {page === 'register' && <Register />}
        {page === 'subscription' && token && <Subscription token={token} onSessionExpired={handleSessionExpired} />}
        {page === 'upload' && token && <PhotoUpload token={token} onSessionExpired={handleSessionExpired} />}
        {/* Only rendered for administrators. Anyone else never gets the admin page, even by changing the page value. */}
        {page === 'admin' && token && isAdmin && <AdminPage key={token} token={token} onSessionExpired={handleSessionExpired} />}
        {/* A new token restarts the page, so no results or Edit buttons remain from the previous user. */}
        {page === 'gallery' && <GalleryPage key={token} token={token} onSessionExpired={handleSessionExpired} />}
      </main>
    </div>
  )
}

export default App
