import { screen } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { renderInApp } from '../../test/render'
import { obligation, paged, server } from '../../test/server'
import { ObligationsPage } from './ObligationsPage'

describe('Obligations page', () => {
  it('lists obligations with links to their pages', async () => {
    renderInApp(<ObligationsPage />, { url: '/obligations' })

    expect(await screen.findByRole('link', { name: 'LN-1001' })).toHaveAttribute(
      'href',
      '/obligations/1',
    )
    expect(screen.queryByText(/Showing the first/)).not.toBeInTheDocument()
  })

  it('says when it shows only part of the obligations', async () => {
    server.use(
      http.get('/api/obligations', () => HttpResponse.json(paged([obligation], 1, 100, 130))),
    )

    renderInApp(<ObligationsPage />, { url: '/obligations' })

    expect(await screen.findByText(/Showing the first 1 of 130 obligations/)).toBeInTheDocument()
  })
})
