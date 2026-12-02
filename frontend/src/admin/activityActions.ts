// Readable names for the action values saved by the backend (ActivityActions.cs).
// Only the label is for people. Filters always send the original value, for example "photo.upload".
export const activityActions: { value: string; label: string }[] = [
  { value: 'auth.register', label: 'Register' },
  { value: 'auth.login', label: 'Log in' },
  { value: 'auth.me', label: 'Load own account' },
  { value: 'subscription.view', label: 'View subscription' },
  { value: 'subscription.change_request', label: 'Request package change' },
  { value: 'subscription.package_activated', label: 'Scheduled package activated' },
  { value: 'photo.gallery', label: 'View gallery' },
  { value: 'photo.search', label: 'Search photos' },
  { value: 'photo.upload', label: 'Upload photo' },
  { value: 'photo.edit', label: 'Edit own photo' },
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

// An action without a label (for example a newer backend) is shown with its original value.
export function getActionLabel(value: string) {
  return activityActions.find((action) => action.value === value)?.label ?? value
}
