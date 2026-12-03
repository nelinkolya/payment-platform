import { traceUrl } from './traceLinks'

/** Opens the payment's trace in the Aspire Dashboard, in a new tab (development builds only). */
export function TraceLink({ paymentId }: { paymentId: string }) {
  return (
    <a
      href={traceUrl(paymentId)}
      target="_blank"
      rel="noreferrer"
      aria-label={`Trace of payment ${paymentId} in Aspire`}
      title="Open this payment's trace in the Aspire Dashboard"
    >
      Trace ↗
    </a>
  )
}
