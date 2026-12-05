// The owner deletes their own photo from a PhotoCard (DELETE /api/photos/{id}).
// This file has no React and no browser code, so its rules can be tested with Node (tests/frontend/photo-delete.test.mjs).

// idle: Edit and Delete are shown. confirming: the user must confirm. deleting: the request is running.
export type DeleteStep = 'idle' | 'confirming' | 'deleting'

// What the card does with the answer.
export type DeleteOutcome = 'deleted' | 'sessionExpired' | 'failed'

export const deleteConfirmText = 'Delete this photo permanently? Its image file is removed too. This cannot be undone.'
export const deleteFailedText = 'The photo could not be deleted. Please try again.'
export const deleteNetworkText = 'Could not reach the server. Please try again.'

// Only the owner sees Delete. isOwner is calculated by the backend from the session cookie;
// the backend checks the owner again when the photo is deleted.
export function canDeletePhoto(photo: { isOwner: boolean }) {
  return photo.isOwner
}

// The request is sent only after the user confirmed, and not again while it is running.
export function canSendDelete(step: DeleteStep) {
  return step === 'confirming'
}

export function deleteOutcome(status: number): DeleteOutcome {
  // 404: the photo is already gone, for example an administrator deleted it at the same moment.
  // For the user the result is the same, so the photo is removed from the page.
  if (status === 204 || status === 404) {
    return 'deleted'
  }

  if (status === 401) {
    return 'sessionExpired'
  }

  return 'failed'
}
