import { defineStore } from 'pinia'
import { applyDocumentTheme, loadStoredTheme, storeTheme, type ThemeMode } from '@/utils/theme'

const WORD_WRAP_KEY = 'termwork.wordWrap'
const RAIL_MODE_KEY = 'termwork.workspaceRailMode'
const GIT_QUICK_DIFF_KEY = 'termwork.git.quickDiff'
const GIT_BLAME_KEY = 'termwork.git.blame'
const RAIL_WIDTH_KEY = 'termwork.workspaceRailWidth'

const RAIL_WIDTH_DEFAULT = 170
const RAIL_WIDTH_MIN = 120
const RAIL_WIDTH_MAX = 480

export type WorkspaceRailMode = 'icons' | 'list'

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
    sidebarTab: 'files' as 'files' | 'git' | 'sessions' | 'codex' | 'makefile' | 'npm' | 'skills',
    editorVisible: true,
    theme: loadStoredTheme() as ThemeMode,
    wordWrap: loadStoredWordWrap(),
    workspaceRailMode: loadStoredRailMode(),
    gitQuickDiff: loadStoredFlag(GIT_QUICK_DIFF_KEY, true),
    gitBlame: loadStoredFlag(GIT_BLAME_KEY, true),
    /** 当前活动编辑器光标行的 Blame 文本，由编辑器同步给底部状态栏显示。 */
    statusBlame: '',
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
  },
})
