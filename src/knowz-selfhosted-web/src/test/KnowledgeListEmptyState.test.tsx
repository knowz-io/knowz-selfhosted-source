import { describe, it, expect, vi, beforeEach } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import { renderWithProviders } from './test-utils'
import KnowledgeListPage from '../pages/KnowledgeListPage'

vi.mock('../lib/api-client', () => ({
  api: {
    listKnowledge: vi.fn().mockResolvedValue({
      items: [],
      page: 1,
      pageSize: 20,
      totalItems: 0,
      totalPages: 0,
    }),
    listVaults: vi.fn().mockResolvedValue({ vaults: [] }),
    getKnowledgeCreators: vi.fn().mockResolvedValue([]),
  },
  ApiError: class ApiError extends Error {
    status: number
    constructor(status: number, message: string) {
      super(message)
      this.status = status
      this.name = 'ApiError'
    }
  },
}))

describe('VERIFY-L4 empty knowledge home', () => {
  beforeEach(() => {
    localStorage.clear()
  })

  it('Should_ShowNewKnowledgeCta_WhenLibraryIsEmpty', async () => {
    renderWithProviders(<KnowledgeListPage />, { initialEntries: ['/knowledge'] })

    await waitFor(() => {
      expect(screen.getByTestId('knowledge-empty-cta')).toBeInTheDocument()
    })
    const cta = screen.getByTestId('knowledge-empty-cta')
    expect(cta).toHaveAttribute('href', '/knowledge/new')
    expect(cta.textContent).toMatch(/New Knowledge/)
    expect(screen.queryByText(/create your first item/i)).not.toBeInTheDocument()
  })
})

it('offers a short path from the empty library to vaults and agent setup', async () => {
  renderWithProviders(<KnowledgeListPage />)
  expect(await screen.findByRole('link', { name: 'Browse vaults' })).toHaveAttribute('href', '/vaults')
  expect(screen.getByRole('link', { name: 'Connect an agent' })).toHaveAttribute('href', '/mcp-setup')
})

it('distinguishes a failed load from an empty library and retries in place', async () => {
  const { api } = await import('../lib/api-client')
  vi.mocked(api.listKnowledge).mockRejectedValueOnce(new Error('temporarily offline'))
  const { default: userEvent } = await import('@testing-library/user-event')
  const user = userEvent.setup()
  renderWithProviders(<KnowledgeListPage />)
  const retry = await screen.findByRole('button', { name: 'Try again' })
  expect(screen.queryByTestId('knowledge-empty-cta')).toBeNull()
  await user.click(retry)
  expect(await screen.findByTestId('knowledge-empty-cta')).toBeInTheDocument()
})
