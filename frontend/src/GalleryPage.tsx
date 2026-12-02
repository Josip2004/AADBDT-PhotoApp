import { useCallback, useState } from 'react'
import LatestPhotos from './LatestPhotos.tsx'
import PhotoModal from './PhotoModal.tsx'
import PhotoSearch from './PhotoSearch.tsx'
import type { Photo } from './photos.ts'

// The public gallery page: search, the latest photos and the full-size view they share.
interface GalleryPageProps {
  token: string
  // Called when an edit gets 401: the login expired or is no longer valid.
  onSessionExpired: () => void
}

function GalleryPage({ token, onSessionExpired }: GalleryPageProps) {
  const [openPhoto, setOpenPhoto] = useState<Photo | null>(null)
  // Goes up after each edit, so both photo lists load the new values.
  const [refreshVersion, setRefreshVersion] = useState(0)
  const closePhoto = useCallback(() => setOpenPhoto(null), [])
  const refreshPhotos = useCallback(() => setRefreshVersion((version) => version + 1), [])

  return (
    <>
      <PhotoSearch token={token} refreshVersion={refreshVersion} onOpenPhoto={setOpenPhoto} onEdited={refreshPhotos} onSessionExpired={onSessionExpired} />
      <LatestPhotos token={token} refreshVersion={refreshVersion} onOpenPhoto={setOpenPhoto} onEdited={refreshPhotos} onSessionExpired={onSessionExpired} />
      {openPhoto && <PhotoModal photo={openPhoto} onClose={closePhoto} />}
    </>
  )
}

export default GalleryPage
