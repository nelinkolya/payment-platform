/**
 * Thin fetch wrapper. All requests use relative URLs; in development Vite proxies them to Payment.Api.
 */
export class ApiError extends Error {
  readonly status: number

  constructor(status: number, message: string) {
    super(message)
    this.name = 'ApiError'
    this.status = status
  }
}

export async function getText(path: string, signal?: AbortSignal): Promise<string> {
  const response = await fetch(path, { signal })
  const body = await response.text()
  if (!response.ok) {
    throw new ApiError(response.status, body || response.statusText)
  }
  return body
}
