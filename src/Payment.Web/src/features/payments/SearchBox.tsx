import { useEffect, useRef, useState } from 'react'
import { MAX_SEARCH_LENGTH } from './usePaymentFilters'

export const SEARCH_DEBOUNCE_MS = 300

interface Props {
  /** The search applied in the URL (the source of truth). */
  applied: string | undefined
  /** Applies a search; called at most once per pause in typing. */
  onSearch: (search: string | undefined) => void
}

/**
 * What the user is typing is local state; what is applied lives in the URL. Applying waits until typing pauses
 * for 300 ms, so "lopez" sends one request, not five. Requests for searches that are no longer wanted are
 * aborted by TanStack Query (their key loses its observer) and the server cancels their SQL (ADR 0011).
 */
export function SearchBox({ applied, onSearch }: Props) {
  const [text, setText] = useState(applied ?? '')
  // What this box last applied: a different `applied` comes from outside (back/forward, a shared link).
  const lastApplied = useRef(applied)

  useEffect(() => {
    if (applied !== lastApplied.current) {
      lastApplied.current = applied
      setText(applied ?? '')
    }
  }, [applied])

  useEffect(() => {
    const value = text.trim() || undefined
    if (value === lastApplied.current) return
    const timer = setTimeout(() => {
      lastApplied.current = value
      onSearch(value)
    }, SEARCH_DEBOUNCE_MS)
    return () => clearTimeout(timer)
  }, [text, onSearch])

  return (
    <label className="search">
      Search
      <input
        type="search"
        aria-label="Search payments"
        placeholder="Customer, obligation or transaction number"
        maxLength={MAX_SEARCH_LENGTH}
        value={text}
        onChange={(e) => setText(e.target.value)}
      />
    </label>
  )
}
