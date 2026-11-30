import { screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { renderWithQuery } from '../../test/render'
import { ApiStatus } from './ApiStatus'

describe('ApiStatus', () => {
  it('shows ready when /health/ready returns 200', async () => {
    const fetchMock = vi
      .spyOn(globalThis, 'fetch')
      .mockResolvedValue(new Response('Healthy', { status: 200 }))

    renderWithQuery(<ApiStatus />)

    expect(screen.getByText('API: checking…')).toBeInTheDocument()
    expect(await screen.findByText('API: ready')).toBeInTheDocument()
    expect(fetchMock).toHaveBeenCalledWith(
      '/health/ready',
      expect.objectContaining({ signal: expect.any(AbortSignal) }),
    )
  })

  it('shows unavailable when the API is not ready', async () => {
    vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response('Unhealthy', { status: 503 }))

    renderWithQuery(<ApiStatus />)

    expect(await screen.findByText('API: unavailable')).toBeInTheDocument()
  })
})
