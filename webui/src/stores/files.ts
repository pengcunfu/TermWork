import { defineStore } from 'pinia'
import { rpc } from '@/bridge/rpc'
import { basename, dirname } from '@/utils/format'
import type { GitHunk } from '@/bridge/contracts'

export type FileMode = 'code' | 'markdown' | 'image' | 'pdf' | 'audio' | 'video' | 'binary'

export interface OpenFile {
  id: string
  path: string
  /** 文件来源：workspace 为工作空间内文件，skill 为 Claude 技能目录内的文件。 */
  origin?: 'workspace' | 'skill'
  skillSource?: 'user' | 'project'
  skillDirName?: string
  /** 展示在标签提示与工具栏中的完整路径（技能文件使用绝对路径）。 */
  displayPath?: string
  name: string
  kind: string
  language: string
  content: string
  savedContent: string
  encoding: string
  eol: string
  mtimeMs: number
  readOnly: boolean
  truncated: boolean
  loading: boolean
  saving: boolean
  error?: string
  mode: FileMode
  previewMode: boolean
  /** 用户是否手动切换过预览/源码；未切换时 Markdown 默认走预览模式。 */
  previewExplicit?: boolean
  html: string
  externalChanged: boolean
  conflict: boolean
}

export interface DiffGitContext {
  kind: 'worktree' | 'commit' | 'head' | 'stash'
  path: string
  origPath?: string
  staged?: boolean
  untracked?: boolean
  sha?: string
  status?: string
  stashRef?: string
}

export interface MultiDiffFileEntry {
  path: string
  origPath?: string
  status: string
  additions?: number | null
  deletions?: number | null
  untracked?: boolean
}

export type MultiDiffContext =
  | { kind: 'commit'; sha: string; files: MultiDiffFileEntry[] }
  | { kind: 'stash'; stashRef: string; files: MultiDiffFileEntry[] }
  | { kind: 'compare'; base: string; target: string; files: MultiDiffFileEntry[] }
  | { kind: 'worktree'; staged: boolean; files: MultiDiffFileEntry[] }

export interface DiffTab {
  id: string
  key: string
  title: string
  path: string
  loading: boolean
  original: string
  modified: string
  language: string
  isBinary: boolean
  truncated: boolean
  error: string
  sideBySide: boolean
  hunks: GitHunk[]
  originalImage?: string
  modifiedImage?: string
  gitContext?: DiffGitContext
  multi?: MultiDiffContext
  multiActivePath?: string
}

export interface WorkspaceFilesState {
  openFiles: OpenFile[]
  diffTabs: DiffTab[]
  activeId: string
  activeDiffId: string
  treeVersion: number
  treeFullRefresh: boolean
  dirtyDirs: string[]
  gitVersion: number
  restorePaths?: string[]
  restoreActivePath?: string
  restorePreviewFlags?: Record<string, boolean>
  restored: boolean
}

export interface SaveOutcome {
  ok: boolean
  conflict: boolean
  message: string
}

export interface FileClipboardItem {
  path: string
  name: string
  isDir: boolean
}

export interface FileClipboard {
  workspaceId: string
  /** copy 为复制粘贴，cut 为剪切（粘贴时移动）。 */
  mode: 'copy' | 'cut'
  items: FileClipboardItem[]
}

function emptyState(): WorkspaceFilesState {
  return {
    openFiles: [],
    diffTabs: [],
    activeId: '',
    activeDiffId: '',
    treeVersion: 0,
    treeFullRefresh: false,
    dirtyDirs: [],
    gitVersion: 0,
    restored: true,
  }
}

function newId(): string {
  return Math.random().toString(36).slice(2, 10) + Date.now().toString(36).slice(-4)
}

function modeFromResult(kind: string, isBinary: boolean): FileMode {
  if (kind === 'image') return 'image'
  if (kind === 'pdf') return 'pdf'
  if (kind === 'audio') return 'audio'
  if (kind === 'video') return 'video'
  if (isBinary || kind === 'binary') return 'binary'
  if (kind === 'markdown') return 'markdown'
  return 'code'
}

/** 按扩展名判断是否为 Markdown 文件（与后端 FileTypeDetector 保持一致）。 */
export function isMarkdownPath(path: string): boolean {
  const lower = path.toLowerCase()
  return lower.endsWith('.md') || lower.endsWith('.markdown')
}

