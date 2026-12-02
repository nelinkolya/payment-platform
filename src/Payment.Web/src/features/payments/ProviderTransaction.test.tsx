import { act, render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { ProviderTransaction } from './ProviderTransaction'

const ID = '3f2a6b1c-8d4e-4f5a-9b6c-7d8e9f0a9c1d'
const copyButton = () => screen.getByRole('button', { name: 'Copy provider transaction number' })

describe('ProviderTransaction', () => {
  beforeEach(() => vi.useFakeTimers({ shouldAdvanceTime: true }))
  afterEach(() => vi.useRealTimers())

  const setup = () => userEvent.setup({ advanceTimers: vi.advanceTimersByTime }) // also stubs the clipboard

  it('has the whole number in the page (selecting it by hand copies all of it), shortened only visually', () => {
    render(<ProviderTransaction id={ID} />)

    expect(copyButton()).not.toHaveTextContent(/\w/) // an icon, no word on the button

    const number = screen.getByText(ID)
    expect(number.closest('code')).toHaveAttribute('title', ID)
    expect(copyButton()).toHaveAccessibleDescription(ID)
  })

  it('copies the whole number, says so on the button and to screen readers, then offers copying again', async () => {
    const user = setup()
    render(<ProviderTransaction id={ID} />)

    await user.click(copyButton())

    expect(await navigator.clipboard.readText()).toBe(ID)
    expect(copyButton()).toHaveAttribute('data-status', 'copied')
    expect(copyButton()).toHaveAttribute('title', 'Copied')
    expect(screen.getByRole('status')).toHaveTextContent('Copied')
    act(() => vi.advanceTimersByTime(1500))
    expect(copyButton()).toHaveAttribute('data-status', 'idle')
    expect(copyButton()).toHaveAttribute('title', 'Copy')
    expect(screen.getByRole('status').textContent).toBe('')
  })

  it('a second click restarts the confirmation', async () => {
    const user = setup()
    render(<ProviderTransaction id={ID} />)
    await user.click(copyButton())
    act(() => vi.advanceTimersByTime(1000))
    const firstAnnouncement = screen.getByRole('status').firstElementChild

    await user.click(copyButton())
    // A new node with the same words: screen readers announce the repeated copy too.
    const second = screen.getByRole('status').firstElementChild
    expect(second).not.toBe(firstAnnouncement)
    expect(second).toHaveTextContent('Copied')
    act(() => vi.advanceTimersByTime(700))

    // 1.7 s after the first click (its timer would have reset it), 0.7 s after the second.
    expect(copyButton()).toHaveAttribute('data-status', 'copied')
  })

  it('a late answer to an older click does not override the newer one', async () => {
    const user = setup()
    let refuseFirst: (reason: Error) => void = () => {}
    const write = vi.spyOn(navigator.clipboard, 'writeText')
    write.mockImplementationOnce(() => new Promise<void>((_, reject) => (refuseFirst = reject)))
    render(<ProviderTransaction id={ID} />)

    await user.click(copyButton()) // still waiting for the clipboard
    await user.click(copyButton()) // copied
    expect(copyButton()).toHaveAttribute('data-status', 'copied')
    await act(async () => refuseFirst(new Error('denied')))

    expect(copyButton()).toHaveAttribute('data-status', 'copied')
  })

  it('says so when the clipboard refuses', async () => {
    const user = setup()
    vi.spyOn(navigator.clipboard, 'writeText').mockRejectedValue(new Error('denied'))
    render(<ProviderTransaction id={ID} />)

    await user.click(copyButton())

    expect(copyButton()).toHaveAttribute('data-status', 'failed')
    expect(screen.getByRole('status')).toHaveTextContent('Copy failed')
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
