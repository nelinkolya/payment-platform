import { useApiHealth } from './useApiHealth'

export function ApiStatus() {
  const { isPending, isError } = useApiHealth()

  if (isPending) {
    return (
      <span className="api-status" data-state="pending">
        API: checking…
      </span>
    )
  }

  return isError ? (
    <span className="api-status" data-state="down">
      API: unavailable
    </span>
  ) : (
    <span className="api-status" data-state="ok">
      API: ready
    </span>
  )
}
