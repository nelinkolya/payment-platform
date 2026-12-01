// k6 load test (phase 8, docs/adr/0019-test-pipelines.md). Runs against a local API in Development (the
// setup uses the development-only POST /api/dev/obligations):
//
//   k6 run tests/LoadTests/payments.js                       # BASE_URL defaults to http://localhost:5080
//   k6 run -e BASE_URL=http://localhost:5080 -e DURATION=1m tests/LoadTests/payments.js
//
// Three scenarios at once:
//   create   - operators create payments (fresh key each), the hot write path with its reservation
//   retries  - one intent sent several times with one key: must stay one payment (idempotency under load)
//   reads    - dashboards reading the list, the scroll list and the stats
// Correctness is checked as well as speed: once the run's payments have settled, teardown reconciles every
// obligation it used against its payments (in cents): reserved = the sum of payments still in flight, and
// outstanding = principal - the sum of succeeded payments. A lost update would break these even where the
// database's CHECK constraints (reserved <= outstanding, outstanding >= 0) still hold.

import http from 'k6/http'
import { check, fail, sleep } from 'k6'
import { Counter } from 'k6/metrics'
import exec from 'k6/execution'

const BASE_URL = __ENV.BASE_URL || 'http://localhost:5080'
const DURATION = __ENV.DURATION || '30s'
const OBLIGATIONS = 20
const PRINCIPAL = 10000000

const headers = { 'Content-Type': 'application/json', 'X-Partner-Id': 'acme', 'X-Operator-Id': 'alice' }
const duplicatePayments = new Counter('duplicate_payments_for_one_key')

export const options = {
  scenarios: {
    create: { executor: 'constant-vus', vus: 20, duration: DURATION, exec: 'create' },
    retries: { executor: 'constant-vus', vus: 5, duration: DURATION, exec: 'retries' },
    reads: { executor: 'constant-vus', vus: 10, duration: DURATION, exec: 'reads' },
  },
  // Latency limits with headroom over a local run (p95 create 196 ms, reads 30 ms): a CI runner is slower and
  // shares its cores with SQL Server; the correctness thresholds are the strict ones.
  thresholds: {
    'http_req_duration{scenario:create}': ['p(95)<800'],
    'http_req_duration{scenario:reads}': ['p(95)<500'],
    'http_req_failed{scenario:create}': ['rate<0.01'],
    'http_req_failed{scenario:retries}': ['rate<0.01'],
    'http_req_failed{scenario:reads}': ['rate<0.01'],
    checks: ['rate>0.99'],
    duplicate_payments_for_one_key: ['count==0'],
  },
}

export function setup() {
  const ready = http.get(`${BASE_URL}/health/ready`)
  if (ready.status !== 200) fail(`API not ready at ${BASE_URL}: ${ready.status}`)
  const obligations = []
  for (let i = 0; i < OBLIGATIONS; i++) {
    // Large principals: the run measures throughput, not refusals for lack of balance.
    const res = http.post(`${BASE_URL}/api/dev/obligations`, JSON.stringify({ principal: PRINCIPAL }), { headers })
    if (res.status !== 200) fail(`Could not create an obligation (is the API in Development?): ${res.status}`)
    obligations.push(res.json('id'))
  }
  return { obligations }
}

function amount() {
  // Never .13: the provider's decline trigger.
  const cents = 14 + Math.floor(Math.random() * 80)
  return `${1 + Math.floor(Math.random() * 20)}.${cents}`
}

function pay(obligationId, key, value) {
  return http.post(`${BASE_URL}/api/payments`, `{"obligationId":${obligationId},"amount":${value},"currency":"USD"}`, {
    headers: { ...headers, 'Idempotency-Key': key },
    tags: { name: 'POST /api/payments' },
  })
}

export function create(data) {
  const obligationId = data.obligations[exec.vu.idInTest % data.obligations.length]
  const res = pay(obligationId, crypto.randomUUID(), amount())
  check(res, { 'payment created (201)': (r) => r.status === 201 })
}

