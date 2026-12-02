/**
 * Development builds only: a payment's trace in the Aspire Dashboard (ADR 0010), filtered by the `payment.id`
 * tag the outbox dispatcher puts on the provider call. One trace holds the payment's whole story: the request,
 * the provider call (from the worker), the provider's processing, its webhook and our inbox.
 */
export function traceUrl(paymentId: string): string {
  return `${__ASPIRE_DASHBOARD_URL__}/traces?filters=${encodeURIComponent(`payment.id:equals:${paymentId}`)}`
}

/** Whether payment rows show the trace link (a development tool: no column in production builds). */
export function showTraceLinks(): boolean {
  return import.meta.env.DEV
}
