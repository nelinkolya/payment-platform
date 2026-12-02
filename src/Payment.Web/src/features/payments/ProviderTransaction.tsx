import { useEffect, useState } from 'react'

/**
 * The provider's transaction number: what a customer sees on a bank statement and quotes to support, and what
 * the payments search finds exactly. Shortened on screen to its last 12 characters (full number in the tooltip
 * and selectable as one word), with a button that copies the full number.
 *
 * No number yet ("—"): the provider has not registered the payment (still being submitted, refused before it
 * got one, or an unknown outcome still being reconciled).
 */
export function ProviderTransaction({ id }: { id: string | null }) {
  const [copy, setCopy] = useState<'idle' | 'copied' | 'failed'>('idle')

  // The confirmation goes back to "Copy" after a moment; cleared on unmount.
  useEffect(() => {
    if (copy === 'idle') return
    const timer = setTimeout(() => setCopy('idle'), 1500)
    return () => clearTimeout(timer)
  }, [copy])

  if (!id)
    return (
      <span className="muted" title="The provider has not registered this payment yet">
        —
      </span>
    )

  // The end of the number: the provider's ids are UUID v7, whose first characters encode the creation time
  // (alike for payments made close together); the last 12 are random, so they tell rows apart.
  const short = id.length > 13 ? `…${id.slice(-12)}` : id

  async function copyId() {
    try {
      await navigator.clipboard.writeText(id!)
      setCopy('copied')
    } catch {
      // No clipboard access (permission denied, insecure context): the number stays selectable by hand.
      setCopy('failed')
    }
  }

  return (
    <span className="transaction">
      <code title={id}>{short}</code>
      <button
        type="button"
        className="copy"
        aria-label={`Copy provider transaction number ${id}`}
        onClick={() => void copyId()}
      >
        {copy === 'copied' ? 'Copied' : copy === 'failed' ? 'Copy failed' : 'Copy'}
      </button>
    </span>
  )
}