export function retries(data) {
  // One intent, three copies at the same moment (a double click plus a retry): one payment, the same answer.
  const obligationId = data.obligations[exec.vu.idInTest % data.obligations.length]
  const key = crypto.randomUUID()
  const value = amount()
  const body = `{"obligationId":${obligationId},"amount":${value},"currency":"USD"}`
  const request = {
    method: 'POST',
    url: `${BASE_URL}/api/payments`,
    body,
    params: { headers: { ...headers, 'Idempotency-Key': key }, tags: { name: 'POST /api/payments (same key)' } },
  }
  const responses = http.batch([request, request, request])
  const ids = new Set()
  for (const res of responses) {
    const ok = check(res, {
      'same-key copy answered with the intent (201/202)': (r) => r.status === 201 || r.status === 202,
      'same-key copy names the payment': (r) => r.status >= 300 || Boolean(r.json('id')),
    })
    if (ok) ids.add(res.json('id'))
  }
  if (ids.size !== 1) duplicatePayments.add(1)
}

export function reads() {
  const list = http.get(`${BASE_URL}/api/payments?page=1&pageSize=20`, { headers, tags: { name: 'GET /api/payments' } })
  const scroll = http.get(`${BASE_URL}/api/payments/scroll?pageSize=50`, { headers, tags: { name: 'GET /api/payments/scroll' } })
  const stats = http.get(`${BASE_URL}/api/payments/stats`, { headers, tags: { name: 'GET /api/payments/stats' } })
  check(list, { 'list 200': (r) => r.status === 200 })
  check(scroll, { 'scroll 200': (r) => r.status === 200 })
  check(stats, { 'stats 200': (r) => r.status === 200 })
}

const IN_FLIGHT = ['Reserved', 'Processing', 'Unknown']

function cents(x) {
  return Math.round(x * 100)
}

/** Every payment of the partner (keyset pages of 100), as { obligationId, status, cents }. */
function allPayments() {
  const all = []
  let cursor = ''
  do {
    const res = http.get(`${BASE_URL}/api/payments/scroll?pageSize=100${cursor ? `&cursor=${cursor}` : ''}`, {
      headers,
    })
    if (res.status !== 200) fail(`Could not read payments: ${res.status}`)
    for (const p of res.json('items')) all.push({ obligationId: p.obligationId, status: p.status, cents: cents(p.amount) })
    cursor = res.json('nextCursor') || ''
  } while (cursor)
  return all
}

export function teardown(data) {
  const used = new Set(data.obligations)
  // Let the run's payments settle (the provider decides in about a second in Development).
  let payments = []
  for (let i = 0; i < 30; i++) {
    payments = allPayments().filter((p) => used.has(p.obligationId))
    if (!payments.some((p) => IN_FLIGHT.includes(p.status))) break
    sleep(1)
  }

  for (const id of data.obligations) {
    const res = http.get(`${BASE_URL}/api/obligations/${id}`, { headers })
    if (res.status !== 200) fail(`Could not read obligation ${id}: ${res.status}`)
    const o = res.json()
    const mine = payments.filter((p) => p.obligationId === id)
    const inFlight = mine.filter((p) => IN_FLIGHT.includes(p.status)).reduce((s, p) => s + p.cents, 0)
    const succeeded = mine.filter((p) => p.status === 'Succeeded').reduce((s, p) => s + p.cents, 0)
    const ok = check(o, {
      'reserved = the payments in flight': (x) => cents(x.reservedAmount) === inFlight,
      'outstanding = principal - the succeeded payments': (x) =>
        cents(x.outstandingAmount) === cents(PRINCIPAL) - succeeded,
    })
    if (!ok) {
      fail(
        `Obligation ${id} does not reconcile: reserved ${o.reservedAmount} vs in flight ${inFlight / 100}, ` +
          `outstanding ${o.outstandingAmount} vs ${PRINCIPAL - succeeded / 100}`,
      )
    }
  }
}
