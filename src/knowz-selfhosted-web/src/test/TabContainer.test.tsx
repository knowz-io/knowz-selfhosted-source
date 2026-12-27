import { expect, it, vi } from 'vitest'
import { render, screen } from '@testing-library/react'
import TabContainer from '../components/TabContainer'

it('reveals the active settings tab when opened from a deep link', () => {
  const tabs = [{ key: 'connection', label: 'Connection' }, { key: 'mcp', label: 'MCP Setup' }]
  const props = { tabs, onTabChange: vi.fn() }
  const { rerender } = render(<TabContainer {...props} activeTab="connection" />)
  const target = screen.getByRole('button', { name: 'MCP Setup' })
  const strip = target.parentElement!.parentElement!
  Object.defineProperty(strip, 'clientWidth', { value: 320 })
  Object.defineProperties(target, { offsetLeft: { value: 450 }, offsetWidth: { value: 128 } })
  rerender(<TabContainer {...props} activeTab="mcp" />)
  expect(strip.scrollLeft).toBeGreaterThanOrEqual(258)
  expect(target).toHaveAttribute('aria-pressed', 'true')
})
