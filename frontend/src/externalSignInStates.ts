// State pattern for the Google/GitHub sign-in page (ExternalSignIn.tsx is the context).
// Each step of the sign-in is its own class: it decides what a server status means for it, which step comes
// next, what its form checks and sends, and which texts it shows.
import { externalMessages, isRetryableOnForm, type ExternalStatus } from './externalAuthStatus.ts'

export type RegisterBody = { package: string }
export type LinkBody = { password: string }

export type SignInRequest = { endpoint: 'register'; body: RegisterBody } | { endpoint: 'link'; body: LinkBody }

// What the user entered on the form.
export type FormInput = { package: string; password: string }

// The result of submitting: a request to send, a message for wrong input, or nothing (no form in this step).
export type SubmitResult = SignInRequest | { error: string } | null

// The next step and the message to show with it.
export type Transition = { state: SignInState; message: string }

// What a form step shows besides its title and text.
export type FormView = {
  input: 'package' | 'password'
  submitLabel: string
  busyLabel: string
  // Before anything was sent: going back does nothing.
  idleHint: string
  // A request is on its way: going back does not cancel it.
  pendingHint: string
}

export abstract class SignInState {
  abstract readonly title: string
  abstract readonly text: string
  readonly form: FormView | null = null

  abstract onStatus(status: ExternalStatus): Transition

  submit(_input: FormInput): SubmitResult {
    return null
  }
}

// The steps every state moves to for a status it does not handle itself.
function nextStep(status: ExternalStatus): Transition {
  if (status === 'registrationRequired') return { state: new RegisterState(), message: '' }
  if (status === 'linkRequired') return { state: new LinkState(), message: '' }
  return { state: new EndedState(externalMessages[status]), message: '' }
}

// Waiting for the answer to POST complete. There is no form yet, so even a retryable status ends the sign-in.
export class CompletingState extends SignInState {
  readonly title = 'Signing in'
  readonly text = 'Finishing your sign-in...'

  onStatus(status: ExternalStatus): Transition {
    return nextStep(status)
  }
}

// A new account: the user chooses a package.
export class RegisterState extends SignInState {
  readonly title = 'Complete registration'
  readonly text = 'There is no PhotoApp account for this email yet. Choose a package to create one.'
  readonly form: FormView = {
    input: 'package',
    submitLabel: 'Create account',
    busyLabel: 'Creating account...',
    idleHint:
      'Going back before you select Create account does not create an account. You can sign in with Google or GitHub again later.',
    pendingHint:
      'Your request has already been sent. Leaving does not cancel it, so the account may still be created. Sign in with Google or GitHub again to see the result.',
  }

  onStatus(status: ExternalStatus): Transition {
    // Wrong package, or another request is running: the same form, with a message.
    if (isRetryableOnForm(status)) return { state: this, message: externalMessages[status] }
    return nextStep(status)
  }

  submit(input: FormInput): SubmitResult {
    if (!input.package) return { error: 'Please choose a package.' }
    return { endpoint: 'register', body: { package: input.package } }
  }
}

// An existing PhotoApp account with the same email: the user enters its password to connect it.
export class LinkState extends SignInState {
  readonly title = 'Connect your account'
  readonly text =
    'A PhotoApp account already uses the verified email address from your provider. To connect them, enter the password of that PhotoApp account. Your roles and package stay as they are.'
  readonly form: FormView = {
    input: 'password',
    submitLabel: 'Connect and log in',
    busyLabel: 'Connecting...',
    idleHint:
      'Going back before you select Connect and log in does not connect anything. You can sign in with Google or GitHub again later.',
    pendingHint:
      'Your request has already been sent. Leaving does not cancel it, so the accounts may still be connected. Sign in with Google or GitHub again to see the result.',
  }

  onStatus(status: ExternalStatus): Transition {
    // Wrong password, or another request is running: the same form, with a message.
    if (isRetryableOnForm(status)) return { state: this, message: externalMessages[status] }
    return nextStep(status)
  }

  submit(input: FormInput): SubmitResult {
    if (!input.password) return { error: 'Please enter your PhotoApp password.' }
    return { endpoint: 'link', body: { password: input.password } }
  }
}

// The end of this sign-in: only a message and the way back to the login page.
export class EndedState extends SignInState {
  readonly title = 'Sign-in not completed'
  readonly text: string

  constructor(message: string) {
    super()
    this.text = message
  }

  onStatus(): Transition {
    return { state: this, message: '' }
  }
}
