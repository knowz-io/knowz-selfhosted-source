import { afterEach, expect, it, vi } from 'vitest'
import { fireEvent, screen, waitFor } from '@testing-library/react'
import McpSetupPage from '../pages/McpSetupPage'
import { renderWithProviders } from './test-utils'

afterEach(() => vi.unstubAllGlobals())

function setup(config: unknown) {
  const writeText = vi.fn().mockResolvedValue(undefined)
  vi.stubGlobal('fetch', vi.fn().mockResolvedValue({ ok: true, json: async () => config }))
  vi.stubGlobal('navigator', { clipboard: { writeText } })
  renderWithProviders(<McpSetupPage />)
  return writeText
}

it('copies the remapped MCP endpoint and a header template without a credential', async () => {
  const write = setup({ enabled: true, port: 3057 })
  fireEvent.click(await screen.findByTitle('Copy URL'))
  const url = 'http://localhost:3057/mcp'
  await waitFor(() => expect(write).toHaveBeenCalledWith(url))
  fireEvent.click(screen.getByTitle('Copy configuration'))
  await waitFor(() => expect(write).toHaveBeenCalledTimes(2))
  expect(JSON.parse(write.mock.calls[1][0])).toEqual({
    mcpServers: { knowz: { url, headers: { 'X-Api-Key': 'your-api-key-here' } } },
  })
  expect(document.body.textContent).not.toContain('localhost')
})

it('does not offer a connection when the service is disabled', async () => {
  setup({ enabled: false, port: 3001 })
  expect(await screen.findByText(/MCP is turned off/i)).toBeVisible()
  expect(screen.queryByTitle('Copy URL')).toBeNull()
})

it('does not guess a port on an older kit', async () => {
  setup({})
  expect(await screen.findByText(/published MCP port/i)).toBeVisible()
  expect(screen.queryByTitle('Copy URL')).toBeNull()
})
