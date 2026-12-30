import { defineStore } from 'pinia'
import { applyDocumentTheme, loadStoredTheme, storeTheme, type ThemeMode } from '@/utils/theme'

const WORD_WRAP_KEY = 'sigxorworkbench.wordWrap'
const RAIL_MODE_KEY = 'sigxorworkbench.workspaceRailMode'
const GIT_QUICK_DIFF_KEY = 'sigxorworkbench.git.quickDiff'
const GIT_BLAME_KEY = 'sigxorworkbench.git.blame'
const RAIL_WIDTH_KEY = 'sigxorworkbench.workspaceRailWidth'
const HIDDEN_DIRS_KEY = 'sigxorworkbench.hiddenDirs'
const AUTO_RECLAIM_KEY = 'sigxorworkbench.autoReclaimTerminals'
const RECLAIM_MINUTES_KEY = 'sigxorworkbench.terminalReclaimMinutes'

export const RECLAIM_MINUTES_DEFAULT = 10
export const RECLAIM_MINUTES_MIN = 1
export const RECLAIM_MINUTES_MAX = 1440

const RAIL_WIDTH_DEFAULT = 170
const RAIL_WIDTH_MIN = 120
const RAIL_WIDTH_MAX = 480

export type WorkspaceRailMode = 'icons' | 'list'

/** 解析隐藏目录设置：支持逗号、分号、空格、换行分隔，忽略空项并按不区分大小写去重。 */
export function parseHiddenDirs(text: string): string[] {
  const seen = new Set<string>()
  const result: string[] = []
  for (const part of (text ?? '').split(/[\s,，;；]+/)) {
    const name = part.trim()
    if (!name) continue
    const key = name.toLowerCase()
    if (seen.has(key)) continue
    seen.add(key)
    result.push(name)
  }
  return result
}

function loadStoredHiddenDirs(): string[] {
  try {
    const raw = localStorage.getItem(HIDDEN_DIRS_KEY)
    if (!raw) return []
    const parsed = JSON.parse(raw) as unknown
    if (Array.isArray(parsed)) {
      return parseHiddenDirs(parsed.filter((item): item is string => typeof item === 'string').join('\n'))
    }
    return []
  } catch {
    return []
  }
}

function storeHiddenDirs(dirs: string[]) {
  try {
    localStorage.setItem(HIDDEN_DIRS_KEY, JSON.stringify(dirs))
  } catch {
    // 无痕/受限环境下忽略
  }
}

function loadStoredRailWidth(): number {
  try {
    const raw = Number(localStorage.getItem(RAIL_WIDTH_KEY))
    if (!Number.isFinite(raw) || raw <= 0) return RAIL_WIDTH_DEFAULT
    return Math.min(RAIL_WIDTH_MAX, Math.max(RAIL_WIDTH_MIN, raw))
  } catch {
    return RAIL_WIDTH_DEFAULT
  }
}

function storeRailWidth(width: number) {
  try {
    localStorage.setItem(RAIL_WIDTH_KEY, String(width))
  } catch {
    // 无痕/受限环境下忽略
  }
}

function loadStoredRailMode(): WorkspaceRailMode {
  try {
    return localStorage.getItem(RAIL_MODE_KEY) === 'list' ? 'list' : 'icons'
  } catch {
    return 'icons'
  }
}

function storeRailMode(mode: WorkspaceRailMode) {
  try {
    localStorage.setItem(RAIL_MODE_KEY, mode)
  } catch {
    // 无痕/受限环境下忽略
  }
}

function loadStoredWordWrap(): boolean {
  try {
    return localStorage.getItem(WORD_WRAP_KEY) === '1'
  } catch {
    return false
  }
}

function storeWordWrap(value: boolean) {
  try {
    localStorage.setItem(WORD_WRAP_KEY, value ? '1' : '0')
  } catch {
    // 无痕/受限环境下忽略
  }
}

function loadStoredReclaimMinutes(): number {
  try {
    const raw = Number(localStorage.getItem(RECLAIM_MINUTES_KEY))
    if (!Number.isFinite(raw) || raw <= 0) return RECLAIM_MINUTES_DEFAULT
    return Math.min(RECLAIM_MINUTES_MAX, Math.max(RECLAIM_MINUTES_MIN, Math.round(raw)))
  } catch {
    return RECLAIM_MINUTES_DEFAULT
  }
}

function storeReclaimMinutes(minutes: number) {
  try {
    localStorage.setItem(RECLAIM_MINUTES_KEY, String(minutes))
  } catch {
    // 无痕/受限环境下忽略
  }
}

