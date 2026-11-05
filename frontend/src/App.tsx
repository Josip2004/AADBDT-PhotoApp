import { useState } from 'react'
import './App.css'
import GalleryPage from './GalleryPage.tsx'
import Login from './Login.tsx'
import PhotoUpload from './PhotoUpload.tsx'
import Register from './Register.tsx'
import Subscription from './Subscription.tsx'

function App() {
  const [page, setPage] = useState('gallery')
  const [token, setToken] = useState('')
  const [user, setUser] = useState<{ email: string; roles: string[] } | null>(null)

  function handleLogin(accessToken: string, email: string, roles: string[]) {
    setToken(accessToken)
    setUser({ email, roles })
    setPage('gallery')
  }

  function handleLogout() {
    setToken('')
    setUser(null)
    setPage('gallery')
  }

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

        {page === 'login' && <Login onLogin={handleLogin} />}
        {page === 'register' && <Register />}
        {page === 'subscription' && token && <Subscription token={token} />}
        {page === 'upload' && token && <PhotoUpload token={token} />}
        {/* A new token restarts the page, so no results or Edit buttons remain from the previous user. */}
        {page === 'gallery' && <GalleryPage key={token} token={token} />}
      </main>
    </div>
  )
}

export default App
