function PackageBadge({ name }: { name: string }) {
  return <span className={`package-badge package-${name.toLowerCase()}`}>{name}</span>
}

export default PackageBadge