function loadStoredFlag(key: string, fallback: boolean): boolean {
  try {
    const raw = localStorage.getItem(key)
    if (raw === null) return fallback
    return raw === '1'
  } catch {
    return fallback
  }
}

function storeStoredFlag(key: string, value: boolean) {
  try {
    localStorage.setItem(key, value ? '1' : '0')
  } catch {
    // 无痕/受限环境下忽略
  }
}

export const useLayoutStore = defineStore('layout', {
  state: () => ({
    sidebarWidth: 280,
    editorWidth: 520,
    workspaceRailWidth: loadStoredRailWidth(),
    sidebarCollapsed: false,
    sidebarTab: 'files' as
      | 'files'
      | 'git'
      | 'sessions'
      | 'makefile'
      | 'npm'
      | 'history'
      | 'skills',
    editorVisible: true,
    theme: loadStoredTheme() as ThemeMode,
    wordWrap: loadStoredWordWrap(),
    workspaceRailMode: loadStoredRailMode(),
    gitQuickDiff: loadStoredFlag(GIT_QUICK_DIFF_KEY, true),
    gitBlame: loadStoredFlag(GIT_BLAME_KEY, true),
    /** 文件树中按名称隐藏的目录，默认为空（不隐藏任何目录）。 */
    hiddenDirs: loadStoredHiddenDirs(),
    /** 当前活动编辑器光标行的 Blame 文本，由编辑器同步给底部状态栏显示。 */
    statusBlame: '',
    /** 是否自动回收长时间未查看且没有任务运行的终端。 */
    autoReclaimTerminals: loadStoredFlag(AUTO_RECLAIM_KEY, true),
    /** 终端空闲多久（分钟）后允许回收。 */
    terminalReclaimMinutes: loadStoredReclaimMinutes(),
  }),
  actions: {
    setSidebarWidth(width: number) {
      this.sidebarWidth = Math.min(520, Math.max(180, width))
    },
    setEditorWidth(width: number) {
      this.editorWidth = Math.min(1000, Math.max(320, width))
    },
    setWorkspaceRailWidth(width: number) {
      const clamped = Math.min(RAIL_WIDTH_MAX, Math.max(RAIL_WIDTH_MIN, width))
      if (clamped === this.workspaceRailWidth) return
      this.workspaceRailWidth = clamped
      storeRailWidth(clamped)
    },
    toggleSidebar() {
      this.sidebarCollapsed = !this.sidebarCollapsed
    },
    applyTheme(theme: ThemeMode) {
      this.theme = theme === 'light' ? 'light' : 'dark'
      applyDocumentTheme(this.theme)
      storeTheme(this.theme)
    },
    toggleTheme() {
      this.applyTheme(this.theme === 'dark' ? 'light' : 'dark')
    },
    setWordWrap(value: boolean) {
      this.wordWrap = value
      storeWordWrap(value)
    },
    toggleWordWrap() {
      this.setWordWrap(!this.wordWrap)
    },
    setWorkspaceRailMode(mode: WorkspaceRailMode) {
      this.workspaceRailMode = mode
      storeRailMode(mode)
    },
    toggleWorkspaceRailMode() {
      this.setWorkspaceRailMode(this.workspaceRailMode === 'list' ? 'icons' : 'list')
    },
    setGitQuickDiff(value: boolean) {
      this.gitQuickDiff = value
      storeStoredFlag(GIT_QUICK_DIFF_KEY, value)
    },
    toggleGitQuickDiff() {
      this.setGitQuickDiff(!this.gitQuickDiff)
    },
    setGitBlame(value: boolean) {
      this.gitBlame = value
      storeStoredFlag(GIT_BLAME_KEY, value)
    },
    toggleGitBlame() {
      this.setGitBlame(!this.gitBlame)
    },
    setStatusBlame(text: string) {
      this.statusBlame = text
    },
    setHiddenDirs(dirs: string[]) {
      const normalized = parseHiddenDirs(dirs.join('\n'))
      this.hiddenDirs = normalized
      storeHiddenDirs(normalized)
    },
    setAutoReclaimTerminals(value: boolean) {
      this.autoReclaimTerminals = value
      storeStoredFlag(AUTO_RECLAIM_KEY, value)
    },
    toggleAutoReclaimTerminals() {
      this.setAutoReclaimTerminals(!this.autoReclaimTerminals)
    },
    setTerminalReclaimMinutes(minutes: number) {
      if (!Number.isFinite(minutes)) return
      const clamped = Math.min(RECLAIM_MINUTES_MAX, Math.max(RECLAIM_MINUTES_MIN, Math.round(minutes)))
      this.terminalReclaimMinutes = clamped
      storeReclaimMinutes(clamped)
    },
  },
})
