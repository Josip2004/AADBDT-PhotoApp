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

// Read once when the app starts: after Google or GitHub, the backend sends the browser to
// /?externalLogin=done, failed or cancelled. Reading does not change the address (that happens in an effect).
const externalCallback = readExternalCallback(window.location.search)

// One session per page load. The login itself is the HttpOnly session cookie; see session.ts.
const session = new BrowserSession()

const sessionEndedMessage = 'Your session has expired or is no longer valid. Please log in again.'

// Messages after a Google/GitHub sign-in that finished, but could not be used as it was (session.ts explains why).
// conflictUnresolved has no message here: the session is then in the safe unavailable state, which shows its own.
const externalOutcomeMessages: Partial<Record<ExternalOutcome, string>> = {
  failed: 'Your sign-in finished, but your account could not be loaded. Please reload the page or log in again.',
  conflict:
    'A Google or GitHub sign-in finished after you had already logged in or out on this page. To be safe, you have been logged out. Please log in again.',
}

// Pages that need a login; after the session ended through Retry, the gallery is shown instead.
const signedInPages = ['upload', 'subscription', 'admin']

function App() {
  const { phase, user, identity, unavailableMessage, loggingOut, logoutError } = useSyncExternalStore(
    session.subscribe,
    session.getSnapshot,
  )
  const [page, setPage] = useState(externalCallback === 'done' ? 'external' : externalCallback ? 'login' : 'gallery')
  // Shown on the login page after the session ended, for example because it expired.
  const [sessionMessage, setSessionMessage] = useState('')
  // Shown on the login page after a failed or cancelled Google/GitHub sign-in.
  const [externalNotice, setExternalNotice] = useState(
    externalCallback === 'failed'
      ? 'Sign-in with Google or GitHub did not work. Please try again, or log in with your password.'
      : externalCallback === 'cancelled'
        ? 'Sign-in with Google or GitHub was cancelled.'
        : '',
  )
  // Shown on the gallery when Google/GitHub sent the browser back while someone was already logged in.
  const [galleryNotice, setGalleryNotice] = useState('')

  // Remove ?externalLogin=... from the address without reloading; other parameters and the #hash stay.
  // Safe to run twice (StrictMode): the second time there is nothing to remove.
  useEffect(() => {
    if (externalCallback) {
      window.history.replaceState(window.history.state, '', addressWithoutExternalCallback(window.location.href))
    }
  }, [])

  // After the startup check: if someone is already logged in when Google/GitHub sends the browser back, the
  // completion request is NOT sent (it would replace the current session cookie). The current session stays.
  const afterStartupCheck = useCallback(() => {
    if (externalCallback === 'done' && session.getSnapshot().user) {
      setPage((current) => (current === 'external' ? 'gallery' : current))
      setGalleryNotice('You are already logged in, so the Google or GitHub sign-in was not used.')
    }
  }, [])

  // After Retry on the unavailable screen (the startup check again, or a pending logout/cleanup and then the check).
  const afterRetry = useCallback(() => {
    afterStartupCheck()
    if (!session.getSnapshot().user) {
      setPage((current) => (signedInPages.includes(current) ? 'gallery' : current))
    }
  }, [afterStartupCheck])

  // Restore the session when the app starts: GET /api/auth/me with the cookie. StrictMode runs this twice; both
  // runs share one request (BrowserSession.start), and only the mounted run reacts to it.
  useEffect(() => {
    let active = true
    void session.start().then(() => {
      if (active) afterStartupCheck()
    })
    return () => {
      active = false
    }
  }, [afterStartupCheck])

  // What a session check found: the session ended (log out with a message), or another user is logged in now.
  const showCheckOutcome = useCallback((outcome: CheckOutcome) => {
    if (outcome === 'ended') {
      setSessionMessage(sessionEndedMessage)
      setPage('login')
    } else if (outcome === 'changed' && session.getSnapshot().user) {
      setPage((current) => (current === 'login' || current === 'register' || current === 'external' ? 'gallery' : current))
    }
  }, [])

  // When the tab becomes visible again, check whether the session is still the same (see BrowserSession.recheck).
  useEffect(() => {
    function handleVisible() {
      if (document.visibilityState === 'visible') {
        void session.recheck().then(showCheckOutcome)
      }
    }
    document.addEventListener('visibilitychange', handleVisible)
    return () => document.removeEventListener('visibilitychange', handleVisible)
  }, [showCheckOutcome])

  // Called by every page when the backend answers 401 to a request that needs a login. The session is checked once
  // more before logging out (BrowserSession.confirmExpired). A 403 (logged in, but not allowed) never logs out.
  const handleSessionExpired = useCallback(() => {
    void session.confirmExpired().then(showCheckOutcome)
  }, [showCheckOutcome])

  // The roles come from /api/auth/me. They only decide what is shown here;
  // the backend checks the Admin role again on every admin request.
  const isAdmin = user?.roles.includes('Admin') ?? false

  function openGalleryAsSignedIn() {
    setSessionMessage('')
    setExternalNotice('')
    setGalleryNotice('')
    setPage('gallery')
  }

  // The password login: the server set the cookie; load the user before showing them as logged in.
  async function handlePasswordSignIn() {
    const outcome = await session.loadSignedInUser()
    if (outcome === 'loaded') openGalleryAsSignedIn()
    return outcome
  }

  // A Google/GitHub request answered with success (also a late answer after the user left that page).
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

  // Only after the server confirmed the logout. A second click while it runs sends nothing (BrowserSession.logout).
  async function handleLogout() {
    if (await session.logout()) {
      setPage('gallery')
    }
  }

  if (phase !== 'ready') {
    // Nothing is shown as logged in or logged out until the server answered.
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
        {/* The key is the signed-in identity: a new user starts every page again, so no results, forms or
            Edit/Delete buttons remain from the previous user. */}
        {page === 'subscription' && user && <Subscription key={identity} onSessionExpired={handleSessionExpired} />}
        {page === 'upload' && user && <PhotoUpload key={identity} onSessionExpired={handleSessionExpired} />}
        {/* Only rendered for administrators. Anyone else never gets the admin page, even by changing the page value. */}
        {page === 'admin' && user && isAdmin && <AdminPage key={identity} onSessionExpired={handleSessionExpired} />}
        {page === 'gallery' && <GalleryPage key={identity} onSessionExpired={handleSessionExpired} />}
      </main>
    </div>
  )
}

export default App
