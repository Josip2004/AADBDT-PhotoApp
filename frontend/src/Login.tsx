import { useState, type SubmitEvent } from 'react'
import { loginWithPassword, networkErrorMessage } from './api.ts'
import ExternalProviderButtons from './ExternalProviderButtons.tsx'
import type { LoadOutcome } from './session.ts'

interface LoginProps {
  // Called after the server accepted the password and set the session cookie. The app loads the user through
  // GET /api/auth/me and shows them as logged in only when that worked (BrowserSession.loadSignedInUser).
  onSignedIn: () => Promise<LoadOutcome>
}

function Login({ onSignedIn }: LoginProps) {
  const [email, setEmail] = useState('')
  const [password, setPassword] = useState('')
  const [error, setError] = useState('')
  const [submitting, setSubmitting] = useState(false)

  async function handleSubmit(event: SubmitEvent<HTMLFormElement>) {
    event.preventDefault()
    setError('')

    if (!email || !password) {
      setError('Please enter your email and password.')
      return
    }

    setSubmitting(true)

    try {
      // A wrong password is answered with 401 here; it never counts as an expired session.
      const result = await loginWithPassword(email, password)

      if (result === 'invalid') {
        setError('Invalid email or password.')
        return
      }

      if (result === 'network') {
        setError(networkErrorMessage)
        return
      }

      if (result === 'failed') {
        setError('Login failed. Please try again.')
        return
      }

      // 'superseded': another sign-in finished meanwhile; the app shows what happened.
      if ((await onSignedIn()) === 'failed') {
        setError('Could not load your account. Please try again.')
      }
    } finally {
      setSubmitting(false)
    }
  }

  return (
    <form className="auth-form" onSubmit={handleSubmit} noValidate>
      <h2>Login</h2>

      <label>
        Email
        <input
          type="email"
          autoComplete="username"
          value={email}
          onChange={(event) => setEmail(event.target.value)}
        />
      </label>

      <label>
        Password
        <input
          type="password"
          autoComplete="current-password"
          value={password}
          onChange={(event) => setPassword(event.target.value)}
        />
      </label>

      {error && <p className="error">{error}</p>}

      <button type="submit" disabled={submitting}>
        {submitting ? 'Logging in...' : 'Login'}
      </button>

      <ExternalProviderButtons />
    </form>
  )
}

export default Login
