import { useEffect, useState } from 'react'
import { Copy, CheckCircle } from 'lucide-react'
import { Link } from 'react-router-dom'
import { INSTANCE_URL_PLACEHOLDER } from '../lib/instanceUrl'

type Connection = 'loading' | 'disabled' | 'manual' | URL

async function readConnection(signal: AbortSignal): Promise<Connection> {
  const response = await fetch('/mcp-config.json', { signal, cache: 'no-store', redirect: 'error' })
  if (!response.ok) return 'manual'
  const { enabled, port } = await response.json()
  if (enabled === false) return 'disabled'
  const url = new URL('/mcp', window.location.origin)
  // An HTTPS proxy or a separate API host can expose a different public MCP URL.
  // Do not send an agent to an inferred address in that case.
  if (enabled !== true || !Number.isInteger(port) || port < 1 || port > 65535 ||
      url.protocol !== 'http:' || !['localhost', '127.0.0.1', '[::1]'].includes(url.hostname) ||
      localStorage.getItem('apiUrl')?.trim()) return 'manual'
  url.port = String(port)
  return url
}

export default function McpSetupPage() {
  const [connection, setConnection] = useState<Connection>('loading')
  const [feedback, setFeedback] = useState('')
  useEffect(() => {
    const controller = new AbortController()
    readConnection(controller.signal)
      .then(value => { if (!controller.signal.aborted) setConnection(value) })
      .catch(() => { if (!controller.signal.aborted) setConnection('manual') })
    return () => controller.abort()
  }, [])

  if (connection === 'loading') return <p role="status">Checking MCP settings…</p>
  if (connection === 'disabled') return (
    <div className="sh-surface max-w-2xl space-y-2 p-5">
      <h2 className="text-lg font-semibold">MCP is turned off</h2>
      <p>Enable MCP in the setup console for this installation and restart the services to connect an agent.</p>
    </div>
  )

  const configuration = (url: string) => JSON.stringify({
    mcpServers: { knowz: { url, headers: { 'X-Api-Key': 'your-api-key-here' } } },
  }, null, 2)
  const copy = async (label: string, value: string) => {
    try {
      await navigator.clipboard.writeText(value)
      setFeedback(label + ' copied')
    } catch {
      setFeedback('Clipboard unavailable. Enter the MCP address from setup in your client.')
    }
  }
  const copyButton = (label: string, value: string) => (
    <button title={'Copy ' + label} onClick={() => copy(label, value)}
      className="inline-flex shrink-0 items-center gap-2 rounded-lg border border-input px-3 py-2 text-sm hover:bg-muted">
      {feedback === label + ' copied' ? <CheckCircle size={15} /> : <Copy size={15} />}
      Copy {label}
    </button>
  )
  const display = connection === 'manual'
    ? 'your MCP address/mcp'
    : INSTANCE_URL_PLACEHOLDER + ' · port ' + connection.port + ' · /mcp'

  return (
    <div className="max-w-2xl space-y-4">
      <section className="sh-surface space-y-4 p-5">
        <h2 className="text-lg font-semibold">Connect an agent</h2>
        <p className="text-sm text-muted-foreground">
          Choose Streamable HTTP in your MCP client. The agent can read and change knowledge
          using the permissions of your key. An external assistant may send content to its provider.
        </p>
        {connection === 'manual' ? (
          <p role="status">Check the published MCP port in setup or ask your administrator for the
            external HTTPS address. Use the MCP service with the /mcp path.</p>
        ) : (
          <div className="flex flex-wrap items-center justify-between gap-3">
            <code className="text-sm">{display}</code>
            {copyButton('URL', connection.href)}
          </div>
        )}
        <p className="text-sm">
          Create a key in <Link className="text-primary underline" to="/settings?tab=api-keys">API Keys</Link>.
          Add it as the <code>X-Api-Key</code> header in your client. Keep the key private.
        </p>
      </section>
      <section className="sh-surface space-y-3 p-5">
        <h2 className="font-semibold">JSON configuration</h2>
        <p className="text-sm text-muted-foreground">
          For clients that accept mcpServers and custom headers, replace the placeholder in a private
          configuration file. Reconnect and try listing your vaults.
        </p>
        <pre className="whitespace-pre-wrap break-words rounded-lg bg-muted p-3 text-xs">{configuration(connection === 'manual' ? '<external MCP URL>' : 'http://<host>:' + connection.port + '/mcp')}</pre>
        {connection !== 'manual' && copyButton('configuration', configuration(connection.href))}
        <p className="text-sm" role="status">{feedback}</p>
      </section>
    </div>
  )
}
