import { describe, expect, it } from 'vitest'
import { traceUrl } from './traceLinks'

describe('traceUrl', () => {
  it('opens the Aspire traces filtered by the payment.id tag', () => {
    const url = new URL(traceUrl('01a23768-0c01-7bd3-98b7-839686fb5ebb'))

    expect(`${url.origin}${url.pathname}`).toBe(`${__ASPIRE_DASHBOARD_URL__}/traces`)
    // Aspire's filter syntax: field:condition:value (verified against the running dashboard).
    expect(url.searchParams.get('filters')).toBe(
      'payment.id:equals:01a23768-0c01-7bd3-98b7-839686fb5ebb',
    )
  })
})
