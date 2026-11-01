import { useEffect, useState } from 'react'
import './App.css'

interface Photo {
  id: number
  description: string
  author: string
}

function App() {
  const [photos, setPhotos] = useState<Photo[]>([])
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')

  useEffect(() => {
    fetch('http://localhost:5021/api/photos')
      .then((response) => {
        if (!response.ok) {
          throw new Error('Request failed')
        }
        return response.json()
      })
      .then((data: Photo[]) => {
        setPhotos(data)
        setLoading(false)
      })
      .catch(() => {
        setError('Could not load photos. Is the backend running?')
        setLoading(false)
      })
  }, [])

  return (
    <div className="app">
      <h1>PhotoApp</h1>

      {loading && <p>Loading photos...</p>}
      {error && <p className="error">{error}</p>}

      {!loading && !error && (
        <div className="photo-list">
          {photos.map((photo) => (
            <div className="photo-card" key={photo.id}>
              <p className="description">{photo.description}</p>
              <p className="author">by {photo.author}</p>
            </div>
          ))}
        </div>
      )}
    </div>
  )
}

export default App
