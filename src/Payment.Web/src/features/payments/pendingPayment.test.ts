import { act, renderHook } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { useIdentityStore } from '../../identity/identityStore'
import type { CreatePaymentInput } from './api'
import { usePendingPayment, usePendingPaymentStore } from './pendingPayment'

const request = (key: string, amount = '10'): CreatePaymentInput => ({
  obligationId: 1,
  amount,
  idempotencyKey: key,
})

function asAcme() {
  useIdentityStore.setState({ identity: { partner: 'acme', operator: 'alice' } })
  return renderHook(() => usePendingPayment()).result
}

describe('pending payment request', () => {
  it('a late answer to an earlier request neither erases nor replaces a newer one', () => {
    const pending = asAcme()
    const a = request('key-a')
    const b = request('key-b')

    act(() => void pending.current.begin(a))
    act(() => pending.current.resolve(a)) // A resumed elsewhere and created
    act(() => void pending.current.begin(b)) // the operator starts B

    // A's original request now answers late: created, then (another copy) a network failure.
    act(() => pending.current.resolve(a))
    act(() => pending.current.keep(a))

    expect(pending.current.unresolved).toEqual(b)
  })

  it('a late unknown outcome does not bring back a request resolved meanwhile', () => {
    const pending = asAcme()
    const a = request('key-a')
    act(() => void pending.current.begin(a))
    act(() => pending.current.resolve(a))

    act(() => pending.current.keep(a))

    expect(pending.current.unresolved).toBeNull()
  })

  it('refuses to start another request while one is unresolved, so its key is not lost', () => {
    const pending = asAcme()
    act(() => void pending.current.begin(request('key-a')))
    act(() => pending.current.keep(request('key-a')))

    let answer = ''
    act(() => void (answer = pending.current.begin(request('key-b'))))

    expect(answer).toBe('other-pending')
    expect(pending.current.unresolved?.idempotencyKey).toBe('key-a')
  })

  it('a retry keeps the age of the first attempt', () => {
    const pending = asAcme()
    act(() => void pending.current.begin(request('key-a')))
    const first = usePendingPaymentStore.getState().byPartner.acme!.savedAt
    usePendingPaymentStore.setState({
      byPartner: { acme: { input: request('key-a'), savedAt: first - 1000 } },
    })

    act(() => void pending.current.begin(request('key-a')))

    expect(usePendingPaymentStore.getState().byPartner.acme!.savedAt).toBe(first - 1000)
  })

  it('an entry stored by the previous version is kept, as too old to retry', async () => {
    sessionStorage.setItem(
      'payment-platform.pending-payment',
      JSON.stringify({
        state: { pending: { partner: 'acme', input: request('key-a') } },
        version: 0,
      }),
    )
    await usePendingPaymentStore.persist.rehydrate()

    const pending = asAcme()

    expect(pending.current.unresolved).toBeNull()
    expect(pending.current.expired?.input.idempotencyKey).toBe('key-a')
  })
})
