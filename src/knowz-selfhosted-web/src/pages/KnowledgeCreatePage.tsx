import { useState, useRef, useCallback } from 'react'
import { useNavigate, Link } from 'react-router-dom'
import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query'
import { api } from '../lib/api-client'
import { ArrowLeft, Upload, X, Loader2, Paperclip, CheckCircle2, AlertCircle } from 'lucide-react'
import MarkdownContent from '../components/MarkdownContent'
import { formatFileSize } from '../lib/format-utils'

const KNOWLEDGE_TYPES = ['Note', 'Document', 'Image', 'Audio', 'Video', 'Code', 'Link']

interface PendingFile {
  id: string
  file: File
  fileRecordId?: string
  uploading: boolean
  error?: string
}

export default function KnowledgeCreatePage() {
  const navigate = useNavigate()
  const queryClient = useQueryClient()

  const [title, setTitle] = useState('')
  const [content, setContent] = useState('')
  const [type, setType] = useState('Note')
  const [vaultId, setVaultId] = useState('')
  const [tags, setTags] = useState('')
  const [source, setSource] = useState('')
  const [validationError, setValidationError] = useState('')
  const [activeTab, setActiveTab] = useState<'write' | 'preview'>('write')
  const [pendingFiles, setPendingFiles] = useState<PendingFile[]>([])
  const [isDragOver, setIsDragOver] = useState(false)
  const fileInputRef = useRef<HTMLInputElement>(null)

  const vaults = useQuery({
    queryKey: ['vaults', 'create'],
    queryFn: () => api.listVaults(false),
  })

  const isAnyUploading = pendingFiles.some((f) => f.uploading)

  const [vaultName, setVaultName] = useState('')
  const firstVault = useMutation({
    mutationFn: () => api.createVault({ name: vaultName.trim() }),
    onSuccess: async vault => {
      setVaultName('')
      setVaultId('')
      setValidationError('')
      await queryClient.invalidateQueries({ queryKey: ['vaults'], refetchType: 'none' })
      const refreshed = await vaults.refetch()
      if (refreshed.isError) return
      if (refreshed.data?.vaults.some(v => v.id === vault.id)) setVaultId(vault.id)
      else setValidationError('Vault created. Could not confirm access. Ask your administrator for write access before attaching files.')
    },
  })

  // Keep successful staging IDs across retries. A failed file must stop the
  // whole submission before the API commits the note and its attachments.
  const stageFile = async (pending: PendingFile) => {
    if (pending.fileRecordId) return pending.fileRecordId
    const update = (changes: Partial<PendingFile>) => setPendingFiles(files =>
      files.map(f => f.id === pending.id ? { ...f, ...changes } : f))
    update({ uploading: true, error: undefined })
    try {
      const { fileRecordId } = await api.uploadFile(pending.file)
      update({ uploading: false, fileRecordId })
      return fileRecordId
    } catch (error) {
      update({ uploading: false, error: 'Upload failed' })
      throw error
    }
  }

  const addFiles = useCallback(
    (files: FileList | File[]) => {
      const newPendingFiles: PendingFile[] = Array.from(files).map((file) => ({
        id: `${Date.now()}-${Math.random().toString(36).slice(2)}`,
        file,
        uploading: false,
      }))

      setPendingFiles((prev) => [...prev, ...newPendingFiles])
    },
    [],
  )

  const removeFile = useCallback((id: string) => {
    setPendingFiles((prev) => prev.filter((f) => f.id !== id))
  }, [])

  const handleFileSelect = (e: React.ChangeEvent<HTMLInputElement>) => {
    if (e.target.files && e.target.files.length > 0) {
      addFiles(e.target.files)
    }
    if (fileInputRef.current) {
      fileInputRef.current.value = ''
    }
  }

  const handleDragOver = useCallback((e: React.DragEvent) => {
    e.preventDefault()
    setIsDragOver(true)
  }, [])

  const handleDragLeave = useCallback((e: React.DragEvent) => {
    e.preventDefault()
    setIsDragOver(false)
  }, [])

  const handleDrop = useCallback(
    (e: React.DragEvent) => {
      e.preventDefault()
      setIsDragOver(false)
      if (e.dataTransfer.files.length > 0) {
        addFiles(e.dataTransfer.files)
      }
    },
    [addFiles],
  )

  const createMut = useMutation({
    mutationFn: async () => {
      const completedFileRecordIds: string[] = []
      for (const file of pendingFiles) completedFileRecordIds.push(await stageFile(file))

      return api.createKnowledge({
        title: title || undefined,
        content,
        type,
        vaultId: vaultId || undefined,
        tags: tags
          .split(',')
          .map((t) => t.trim())
          .filter(Boolean),
        source: source || undefined,
        attachmentFileRecordIds: completedFileRecordIds.length > 0 ? completedFileRecordIds : undefined,
      }).catch((error: unknown) => {
        if (error instanceof Error && 'status' in error && typeof error.status === 'number' &&
            error.status >= 400 && error.status < 500 && error.status !== 408) throw error
        throw new Error('Save unconfirmed. Check your library in another tab before trying again to avoid a duplicate.')
      })
    },
    retry: false,
    onSuccess: (data) => {
      queryClient.invalidateQueries({ queryKey: ['knowledge'] })
      navigate(`/knowledge/${data.id}`)
    },
  })

  const handleSubmit = (e: React.FormEvent) => {
    e.preventDefault()
    setValidationError('')
    if (createMut.isPending || firstVault.isPending) return
    if (!content.trim()) {
      setValidationError('Add some content, even a short description of your files.')
      return
    }
    if (pendingFiles.length && (vaults.isError || !vaults.data?.vaults.some(v => v.id === vaultId))) {
      setValidationError('Choose a writable vault for your attachments before saving.')
      return
    }
    createMut.mutate()
  }

  return (
    <div className="mx-auto max-w-3xl space-y-4">
      <Link
        to="/knowledge"
        className="inline-flex items-center gap-1 text-sm text-muted-foreground hover:text-foreground transition-colors"
      >
        <ArrowLeft size={16} /> Back to Knowledge
      </Link>

      <h1 className="text-2xl font-bold">Create Knowledge</h1>

      <form onSubmit={handleSubmit}>
        <fieldset disabled={createMut.isPending || firstVault.isPending} className="min-w-0 space-y-4">
          <div>
            <label htmlFor="note-Title" className="block text-sm font-medium mb-1">Title</label>
            <input
              type="text"
              id="note-Title" value={title}
              onChange={(e) => setTitle(e.target.value)}
              placeholder="Optional - auto-generated from content if empty"
              className="w-full px-3 py-2 border border-input rounded-md bg-card text-sm"
            />
          </div>

          <div>
            <label htmlFor="note-content" className="block text-sm font-medium mb-1">
              Content (required)
            </label>
            <div className="border border-input rounded-md overflow-hidden">
              <div className="flex border-b border-input bg-muted">
                <button
                  type="button"
                  onClick={() => setActiveTab('write')}
                  className={`px-4 py-2 text-sm font-medium transition-colors ${
                    activeTab === 'write'
                      ? 'text-foreground bg-card border-b-2 border-foreground'
                      : 'text-muted-foreground hover:text-foreground'
                  }`}
                >
                  Write
                </button>
                <button
                  type="button"
                  onClick={() => setActiveTab('preview')}
                  className={`px-4 py-2 text-sm font-medium transition-colors ${
                    activeTab === 'preview'
                      ? 'text-foreground bg-card border-b-2 border-foreground'
                      : 'text-muted-foreground hover:text-foreground'
                  }`}
                >
                  Preview
                </button>
              </div>
              {activeTab === 'write' ? (
                <textarea
                  id="note-content" value={content}
                  onChange={(e) => setContent(e.target.value)}
                  rows={12}
                  placeholder="Enter knowledge content... (supports Markdown)"
                  className="w-full px-3 py-2 bg-card text-sm font-mono border-0 focus:ring-0 focus:outline-none"
                />
              ) : (
                <div className="px-3 py-2 bg-card min-h-[288px]">
                  {content.trim() ? (
                    <MarkdownContent content={content} />
                  ) : (
                    <p className="text-muted-foreground text-sm italic">
                      Nothing to preview
                    </p>
                  )}
                </div>
              )}
            </div>
          </div>

          {/* File Upload Zone */}
          <div>
            <label className="block text-sm font-medium mb-1">Attachments</label>
            <button type="button"
              onDragOver={handleDragOver}
              onDragLeave={handleDragLeave}
              onDrop={createMut.isPending ? e => e.preventDefault() : handleDrop}
              onClick={() => fileInputRef.current?.click()}
              className={`border-2 border-dashed rounded-lg w-full p-6 text-center cursor-pointer transition-colors ${
                isDragOver
                  ? 'border-primary bg-primary/5'
                  : 'border-border hover:border-primary/50 hover:bg-muted/30'
              }`}
            >
              <Upload size={24} className="mx-auto text-muted-foreground mb-2" />
              <span className="text-sm text-muted-foreground">
                <span className="font-medium text-foreground">Choose files</span> or drag and drop
              </span>
              <span className="block text-xs text-muted-foreground mt-1">
                Files upload when you press Create. Retry to finish any interrupted uploads.
              </span>
            </button>
            <input
              ref={fileInputRef}
              type="file"
              multiple
              onChange={handleFileSelect}
              className="hidden"
            />

            {/* Pending files list */}
            {pendingFiles.length > 0 && (
              <div className="mt-3 space-y-2">
                {pendingFiles.map((pf) => (
                  <div
                    key={pf.id}
                    className="flex items-center gap-3 px-3 py-2 bg-card border border-border/60 rounded-lg"
                  >
                    <Paperclip size={14} className="text-muted-foreground flex-shrink-0" />
                    <div className="flex-1 min-w-0">
                      <p className="text-sm truncate">{pf.file.name}</p>
                      <p className="text-[10px] text-muted-foreground">{formatFileSize(pf.file.size)}</p>
                    </div>
                    <div className="flex items-center gap-2 flex-shrink-0">
                      {pf.uploading && (
                        <Loader2 size={14} className="animate-spin text-primary" />
                      )}
                      {pf.fileRecordId && !pf.uploading && (
                        <CheckCircle2 size={14} className="text-green-600 dark:text-green-400" />
                      )}
                      {pf.error && (
                        <span className="flex items-center gap-1 text-[10px] text-red-600 dark:text-red-400">
                          <AlertCircle size={12} />
                          {pf.error}
                        </span>
                      )}
                      <button
                        type="button"
                        onClick={(e) => {
                          e.stopPropagation()
                          removeFile(pf.id)
                        }}
                        className="p-1 text-muted-foreground hover:text-red-600 rounded transition-colors"
                        title="Remove"
                      >
                        <X size={14} />
                      </button>
                    </div>
                  </div>
                ))}
              </div>
            )}
          </div>

          <div className="grid grid-cols-1 sm:grid-cols-2 gap-4">
            <div>
              <label htmlFor="note-Type" className="block text-sm font-medium mb-1">Type</label>
              <select
                id="note-Type" value={type}
                onChange={(e) => setType(e.target.value)}
                className="w-full px-3 py-2 border border-input rounded-md bg-card text-sm"
              >
                {KNOWLEDGE_TYPES.map((t) => (
                  <option key={t} value={t}>{t}</option>
                ))}
              </select>
            </div>

            <div>
              <label htmlFor="destination" className="block text-sm font-medium mb-1">Vault</label>
              <select
                id="destination"
                value={vaultId}
                onChange={(e) => setVaultId(e.target.value)}
                className="w-full px-3 py-2 border border-input rounded-md bg-card text-sm"
              >
                <option value="">{pendingFiles.length ? 'Choose a vault' : 'Default if available'}</option>
                {vaults.data?.vaults.map((v) => (
                  <option key={v.id} value={v.id}>{v.name}</option>
                ))}
              </select>
            </div>
          </div>

          {pendingFiles.length > 0 && vaults.isError && (
            <p role="alert">Could not load vaults. <button className="underline" type="button" onClick={() => vaults.refetch()}>Retry</button></p>
          )}
          {pendingFiles.length > 0 && vaults.data?.vaults.length === 0 && (
            <div className="space-y-2 rounded-lg border p-4">
              <p className="text-sm">Attachments need a vault. Create one here to keep your draft open.</p>
              <label className="block text-sm font-medium" htmlFor="new-vault">New vault name</label>
              <div className="flex flex-wrap gap-2">
                <input id="new-vault" className="min-w-0 flex-1 rounded-md border bg-card px-3 py-2 text-sm"
                  value={vaultName} onChange={e => setVaultName(e.target.value)} />
                <button type="button" disabled={!vaultName.trim()} className="rounded-md border px-3 py-2 text-sm disabled:opacity-50"
                  onClick={() => firstVault.mutate()}>Create vault</button>
              </div>
              {firstVault.error && <p role="alert">{firstVault.error.message}</p>}
            </div>
          )}

          <div>
            <label htmlFor="note-Tags" className="block text-sm font-medium mb-1">Tags</label>
            <input
              type="text"
              id="note-Tags" value={tags}
              onChange={(e) => setTags(e.target.value)}
              placeholder="Comma-separated tags"
              className="w-full px-3 py-2 border border-input rounded-md bg-card text-sm"
            />
          </div>

          <div>
            <label htmlFor="note-Source" className="block text-sm font-medium mb-1">Source</label>
            <input
              type="text"
              id="note-Source" value={source}
              onChange={(e) => setSource(e.target.value)}
              placeholder="URL or reference (optional)"
              className="w-full px-3 py-2 border border-input rounded-md bg-card text-sm"
            />
          </div>

          {validationError && <p role="alert" className="text-red-600 dark:text-red-400 text-sm">{validationError}</p>}
          {createMut.error && (
            <p role="alert" className="text-red-600 dark:text-red-400 text-sm">
              {createMut.error instanceof Error ? createMut.error.message : 'Failed to create'}
            </p>
          )}

          <button
            type="submit"
            disabled={createMut.isPending || isAnyUploading}
            className="px-6 py-2 bg-primary text-primary-foreground rounded-md text-sm font-medium disabled:opacity-50 hover:opacity-90 transition-opacity"
          >
            {isAnyUploading ? 'Uploading files...' : createMut.isPending ? 'Creating...' : 'Create'}
          </button>
        </fieldset>
      </form>
    </div>
  )
}
