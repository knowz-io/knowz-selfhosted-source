import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { renderWithProviders } from './test-utils'
import BrowsePlatformModal from '../components/platform-sync/BrowsePlatformModal'
import type {
  VaultSyncStatusDto,
  PlatformVaultDto,
  PlatformKnowledgeSummaryDto,
  PlatformKnowledgeDetailDto,
} from '../lib/types'

vi.mock('../lib/api-client', () => ({
  api: {
    listPlatformVaults: vi.fn(),
    listPlatformKnowledge: vi.fn(),
    getPlatformKnowledge: vi.fn(),
    pullPlatformItem: vi.fn(),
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

import { api } from '../lib/api-client'

const mockListVaults = vi.mocked(api.listPlatformVaults)
const mockListKnowledge = vi.mocked(api.listPlatformKnowledge)
const mockGetKnowledge = vi.mocked(api.getPlatformKnowledge)
const mockPullItem = vi.mocked(api.pullPlatformItem)

const vaultA: PlatformVaultDto = {
  id: 'vault-a',
  name: 'Vault A',
  description: 'First vault',
  knowledgeCount: 3,
  updatedAt: '2026-03-01T00:00:00Z',
}

const knowledgeItem: PlatformKnowledgeSummaryDto = {
  id: 'k-1',
  title: 'First Item',
  summary: 'A summary',
  updatedAt: '2026-03-01T00:00:00Z',
  createdBy: 'alice',
}

const knowledgeDetail: PlatformKnowledgeDetailDto = {
  id: 'k-1',
  title: 'First Item',
  summary: 'A summary',
  content: 'This is the full content of the knowledge item.',
  tags: null,
  updatedAt: '2026-03-01T00:00:00Z',
  createdBy: 'alice',
}

const link: VaultSyncStatusDto = {
  linkId: 'link-1',
  localVaultId: 'local-vault-1',
  localVaultName: 'Local A',
  remoteVaultId: 'vault-a',
  platformApiUrl: 'https://api.knowz.io',
  status: 'Ok',
  lastSyncError: null,
  lastSyncCompletedAt: null,
  lastPullCursor: null,
  lastPushCursor: null,
  syncEnabled: true,
}

describe('BrowsePlatformModal', () => {
  beforeEach(() => {
    mockListVaults.mockResolvedValue({ vaults: [vaultA], totalCount: 1 })
    mockListKnowledge.mockResolvedValue({
      items: [knowledgeItem],
      page: 1,
      pageSize: 25,
      totalCount: 1,
    })
    mockGetKnowledge.mockResolvedValue(knowledgeDetail)
    mockPullItem.mockResolvedValue({
      success: true,
      outcome: 'Created',
      localKnowledgeId: 'local-k-1',
      message: null,
      duration: '00:00:01',
    })
  })

  afterEach(() => {
    vi.clearAllMocks()
  })

  it('Should_RenderHeader_WhenOpened', () => {
    renderWithProviders(<BrowsePlatformModal links={[link]} onClose={() => {}} />)
    expect(screen.getByText('Browse Knowz Cloud')).toBeInTheDocument()
  })

  it('Should_RenderVaultList_WhenVaultsLoad', async () => {
    renderWithProviders(<BrowsePlatformModal links={[link]} onClose={() => {}} />)
    await waitFor(() => {
      expect(screen.getByText('Vault A')).toBeInTheDocument()
      expect(screen.getByText('First vault')).toBeInTheDocument()
    })
  })

  it('Should_LoadKnowledge_WhenVaultClicked', async () => {
    const user = userEvent.setup()
    renderWithProviders(<BrowsePlatformModal links={[link]} onClose={() => {}} />)
    await waitFor(() => {
      expect(screen.getByText('Vault A')).toBeInTheDocument()
    })
    await user.click(screen.getByText('Vault A'))
    await waitFor(() => {
      expect(mockListKnowledge).toHaveBeenCalledWith('vault-a', 1, 25, undefined, undefined)
      expect(screen.getByText('First Item')).toBeInTheDocument()
    })
  })

  it('Should_DebounceSearch_BeforeCallingApi', async () => {
    const user = userEvent.setup()
    renderWithProviders(<BrowsePlatformModal links={[link]} onClose={() => {}} />)
    await waitFor(() => {
      expect(screen.getByText('Vault A')).toBeInTheDocument()
    })
    await user.click(screen.getByText('Vault A'))
    await waitFor(() => {
      expect(screen.getByPlaceholderText('Search items...')).toBeInTheDocument()
    })
    mockListKnowledge.mockClear()
    await user.type(screen.getByPlaceholderText('Search items...'), 'hello')
    // Debounced search triggers a single new call with the trimmed query.
    await waitFor(
      () => {
        expect(mockListKnowledge).toHaveBeenCalledWith('vault-a', 1, 25, 'hello', undefined)
      },
      { timeout: 2000 },
    )
  })

  it('Should_NavigateByRemoteTotal_AndRestartAtTheFirstSearchPage', async () => {
    mockListKnowledge.mockImplementation(async (_id, page = 1, pageSize = 25, search) => ({
      items: [{ ...knowledgeItem, title: search ? 'Search match' : `Result on page ${page}` }],
      page,
      pageSize,
      totalCount: search ? 1 : 63,
    }))
    const user = userEvent.setup()
    renderWithProviders(<BrowsePlatformModal links={[link]} onClose={() => {}} />)
    await user.click(await screen.findByText('Vault A'))
    expect(await screen.findByText('Page 1 of 3')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Next page' }))
    expect(await screen.findByText('Result on page 2')).toBeInTheDocument()
    expect(screen.getByText('Page 2 of 3')).toBeInTheDocument()
    expect(mockListKnowledge).toHaveBeenCalledWith('vault-a', 2, 25, undefined, undefined)

    await user.type(screen.getByPlaceholderText('Search items...'), 'incident')
    expect(await screen.findByText('Search match')).toBeInTheDocument()
    await waitFor(() => expect(mockListKnowledge).toHaveBeenLastCalledWith('vault-a', 1, 25, 'incident', undefined))
    expect(mockListKnowledge.mock.calls.filter(([, , , search]) => search)).toEqual([
      ['vault-a', 1, 25, 'incident', undefined],
    ])
  })

  it('Should_DefaultStrategyToSkip_WhenVaultSelected', async () => {
    const user = userEvent.setup()
    renderWithProviders(<BrowsePlatformModal links={[link]} onClose={() => {}} />)
    await waitFor(() => {
      expect(screen.getByText('Vault A')).toBeInTheDocument()
    })
    await user.click(screen.getByText('Vault A'))
    await waitFor(() => {
      expect(screen.getByText('First Item')).toBeInTheDocument()
    })
    const select = screen.getByRole('combobox') as HTMLSelectElement
    expect(select.value).toBe('Skip')
  })

  it('Should_RevealOverwriteCheckbox_WhenOverwriteSelected', async () => {
    const user = userEvent.setup()
    renderWithProviders(<BrowsePlatformModal links={[link]} onClose={() => {}} />)
    await waitFor(() => {
      expect(screen.getByText('Vault A')).toBeInTheDocument()
    })
    await user.click(screen.getByText('Vault A'))
    await waitFor(() => {
      expect(screen.getByText('First Item')).toBeInTheDocument()
    })
    const select = screen.getByRole('combobox')
    await user.selectOptions(select, 'Overwrite')
    expect(screen.getByText(/I understand this will replace local data/)).toBeInTheDocument()
  })

  it('Should_WarnToAcknowledge_WhenOverwritePullWithoutConfirm', async () => {
    const user = userEvent.setup()
    renderWithProviders(<BrowsePlatformModal links={[link]} onClose={() => {}} />)
    await waitFor(() => {
      expect(screen.getByText('Vault A')).toBeInTheDocument()
    })
    await user.click(screen.getByText('Vault A'))
    await waitFor(() => {
      expect(screen.getByText('First Item')).toBeInTheDocument()
    })
    // Select the item
    const checkboxes = screen.getAllByRole('checkbox')
    await user.click(checkboxes[0])
    await user.selectOptions(screen.getByRole('combobox'), 'Overwrite')
    // Pull without acknowledging
    await user.click(screen.getByRole('button', { name: /pull selected/i }))
    await waitFor(() => {
      expect(screen.getByText(/Please check the acknowledgement box/)).toBeInTheDocument()
    })
    expect(mockPullItem).not.toHaveBeenCalled()
  })

  it('Should_ShowPreview_WhenPreviewClicked', async () => {
    const user = userEvent.setup()
    renderWithProviders(<BrowsePlatformModal links={[link]} onClose={() => {}} />)
    await waitFor(() => {
      expect(screen.getByText('Vault A')).toBeInTheDocument()
    })
    await user.click(screen.getByText('Vault A'))
    await waitFor(() => {
      expect(screen.getByText('First Item')).toBeInTheDocument()
    })
    await user.click(screen.getByRole('button', { name: /preview/i }))
    await waitFor(() => {
      expect(
        screen.getByText('This is the full content of the knowledge item.'),
      ).toBeInTheDocument()
    })
  })

  it('Should_CallOnClose_WhenCloseClicked', async () => {
    const user = userEvent.setup()
    const onClose = vi.fn()
    renderWithProviders(<BrowsePlatformModal links={[link]} onClose={onClose} />)
    await user.click(screen.getByRole('button', { name: /close/i }))
    expect(onClose).toHaveBeenCalled()
  })

  it('Should_DisablePull_WhenNoItemsSelected', async () => {
    const user = userEvent.setup()
    renderWithProviders(<BrowsePlatformModal links={[link]} onClose={() => {}} />)
    await waitFor(() => {
      expect(screen.getByText('Vault A')).toBeInTheDocument()
    })
    await user.click(screen.getByText('Vault A'))
    await waitFor(() => {
      expect(screen.getByText('First Item')).toBeInTheDocument()
    })
    expect(screen.getByRole('button', { name: /pull selected/i })).toBeDisabled()
  })
})

// ---------- UI_SH_PeerDestination : destination picker ----------
describe('BrowsePlatformModal — destination picker (UI_SH_PeerDestination)', () => {
  const base = {
    hasApiKey: true,
    apiKeyMask: 'ukz_****ABCD',
    remoteTenantId: null,
    lastTestedAt: null,
    lastTestStatus: 'Ok' as const,
    lastTestError: null,
    updatedAt: '2026-09-23T00:00:00Z',
  }
  const cloud = { ...base, id: 'c-cloud', platformApiUrl: 'https://api.knowz.io', displayName: null }
  const peer = {
    ...base,
    id: 'c-peer',
    platformApiUrl: 'https://knowz.example.com',
    displayName: 'Office instance',
  }

  beforeEach(() => {
    mockListVaults.mockResolvedValue({ vaults: [vaultA], totalCount: 1 })
    mockListKnowledge.mockResolvedValue({ items: [knowledgeItem], page: 1, pageSize: 25, totalCount: 1 })
  })

  afterEach(() => {
    vi.clearAllMocks()
  })

  it('Should_BrowseThePrimary_WithoutAPicker_WhenOnlyOneConnection', async () => {
    renderWithProviders(
      <BrowsePlatformModal links={[link]} connections={[cloud]} onClose={() => {}} />,
    )
    expect(screen.getByRole('heading', { name: 'Browse Knowz Cloud' })).toBeInTheDocument()
    expect(screen.queryByTestId('browse-destination-picker')).toBeNull()
    await waitFor(() => {
      expect(mockListVaults).toHaveBeenCalledWith('c-cloud')
    })
  })

  it('Should_SwitchDestination_AndRebrowse_WithTheSelectedConnectionId', async () => {
    const user = userEvent.setup()
    renderWithProviders(
      <BrowsePlatformModal links={[link]} connections={[cloud, peer]} onClose={() => {}} />,
    )
    await waitFor(() => {
      expect(mockListVaults).toHaveBeenCalledWith('c-cloud')
    })
    await user.selectOptions(screen.getByTestId('browse-destination-picker'), 'c-peer')
    expect(screen.getByRole('heading', { name: 'Browse Office instance' })).toBeInTheDocument()
    await waitFor(() => {
      expect(mockListVaults).toHaveBeenCalledWith('c-peer')
    })
    await waitFor(() => {
      expect(screen.getByText('Vault A')).toBeInTheDocument()
    })
    await user.click(screen.getByText('Vault A'))
    await waitFor(() => {
      expect(mockListKnowledge).toHaveBeenCalledWith('vault-a', 1, 25, undefined, 'c-peer')
    })
  })

  it('Should_NotReuseACloudLink_ForTheSameVaultIdOnAPeer', async () => {
    const user = userEvent.setup()
    renderWithProviders(
      <BrowsePlatformModal links={[link]} connections={[cloud, peer]} onClose={() => {}} />,
    )
    await user.selectOptions(screen.getByTestId('browse-destination-picker'), 'c-peer')
    await waitFor(() => {
      expect(screen.getByText('Vault A')).toBeInTheDocument()
    })
    await user.click(screen.getByText('Vault A'))
    await waitFor(() => {
      expect(screen.getByText('First Item')).toBeInTheDocument()
    })
    await user.click(screen.getByRole('checkbox'))
    await user.click(screen.getByRole('button', { name: /pull selected/i }))
    expect(screen.getByText(/No sync link exists for this vault on Office instance/)).toBeInTheDocument()
    expect(mockPullItem).not.toHaveBeenCalled()
  })
})
