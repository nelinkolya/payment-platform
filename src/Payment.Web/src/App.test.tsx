import { screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import App from './App'
import { renderInApp } from './test/render'

// The menu is what is tested here, not the live connection.
vi.mock('./live/useLiveUpdates', () => ({ useLiveUpdates: () => {} }))

describe('App menu', () => {
  it('links to the API’s Hangfire dashboard in a new tab (development builds)', async () => {
    renderInApp(<App />)

    const link = await screen.findByRole('link', { name: 'Hangfire ↗' })
    expect(link).toHaveAttribute('href', '/hangfire')
    expect(link).toHaveAttribute('target', '_blank')
    expect(link).toHaveAttribute('rel', 'noreferrer')
  })
})
