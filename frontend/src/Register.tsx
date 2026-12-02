import { useState, type SubmitEvent } from 'react'
import { API_BASE_URL } from './api.ts'
import { packages } from './packages.ts'

function Register() {
  const [email, setEmail] = useState('')
  const [password, setPassword] = useState('')
  const [confirmPassword, setConfirmPassword] = useState('')
  const [selectedPackage, setSelectedPackage] = useState('FREE')
  const [error, setError] = useState('')
  const [success, setSuccess] = useState('')
  const [submitting, setSubmitting] = useState(false)

  async function handleSubmit(event: SubmitEvent<HTMLFormElement>) {
    event.preventDefault()
    setError('')
    setSuccess('')

    if (!email || !password || !confirmPassword) {
      setError('Please fill in all fields.')
      return
    }

    if (!email.includes('@')) {
      setError('Please enter a valid email address.')
      return
    }

    if (password.length < 8) {
      setError('Password must be at least 8 characters long.')
      return
    }

    if (password !== confirmPassword) {
      setError('Passwords do not match.')
      return
    }

    setSubmitting(true)

    try {
      const response = await fetch(`${API_BASE_URL}/api/auth/register`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ email, password, package: selectedPackage }),
      })

      if (response.ok) {
        setSuccess('Registration successful. You can now log in.')
        setEmail('')
        setPassword('')
        setConfirmPassword('')
        setSelectedPackage('FREE')
        return
      }

      // For rejected registrations, the backend returns a list of readable messages.
      const data = response.status === 400 ? await response.json().catch(() => null) : null
      setError(Array.isArray(data) ? data.join(' ') : 'Registration failed. Please try again.')
    } catch {
      setError('Could not reach the server. Is the backend running?')
    } finally {
      setSubmitting(false)
    }
  }

  return (
    <form className="auth-form" onSubmit={handleSubmit} noValidate>
      <h2>Register</h2>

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
          autoComplete="new-password"
          value={password}
          onChange={(event) => setPassword(event.target.value)}
        />
      </label>

      <label>
        Confirm password
        <input
          type="password"
          autoComplete="new-password"
          value={confirmPassword}
          onChange={(event) => setConfirmPassword(event.target.value)}
        />
      </label>

      <fieldset className="package-options">
        <legend>Package</legend>
        {packages.map((item) => (
          <label
            key={item.name}
            className={`package-option package-${item.name.toLowerCase()} ${selectedPackage === item.name ? 'selected' : ''}`}
          >
            <input
              type="radio"
              name="package"
              value={item.name}
              checked={selectedPackage === item.name}
              onChange={() => setSelectedPackage(item.name)}
            />
            <span>
              <strong>{item.name}</strong>
              <small>{item.description}</small>
            </span>
          </label>
        ))}
      </fieldset>

      {error && <p className="error">{error}</p>}
      {success && <p className="success">{success}</p>}

      <button type="submit" disabled={submitting}>
        {submitting ? 'Registering...' : 'Register'}
      </button>
    </form>
  )
}

export default Register
