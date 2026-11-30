import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { render, type RenderOptions } from '@testing-library/react'
import type { ReactElement } from 'react'
import { MemoryRouter } from 'react-router'
import { useIdentityStore, type Identity } from '../identity/identityStore'
import { LocationProbe } from './LocationProbe'

function testQueryClient() {
  return new QueryClient({
    defaultOptions: { queries: { retry: false, gcTime: Infinity }, mutations: { retry: false } },
  })
}

/** Renders with a fresh QueryClient per test: no cache shared between tests, no retries. */
export function renderWithQuery(ui: ReactElement, options?: RenderOptions) {
  const queryClient = testQueryClient()
  return {
    queryClient,
    ...render(<QueryClientProvider client={queryClient}>{ui}</QueryClientProvider>, options),
  }
}

interface AppRenderOptions {
  url?: string
  identity?: Identity | null
}

/** Renders inside a router and QueryClient, acting as the given identity (default acme/alice). */
export function renderInApp(ui: ReactElement, options: AppRenderOptions = {}) {
  useIdentityStore.setState({
    identity:
      options.identity === undefined ? { partner: 'acme', operator: 'alice' } : options.identity,
  })
  const queryClient = testQueryClient()
  return {
    queryClient,
    ...render(
      <QueryClientProvider client={queryClient}>
        <MemoryRouter initialEntries={[options.url ?? '/payments']}>
          {ui}
          <LocationProbe />
        </MemoryRouter>
      </QueryClientProvider>,
    ),
  }
}
