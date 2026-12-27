import { useEffect, useRef, useState } from 'react'
import { Link } from 'react-router-dom'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import {
  Check,
  Cloud,
  Copy,
  ExternalLink,
  Loader2,
  Lock,
  MessageSquarePlus,
  RefreshCw,
  Share2,
  Trash2,
  X,
} from 'lucide-react'
import { api, ApiError } from '../lib/api-client'
import { toUserError } from '../lib/toUserError'
import type {
  CloudRelayShareDto,
  CloudShareAccessLevel,
  CloudSharePageLayout,
} from '../lib/types'
import { AnchoredPortal } from './ui/AnchoredPortal'

interface CloudSharePopoverProps {
  knowledgeId: string
  knowledgeTitle: string
  disabled?: boolean
  disabledReason?: string
}

const LAYOUT_OPTIONS: { value: CloudSharePageLayout; label: string }[] = [
  { value: 'auto', label: 'Auto' },
  { value: 'classic', label: 'Classic' },
  { value: 'spotlight', label: 'Spotlight' },
  { value: 'article', label: 'Article' },
  { value: 'gallery', label: 'Gallery' },
  { value: 'document', label: 'Document' },
  { value: 'reference', label: 'Reference' },
  { value: 'timeline', label: 'Timeline' },
  { value: 'audio', label: 'Audio' },
  { value: 'showcase', label: 'Showcase' },
]

