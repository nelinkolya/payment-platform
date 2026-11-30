import { currentIdentity } from '../identity/identityStore'

/** RFC 9457 problem details as returned by Payment.Api (spec §8). */
export interface ProblemDetails {
  status?: number
  title?: string
  detail?: string
  code?: string
  errors?: Record<string, string[]>
}

export class ApiError extends Error {
  readonly status: number
  readonly code: string | undefined
  readonly fieldErrors: Record<string, string[]>

  constructor(status: number, problem: ProblemDetails | undefined, fallback: string) {
    super(problem?.detail ?? problem?.title ?? fallback)
    this.name = 'ApiError'
    this.status = status
    this.code = problem?.code
    this.fieldErrors = problem?.errors ?? {}
  }
}

interface RequestOptions {
  method?: 'GET' | 'POST' | 'PUT'
  /** Already-serialized JSON. Callers serialize so they control number formatting (see payments/api.ts). */
  json?: string
  headers?: Record<string, string>
  signal?: AbortSignal
}

function identityHeaders(): Record<string, string> {
  const identity = currentIdentity()
  return identity ? { 'X-Partner-Id': identity.partner, 'X-Operator-Id': identity.operator } : {}
}

/**
 * Fetch wrapper: relative URLs (Vite proxies them in development), identity headers,
 * ProblemDetails → ApiError.
 */
export async function apiRequest<T>(path: string, options: RequestOptions = {}): Promise<T> {
  const headers: Record<string, string> = {
    Accept: 'application/json',
    ...identityHeaders(),
    ...options.headers,
  }
  if (options.json !== undefined) {
    headers['Content-Type'] = 'application/json'
  }

  const response = await fetch(path, {
    method: options.method ?? 'GET',
    headers,
    body: options.json,
    signal: options.signal,
  })

  if (!response.ok) {
    let problem: ProblemDetails | undefined
    try {
      problem = (await response.json()) as ProblemDetails
    } catch {
      problem = undefined
    }
    throw new ApiError(response.status, problem, response.statusText || `HTTP ${response.status}`)
  }

  if (response.status === 204) {
    return undefined as T
  }
  return (await response.json()) as T
}

export async function getText(path: string, signal?: AbortSignal): Promise<string> {
  const response = await fetch(path, { signal })
  const body = await response.text()
  if (!response.ok) {
    throw new ApiError(response.status, undefined, body || response.statusText)
  }
  return body
}

export interface Paged<T> {
  items: T[]
  page: number
  pageSize: number
  totalCount: number
}
