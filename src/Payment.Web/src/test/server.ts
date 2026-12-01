import { http, HttpResponse } from 'msw'
import { setupServer } from 'msw/node'
import type { Paged } from '../api/client'
import type { Obligation } from '../features/obligations/api'
import type { Payment, PaymentStats } from '../features/payments/api'
import type { PartnerIdentity } from '../identity/useIdentities'

export const identities: PartnerIdentity[] = [
  {
    code: 'acme',
    name: 'Acme Lending',
    operators: [
      { code: 'alice', name: 'Alice Walker' },
      { code: 'bob', name: 'Bob Martinez' },
    ],
  },
  { code: 'globex', name: 'Globex Finance', operators: [{ code: 'carol', name: 'Carol Nguyen' }] },
]

export const obligation: Obligation = {
  id: 1,
  reference: 'LN-1001',
  customerId: 1,
  customerName: 'John Carter',
  status: 'Active',
  principalAmount: 1000,
  outstandingAmount: 1000,
  reservedAmount: 0,
  availableAmount: 1000,
  currency: 'USD',
}

export function makePayment(overrides: Partial<Payment> = {}): Payment {
  return {
    id: crypto.randomUUID(),
    status: 'Succeeded',
    amount: 300,
    currency: 'USD',
    obligationId: 1,
    obligationReference: 'LN-1001',
    customerId: 1,
    customerName: 'John Carter',
    createdBy: 'alice',
    providerPaymentId: 'prov-1',
    failureReason: null,
    createdAt: '2026-12-01T15:00:00Z',
    updatedAt: '2026-12-01T15:00:01Z',
    refund: null,
    ...overrides,
  }
}

export const emptyStats: PaymentStats = {
  collectedAmount: 0,
  succeededCount: 0,
  pendingAmount: 0,
  pendingCount: 0,
  failedAmount: 0,
  failedCount: 0,
  refundedAmount: 0,
  refundsInFlight: 0,
}

export function paged<T>(items: T[], page = 1, pageSize = 20, totalCount = items.length): Paged<T> {
  return { items, page, pageSize, totalCount }
}

/** Default handlers; tests override per case with server.use(...). */
export const server = setupServer(
  http.get('/api/identities', () => HttpResponse.json(identities)),
  http.get('/api/obligations', () => HttpResponse.json(paged([obligation]))),
  // No mandate unless a test says otherwise.
  http.get('/api/obligations/:id/mandate', () =>
    HttpResponse.json({ status: 404, code: 'not_found' }, { status: 404 }),
  ),
  http.get('/api/payments/stats', () => HttpResponse.json(emptyStats)),
  http.get('/api/payments', () => HttpResponse.json(paged([makePayment()]))),
  http.get('/health/ready', () => HttpResponse.text('Healthy')),
)
