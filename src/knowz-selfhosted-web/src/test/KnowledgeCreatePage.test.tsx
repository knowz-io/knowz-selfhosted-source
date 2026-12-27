import { beforeEach, expect, it, vi } from 'vitest'
import { screen, fireEvent, waitFor } from '@testing-library/react'
import { renderWithProviders } from './test-utils'
import KnowledgeCreatePage from '../pages/KnowledgeCreatePage'

const api = vi.hoisted(() => ({
  listVaults: vi.fn(), createVault: vi.fn(), uploadFile: vi.fn(), createKnowledge: vi.fn(),
}))
vi.mock('../lib/api-client', () => ({ api }))

beforeEach(() => {
  vi.resetAllMocks()
  api.listVaults.mockResolvedValue({ vaults: [] })
  api.createVault.mockResolvedValue({ id: 'green', name: 'Plants' })
  api.uploadFile.mockResolvedValue({ fileRecordId: 'one' })
  api.createKnowledge.mockResolvedValue({ id: 'note' })
})

function draft(count = 1) {
  const { container } = renderWithProviders(<KnowledgeCreatePage />)
  fireEvent.change(screen.getByPlaceholderText(/Enter knowledge/), { target: { value: 'Orchids' } })
  const files = Array.from({ length: count }, (_, i) => new File(['text'], i + '.txt'))
  fireEvent.change(container.querySelector('input[type=file]')!, { target: { files } })
}
const save = () => fireEvent.click(screen.getByRole('button', { name: 'Create' }))

it('holds files locally and creates the first vault without losing a draft', async () => {
  draft()
  save()
  expect(api.uploadFile).not.toHaveBeenCalled()
  expect(api.createKnowledge).not.toHaveBeenCalled()
  fireEvent.change(await screen.findByLabelText('New vault name'), { target: { value: 'Plants' } })
  api.listVaults.mockResolvedValue({ vaults: [{ id: 'green', name: 'Plants' }] })
  fireEvent.click(screen.getByRole('button', { name: 'Create vault' }))
  await waitFor(() => expect(screen.getByLabelText('Vault')).toHaveValue('green'))
  save()
  await waitFor(() => expect(api.createKnowledge).toHaveBeenCalledWith(expect.objectContaining({
    vaultId: 'green', content: 'Orchids', attachmentFileRecordIds: ['one'],
  })))
})

it('requires a note before staging and never silently drops a failed file on retry', async () => {
  api.listVaults.mockResolvedValue({ vaults: [{ id: 'green', name: 'Plants' }] })
  api.uploadFile.mockResolvedValueOnce({ fileRecordId: 'one' }).mockRejectedValueOnce(new Error('Interrupted'))
    .mockResolvedValueOnce({ fileRecordId: 'two' })
  draft(2)
  await screen.findByRole('option', { name: 'Plants' })
  fireEvent.change(screen.getByLabelText('Vault'), { target: { value: 'green' } })
  const input = screen.getByPlaceholderText(/Enter knowledge/)
  fireEvent.change(input, { target: { value: '' } })
  save()
  expect(api.uploadFile).not.toHaveBeenCalled()
  expect(screen.getByRole('alert')).toHaveTextContent(/content/i)
  fireEvent.change(input, { target: { value: 'Orchids' } })
  save()
  await screen.findByText(/Interrupted/)
  expect(api.createKnowledge).not.toHaveBeenCalled()
  save()
  await waitFor(() => expect(api.createKnowledge).toHaveBeenCalledWith(expect.objectContaining({
    attachmentFileRecordIds: ['one', 'two'],
  })))
  expect(api.uploadFile).toHaveBeenCalledTimes(3)
})

it('keeps a plain note available on an empty installation', async () => {
  renderWithProviders(<KnowledgeCreatePage />)
  fireEvent.change(screen.getByPlaceholderText(/Enter knowledge/), { target: { value: 'Orchids' } })
  save()
  await waitFor(() => expect(api.createKnowledge).toHaveBeenCalledWith(expect.objectContaining({ content: 'Orchids' })))
  expect(api.createVault).not.toHaveBeenCalled()
})

it.each(['empty', 'error'])('checks the refreshed vault list before staging (%s)', async result => {
  draft()
  fireEvent.change(await screen.findByLabelText('New vault name'), { target: { value: 'Plants' } })
  if (result === 'error') api.listVaults.mockRejectedValue(new Error('Offline'))
  fireEvent.click(screen.getByRole('button', { name: 'Create vault' }))
  await screen.findByText(/confirm access|could not load vaults/i)
  await waitFor(() => expect(screen.getByRole('button', { name: 'Create' })).toBeEnabled())
  save()
  expect(api.uploadFile).not.toHaveBeenCalled()
  expect(screen.getByPlaceholderText(/Enter knowledge/)).toHaveValue('Orchids')
  expect(screen.getByLabelText('Vault')).toHaveValue('')
})

it('offers only supported types and warns about an unconfirmed final save', async () => {
  api.createKnowledge.mockRejectedValue(new TypeError('Connection closed'))
  renderWithProviders(<KnowledgeCreatePage />)
  expect(screen.queryByRole('option', { name: 'Email' })).not.toBeInTheDocument()
  fireEvent.change(screen.getByPlaceholderText(/Enter knowledge/), { target: { value: 'Orchids' } })
  save()
  await screen.findByText(/check.*library.*before/i)
  expect(api.createKnowledge).toHaveBeenCalledTimes(1)
})
