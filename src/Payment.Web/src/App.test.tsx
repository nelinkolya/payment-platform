import { screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import App from './App'
import { renderInApp } from './test/render'

// The menu is what is tested here, not the live connection.
vi.mock('./live/useLiveUpdates', () => ({ useLiveUpdates: () => {} }))

describe('App menu', () => {
  afterEach(() => vi.unstubAllEnvs())

  // No identity: the menu renders, the pages (and their requests) do not.
  const renderMenu = () => renderInApp(<App />, { identity: null })

  it('links to the API’s Hangfire dashboard in a new tab (development builds)', async () => {
    renderMenu()

    const link = await screen.findByRole('link', { name: 'Hangfire ↗' })
    expect(link).toHaveAttribute('href', 'http://localhost:5080/hangfire') // on the API, not proxied
    expect(link).toHaveAttribute('target', '_blank')
    expect(link).toHaveAttribute('rel', 'noreferrer')
  })

  it('links to the Aspire Dashboard in a new tab (development builds)', async () => {
    renderMenu()

    const link = await screen.findByRole('link', { name: 'Aspire ↗' })
    expect(link).toHaveAttribute('href', 'http://localhost:18888')
    expect(link).toHaveAttribute('target', '_blank')
  })

  it('has no development tool links in a production build', async () => {
    vi.stubEnv('DEV', false)
    renderMenu()

    expect(await screen.findByRole('link', { name: 'Payments' })).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Hangfire ↗' })).not.toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Aspire ↗' })).not.toBeInTheDocument()
  })
})
