import { packages } from './packages.ts'

interface PackagePickerProps {
  legend: string
  name: string
  selected: string
  onChange: (packageName: string) => void
  exclude?: string
  disabled?: boolean
}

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
