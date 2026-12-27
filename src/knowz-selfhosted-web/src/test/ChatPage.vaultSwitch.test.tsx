import { describe, it, expect, vi, beforeEach, beforeAll } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { renderWithProviders } from './test-utils'
import ChatPage from '../pages/ChatPage'
import type { ChatRequestData } from '../lib/types'

beforeAll(() => {
  Element.prototype.scrollIntoView = vi.fn()
})

const mockListVaults = vi.fn()
const mockChatStream = vi.fn()

vi.mock('../lib/api-client', () => ({
  api: {
    listVaults: (...args: unknown[]) => mockListVaults(...args),
    chatStream: (...args: unknown[]) => mockChatStream(...args),
  },
}))

describe('ChatPage — B4-R2-13 vault scope switch isolation', () => {
  beforeEach(() => {
    vi.clearAllMocks()
    localStorage.clear()
    mockListVaults.mockResolvedValue({
      vaults: [
        { id: 'vault-a', name: 'Vault Alpha' },
        { id: 'vault-b', name: 'Vault Beta' },
      ],
    })
  })

  it('starts a fresh conversation and clears cross-vault conversationHistory when selectedVaultId changes', async () => {
    const user = userEvent.setup()
    const capturedRequests: ChatRequestData[] = []

    mockChatStream.mockImplementation(
      async (
        req: ChatRequestData,
        onEvent: (ev: { type: string; content?: string }) => void,
      ) => {
        capturedRequests.push(req)
        onEvent({ type: 'token', content: `Reply for ${req.vaultId ?? 'all'}: SECRET_ALPHA_DATA` })
        onEvent({ type: 'done' })
      },
    )

    renderWithProviders(<ChatPage />)

    const select = await screen.findByRole('combobox')
    await waitFor(() => expect(screen.getByText('Vault Alpha')).toBeInTheDocument())

    // Turn 1 in Vault Alpha
    await user.selectOptions(select, 'vault-a')
    const input = screen.getByPlaceholderText(/Ask a question/i)
    await user.type(input, 'Alpha secret question{enter}')

    await waitFor(() => expect(capturedRequests).toHaveLength(1))
    expect(capturedRequests[0].vaultId).toBe('vault-a')
    expect(capturedRequests[0].conversationHistory).toBeUndefined()
    await waitFor(() =>
      expect(screen.getByText(/Reply for vault-a: SECRET_ALPHA_DATA/)).toBeInTheDocument(),
    )

    // Switch vault selector to Vault Beta on an active conversation
    await user.selectOptions(select, 'vault-b')

    // Old Vault Alpha transcript must not remain visible in the active Vault Beta chat
    await waitFor(() =>
      expect(screen.queryByText(/SECRET_ALPHA_DATA/)).not.toBeInTheDocument(),
    )

    // Turn 2 in Vault Beta MUST NOT send Vault Alpha's conversationHistory
    await user.type(input, 'Beta question{enter}')
    await waitFor(() => expect(capturedRequests).toHaveLength(2))
    expect(capturedRequests[1].vaultId).toBe('vault-b')
    expect(capturedRequests[1].conversationHistory).toBeUndefined()
  })

  it('aborts an in-flight stream when selectedVaultId changes mid-stream', async () => {
    const user = userEvent.setup()
    let capturedSignal: AbortSignal | undefined
    let resolveStream: (() => void) | undefined

    mockChatStream.mockImplementation(
      (
        _req: ChatRequestData,
        onEvent: (ev: { type: string; content?: string }) => void,
        signal?: AbortSignal,
      ) =>
        new Promise<void>((resolve, reject) => {
          capturedSignal = signal
          resolveStream = resolve
          onEvent({ type: 'token', content: 'Streaming Vault Alpha secret...' })
          signal?.addEventListener('abort', () => {
            reject(new DOMException('Aborted', 'AbortError'))
          })
        }),
    )

    renderWithProviders(<ChatPage />)

    const select = await screen.findByRole('combobox')
    await waitFor(() => expect(screen.getByText('Vault Alpha')).toBeInTheDocument())

    await user.selectOptions(select, 'vault-a')
    const input = screen.getByPlaceholderText(/Ask a question/i)
    await user.type(input, 'Start streaming{enter}')

    await waitFor(() =>
      expect(screen.getByText(/Streaming Vault Alpha secret/)).toBeInTheDocument(),
    )
    expect(capturedSignal?.aborted).toBe(false)

    // Switching vault while streaming must abort the in-flight request immediately
    await user.selectOptions(select, 'vault-b')

    expect(capturedSignal?.aborted).toBe(true)
    await waitFor(() =>
      expect(screen.queryByText(/Streaming Vault Alpha secret/)).not.toBeInTheDocument(),
    )
    resolveStream?.()
  })
})