export default function CloudSharePopover({
  knowledgeId,
  knowledgeTitle,
  disabled = false,
  disabledReason,
}: CloudSharePopoverProps) {
  const queryClient = useQueryClient()
  const triggerRef = useRef<HTMLButtonElement>(null)
  const panelRef = useRef<HTMLDivElement>(null)

  const [open, setOpen] = useState(false)
  const [accessLevel, setAccessLevel] = useState<CloudShareAccessLevel>('Public')
  const [pageLayout, setPageLayout] = useState<CloudSharePageLayout>('auto')
  const [hostPrompt, setHostPrompt] = useState('')
  const [passcode, setPasscode] = useState('')
  const [allowComments, setAllowComments] = useState(true)
  const [allowUploads, setAllowUploads] = useState(false)
  const [allowReactions, setAllowReactions] = useState(true)
  const [allowNameOnlyContribution, setAllowNameOnlyContribution] = useState(false)
  const [requireApproval, setRequireApproval] = useState(false)
  const [copiedCode, setCopiedCode] = useState<string | null>(null)
  /** The share whose last replies could not be copied. Revoking it again deletes them too. */
  const [uncollectedCode, setUncollectedCode] = useState<string | null>(null)
  const [feedback, setFeedback] = useState<{ type: 'success' | 'error'; text: string } | null>(null)

  useEffect(() => {
    if (!open) return

    const handlePointerDown = (event: MouseEvent) => {
      const target = event.target as Node
      if (panelRef.current?.contains(target) || triggerRef.current?.contains(target)) {
        return
      }
      setOpen(false)
    }

    const handleKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        setOpen(false)
        triggerRef.current?.focus()
      }
    }

    document.addEventListener('mousedown', handlePointerDown)
    document.addEventListener('keydown', handleKeyDown)
    return () => {
      document.removeEventListener('mousedown', handlePointerDown)
      document.removeEventListener('keydown', handleKeyDown)
    }
  }, [open])

  const statusQuery = useQuery({
    queryKey: ['cloud-share-status'],
    queryFn: () => api.getCloudShareStatus(),
    enabled: open && !disabled,
    staleTime: 30_000,
  })

  const connected = statusQuery.data?.connected === true

  const sharesQuery = useQuery({
    queryKey: ['cloud-shares', knowledgeId],
    queryFn: () => api.listCloudShares(knowledgeId),
    enabled: open && !disabled && connected,
  })

  const publishMut = useMutation({
    mutationFn: () =>
      api.createCloudShare({
        knowledgeId,
        accessLevel,
        pageLayout,
        pagePalette: 'auto',
        allowComments,
        allowUploads,
        hostPrompt: hostPrompt.trim() || null,
        requireApproval,
        allowReactions,
        allowNameOnlyContribution,
        passcode: passcode.trim() || null,
      }),
    onSuccess: async (created) => {
      queryClient.invalidateQueries({ queryKey: ['cloud-shares', knowledgeId] })
      setPasscode('')
      setFeedback({ type: 'success', text: 'Published share link via Knowz Cloud.' })
      await copyUrl(created.shortCode, created.shareUrl)
    },
    onError: (err) => {
      setFeedback({ type: 'error', text: toUserError(err) })
    },
  })

  const revokeMut = useMutation({
    mutationFn: (shortCode: string) =>
      api.revokeCloudShare(shortCode, knowledgeId, shortCode === uncollectedCode),
    onSuccess: () => {
      setUncollectedCode(null)
      queryClient.invalidateQueries({ queryKey: ['comments', knowledgeId] })
      queryClient.invalidateQueries({ queryKey: ['cloud-shares', knowledgeId] })
      setFeedback({ type: 'success', text: 'Share link revoked on Knowz Cloud.' })
    },
    onError: (err, shortCode) => {
      if (err instanceof ApiError && err.status === 422) {
        setUncollectedCode(shortCode)
        queryClient.invalidateQueries({ queryKey: ['cloud-shares', knowledgeId] })
        setFeedback({
          type: 'error',
          text: 'The page is off, but some visitor replies could not be copied yet. Sync them again, or delete them with the share.',
        })
        return
      }
      setFeedback({ type: 'error', text: toUserError(err) })
    },
  })

  const pullMut = useMutation({
    mutationFn: (shortCode: string) => api.pullCloudShareContributions(shortCode, knowledgeId),
    onSuccess: (res) => {
      queryClient.invalidateQueries({ queryKey: ['comments', knowledgeId] })
      queryClient.invalidateQueries({ queryKey: ['cloud-shares', knowledgeId] })
      const left = res.filesLeftOnRelay ?? 0
      const imported =
        res.importedCount > 0
          ? `Imported ${res.importedCount} visitor ${res.importedCount === 1 ? 'reply' : 'replies'} into local comments.`
          : left > 0 ? '' : 'No new visitor replies to import.'
      const waiting =
        left > 0 ? `${left} visitor ${left === 1 ? 'file' : 'files'} could not be copied. Sync again to retry.` : ''
      setFeedback({ type: 'success', text: [imported, waiting].filter(Boolean).join(' ') })
    },
    onError: (err) => {
      setFeedback({ type: 'error', text: toUserError(err) })
    },
  })

  const copyUrl = async (shortCode: string, url: string) => {
    try {
      await navigator.clipboard.writeText(url)
      setCopiedCode(shortCode)
      window.setTimeout(() => {
        setCopiedCode((prev) => (prev === shortCode ? null : prev))
      }, 2000)
    } catch {
      // Clipboard API may be unavailable in restricted contexts.
    }
  }

  const shares: CloudRelayShareDto[] = sharesQuery.data ?? []
  const activeShares = shares.filter((s) => s.isActive)

  return (
    <>
      <button
        ref={triggerRef}
        type="button"
        disabled={disabled}
        onClick={() => {
          if (disabled) return
          setFeedback(null)
          setOpen((prev) => !prev)
        }}
        title={
          disabled
            ? disabledReason ?? 'Encrypted or protected items cannot be shared via Knowz Cloud.'
            : 'Share via Knowz Cloud'
        }
        aria-expanded={open}
        aria-haspopup="dialog"
        className="inline-flex items-center gap-1.5 px-3 py-1.5 border border-input rounded-md text-sm disabled:opacity-50 disabled:cursor-not-allowed hover:bg-muted transition-colors"
      >
        <Share2 size={14} /> Share
      </button>

      <AnchoredPortal
        open={open && !disabled}
        anchorRef={triggerRef}
        panelRef={panelRef}
        placement="bottom-end"
        role="dialog"
        aria-label={`Share ${knowledgeTitle} via Knowz Cloud`}
        className="w-[380px] max-w-[calc(100vw-1rem)] max-h-[85vh] overflow-y-auto rounded-xl border border-border bg-card p-4 shadow-lg"
      >
        <div className="flex items-start justify-between gap-2 pb-3 border-b border-border/60">
          <div className="flex items-center gap-2 min-w-0">
            <Cloud size={16} className="text-primary shrink-0" />
            <div className="min-w-0">
              <h2 className="text-sm font-semibold leading-tight">Share via Knowz Cloud</h2>
              {connected && statusQuery.data?.destinationName && (
                <p className="text-[11px] text-muted-foreground truncate">
                  Destination: {statusQuery.data.destinationName}
                </p>
              )}
            </div>
          </div>
          <button
            type="button"
            onClick={() => setOpen(false)}
            aria-label="Close share popover"
            className="p-1 rounded-md text-muted-foreground hover:text-foreground hover:bg-muted transition-colors"
          >
            <X size={14} />
          </button>
        </div>

        <div className="pt-3 space-y-4">
          {statusQuery.isLoading ? (
            <div className="flex items-center gap-2 py-4 text-sm text-muted-foreground">
              <Loader2 size={15} className="animate-spin" />
              Checking Knowz Cloud connection…
            </div>
          ) : statusQuery.error ? (
            <p className="text-xs text-red-600 dark:text-red-400">
              {toUserError(statusQuery.error)}
            </p>
          ) : !connected ? (
            <div className="rounded-lg border border-border/70 bg-muted/40 p-3.5 space-y-2.5">
              <p className="text-sm font-medium">Knowz Cloud is not connected</p>
              <p className="text-xs text-muted-foreground leading-relaxed">
                This instance stays private and exposes no public share routes. Link your Knowz
                Cloud account in Destinations to publish sanitized share links and pull visitor
                replies back into local comments.
              </p>
              <Link
                to="/sync"
                onClick={() => setOpen(false)}
                className="inline-flex items-center gap-1 text-xs font-medium text-primary hover:underline"
              >
                Set up Knowz Cloud in Destinations →
              </Link>
            </div>
          ) : (
            <>
              {feedback && (
                <p
                  role="status"
                  className={`rounded-md px-2.5 py-1.5 text-xs ${
                    feedback.type === 'success'
                      ? 'bg-green-500/10 text-green-700 dark:text-green-400'
                      : 'bg-red-500/10 text-red-700 dark:text-red-400'
                  }`}
                >
                  {feedback.text}
                </p>
              )}

              {/* Active relayed shares for this item */}
              {sharesQuery.isLoading ? (
                <div className="flex items-center gap-2 text-xs text-muted-foreground">
                  <Loader2 size={13} className="animate-spin" />
                  Loading active links…
                </div>
              ) : sharesQuery.error ? (
                <p className="text-xs text-red-600 dark:text-red-400">
                  {toUserError(sharesQuery.error)}
                </p>
              ) : activeShares.length > 0 ? (
                <div className="space-y-2">
                  <p className="text-xs font-medium text-muted-foreground">Active share links</p>
                  {activeShares.map((share) => (
                    <div
                      key={share.shortCode}
                      className="rounded-lg border border-border/70 bg-muted/30 p-2.5 space-y-2"
                    >
                      <div className="flex items-center justify-between gap-2">
                        <a
                          href={share.shareUrl}
                          target="_blank"
                          rel="noreferrer"
                          className="inline-flex items-center gap-1 text-xs font-medium text-primary hover:underline truncate"
                        >
                          <span className="truncate">{share.shareUrl}</span>
                          <ExternalLink size={11} className="shrink-0" />
                        </a>
                        <span className="shrink-0 rounded bg-muted px-1.5 py-0.5 text-[10px] text-muted-foreground">
                          {share.accessLevel} · {share.pageLayout}
                        </span>
                      </div>

                      <div className="flex flex-wrap items-center gap-1.5">
                        <button
                          type="button"
                          onClick={() => copyUrl(share.shortCode, share.shareUrl)}
                          className="inline-flex items-center gap-1 px-2 py-1 rounded border border-input bg-card text-xs hover:bg-muted transition-colors"
                        >
                          {copiedCode === share.shortCode ? (
                            <>
                              <Check size={12} className="text-green-600" /> Copied
                            </>
                          ) : (
                            <>
                              <Copy size={12} /> Copy Link
                            </>
                          )}
                        </button>

                        <button
                          type="button"
                          onClick={() => pullMut.mutate(share.shortCode)}
                          disabled={pullMut.isPending}
                          className="inline-flex items-center gap-1 px-2 py-1 rounded border border-input bg-card text-xs hover:bg-muted disabled:opacity-50 transition-colors"
                        >
                          {pullMut.isPending && pullMut.variables === share.shortCode ? (
                            <Loader2 size={12} className="animate-spin" />
                          ) : (
                            <RefreshCw size={12} />
                          )}
                          Sync Visitor Replies
                          {share.pendingContributionCount > 0 && (
                            <span className="ml-0.5 rounded-full bg-primary/15 px-1.5 text-[10px] font-semibold text-primary">
                              {share.pendingContributionCount}
                            </span>
                          )}
                        </button>

                        <button
                          type="button"
                          onClick={() => revokeMut.mutate(share.shortCode)}
                          disabled={revokeMut.isPending}
                          className="inline-flex items-center gap-1 px-2 py-1 rounded border border-red-300 dark:border-red-800 text-red-600 dark:text-red-400 text-xs hover:bg-red-50 dark:hover:bg-red-950/30 disabled:opacity-50 transition-colors ml-auto"
                        >
                          <Trash2 size={12} /> {share.shortCode === uncollectedCode ? 'Delete with replies' : 'Revoke'}
                        </button>
                      </div>
                    </div>
                  ))}
                </div>
              ) : null}

              {/* Publish form */}
              <div className="space-y-3 pt-1 border-t border-border/50">
                <p className="text-xs font-medium text-muted-foreground">
                  {activeShares.length > 0 ? 'Publish another snapshot' : 'Publish a snapshot'}
                </p>

                <div className="grid grid-cols-2 gap-2">
                  <label className="space-y-1 text-xs">
                    <span className="text-muted-foreground">Audience</span>
                    <select
                      value={accessLevel}
                      onChange={(e) => setAccessLevel(e.target.value as CloudShareAccessLevel)}
                      className="w-full rounded-md border border-input bg-card px-2 py-1.5 text-xs"
                    >
                      <option value="Public">Anyone with link</option>
                      <option value="ExplicitOnly">Verified visitors only</option>
                    </select>
                  </label>

                  <label className="space-y-1 text-xs">
                    <span className="text-muted-foreground">Layout</span>
                    <select
                      value={pageLayout}
                      onChange={(e) => setPageLayout(e.target.value as CloudSharePageLayout)}
                      className="w-full rounded-md border border-input bg-card px-2 py-1.5 text-xs"
                    >
                      {LAYOUT_OPTIONS.map((opt) => (
                        <option key={opt.value} value={opt.value}>
                          {opt.label}
                        </option>
                      ))}
                    </select>
                  </label>
                </div>

                <label className="block space-y-1 text-xs">
                  <span className="inline-flex items-center gap-1 text-muted-foreground">
                    <MessageSquarePlus size={12} /> Host prompt (optional)
                  </span>
                  <input
                    type="text"
                    value={hostPrompt}
                    onChange={(e) => setHostPrompt(e.target.value)}
                    maxLength={500}
                    placeholder="Ask visitors a question or invite memories…"
                    className="w-full rounded-md border border-input bg-card px-2.5 py-1.5 text-xs"
                  />
                </label>

                <label className="block space-y-1 text-xs">
                  <span className="inline-flex items-center gap-1 text-muted-foreground">
                    <Lock size={12} /> Passcode (optional)
                  </span>
                  <input
                    type="password"
                    value={passcode}
                    onChange={(e) => setPasscode(e.target.value)}
                    maxLength={128}
                    autoComplete="new-password"
                    placeholder="Leave blank for open link"
                    className="w-full rounded-md border border-input bg-card px-2.5 py-1.5 text-xs"
                  />
                </label>

                <div className="grid grid-cols-2 gap-y-1.5 gap-x-2 text-xs">
                  <label className="inline-flex items-center gap-1.5 cursor-pointer">
                    <input
                      type="checkbox"
                      checked={allowComments}
                      onChange={(e) => setAllowComments(e.target.checked)}
                    />
                    <span>Allow comments</span>
                  </label>
                  <label className="inline-flex items-center gap-1.5 cursor-pointer">
                    <input
                      type="checkbox"
                      checked={allowReactions}
                      onChange={(e) => setAllowReactions(e.target.checked)}
                    />
                    <span>Allow reactions</span>
                  </label>
                  <label className="inline-flex items-center gap-1.5 cursor-pointer">
                    <input
                      type="checkbox"
                      checked={allowUploads}
                      onChange={(e) => setAllowUploads(e.target.checked)}
                    />
                    <span>Voice and video replies</span>
                  </label>
                  <label className="inline-flex items-center gap-1.5 cursor-pointer">
                    <input
                      type="checkbox"
                      checked={allowNameOnlyContribution}
                      onChange={(e) => setAllowNameOnlyContribution(e.target.checked)}
                    />
                    <span>Name-only replies</span>
                  </label>
                  <label className="inline-flex items-center gap-1.5 cursor-pointer">
                    <input
                      type="checkbox"
                      checked={requireApproval}
                      onChange={(e) => setRequireApproval(e.target.checked)}
                    />
                    <span>Require approval</span>
                  </label>
                </div>

                <button
                  type="button"
                  onClick={() => publishMut.mutate()}
                  disabled={publishMut.isPending}
                  className="w-full inline-flex items-center justify-center gap-1.5 rounded-md bg-primary px-3 py-2 text-xs font-medium text-primary-foreground hover:opacity-95 disabled:opacity-50 transition-opacity"
                >
                  {publishMut.isPending ? (
                    <>
                      <Loader2 size={13} className="animate-spin" /> Publishing…
                    </>
                  ) : (
                    <>
                      <Cloud size={13} /> Publish via Knowz Cloud
                    </>
                  )}
                </button>
              </div>
            </>
          )}
        </div>
      </AnchoredPortal>
    </>
  )
}
