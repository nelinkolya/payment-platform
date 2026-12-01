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
// Correctness is checked as well as speed: teardown reads every obligation it used and fails the run if any
// balance broke its invariants (reserved > outstanding, outstanding < 0).

import http from 'k6/http'
import { check, fail } from 'k6'
import { Counter } from 'k6/metrics'
import exec from 'k6/execution'

const BASE_URL = __ENV.BASE_URL || 'http://localhost:5080'
const DURATION = __ENV.DURATION || '30s'
const OBLIGATIONS = 20

const headers = { 'Content-Type': 'application/json', 'X-Partner-Id': 'acme', 'X-Operator-Id': 'alice' }
const duplicatePayments = new Counter('duplicate_payments_for_one_key')

export const options = {
  scenarios: {
    create: { executor: 'constant-vus', vus: 20, duration: DURATION, exec: 'create' },
    retries: { executor: 'constant-vus', vus: 5, duration: DURATION, exec: 'retries' },
    reads: { executor: 'constant-vus', vus: 10, duration: DURATION, exec: 'reads' },
  },
  thresholds: {
    'http_req_duration{scenario:create}': ['p(95)<500'],
    'http_req_duration{scenario:reads}': ['p(95)<300'],
    'http_req_failed{scenario:create}': ['rate<0.01'],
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
    const res = http.post(`${BASE_URL}/api/dev/obligations`, JSON.stringify({ principal: 10000000 }), { headers })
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
  const obligationId = data.obligations[exec.vu.idInTest % data.obligations.length]
  const key = crypto.randomUUID()
  const value = amount()
  const ids = new Set()
  for (let attempt = 0; attempt < 3; attempt++) {
    const res = pay(obligationId, key, value)
    check(res, { 'retry answered with the same intent (201/202)': (r) => r.status === 201 || r.status === 202 })
    if (r2xx(res)) ids.add(res.json('id'))
  }
  if (ids.size > 1) duplicatePayments.add(1)
}

function r2xx(res) {
  return res.status >= 200 && res.status < 300
}

export function reads() {
  const list = http.get(`${BASE_URL}/api/payments?page=1&pageSize=20`, { headers, tags: { name: 'GET /api/payments' } })
  const scroll = http.get(`${BASE_URL}/api/payments/scroll?pageSize=50`, { headers, tags: { name: 'GET /api/payments/scroll' } })
  const stats = http.get(`${BASE_URL}/api/payments/stats`, { headers, tags: { name: 'GET /api/payments/stats' } })
  check(list, { 'list 200': (r) => r.status === 200 })
  check(scroll, { 'scroll 200': (r) => r.status === 200 })
  check(stats, { 'stats 200': (r) => r.status === 200 })
}

export function teardown(data) {
  for (const id of data.obligations) {
    const res = http.get(`${BASE_URL}/api/obligations/${id}`, { headers })
    const o = res.json()
    const ok = check(o, {
      'reserved never exceeds outstanding': (x) => x.reservedAmount <= x.outstandingAmount,
      'outstanding never negative': (x) => x.outstandingAmount >= 0,
      'available never negative': (x) => x.availableAmount >= 0,
    })
    if (!ok) fail(`Obligation ${id} broke its balance invariants: ${res.body}`)
  }
}
