import { useLocation } from 'react-router'

/** Shows the current URL so tests can assert on search params. */
export function LocationProbe() {
  const location = useLocation()
  return <output data-testid="location">{location.pathname + location.search}</output>
}
