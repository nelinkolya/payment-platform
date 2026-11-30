import { screen } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { server } from '../../test/server'
import { renderWithQuery } from '../../test/render'
import { ApiStatus } from './ApiStatus'

describe('ApiStatus', () => {
  it('shows ready when /health/ready returns 200', async () => {
    renderWithQuery(<ApiStatus />)

    expect(screen.getByText('API: checking…')).toBeInTheDocument()
    expect(await screen.findByText('API: ready')).toBeInTheDocument()
  })

  it('shows unavailable when the API is not ready', async () => {
    server.use(http.get('/health/ready', () => HttpResponse.text('Unhealthy', { status: 503 })))

    renderWithQuery(<ApiStatus />)

    expect(await screen.findByText('API: unavailable')).toBeInTheDocument()
  })
})
