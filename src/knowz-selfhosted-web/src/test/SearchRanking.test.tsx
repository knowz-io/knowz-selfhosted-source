import { useLocation } from 'react-router-dom'
import { expect, it, vi } from 'vitest'
import { act, screen } from '@testing-library/react'
import SearchPage from '../pages/SearchPage'
import { renderWithProviders } from './test-utils'

vi.mock('../lib/api-client', () => ({
  api: {
    listVaults: async () => [],
    search: async () => ({
      totalResults: 2,
      items: [
        { knowledgeId: 'a', title: 'Orchid', tags: [], score: 2.87 },
        { knowledgeId: 'b', title: 'Garden', tags: [], score: 0.71 },
      ],
    }),
  },
}))

it('preserves server order without presenting unbounded scores as confidence percentages', async () => {
  renderWithProviders(<SearchPage />, { initialEntries: ['/search?q=flower'] })
  const links = await screen.findAllByRole('link')
  expect(links.map(link => link.getAttribute('href'))).toEqual(['/knowledge/a', '/knowledge/b'])
  expect(screen.queryAllByText(/\d+%/)).toHaveLength(0)
})

it('keeps the current history entry while reading settled search results', async () => {
  function Entry() {
    return <output>{useLocation().key}</output>
  }
  renderWithProviders(<><Entry /><SearchPage /></>, { initialEntries: ['/search?q=flower'] })
  const entry = screen.getByRole('status').textContent
  await screen.findAllByRole('link')
  await act(async () => { await new Promise(resolve => setTimeout(resolve, 400)) })
  expect(screen.getByRole('status').textContent).toBe(entry)
})

it('only offers canonical knowledge types for filtering', async () => {
  renderWithProviders(<SearchPage />, { initialEntries: ['/search?type=Note'] })
  const options = (await screen.findAllByRole('option')).map(item => item.getAttribute('value')).filter(Boolean)
  expect(options.sort()).toEqual(['Note', 'Code', 'Document', 'QuestionAnswer', 'Journal', 'Link', 'File',
    'Prompt', 'Transcript', 'Image', 'Video', 'Audio', 'CommitHistory', 'Commit'].sort())
})
