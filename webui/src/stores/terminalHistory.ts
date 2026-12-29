import { defineStore } from 'pinia'
import type { SerializedNode } from './terminals'

/** 被回收（或关闭）后保留在「历史终端」里的终端标签快照。 */
export interface TerminalHistoryEntry {
  id: string
  workspaceId: string
  workspaceName: string
  title: string
  /** 标签分屏结构（与 session.json 相同的序列化格式），恢复时据此重建窗格。 */
  root: SerializedNode
  paneCount: number
  /** 含 Claude / Codex 终端时记录类型，恢复时会自动接回原会话。 */
  agentKind?: 'claude' | 'codex'
  /** 回收前最后一次被查看的时间（毫秒时间戳）。 */
  lastActiveAt: number
  /** 回收时间（毫秒时间戳）。 */
  reclaimedAt: number
}

const STORAGE_KEY = 'termwork.terminalHistory.v1'
const MAX_ENTRIES = 100

function isValidNode(node: unknown): node is SerializedNode {
  if (!node || typeof node !== 'object') return false
  const value = node as Record<string, unknown>
  if (value.type === 'leaf') return true
  if (value.type === 'split') return isValidNode(value.first) && isValidNode(value.second)
  return false
}

function isValidEntry(value: unknown): value is TerminalHistoryEntry {
  if (!value || typeof value !== 'object') return false
  const entry = value as Record<string, unknown>
  return (
    typeof entry.id === 'string' &&
    typeof entry.workspaceId === 'string' &&
    typeof entry.title === 'string' &&
    typeof entry.reclaimedAt === 'number' &&
    isValidNode(entry.root)
  )
}

function loadEntries(): TerminalHistoryEntry[] {
  try {
    const raw = localStorage.getItem(STORAGE_KEY)
    if (!raw) return []
    const parsed = JSON.parse(raw) as unknown
    if (!Array.isArray(parsed)) return []
    return parsed.filter(isValidEntry).slice(0, MAX_ENTRIES)
  } catch {
    return []
  }
}

function persist(entries: TerminalHistoryEntry[]) {
  try {
    localStorage.setItem(STORAGE_KEY, JSON.stringify(entries))
  } catch {
    // 无痕/受限环境下忽略
  }
}

export const useTerminalHistoryStore = defineStore('terminalHistory', {
  state: () => ({
    entries: loadEntries(),
  }),
  actions: {
    add(entry: TerminalHistoryEntry) {
      this.entries.unshift(entry)
      if (this.entries.length > MAX_ENTRIES) this.entries = this.entries.slice(0, MAX_ENTRIES)
      persist(this.entries)
    },
    remove(id: string) {
      const next = this.entries.filter((entry) => entry.id !== id)
      if (next.length === this.entries.length) return
      this.entries = next
      persist(this.entries)
    },
    clear() {
      this.entries = []
      persist(this.entries)
    },
    clearByWorkspace(workspaceId: string) {
      const next = this.entries.filter((entry) => entry.workspaceId !== workspaceId)
      if (next.length === this.entries.length) return
      this.entries = next
      persist(this.entries)
    },
  },
})
