import { useEffect, useId, useRef, useState } from 'react'

type CopyStatus = 'idle' | 'copied' | 'failed'

const STATUS_TEXT: Record<CopyStatus, string> = {
  idle: '',
  copied: 'Copied',
  failed: 'Copy failed',
}

/**
 * The provider's transaction number: what a customer sees on a bank statement and quotes to support, and what
 * the payments search finds exactly (the whole number only).
 *
 * - The whole number is in the page, shortened only visually from the left (the provider's ids are UUID v7,
 *   whose beginning is a timestamp alike for nearby payments; the end tells rows apart). So selecting it by hand,
 *   when the clipboard is refused, copies the whole number too; the tooltip shows it as well.
 * - A copy icon button writes the whole number to the clipboard. The result is shown by its icon (a check
 *   mark or a cross) and tooltip, and announced through a live region; the button's name stays the same.
 * - No number yet ("—"): the provider has not registered the payment (still being submitted, refused before it
 *   got one, or an unknown outcome still being reconciled).
 */
export function ProviderTransaction({ id }: { id: string | null }) {
  // Every click is its own attempt (n): its result restarts the timer, and a result of an older click that
  // arrives later is ignored.
  const [copy, setCopy] = useState<{ status: CopyStatus; n: number }>({ status: 'idle', n: 0 })
  const latest = useRef(0)
  const numberId = useId()

  // The result goes back to "Copy" after a moment; cleared on unmount and on a newer click.
  useEffect(() => {
    if (copy.status === 'idle') return
    const timer = setTimeout(() => setCopy((c) => ({ ...c, status: 'idle' })), 1500)
    return () => clearTimeout(timer)
  }, [copy])

  if (!id)
    return (
      <span className="muted" title="The provider has not registered this payment yet">
        —
      </span>
    )

  async function copyId(number: string) {
    const n = ++latest.current
    let status: CopyStatus
    try {
      await navigator.clipboard.writeText(number)
      status = 'copied'
    } catch {
      // No clipboard access (permission denied, insecure context): the number stays selectable by hand.
      status = 'failed'
    }
    if (n === latest.current) setCopy({ status, n })
  }

  return (
    <span className="transaction">
      <code id={numberId} title={id}>
        {/* The box is right-to-left only to cut from the left; the number itself stays left-to-right. */}
        <span dir="ltr">{id}</span>
      </code>
      <button
        type="button"
        className={`copy icon copy-${copy.status}`}
        aria-label="Copy provider transaction number"
        aria-describedby={numberId}
        title={copy.status === 'idle' ? 'Copy' : STATUS_TEXT[copy.status]}
        data-status={copy.status}
        onClick={() => void copyId(id)}
      >
        <Icon status={copy.status} />
      </button>
      <span role="status" className="visually-hidden">
        {/* A new node per attempt: a repeated "Copied" is a change, so it is announced again. */}
        <span key={copy.n}>{STATUS_TEXT[copy.status]}</span>
      </span>
    </span>
  )
}

/** Copy (two sheets), then a check mark or a cross for a moment. Decorative: the button has its own name. */
function Icon({ status }: { status: CopyStatus }) {
  return (
    <svg
      width="14"
      height="14"
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth="2"
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
      focusable="false"
    >
      {status === 'copied' ? (
        <path d="M20 6 9 17l-5-5" />
      ) : status === 'failed' ? (
        <path d="M18 6 6 18M6 6l12 12" />
      ) : (
        <>
          <rect x="9" y="9" width="12" height="12" rx="2" />
          <path d="M5 15H4a1 1 0 0 1-1-1V4a1 1 0 0 1 1-1h10a1 1 0 0 1 1 1v1" />
        </>
      )}
    </svg>
  )
}
