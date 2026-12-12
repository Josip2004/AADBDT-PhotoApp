export type DeleteStep = 'idle' | 'confirming' | 'deleting'

export type DeleteOutcome = 'deleted' | 'sessionExpired' | 'failed'

export const deleteConfirmText = 'Delete this photo permanently? Its image file is removed too. This cannot be undone.'
export const deleteFailedText = 'The photo could not be deleted. Please try again.'
export const deleteNetworkText = 'Could not reach the server. Please try again.'

export function canDeletePhoto(photo: { isOwner: boolean }) {
  return photo.isOwner
}

export function canSendDelete(step: DeleteStep) {
  return step === 'confirming'
}

export function deleteOutcome(status: number): DeleteOutcome {
  if (status === 204 || status === 404) {
    return 'deleted'
  }

  if (status === 401) {
    return 'sessionExpired'
  }

  return 'failed'
}
