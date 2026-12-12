import { useCallback, useEffect, useState, useSyncExternalStore } from 'react'
import './App.css'
import AdminPage from './admin/AdminPage.tsx'
import ExternalSignIn from './ExternalSignIn.tsx'
import { addressWithoutExternalCallback, readExternalCallback } from './externalAuthStatus.ts'
import GalleryPage from './GalleryPage.tsx'
import Login from './Login.tsx'
import PhotoUpload from './PhotoUpload.tsx'
import Register from './Register.tsx'
import { BrowserSession, type CheckOutcome, type ExternalOutcome } from './session.ts'
import Subscription from './Subscription.tsx'

const externalCallback = readExternalCallback(window.location.search)

const session = new BrowserSession()

const sessionEndedMessage = 'Your session has expired or is no longer valid. Please log in again.'

const externalOutcomeMessages: Partial<Record<ExternalOutcome, string>> = {
  failed: 'Your sign-in finished, but your account could not be loaded. Please reload the page or log in again.',
  conflict:
    'A Google or GitHub sign-in finished after you had already logged in or out on this page. To be safe, you have been logged out. Please log in again.',
}

const signedInPages = ['upload', 'subscription', 'admin']

function App() {
  const { phase, user, identity, unavailableMessage, loggingOut, logoutError } = useSyncExternalStore(
    session.subscribe,
    session.getSnapshot,
  )
  const [page, setPage] = useState(externalCallback === 'done' ? 'external' : externalCallback ? 'login' : 'gallery')
  const [sessionMessage, setSessionMessage] = useState('')
  const [externalNotice, setExternalNotice] = useState(
    externalCallback === 'failed'
      ? 'Sign-in with Google or GitHub did not work. Please try again, or log in with your password.'
      : externalCallback === 'cancelled'
        ? 'Sign-in with Google or GitHub was cancelled.'
        : '',
  )
  const [galleryNotice, setGalleryNotice] = useState('')

  useEffect(() => {
    if (externalCallback) {
      window.history.replaceState(window.history.state, '', addressWithoutExternalCallback(window.location.href))
    }
  }, [])

  const afterStartupCheck = useCallback(() => {
    if (externalCallback === 'done' && session.getSnapshot().user) {
      setPage((current) => (current === 'external' ? 'gallery' : current))
      setGalleryNotice('You are already logged in, so the Google or GitHub sign-in was not used.')
    }
  }, [])

  const afterRetry = useCallback(() => {
    afterStartupCheck()
    if (!session.getSnapshot().user) {
      setPage((current) => (signedInPages.includes(current) ? 'gallery' : current))
    }
  }, [afterStartupCheck])

  useEffect(() => {
    let active = true
    void session.start().then(() => {
      if (active) afterStartupCheck()
    })
    return () => {
      active = false
    }
  }, [afterStartupCheck])

  const showCheckOutcome = useCallback((outcome: CheckOutcome) => {
    if (outcome === 'ended') {
      setSessionMessage(sessionEndedMessage)
      setPage('login')
    } else if (outcome === 'changed' && session.getSnapshot().user) {
      setPage((current) => (current === 'login' || current === 'register' || current === 'external' ? 'gallery' : current))
    }
  }, [])

  useEffect(() => {
    function handleVisible() {
      if (document.visibilityState === 'visible') {
        void session.recheck().then(showCheckOutcome)
      }
    }
    document.addEventListener('visibilitychange', handleVisible)
    return () => document.removeEventListener('visibilitychange', handleVisible)
  }, [showCheckOutcome])

  const handleSessionExpired = useCallback(() => {
    void session.confirmExpired().then(showCheckOutcome)
  }, [showCheckOutcome])

  const isAdmin = user?.roles.includes('Admin') ?? false

  function openGalleryAsSignedIn() {
    setSessionMessage('')
    setExternalNotice('')
    setGalleryNotice('')
    setPage('gallery')
  }

  async function handlePasswordSignIn() {
    const outcome = await session.loadSignedInUser()
    if (outcome === 'loaded') openGalleryAsSignedIn()
    return outcome
  }

  async function handleExternalSignedIn(startedIn: number) {
    const outcome = await session.finishExternalSignIn(startedIn)

    if (outcome === 'signedIn') {
      openGalleryAsSignedIn()
      return
    }

    const message = externalOutcomeMessages[outcome]
    if (message) {
      setExternalNotice('')
      setSessionMessage(message)
      setPage('login')
    }
  }

  async function handleLogout() {
    if (await session.logout()) {
      setPage('gallery')
    }
  }

  if (phase !== 'ready') {
    return (
      <div className="app">
        <header className="header">
          <div className="header-content">
            <h1 className="brand">PhotoApp</h1>
          </div>
        </header>
        <main className="content">
          {phase === 'checking' ? (
            <p role="status" aria-busy="true">
              Checking your login...
            </p>
          ) : (
            <div className="session-unavailable">
              <p className="error" role="alert">
                {unavailableMessage}
              </p>
              <button type="button" onClick={() => void session.retry().then(afterRetry)}>
                Retry
              </button>
            </div>
          )}
        </main>
      </div>
    )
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
            {user ? (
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
                <button onClick={() => void handleLogout()} disabled={loggingOut}>
                  {loggingOut ? 'Logging out...' : 'Logout'}
                </button>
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
        {user && logoutError && (
          <p className="error session-message" role="alert">
            {logoutError}
          </p>
        )}

        {page === 'login' && sessionMessage && <p className="error session-message">{sessionMessage}</p>}
        {page === 'login' && externalNotice && (
          <p className={`${externalCallback === 'failed' ? 'error' : 'notice'} session-message`} role="status">
            {externalNotice}
          </p>
        )}
        {page === 'gallery' && galleryNotice && (
          <p className="notice session-message" role="status">
            {galleryNotice}
          </p>
        )}
        {page === 'external' && !user && (
          <ExternalSignIn
            currentGeneration={() => session.currentGeneration()}
            onSignedIn={(startedIn) => void handleExternalSignedIn(startedIn)}
            onLeave={() => setPage('login')}
          />
        )}
        {page === 'login' && !user && <Login onSignedIn={handlePasswordSignIn} />}
        {page === 'register' && !user && <Register />}
        {page === 'subscription' && user && <Subscription key={identity} onSessionExpired={handleSessionExpired} />}
        {page === 'upload' && user && <PhotoUpload key={identity} onSessionExpired={handleSessionExpired} />}
        {page === 'admin' && user && isAdmin && <AdminPage key={identity} onSessionExpired={handleSessionExpired} />}
        {page === 'gallery' && <GalleryPage key={identity} onSessionExpired={handleSessionExpired} />}
      </main>
    </div>
  )
}

export default App