const markdownTimers = new Map<string, number>()

export const useFilesStore = defineStore('files', {
  state: () => ({
    byWorkspace: {} as Record<string, WorkspaceFilesState>,
    clipboard: null as FileClipboard | null,
    eventsBound: false,
  }),
  actions: {
    bindEvents() {
      if (this.eventsBound) return
      this.eventsBound = true
      rpc.on('files.changed', ({ workspaceId, dirs, full, git }) => {
        const state = this.ensure(workspaceId)
        state.treeVersion++
        if (git) state.gitVersion++
        if (full) {
          state.treeFullRefresh = true
          state.dirtyDirs = []
        } else {
          for (const dir of dirs) {
            if (!state.dirtyDirs.includes(dir)) state.dirtyDirs.push(dir)
          }
        }
        for (const file of state.openFiles) {
          if (file.origin === 'skill') {
            if (file.skillSource !== 'project') continue
            if (!full && !dirs.some((d) => d === '.claude' || d.startsWith('.claude/'))) continue
            if (file.loading || file.saving || this.isDirty(file)) continue
            void this.reloadFile(workspaceId, file.id)
            continue
          }
          const parent = dirname(file.path)
          if (!full && !dirs.includes(parent)) continue
          if (file.loading || file.saving) continue
          // 预览/未编辑文件直接重载；有未保存修改时保留编辑内容，仅标记外部变更
          if (this.isDirty(file)) {
            file.externalChanged = true
            continue
          }
          void this.reloadFile(workspaceId, file.id)
        }
      })
      rpc.on('claudeSkills.changed', () => {
        for (const [wsId, state] of Object.entries(this.byWorkspace)) {
          for (const file of state.openFiles) {
            if (file.origin !== 'skill' || file.skillSource !== 'user') continue
            if (file.loading || file.saving || this.isDirty(file)) continue
            void this.reloadFile(wsId, file.id)
          }
        }
      })
    },

    ensure(wsId: string): WorkspaceFilesState {
      if (!this.byWorkspace[wsId]) this.byWorkspace[wsId] = emptyState()
      return this.byWorkspace[wsId]
    },

    activeFile(wsId: string): OpenFile | undefined {
      const state = this.byWorkspace[wsId]
      if (!state) return undefined
      return state.openFiles.find((f) => f.id === state.activeId)
    },

    isDirty(file: OpenFile): boolean {
      return file.content !== file.savedContent
    },

    async openFile(wsId: string, path: string) {
      const state = this.ensure(wsId)
      const existing = state.openFiles.find((f) => f.path === path)
      if (existing) {
        state.activeId = existing.id
        state.activeDiffId = ''
        return
      }
      const file: OpenFile = {
        id: newId(),
        path,
        name: basename(path),
        kind: 'text',
        language: 'plaintext',
        content: '',
        savedContent: '',
        encoding: 'utf-8',
        eol: 'lf',
        mtimeMs: 0,
        readOnly: false,
        truncated: false,
        loading: true,
        saving: false,
        mode: 'code',
        previewMode: isMarkdownPath(path),
        html: '',
        externalChanged: false,
        conflict: false,
      }
      state.openFiles.push(file)
      state.activeId = file.id
      state.activeDiffId = ''
      await this.loadFile(wsId, file.id)
    },

    /** 在编辑器中打开 Claude 技能目录内的文件（可编辑，保存走 claudeSkills.write）。 */
    async openSkillFile(
      wsId: string,
      target: { source: 'user' | 'project'; dirName: string; path: string; displayPath?: string },
    ) {
      const state = this.ensure(wsId)
      const existing = state.openFiles.find(
        (f) =>
          f.origin === 'skill' &&
          f.skillSource === target.source &&
          f.skillDirName === target.dirName &&
          f.path === target.path,
      )
      if (existing) {
        if (target.displayPath) existing.displayPath = target.displayPath
        state.activeId = existing.id
        state.activeDiffId = ''
        return
      }
      const file: OpenFile = {
        id: newId(),
        path: target.path,
        origin: 'skill',
        skillSource: target.source,
        skillDirName: target.dirName,
        displayPath: target.displayPath,
        name: basename(target.path),
        kind: 'text',
        language: 'plaintext',
        content: '',
        savedContent: '',
        encoding: 'utf-8',
        eol: 'lf',
        mtimeMs: 0,
        readOnly: false,
        truncated: false,
        loading: true,
        saving: false,
        mode: 'code',
        previewMode: isMarkdownPath(target.path),
        html: '',
        externalChanged: false,
        conflict: false,
      }
      state.openFiles.push(file)
      state.activeId = file.id
      state.activeDiffId = ''
      await this.loadFile(wsId, file.id)
    },

    async loadFile(wsId: string, fileId: string) {
      const file = this.byWorkspace[wsId]?.openFiles.find((f) => f.id === fileId)
      if (!file) return
      file.loading = true
      file.error = undefined
      try {
        if (file.origin === 'skill') {
          const res = await rpc.invoke('claudeSkills.read', {
            workspaceId: wsId,
            source: file.skillSource ?? 'user',
            dirName: file.skillDirName ?? '',
            path: file.path,
          })
          file.kind = res.kind
          file.language = res.language
          file.mtimeMs = res.mtimeMs
          file.truncated = res.truncated
          file.mode = modeFromResult(res.kind, res.isBinary)
          file.content = res.content ?? ''
          file.savedContent = file.content
          file.encoding = res.encoding || 'utf-8'
          file.eol = res.eol || 'lf'
          file.readOnly = res.isBinary || res.truncated || file.mode === 'binary'
          file.externalChanged = false
          file.conflict = false
          file.html = ''
          if (!file.previewExplicit) file.previewMode = file.mode === 'markdown'
          if (file.mode === 'markdown' && file.previewMode) {
            await this.renderMarkdown(wsId, fileId)
          }
          return
        }
        const res = await rpc.invoke('files.read', { workspaceId: wsId, path: file.path })
        file.kind = res.kind
        file.language = res.language
        file.mtimeMs = res.mtimeMs
        file.truncated = res.truncated
        file.mode = modeFromResult(res.kind, res.isBinary)
        file.content = res.content ?? ''
        file.savedContent = file.content
        file.encoding = res.encoding ?? 'utf-8'
        file.eol = res.eol ?? 'lf'
        file.readOnly = res.isBinary || res.truncated || file.mode === 'binary'
        file.externalChanged = false
        file.conflict = false
        file.html = ''
        if (!file.previewExplicit) file.previewMode = file.mode === 'markdown'
        if (file.mode === 'markdown' && file.previewMode) {
          await this.renderMarkdown(wsId, fileId)
        }
      } catch (error) {
        file.error = error instanceof Error ? error.message : String(error)
      } finally {
        file.loading = false
      }
    },

    async reloadFile(wsId: string, fileId: string) {
      await this.loadFile(wsId, fileId)
    },

    setContent(wsId: string, fileId: string, content: string) {
      const file = this.byWorkspace[wsId]?.openFiles.find((f) => f.id === fileId)
      if (!file) return
      file.content = content
      if (file.mode === 'markdown' && file.previewMode) {
        const key = `${wsId}:${fileId}`
        const old = markdownTimers.get(key)
        if (old) window.clearTimeout(old)
        markdownTimers.set(
          key,
          window.setTimeout(() => {
            markdownTimers.delete(key)
            void this.renderMarkdown(wsId, fileId)
          }, 300),
        )
      }
    },

    async renderMarkdown(wsId: string, fileId: string) {
      const file = this.byWorkspace[wsId]?.openFiles.find((f) => f.id === fileId)
      if (!file) return
      try {
        const res = await rpc.invoke('files.markdown', { markdown: file.content })
        file.html = res.html
      } catch (error) {
        file.html = `<p class="md-error">${error instanceof Error ? error.message : String(error)}</p>`
      }
    },

    async toggleMarkdownPreview(wsId: string, fileId: string) {
      const file = this.byWorkspace[wsId]?.openFiles.find((f) => f.id === fileId)
      if (!file) return
      file.previewMode = !file.previewMode
      file.previewExplicit = true
      if (file.previewMode) await this.renderMarkdown(wsId, fileId)
    },

    async saveFile(wsId: string, fileId: string, force = false): Promise<SaveOutcome> {
      const file = this.byWorkspace[wsId]?.openFiles.find((f) => f.id === fileId)
      if (!file) return { ok: false, conflict: false, message: '文件不存在' }
      if (file.readOnly) return { ok: false, conflict: false, message: '该文件为只读预览' }
      if (!this.isDirty(file) && !file.externalChanged) return { ok: true, conflict: false, message: '' }
      file.saving = true
      try {
        const res =
          file.origin === 'skill'
            ? await rpc.invoke('claudeSkills.write', {
                workspaceId: wsId,
                source: file.skillSource ?? 'user',
                dirName: file.skillDirName ?? '',
                path: file.path,
                content: file.content,
                encoding: file.encoding,
                eol: file.eol,
                expectedMtimeMs: force ? undefined : file.mtimeMs,
              })
            : await rpc.invoke('files.write', {
                workspaceId: wsId,
                path: file.path,
                content: file.content,
                encoding: file.encoding,
                eol: file.eol,
                expectedMtimeMs: force ? undefined : file.mtimeMs,
              })
        if (res.ok) {
          file.savedContent = file.content
          file.mtimeMs = res.mtimeMs
          file.conflict = false
          file.externalChanged = false
          return { ok: true, conflict: false, message: '' }
        }
        if (res.conflict) {
          file.conflict = true
          file.mtimeMs = res.mtimeMs
          return { ok: false, conflict: true, message: res.message ?? '文件已被外部修改' }
        }
        return { ok: false, conflict: false, message: res.message ?? '保存失败' }
      } catch (error) {
        return { ok: false, conflict: false, message: error instanceof Error ? error.message : String(error) }
      } finally {
        file.saving = false
      }
    },

    closeFile(wsId: string, fileId: string) {
      const state = this.byWorkspace[wsId]
      if (!state) return
      const index = state.openFiles.findIndex((f) => f.id === fileId)
      if (index < 0) return
      state.openFiles.splice(index, 1)
      if (state.activeId === fileId) {
        const next = state.openFiles[index] ?? state.openFiles[index - 1]
        state.activeId = next?.id ?? ''
        if (!next && state.diffTabs.length > 0) {
          state.activeDiffId = state.diffTabs[state.diffTabs.length - 1].id
        }
      }
    },

    setActiveFile(wsId: string, fileId: string) {
      const state = this.byWorkspace[wsId]
      if (!state) return
      state.activeId = fileId
      state.activeDiffId = ''
    },

    openDiffTab(wsId: string, key: string, title: string, path: string, gitContext?: DiffGitContext): DiffTab {
      const state = this.ensure(wsId)
      const existing = state.diffTabs.find((d) => d.key === key)
      if (existing) {
        existing.title = title
        existing.gitContext = gitContext
        state.activeDiffId = existing.id
        return existing
      }
      const tab: DiffTab = {
        id: newId(),
        key,
        title,
        path,
        loading: true,
        original: '',
        modified: '',
        language: 'plaintext',
        isBinary: false,
        truncated: false,
        error: '',
        sideBySide: true,
        hunks: [],
        gitContext,
      }
      state.diffTabs.push(tab)
      const created = state.diffTabs[state.diffTabs.length - 1]
      state.activeDiffId = created.id
      return created
    },

    setActiveDiff(wsId: string, diffId: string) {
      const state = this.byWorkspace[wsId]
      if (state) state.activeDiffId = diffId
    },

    moveFileTab(wsId: string, fileId: string, toIndex: number) {
      const state = this.byWorkspace[wsId]
      if (!state) return
      const from = state.openFiles.findIndex((f) => f.id === fileId)
      if (from < 0) return
      const [item] = state.openFiles.splice(from, 1)
      const target = Math.max(0, Math.min(state.openFiles.length, toIndex))
      state.openFiles.splice(target, 0, item)
    },

    moveDiffTab(wsId: string, diffId: string, toIndex: number) {
      const state = this.byWorkspace[wsId]
      if (!state) return
      const from = state.diffTabs.findIndex((d) => d.id === diffId)
      if (from < 0) return
      const [item] = state.diffTabs.splice(from, 1)
      const target = Math.max(0, Math.min(state.diffTabs.length, toIndex))
      state.diffTabs.splice(target, 0, item)
    },

    /** 文件或文件夹重命名后同步已打开标签的路径。 */
    handlePathRenamed(wsId: string, oldPath: string, newPath: string) {
      const state = this.byWorkspace[wsId]
      if (!state) return
      const matches = (p: string) => p === oldPath || p.startsWith(oldPath + '/')
      const remap = (p: string) => newPath + p.slice(oldPath.length)
      for (const file of state.openFiles) {
        if (file.origin === 'skill') continue
        if (matches(file.path)) {
          file.path = remap(file.path)
          file.name = basename(file.path)
        }
      }
      for (const diff of state.diffTabs) {
        if (matches(diff.path)) diff.path = remap(diff.path)
      }
    },

    /** 文件或文件夹删除后关闭对应的编辑器标签。 */
    handlePathDeleted(wsId: string, targetPath: string) {
      const state = this.byWorkspace[wsId]
      if (!state) return
      const matches = (p: string) => p === targetPath || p.startsWith(targetPath + '/')
      const fileIds = state.openFiles.filter((f) => f.origin !== 'skill' && matches(f.path)).map((f) => f.id)
      for (const id of fileIds) this.closeFile(wsId, id)
      const diffIds = state.diffTabs.filter((d) => matches(d.path)).map((d) => d.id)
      for (const id of diffIds) this.closeDiffTab(wsId, id)
    },

    closeDiffTab(wsId: string, diffId: string) {
      const state = this.byWorkspace[wsId]
      if (!state) return
      const index = state.diffTabs.findIndex((d) => d.id === diffId)
      if (index < 0) return
      state.diffTabs.splice(index, 1)
      if (state.activeDiffId === diffId) {
        const next = state.diffTabs[index] ?? state.diffTabs[index - 1]
        state.activeDiffId = next?.id ?? ''
      }
    },

    /** 文件树刷新完成后清空脏目录记录（文件树组件调用）。 */
    ackTreeDirty(wsId: string) {
      const state = this.byWorkspace[wsId]
      if (!state) return
      state.treeFullRefresh = false
      state.dirtyDirs = []
    },

    serializeWorkspace(wsId: string) {
      const state = this.byWorkspace[wsId]
      if (!state) return undefined
      // 尚未恢复打开文件的工作空间：原样保留待恢复列表，避免还没激活就丢会话
      if (!state.restored && state.restorePaths) {
        return {
          openPaths: state.restorePaths,
          activePath: state.restoreActivePath,
          previewFlags: state.restorePreviewFlags ?? {},
        }
      }
      const active = state.openFiles.find((f) => f.id === state.activeId)
      const workspaceFiles = state.openFiles.filter((f) => f.origin !== 'skill')
      const previewFlags: Record<string, boolean> = {}
      for (const f of workspaceFiles) {
        if (f.mode === 'markdown' || isMarkdownPath(f.path)) previewFlags[f.path] = f.previewMode
      }
      return {
        openPaths: workspaceFiles.map((f) => f.path),
        activePath: active && active.origin !== 'skill' ? active.path : undefined,
        previewFlags,
      }
    },

    restoreWorkspace(
      wsId: string,
      data?: { openPaths?: string[]; activePath?: string; previewFlags?: Record<string, boolean> },
    ) {
      const state = emptyState()
      if (data && Array.isArray(data.openPaths) && data.openPaths.length > 0) {
        state.restorePaths = data.openPaths
        state.restoreActivePath = data.activePath
        state.restorePreviewFlags = data.previewFlags ?? {}
        state.restored = false
      }
      this.byWorkspace[wsId] = state
    },

    async restoreIfNeeded(wsId: string) {
      const state = this.ensure(wsId)
      if (state.restored) return
      state.restored = true
      const paths = state.restorePaths ?? []
      const activePath = state.restoreActivePath
      const previewFlags = state.restorePreviewFlags ?? {}
      state.restorePaths = undefined
      state.restoreActivePath = undefined
      state.restorePreviewFlags = undefined
      for (const path of paths) {
        if (!state.openFiles.some((f) => f.path === path)) {
          await this.openFile(wsId, path)
          const file = state.openFiles.find((f) => f.path === path)
          if (file && file.mode === 'markdown' && path in previewFlags) {
            // 恢复上次手动选择的预览/源码模式；无记录时沿用默认预览
            file.previewMode = previewFlags[path]
            file.previewExplicit = true
            if (file.previewMode) await this.renderMarkdown(wsId, file.id)
          }
        }
      }
      const active = state.openFiles.find((f) => f.path === activePath)
      if (active) state.activeId = active.id
    },
  },
})
