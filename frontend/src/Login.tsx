import { useState, type SubmitEvent } from 'react'
import { loginWithPassword, networkErrorMessage } from './api.ts'
import ExternalProviderButtons from './ExternalProviderButtons.tsx'
import type { LoadOutcome } from './session.ts'

interface LoginProps {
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
