import { render, screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { ProviderTransaction } from './ProviderTransaction'

const ID = '3f2a6b1c-8d4e-4f5a-9b6c-7d8e9f0a9c1d'

describe('ProviderTransaction', () => {
  it('shows a short number with the full one in the tooltip', () => {
    render(<ProviderTransaction id={ID} />)

    expect(screen.getByText('…7d8e9f0a9c1d')).toHaveAttribute('title', ID)
  })

  it('copies the full number, confirms, then offers copying again', async () => {
    const user = userEvent.setup() // installs a clipboard stub
    render(<ProviderTransaction id={ID} />)

    await user.click(screen.getByRole('button', { name: `Copy provider transaction number ${ID}` }))

    expect(await navigator.clipboard.readText()).toBe(ID)
    expect(screen.getByRole('button', { name: /Copy provider/ })).toHaveTextContent('Copied')
    await waitFor(
      () =>
        expect(screen.getByRole('button', { name: /Copy provider/ })).toHaveTextContent(/^Copy$/),
      {
        timeout: 3000,
      },
    )
  })

  it('says so when the clipboard refuses', async () => {
    const user = userEvent.setup()
    vi.spyOn(navigator.clipboard, 'writeText').mockRejectedValue(new Error('denied'))
    render(<ProviderTransaction id={ID} />)

    await user.click(screen.getByRole('button', { name: /Copy provider/ }))

    expect(await screen.findByText('Copy failed')).toBeInTheDocument()
  })

  it('shows a dash, and nothing to copy, before the provider has a number', () => {
    render(<ProviderTransaction id={null} />)

    expect(screen.getByText('—')).toHaveAttribute(
      'title',
      'The provider has not registered this payment yet',
    )
    expect(screen.queryByRole('button')).not.toBeInTheDocument()
  })
})
