import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { renderWithProviders } from './test-utils'
import CloudSharePopover from '../components/CloudSharePopover'

vi.mock('../lib/api-client', () => ({
  api: {
    getCloudShareStatus: vi.fn(),
    listCloudShares: vi.fn(),
    createCloudShare: vi.fn(),
    revokeCloudShare: vi.fn(),
    pullCloudShareContributions: vi.fn(),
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

import { api, ApiError } from '../lib/api-client'

const mockStatus = vi.mocked(api.getCloudShareStatus)
const mockList = vi.mocked(api.listCloudShares)
const mockCreate = vi.mocked(api.createCloudShare)
const mockRevoke = vi.mocked(api.revokeCloudShare)
const mockPull = vi.mocked(api.pullCloudShareContributions)

describe('CloudSharePopover', () => {
  beforeEach(() => {
    mockStatus.mockResolvedValue({ connected: false })
    mockList.mockResolvedValue([])
    mockCreate.mockResolvedValue({
      shortCode: 'abc12345',
      shareUrl: 'https://knowz.io/s/abc12345',
      title: 'Recipe',
      accessLevel: 'Public',
      pageLayout: 'article',
      pagePalette: 'auto',
      isActive: true,
      createdAt: '2026-12-03T18:00:00Z',
      pendingContributionCount: 0,
      sourceItemId: 'knowledge-1',
    })
    mockRevoke.mockResolvedValue(undefined)
    mockPull.mockResolvedValue({ importedCount: 2, skippedCount: 0 })
  })

  afterEach(() => {
    vi.clearAllMocks()
  })

  it('disables the share button with a clear tooltip for encrypted items', () => {
    renderWithProviders(
      <CloudSharePopover
        knowledgeId="knowledge-1"
        knowledgeTitle="Secret Note"
        disabled
        disabledReason="Encrypted or protected items cannot be shared via Knowz Cloud."
      />,
    )

    const button = screen.getByRole('button', { name: /share/i })
    expect(button).toBeDisabled()
    expect(button).toHaveAttribute(
      'title',
      'Encrypted or protected items cannot be shared via Knowz Cloud.',
    )
    expect(mockStatus).not.toHaveBeenCalled()
  })

  it('shows Destinations setup callout with link to /sync when not connected', async () => {
    const user = userEvent.setup()
    renderWithProviders(
      <CloudSharePopover knowledgeId="knowledge-1" knowledgeTitle="Recipe" />,
    )

    await user.click(screen.getByRole('button', { name: /share/i }))

    await waitFor(() => {
      expect(screen.getByText('Knowz Cloud is not connected')).toBeInTheDocument()
    })

    const link = screen.getByRole('link', { name: /destinations/i })
    expect(link).toHaveAttribute('href', '/sync')
  })

  it('publishes a link, pulls visitor replies, and revokes when connected', async () => {
    mockStatus.mockResolvedValue({
      connected: true,
      destinationName: 'Knowz Cloud',
      platformUrl: 'https://api.knowz.io',
    })
    mockList.mockResolvedValue([
      {
        shortCode: 'live99',
        shareUrl: 'https://knowz.io/s/live99',
        title: 'Recipe',
        accessLevel: 'Public',
        pageLayout: 'spotlight',
        pagePalette: 'auto',
        isActive: true,
        createdAt: '2026-12-03T18:00:00Z',
        pendingContributionCount: 3,
        sourceItemId: 'knowledge-1',
      },
    ])

    const user = userEvent.setup()
    renderWithProviders(
      <CloudSharePopover knowledgeId="knowledge-1" knowledgeTitle="Recipe" />,
    )

    await user.click(screen.getByRole('button', { name: /share/i }))

    await waitFor(() => {
      expect(screen.getByText('https://knowz.io/s/live99')).toBeInTheDocument()
    })

    // Sync visitor replies
    await user.click(screen.getByRole('button', { name: /sync visitor replies/i }))
    await waitFor(() => {
      expect(mockPull).toHaveBeenCalledWith('live99', 'knowledge-1')
      expect(screen.getByRole('status')).toHaveTextContent(/imported 2 visitor replies/i)
    })
    mockPull.mockResolvedValueOnce({ importedCount: 0, skippedCount: 0, filesLeftOnRelay: 2 })
    await user.click(screen.getByRole('button', { name: /sync visitor replies/i }))
    await waitFor(() => {
      expect(screen.getByRole('status')).toHaveTextContent('2 visitor files could not be copied. Sync again to retry.')
    })

    // Publish a new snapshot with custom layout + prompt + passcode
    await user.selectOptions(screen.getByLabelText(/layout/i), 'article')
    await user.type(screen.getByLabelText(/host prompt/i), 'What do you think?')
    await user.type(screen.getByLabelText(/passcode/i), 'secret42')
    expect(screen.getByLabelText(/voice and video/i)).not.toBeChecked()
    await user.click(screen.getByLabelText(/voice and video/i))
    await user.click(screen.getByRole('button', { name: /publish via knowz cloud/i }))

    await waitFor(() => {
      expect(mockCreate).toHaveBeenCalledWith(
        expect.objectContaining({
          knowledgeId: 'knowledge-1',
          accessLevel: 'Public',
          pageLayout: 'article',
          hostPrompt: 'What do you think?',
          passcode: 'secret42',
          allowComments: true,
          allowUploads: true,
          allowReactions: true,
        }),
      )
    })

    // Revoke existing share: the first try finds a reply that could not be copied
    mockRevoke.mockRejectedValueOnce(new ApiError(422, 'waiting'))
    await user.click(screen.getByRole('button', { name: /revoke/i }))
    await waitFor(() => {
      expect(mockRevoke).toHaveBeenCalledWith('live99', 'knowledge-1', false)
      expect(screen.getByRole('status')).toHaveTextContent(/page is off, but some visitor replies could not be copied/i)
    })
    await user.click(screen.getByRole('button', { name: /delete with replies/i }))
    await waitFor(() => {
      expect(mockRevoke).toHaveBeenLastCalledWith('live99', 'knowledge-1', true)
      expect(screen.getByRole('status')).toHaveTextContent(/share link revoked/i)
    })
  })

  it('offers reference and showcase layouts in the layout selector', async () => {
    mockStatus.mockResolvedValue({
      connected: true,
      destinationName: 'Knowz Cloud',
      platformUrl: 'https://api.knowz.io',
    })

    const user = userEvent.setup()
    renderWithProviders(
      <CloudSharePopover knowledgeId="knowledge-1" knowledgeTitle="Architecture Spec" />,
    )

    await user.click(screen.getByRole('button', { name: /share/i }))
    const layoutSelect = await screen.findByLabelText(/layout/i)

    const optionValues = Array.from(layoutSelect.querySelectorAll('option')).map((o) => o.value)
    expect(optionValues).toEqual(
      expect.arrayContaining(['auto', 'classic', 'spotlight', 'article', 'gallery', 'document', 'reference', 'timeline', 'audio', 'showcase']),
    )

    await user.selectOptions(layoutSelect, 'reference')
    await user.click(screen.getByRole('button', { name: /publish via knowz cloud/i }))
    await waitFor(() => {
      expect(mockCreate).toHaveBeenCalledWith(expect.objectContaining({ pageLayout: 'reference' }))
    })

    await user.selectOptions(layoutSelect, 'showcase')
    await user.click(screen.getByRole('button', { name: /publish via knowz cloud/i }))
    await waitFor(() => {
      expect(mockCreate).toHaveBeenCalledWith(expect.objectContaining({ pageLayout: 'showcase' }))
    })
  })
})
