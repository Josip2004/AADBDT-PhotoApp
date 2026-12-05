import { packages } from './packages.ts'

interface PackagePickerProps {
  legend: string
  // The radio group's name; it must be unique on the page.
  name: string
  // '' means nothing is chosen yet.
  selected: string
  onChange: (packageName: string) => void
  // Packages not to offer, for example the current one on the Subscription page.
  exclude?: string
  disabled?: boolean
}

// The FREE / PRO / GOLD choice, used by Register, Subscription and the Google/GitHub registration.
// The descriptions come from packages.ts; the backend enforces the real limits.
function PackagePicker({ legend, name, selected, onChange, exclude, disabled = false }: PackagePickerProps) {
  return (
    <fieldset className="package-options" disabled={disabled}>
      <legend>{legend}</legend>
      {packages
        .filter((item) => item.name !== exclude)
        .map((item) => (
          <label
            key={item.name}
            className={`package-option package-${item.name.toLowerCase()} ${selected === item.name ? 'selected' : ''}`}
          >
            <input
              type="radio"
              name={name}
              value={item.name}
              checked={selected === item.name}
              onChange={() => onChange(item.name)}
            />
            <span>
              <strong>{item.name}</strong>
              <small>{item.description}</small>
            </span>
          </label>
        ))}
    </fieldset>
  )
}

export default PackagePicker
