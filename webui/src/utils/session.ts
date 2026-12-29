import { rpc } from '@/bridge/rpc'
import { useWorkspacesStore } from '@/stores/workspaces'
import { useTerminalsStore, type SerializedWorkspaceTerminals } from '@/stores/terminals'
import { useFilesStore } from '@/stores/files'
import { useLayoutStore } from '@/stores/layout'

export interface SessionWorkspaceData {
  terminals?: SerializedWorkspaceTerminals
  files?: {
    openPaths?: string[]
    activePath?: string
    previewFlags?: Record<string, boolean>
  }
}

export interface SessionData {
  version?: number
  activeWorkspaceId?: string
  layout?: {
    sidebarWidth?: number
    editorWidth?: number
    sidebarCollapsed?: boolean
    sidebarTab?: 'files' | 'git' | 'sessions' | 'codex' | 'makefile' | 'npm' | 'history' | 'skills'
    editorVisible?: boolean
    theme?: 'dark' | 'light'
    wordWrap?: boolean
  }
  workspaces?: Record<string, SessionWorkspaceData>
}

export async function loadSession(): Promise<SessionData | null> {
  try {
    const res = await rpc.invoke('session.load')
    if (!res.data) return null
    const data = JSON.parse(res.data)
    if (!data || typeof data !== 'object') return null
    return data as SessionData
  } catch {
    return null
  }
}

let saveTimer = 0

export function scheduleSessionSave() {
  if (saveTimer) window.clearTimeout(saveTimer)
  saveTimer = window.setTimeout(() => {
    saveTimer = 0
    void saveSessionNow()
  }, 800)
}

export async function saveSessionNow() {
  const workspaces = useWorkspacesStore()
  const terminals = useTerminalsStore()
  const files = useFilesStore()
  const layout = useLayoutStore()

  const data: SessionData = {
    version: 1,
    activeWorkspaceId: workspaces.activeId,
    layout: {
      sidebarWidth: layout.sidebarWidth,
      editorWidth: layout.editorWidth,
      sidebarCollapsed: layout.sidebarCollapsed,
      sidebarTab: layout.sidebarTab,
      editorVisible: layout.editorVisible,
      theme: layout.theme,
      wordWrap: layout.wordWrap,
    },
    workspaces: {},
  }

  for (const ws of workspaces.workspaces) {
    const entry: SessionWorkspaceData = {}
    const t = terminals.serializeWorkspace(ws.id)
    if (t) entry.terminals = t
    const f = files.serializeWorkspace(ws.id)
    if (f) entry.files = f
    if (Object.keys(entry).length > 0) data.workspaces![ws.id] = entry
  }

  try {
    await rpc.invoke('session.save', { data: JSON.stringify(data) })
  } catch {
    // 保存失败不影响使用
  }
}
