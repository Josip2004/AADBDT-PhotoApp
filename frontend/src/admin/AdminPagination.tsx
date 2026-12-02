interface AdminPaginationProps {
  page: number
  totalPages: number
  disabled: boolean
  label: string
  onPageChange: (page: number) => void
}

// Previous / Next buttons used under every admin list. Uses the same styles as the photo search.
function AdminPagination({ page, totalPages, disabled, label, onPageChange }: AdminPaginationProps) {
  if (totalPages <= 1) {
    return null
  }

  return (
    <nav className="pagination" aria-label={label}>
      <button type="button" className="secondary-button" disabled={disabled || page <= 1} onClick={() => onPageChange(page - 1)}>
        Previous
      </button>
      <span>
        Page {page} of {totalPages}
      </span>
      <button
        type="button"
        className="secondary-button"
        disabled={disabled || page >= totalPages}
        onClick={() => onPageChange(page + 1)}
      >
        Next
      </button>
    </nav>
  )
}

export default AdminPagination
