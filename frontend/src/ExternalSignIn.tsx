import { useEffect, useEffectEvent, useRef, useState, type SubmitEvent } from 'react'
import { postExternal } from './externalAuth.ts'
import { externalMessages, type ExternalResult, type ExternalStatus } from './externalAuthStatus.ts'
import { CompletingState, EndedState, type SignInRequest, type SignInState } from './externalSignInStates.ts'
import PackagePicker from './PackagePicker.tsx'

// The one completion request of this page load. The backend sends the browser here exactly once per provider
// sign-in (?externalLogin=done, followed by a full page load), so one request per page load is right.
// Keeping it outside the component means React StrictMode, which mounts components twice during development,
// cannot send it twice: the second mount waits for the same request.
let completion: Promise<ExternalResult> | null = null

interface ExternalSignInProps {
  // The session generation (BrowserSession.currentGeneration), remembered when a request is sent.
  currentGeneration: () => number
  // A request answered with success: the browser already has the new session cookie. The app loads the user,
  // or removes the cookie again if the user logged in or out meanwhile (BrowserSession.finishExternalSignIn).
  onSignedIn: (startedIn: number) => void
  // Back to the login page.
  onLeave: () => void
}

// Shown after Google or GitHub sent the browser back with ?externalLogin=done.
// 1. POST complete: a returning user gets the session cookie (204) and is logged in.
// 2. Otherwise the backend names the next step: choose a package (new account) or enter the password of the
//    existing PhotoApp account with the same verified email (connect it). Nothing happens automatically.
// State pattern: this component is the context. The current step (externalSignInStates.ts) decides what a
// status means, which step comes next and what its form sends; the component keeps the requests and guards.
function ExternalSignIn({ currentGeneration, onSignedIn, onLeave }: ExternalSignInProps) {
  const [state, setState] = useState<SignInState>(() => new CompletingState())
  const [selectedPackage, setSelectedPackage] = useState('')
  // The password exists only here, while the linking form is shown, and is cleared after every submission.
  const [password, setPassword] = useState('')
  const [message, setMessage] = useState('')
  const [submitting, setSubmitting] = useState(false)
  // True after the user left this view: late answers are then ignored.
  const left = useRef(false)
  // Set at once on submit (state updates only arrive with the next render), so a fast double click sends one request.
  const busy = useRef(false)

  // Sends one request. A success is ALWAYS passed to the app, even after this view was left or unmounted: the
  // browser has already stored the session cookie from the answer, and ignoring it here would not remove it.
  // The .then is part of the request itself, so it runs exactly once per request (also for the shared completion).
  function postAndReport(endpoint: 'complete' | 'register' | 'link', body: object) {
    const startedIn = currentGeneration()
    return postExternal(endpoint, body).then((result) => {
      if (result.kind === 'signedIn') onSignedIn(startedIn)
      return result
    })
  }

  useEffect(() => {
    // Each mount has its own flag: in StrictMode the first (test) mount is cleaned up and must not use the answer.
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

  // Called from the effect above with the latest props and state, without making the effect run again.
  const startCompletion = useEffectEvent(() => postAndReport('complete', {}))
  const onCompletion = useEffectEvent((result: ExternalResult) => handleResult(result))

  async function handleResult(result: ExternalResult) {
    if (result.kind === 'network') {
      setState(new EndedState(externalMessages.network))
      return
    }

    // The session cookie is set and postAndReport has told the app, which loads the user and opens the gallery.
    // Until then the "Signing in" step is shown, without a form.
    if (result.kind === 'signedIn') {
      setState(new CompletingState())
      return
    }

    showStatus(result.status)
  }

  // Delegation: the current step chooses the next step and its message.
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
      // The server may have finished the operation, so the form is not offered again.
      setState(new EndedState(externalMessages.network))
      return
    }

    await handleResult(result)
  }

  // Delegation: the current step checks the input and names the request.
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

  // A request may already be on its way (sent from here, or the one the inProgress answer is about). Leaving
  // never cancels it, so the hint must not promise that nothing is created or connected.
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

  // EndedState: no form, only the message and the way back.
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

  // RegisterState or LinkState: one form; only the input differs.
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
