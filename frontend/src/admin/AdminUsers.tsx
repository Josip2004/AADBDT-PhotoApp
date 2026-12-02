import { useEffect, useState, type SubmitEvent } from 'react'
import AdminPagination from './AdminPagination.tsx'
import { adminPageSize, errorText, type AdminPagedResult, type AdminRequest, type AdminUser } from './adminApi.ts'
import PackageBadge from './PackageBadge.tsx'

interface AdminUsersProps {
  request: AdminRequest
  search: string
  page: number
  onSearchChange: (search: string) => void
  onPageChange: (page: number) => void
  onOpenUser: (userId: string) => void
}

// The paginated user list with a search by email.
// The submitted search and page are kept by AdminPage, so they are still there after "Back to users".
function AdminUsers({ request, search, page, onSearchChange, onPageChange, onOpenUser }: AdminUsersProps) {
  const [searchText, setSearchText] = useState(search)
  const [result, setResult] = useState<AdminPagedResult<AdminUser> | null>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState('')

  useEffect(() => {
    // An older request must not overwrite the result of a newer one.
    let isCurrent = true
    const params = new URLSearchParams({ page: String(page), pageSize: String(adminPageSize) })

    if (search) {
      params.set('search', search)
    }

    async function loadUsers() {
      setLoading(true)
      setError('')

      try {
        const data = await request<AdminPagedResult<AdminUser>>(`/api/admin/users?${params}`)

        if (isCurrent) {
          setResult(data)
        }
      } catch (requestError) {
        if (isCurrent) {
          setResult(null)
          setError(errorText(requestError))
        }
      } finally {
        if (isCurrent) {
          setLoading(false)
        }
      }
    }

    loadUsers()

    return () => {
      isCurrent = false
    }
  }, [request, search, page])

  function handleSubmit(event: SubmitEvent<HTMLFormElement>) {
    event.preventDefault()
    onSearchChange(searchText.trim())
    onPageChange(1)
  }

  function handleClear() {
    setSearchText('')
    onSearchChange('')
    onPageChange(1)
  }

  return (
    <div>
      <form className="admin-filter-form" onSubmit={handleSubmit}>
        <label>
          Search by email
          <input type="search" placeholder="Part of an email" value={searchText} onChange={(event) => setSearchText(event.target.value)} />
        </label>
        <div className="search-actions">
          <button type="submit" disabled={loading}>
            Search
          </button>
          <button type="button" className="secondary-button" disabled={loading} onClick={handleClear}>
            Clear
          </button>
        </div>
      </form>

      {error && <p className="error">{error}</p>}
      {loading && !result && <p>Loading users...</p>}
      {result && result.items.length === 0 && <p className="search-message">{search ? 'No users match this search.' : 'There are no users yet.'}</p>}

      {result && result.items.length > 0 && (
        <>
          <p className="search-message">
            {result.totalCount} {result.totalCount === 1 ? 'user' : 'users'}
            {loading && ' (updating...)'}
          </p>

          <div className="admin-table-wrapper">
            <table className="admin-table">
              <thead>
                <tr>
                  <th scope="col">Email</th>
                  <th scope="col">Roles</th>
                  <th scope="col">Package</th>
                  <th scope="col">Pending change</th>
                  <th scope="col">
                    <span className="visually-hidden">Actions</span>
                  </th>
                </tr>
              </thead>
              <tbody>
                {result.items.map((user) => (
                  <tr key={user.id}>
                    <td className="admin-break">{user.email}</td>
                    <td>{user.roles.join(', ') || 'None'}</td>
                    <td>
                      <PackageBadge name={user.currentPackage} />
                    </td>
                    <td>{user.pendingPackage ? <PackageBadge name={user.pendingPackage} /> : <span className="admin-muted">None</span>}</td>
                    <td>
                      <button type="button" className="admin-small-button" onClick={() => onOpenUser(user.id)}>
                        Details
                      </button>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>

          <AdminPagination page={result.page} totalPages={result.totalPages} disabled={loading} label="User list pages" onPageChange={onPageChange} />
        </>
      )}
    </div>
  )
}

export default AdminUsers
