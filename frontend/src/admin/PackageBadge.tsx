// The coloured package label, with the same styles as on the Subscription page.
function PackageBadge({ name }: { name: string }) {
  return <span className={`package-badge package-${name.toLowerCase()}`}>{name}</span>
}

export default PackageBadge
