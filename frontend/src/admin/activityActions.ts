// Readable names for the action values saved by the backend (ActivityActions.cs).
// Only the label is for people. Filters always send the original value, for example "photo.upload".
export const activityActions: { value: string; label: string }[] = [
  { value: 'auth.register', label: 'Register' },
  { value: 'auth.login', label: 'Log in' },
  { value: 'auth.me', label: 'Load own account' },
  { value: 'auth.logout', label: 'Log out' },
  { value: 'auth.external_login', label: 'Google/GitHub sign-in' },
  { value: 'auth.external_register', label: 'Google/GitHub registration' },
  { value: 'auth.external_link', label: 'Connect Google/GitHub to account' },
  { value: 'auth.external_failed', label: 'Google/GitHub sign-in failed or cancelled' },
  { value: 'subscription.view', label: 'View subscription' },
  { value: 'subscription.change_request', label: 'Request package change' },
  { value: 'subscription.package_activated', label: 'Scheduled package activated' },
  { value: 'photo.gallery', label: 'View gallery' },
  { value: 'photo.search', label: 'Search photos' },
  { value: 'photo.upload', label: 'Upload photo' },
  { value: 'photo.edit', label: 'Edit own photo' },
  { value: 'photo.delete', label: 'Delete own photo' },
  { value: 'photo.image', label: 'Load full-size image' },
  { value: 'photo.thumbnail', label: 'Load thumbnail' },
  { value: 'photo.download_original', label: 'Download original' },
  { value: 'photo.download_processed', label: 'Download processed image' },
  { value: 'admin.users.list', label: 'Admin: list users' },
  { value: 'admin.users.view', label: 'Admin: view user' },
  { value: 'admin.users.statistics', label: 'Admin: view user statistics' },
  { value: 'admin.users.update', label: 'Admin: change user email' },
  { value: 'admin.users.package_change', label: 'Admin: change package' },
  { value: 'admin.photos.list', label: 'Admin: list photos' },
  { value: 'admin.photos.edit', label: 'Admin: edit photo' },
  { value: 'admin.photos.delete', label: 'Admin: delete photo' },
  { value: 'admin.activities.list', label: 'Admin: view activity log' },
]

export const actorRoles = ['Anonymous', 'User', 'Admin', 'System']

// The Result column. A Google/GitHub step that only named the next step (for example "registration required")
// is saved as not successful with an HTTP 2xx status: it is neither a completed login nor an error.
export const resultClasses: Record<string, string> = {
  Success: 'result-ok',
  'Not completed': 'result-pending',
  Failed: 'result-failed',
}

export function getResultLabel(activity: { action: string; isSuccessful: boolean; statusCode: number }) {
  if (activity.isSuccessful) return 'Success'
  const isExternalStep = activity.action.startsWith('auth.external_') && activity.action !== 'auth.external_failed'
  return isExternalStep && activity.statusCode >= 200 && activity.statusCode < 300 ? 'Not completed' : 'Failed'
}

// An action without a label (for example a newer backend) is shown with its original value.
export function getActionLabel(value: string) {
  return activityActions.find((action) => action.value === value)?.label ?? value
}
