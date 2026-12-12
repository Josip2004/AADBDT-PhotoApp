import { useEffect, useEffectEvent, useRef, useState, type SubmitEvent } from 'react'
import { postExternal } from './externalAuth.ts'
import { externalMessages, type ExternalResult, type ExternalStatus } from './externalAuthStatus.ts'
import { CompletingState, EndedState, type SignInRequest, type SignInState } from './externalSignInStates.ts'
import PackagePicker from './PackagePicker.tsx'

let completion: Promise<ExternalResult> | null = null

interface ExternalSignInProps {
  currentGeneration: () => number
  onSignedIn: (startedIn: number) => void
  onLeave: () => void
}

function ExternalSignIn({ currentGeneration, onSignedIn, onLeave }: ExternalSignInProps) {
  const [state, setState] = useState<SignInState>(() => new CompletingState())
  const [selectedPackage, setSelectedPackage] = useState('')
  const [password, setPassword] = useState('')
  const [message, setMessage] = useState('')
  const [submitting, setSubmitting] = useState(false)
  const left = useRef(false)
  const busy = useRef(false)

  function postAndReport(endpoint: 'complete' | 'register' | 'link', body: object) {
    const startedIn = currentGeneration()
    return postExternal(endpoint, body).then((result) => {
      if (result.kind === 'signedIn') onSignedIn(startedIn)
      return result
    })
  }

  useEffect(() => {
    let active = true
    left.current = false
    completion ??= startCompletion()
    completion.then((result) => {
      if (active && !left.current) void onCompletion(result)
    })
    return () => {
      active = false
      left.current = true
    }
  }, [])

  const startCompletion = useEffectEvent(() => postAndReport('complete', {}))
  const onCompletion = useEffectEvent((result: ExternalResult) => handleResult(result))

  async function handleResult(result: ExternalResult) {
    if (result.kind === 'network') {
      setState(new EndedState(externalMessages.network))
      return
    }

    if (result.kind === 'signedIn') {
      setState(new CompletingState())
      return
    }

    showStatus(result.status)
  }

  function showStatus(status: ExternalStatus) {
    const next = state.onStatus(status)
    setState(next.state)
    setMessage(next.message)
  }

  async function send(request: SignInRequest) {
    if (busy.current) return
    busy.current = true
    setSubmitting(true)
    setMessage('')

    const result = await postAndReport(request.endpoint, request.body)
    setPassword('')
    busy.current = false

    if (left.current) return
    setSubmitting(false)

    if (result.kind === 'network') {
      setState(new EndedState(externalMessages.network))
      return
    }

    await handleResult(result)
  }

  function handleSubmit(event: SubmitEvent<HTMLFormElement>) {
    event.preventDefault()

    const result = state.submit({ package: selectedPackage, password })
    if (result === null) return

    if ('error' in result) {
      setMessage(result.error)
      return
    }

    void send(result)
  }

  function leave() {
    setPassword('')
    left.current = true
    onLeave()
  }

  const requestPending = submitting || message === externalMessages.inProgress

  const backButton = (
    <button type="button" className="secondary-button" onClick={leave} disabled={submitting}>
      Back to login
    </button>
  )

  if (state instanceof CompletingState) {
    return (
      <div className="auth-form external-signin" aria-busy="true">
        <h2>{state.title}</h2>
        <p role="status">{state.text}</p>
      </div>
    )
  }

  const form = state.form

  if (!form) {
    return (
      <div className="auth-form external-signin">
        <h2>{state.title}</h2>
        <p className="error" role="alert">
          {state.text}
        </p>
        {backButton}
      </div>
    )
  }

  const inputFilled = form.input === 'package' ? selectedPackage !== '' : password !== ''

  return (
    <form className="auth-form external-signin" onSubmit={handleSubmit} noValidate>
      <h2>{state.title}</h2>
      <p>{state.text}</p>

      {form.input === 'package' ? (
        <PackagePicker
          legend="Package"
          name="externalPackage"
          selected={selectedPackage}
          onChange={setSelectedPackage}
          disabled={submitting}
        />
      ) : (
        <label>
          PhotoApp password
          <input
            type="password"
            autoComplete="current-password"
            value={password}
            disabled={submitting}
            onChange={(event) => setPassword(event.target.value)}
          />
        </label>
      )}

      {message && (
        <p className="error" role="alert">
          {message}
        </p>
      )}

      <button type="submit" disabled={submitting || !inputFilled}>
        {submitting ? form.busyLabel : form.submitLabel}
      </button>
      {backButton}
      <p className="hint">{requestPending ? form.pendingHint : form.idleHint}</p>
    </form>
  )
}

export default ExternalSignIn
