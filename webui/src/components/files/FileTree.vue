<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { rpc } from '@/bridge/rpc'
import type { FileEntry, GitFileChange } from '@/bridge/contracts'
import { useFilesStore } from '@/stores/files'
import { useGitStore } from '@/stores/git'
import { useWorkspacesStore } from '@/stores/workspaces'
import { dirname, gitStatusLetter } from '@/utils/format'
import { resolveFileIcon, type FileIcon } from '@/utils/fileIcons'
import { useLayoutStore } from '@/stores/layout'
import ContextMenu, { type ContextMenuItem } from '@/components/common/ContextMenu.vue'

const props = defineProps<{ workspaceId: string }>()
const files = useFilesStore()
const git = useGitStore()
const workspaces = useWorkspacesStore()
const layout = useLayoutStore()

interface Listing {
  entries: FileEntry[]
  loading: boolean
  loaded: boolean
  truncated: boolean
  error: string
}

const listings = reactive<Record<string, Listing>>({})
const expanded = reactive<Record<string, boolean>>({})
const rootLoading = ref(true)
const draggingPath = ref('')
const menu = ref<{ x: number; y: number; entry?: FileEntry } | null>(null)

function ensureListing(path: string): Listing {
  if (!listings[path]) {
    listings[path] = { entries: [], loading: false, loaded: false, truncated: false, error: '' }
  }
  return listings[path]
}

async function loadDir(path: string, force = false) {
  const listing = ensureListing(path)
  if (listing.loading) return
  if (listing.loaded && !force) return
  listing.loading = true
  listing.error = ''
  try {
    const res = await rpc.invoke('files.list', { workspaceId: props.workspaceId, path })
    listing.entries = res.entries
    listing.truncated = res.truncated
    listing.loaded = true
  } catch (error) {
    listing.error = error instanceof Error ? error.message : String(error)
    if (force) {
      listing.entries = []
      listing.loaded = true
    }
  } finally {
    listing.loading = false
    if (path === '') rootLoading.value = false
  }
}

function toggleDir(entry: FileEntry) {
  if (expanded[entry.path]) {
    expanded[entry.path] = false
    return
  }
  expanded[entry.path] = true
  void loadDir(entry.path)
}

function openEntry(entry: FileEntry) {
  if (entry.isDir) {
    toggleDir(entry)
  } else {
    void files.openFile(props.workspaceId, entry.path)
  }
}

const rows = ref<{ entry: FileEntry; depth: number }[]>([])

function rebuildRows() {
  const out: { entry: FileEntry; depth: number }[] = []
  const walk = (dir: string, depth: number) => {
    const listing = listings[dir]
    if (!listing) return
    for (const entry of listing.entries) {
      out.push({ entry, depth })
      if (entry.isDir && expanded[entry.path]) walk(entry.path, depth + 1)
    }
  }
  walk('', 0)
  rows.value = out
}

// listings / expanded 变化后重建可见行
watch([listings, expanded], rebuildRows, { deep: true })
watch(
  () => Object.keys(listings).map((k) => listings[k].loaded).join(','),
  rebuildRows,
)

let refreshTimer = 0
watch(
  () => files.byWorkspace[props.workspaceId]?.treeVersion ?? 0,
  () => {
    if (refreshTimer) return
    refreshTimer = window.setTimeout(() => {
      refreshTimer = 0
      void refreshDirty()
    }, 120)
  },
)

async function refreshDirty() {
  const state = files.byWorkspace[props.workspaceId]
  if (!state) return
  const full = state.treeFullRefresh
  const dirs = [...state.dirtyDirs]
  files.ackTreeDirty(props.workspaceId)
  if (full) {
    await loadDir('', true)
    const expandedDirs = Object.keys(expanded).filter((p) => expanded[p])
    await Promise.all(expandedDirs.map((p) => loadDir(p, true)))
    return
  }
  for (const dir of dirs) {
    if (dir === '' || expanded[dir] || listings[dir]?.loaded) {
      await loadDir(dir, true)
    }
  }
}

function refresh() {
  void loadDir('', true)
  for (const p of Object.keys(expanded)) {
    if (expanded[p]) void loadDir(p, true)
  }
}

function revealRoot() {
  const ws = workspaces.active
  if (ws) void rpc.invoke('files.openExternal', { workspaceId: ws.id, path: '', mode: 'reveal' }).catch(() => {})
}

function openRootInVscode() {
  const ws = workspaces.active
  if (ws) void rpc.invoke('files.openExternal', { workspaceId: ws.id, path: '', mode: 'vscode' }).catch(() => {})
}

// ---------------- 右键菜单与文件操作 ----------------

function errMsg(error: unknown): string {
  return error instanceof Error ? error.message : String(error)
}

function joinRel(dir: string, name: string): string {
  return dir ? `${dir}/${name}` : name
}

function targetDir(entry?: FileEntry): string {
  if (!entry) return ''
  return entry.isDir ? entry.path : dirname(entry.path)
}

function fullPath(rel: string): string {
  const ws = workspaces.workspaces.find((w) => w.id === props.workspaceId) ?? workspaces.active
  const root = (ws?.path ?? '').replace(/[\\/]+$/, '')
  if (!rel) return root
  return root ? `${root}\\${rel.replace(/\//g, '\\')}` : rel
}

function canPaste(dir: string): boolean {
  const clip = files.clipboard
  if (!clip || clip.workspaceId !== props.workspaceId) return false
  if (clip.isDir && (dir === clip.path || dir.startsWith(clip.path + '/'))) return false
  return true
}

async function refreshDir(dir: string) {
  if (dir) expanded[dir] = true
  await loadDir(dir, true)
}

function forgetSubtree(path: string) {
  for (const key of Object.keys(expanded)) {
    if (key === path || key.startsWith(path + '/')) delete expanded[key]
  }
  for (const key of Object.keys(listings)) {
    if (key === path || key.startsWith(path + '/')) delete listings[key]
  }
}

async function promptName(title: string, label: string, initial = ''): Promise<string | null> {
  try {
    const result = await ElMessageBox.prompt(label, title, {
      inputValue: initial,
      confirmButtonText: '确定',
      cancelButtonText: '取消',
      inputValidator: (value: string) => {
        const name = (value ?? '').trim()
        if (!name) return '名称不能为空'
        if (name === '.' || name === '..') return '名称不合法'
        if (/[\\/:*?"<>|]/.test(name)) return '名称不能包含 \\ / : * ? " < > |'
        if (/[. ]$/.test(name)) return '名称不能以空格或点结尾'
        return true
      },
    })
    return result.value.trim()
  } catch {
    return null
  }
}

async function createFile(dir: string) {
  const name = await promptName('新建文件', '文件名', 'untitled.txt')
  if (!name) return
  try {
    const res = await rpc.invoke('files.createFile', {
      workspaceId: props.workspaceId,
      path: joinRel(dir, name),
    })
    await refreshDir(dir)
    void files.openFile(props.workspaceId, res.path)
  } catch (error) {
    ElMessage.error(errMsg(error))
  }
}

async function createDir(dir: string) {
  const name = await promptName('新建文件夹', '文件夹名', '新建文件夹')
  if (!name) return
  try {
    const res = await rpc.invoke('files.createDir', {
      workspaceId: props.workspaceId,
      path: joinRel(dir, name),
    })
    await refreshDir(dir)
    expanded[res.path] = true
    await loadDir(res.path)
  } catch (error) {
    ElMessage.error(errMsg(error))
  }
}

async function renameEntry(entry: FileEntry) {
  const newName = await promptName('重命名', '新名称', entry.name)
  if (!newName || newName === entry.name) return
  try {
    const res = await rpc.invoke('files.rename', {
      workspaceId: props.workspaceId,
      path: entry.path,
      newName,
    })
    if (res.path !== entry.path) {
      files.handlePathRenamed(props.workspaceId, entry.path, res.path)
      if (entry.isDir) forgetSubtree(entry.path)
    }
    await loadDir(dirname(entry.path), true)
  } catch (error) {
    ElMessage.error(errMsg(error))
  }
}

async function deleteEntry(entry: FileEntry) {
  const label = entry.isDir ? `文件夹「${entry.name}」及其中的所有内容` : `文件「${entry.name}」`
  try {
    await ElMessageBox.confirm(`确定删除${label}？此操作不可恢复。`, '删除', {
      confirmButtonText: '删除',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  try {
    await rpc.invoke('files.delete', { workspaceId: props.workspaceId, path: entry.path })
    files.handlePathDeleted(props.workspaceId, entry.path)
    if (entry.isDir) forgetSubtree(entry.path)
    await loadDir(dirname(entry.path), true)
  } catch (error) {
    ElMessage.error(errMsg(error))
  }
}

function copyEntry(entry: FileEntry) {
  files.clipboard = {
    workspaceId: props.workspaceId,
    path: entry.path,
    name: entry.name,
    isDir: entry.isDir,
  }
  ElMessage.success('已复制，可在目标文件夹中右键粘贴')
}

function copyCandidate(name: string, isDir: boolean, index: number): string {
  const suffix = index <= 1 ? ' - 副本' : ` - 副本 ${index}`
  if (isDir) return `${name}${suffix}`
  const dot = name.lastIndexOf('.')
  if (dot <= 0) return `${name}${suffix}`
  return `${name.slice(0, dot)}${suffix}${name.slice(dot)}`
}

async function pasteInto(dir: string) {
  const clip = files.clipboard
  if (!clip || clip.workspaceId !== props.workspaceId || !canPaste(dir)) return
  try {
    const listing = await rpc.invoke('files.list', { workspaceId: props.workspaceId, path: dir })
    const taken = new Set(listing.entries.map((e) => e.name.toLowerCase()))
    let index = 1
    let candidate = copyCandidate(clip.name, clip.isDir, index)
    while (taken.has(candidate.toLowerCase())) {
      index++
      candidate = copyCandidate(clip.name, clip.isDir, index)
    }
    await rpc.invoke('files.copy', {
      workspaceId: props.workspaceId,
      sourcePath: clip.path,
      destPath: joinRel(dir, candidate),
    })
    await refreshDir(dir)
  } catch (error) {
    ElMessage.error(errMsg(error))
  }
}

async function copyText(text: string, label: string) {
  try {
    await navigator.clipboard.writeText(text)
    ElMessage.success(label)
  } catch {
    ElMessage.error('复制失败')
  }
}

function openExternal(path: string, mode: 'default' | 'vscode' | 'reveal') {
  void rpc.invoke('files.openExternal', { workspaceId: props.workspaceId, path, mode }).catch((error) => {
    ElMessage.error(errMsg(error))
  })
}

function openEntryMenu(event: MouseEvent, entry: FileEntry) {
  menu.value = { x: event.clientX, y: event.clientY, entry }
}

function openBlankMenu(event: MouseEvent) {
  menu.value = { x: event.clientX, y: event.clientY }
}

const menuItems = computed<ContextMenuItem[]>(() => {
  const current = menu.value
  if (!current) return []
  const entry = current.entry
  if (!entry) {
    return [
      { label: '新建文件', action: () => void createFile('') },
      { label: '新建文件夹', action: () => void createDir('') },
      { label: '粘贴', disabled: !canPaste(''), action: () => void pasteInto('') },
      { separator: true },
      { label: '刷新', action: refresh },
      { label: '在资源管理器中打开', action: () => openExternal('', 'reveal') },
    ]
  }
  const dir = targetDir(entry)
  return [
    { label: '新建文件', action: () => void createFile(dir) },
    { label: '新建文件夹', action: () => void createDir(dir) },
    { separator: true },
    { label: '复制', action: () => copyEntry(entry) },
    { label: '粘贴', disabled: !canPaste(dir), action: () => void pasteInto(dir) },
    { separator: true },
    { label: '重命名', action: () => void renameEntry(entry) },
    { label: '删除', danger: true, action: () => void deleteEntry(entry) },
    { separator: true },
    { label: '复制相对路径', action: () => void copyText(entry.path, '已复制相对路径') },
    { label: '复制完整路径', action: () => void copyText(fullPath(entry.path), '已复制完整路径') },
    { separator: true },
    { label: '在资源管理器中显示', action: () => openExternal(entry.path, 'reveal') },
    { label: '用 VS Code 打开', action: () => openExternal(entry.path, 'vscode') },
  ]
})

// ---------------- 拖拽到终端 ----------------

function onDragStart(event: DragEvent, entry: FileEntry) {
  if (!event.dataTransfer) return
  const absPath = fullPath(entry.path)
  const payload = JSON.stringify({ path: absPath, name: entry.name, isDir: entry.isDir })
  event.dataTransfer.setData('application/x-termwork-path', payload)
  event.dataTransfer.setData('text/plain', absPath)
  event.dataTransfer.effectAllowed = 'copy'
  draggingPath.value = entry.path
}

function onDragEnd() {
  draggingPath.value = ''
}

// ---------------- 文件图标（VS Code Seti 图标主题） ----------------

function fileIcon(entry: FileEntry): FileIcon {
  return resolveFileIcon(entry.name, layout.theme === 'light')
}

// ---------------- Git 状态着色 ----------------

const gitStatusMap = computed<Map<string, GitFileChange>>(() => {
  const map = new Map<string, GitFileChange>()
  const status = git.byWorkspace[props.workspaceId]?.status
  if (!status?.isRepo) return map
  const normalize = (value: string) => value.replace(/\\/g, '/').replace(/\/+$/, '')
  const wsPath = normalize(workspaces.workspaces.find((w) => w.id === props.workspaceId)?.path ?? '')
  const repoRoot = normalize(status.repoRoot ?? '')
  let prefix = ''
  let prepend = ''
  if (wsPath && repoRoot) {
    if (wsPath.toLowerCase().startsWith(repoRoot.toLowerCase() + '/')) {
      prefix = wsPath.slice(repoRoot.length + 1) + '/'
    } else if (repoRoot.toLowerCase().startsWith(wsPath.toLowerCase() + '/')) {
      prepend = repoRoot.slice(wsPath.length + 1) + '/'
    }
  }
  for (const change of status.files) {
    let path = normalize(change.path)
    if (prefix) {
      if (!path.toLowerCase().startsWith(prefix.toLowerCase())) continue
      path = path.slice(prefix.length)
    } else if (prepend) {
      path = prepend + path
    }
    map.set(path, change)
  }
  return map
})

const dirGitChanged = computed<Set<string>>(() => {
  const dirs = new Set<string>()
  for (const path of gitStatusMap.value.keys()) {
    let index = path.lastIndexOf('/')
    while (index > 0) {
      const dir = path.slice(0, index)
      if (dirs.has(dir)) break
      dirs.add(dir)
      index = path.lastIndexOf('/', index - 1)
    }
  }
  return dirs
})

interface GitRowState {
  code: string
  cls: string
  isDir: boolean
}

function rowGitState(entry: FileEntry): GitRowState | null {
  if (entry.isDir) {
    return dirGitChanged.value.has(entry.path) ? { code: '', cls: 'git-dir-changed', isDir: true } : null
  }
  const change = gitStatusMap.value.get(entry.path)
  if (!change) return null
  const raw = change.conflicted
    ? '!'
    : change.untracked
      ? 'U'
      : change.worktree !== '.'
        ? change.worktree
        : change.index
  const code = gitStatusLetter(raw)
  const cls =
    code === 'A' || code === 'U'
      ? 'git-added'
      : code === 'D'
        ? 'git-deleted'
        : code === 'R' || code === 'C'
          ? 'git-renamed'
          : code === '!'
            ? 'git-conflict'
            : 'git-modified'
  return { code, cls, isDir: false }
}

function ensureGitStatus() {
  const state = git.byWorkspace[props.workspaceId]
  if (!state?.status) void git.refresh(props.workspaceId, true)
}

let gitRefreshTimer = 0
watch(
  () => files.byWorkspace[props.workspaceId]?.gitVersion ?? 0,
  () => {
    if (gitRefreshTimer) return
    gitRefreshTimer = window.setTimeout(() => {
      gitRefreshTimer = 0
      void git.refresh(props.workspaceId, true)
    }, 400)
  },
)

onMounted(() => {
  void loadDir('')
  ensureGitStatus()
})

onBeforeUnmount(() => {
  if (refreshTimer) window.clearTimeout(refreshTimer)
  if (gitRefreshTimer) window.clearTimeout(gitRefreshTimer)
})
</script>

<template>
  <div class="file-tree">
    <div class="tree-toolbar">
      <span class="ws-label ellipsis" :title="workspaces.active?.path">{{ workspaces.active?.name }}</span>
      <button class="icon-btn" title="刷新文件树" @click="refresh">
        <svg width="13" height="13" viewBox="0 0 14 14">
          <path d="M12 7a5 5 0 1 1-1.5-3.5M12 2.5v2.6H9.4" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round" />
        </svg>
      </button>
      <button class="icon-btn" title="在资源管理器中打开工作空间" @click="revealRoot">
        <svg width="13" height="13" viewBox="0 0 14 14">
          <path d="M1.5 4.2c0-.6.5-1.1 1.1-1.1h2.8l1.2 1.4h4.8c.6 0 1.1.5 1.1 1.1v4.7c0 .6-.5 1.1-1.1 1.1H2.6c-.6 0-1.1-.5-1.1-1.1V4.2z" fill="none" stroke="currentColor" stroke-width="1.2" />
        </svg>
      </button>
      <button class="icon-btn" title="用 VS Code 打开工作空间" @click="openRootInVscode">
        <svg width="13" height="13" viewBox="0 0 14 14">
          <path d="M4.6 3.5 1.6 7l3 3.5M9.4 3.5 12.4 7l-3 3.5" fill="none" stroke="currentColor" stroke-width="1.3" stroke-linecap="round" stroke-linejoin="round" />
        </svg>
      </button>
    </div>

    <div class="tree-body" @contextmenu.prevent="openBlankMenu">
      <div v-if="rootLoading" class="empty-hint">正在读取目录…</div>
      <div v-else-if="listings['']?.error" class="tree-error">{{ listings[''].error }}</div>
      <div v-else-if="rows.length === 0" class="empty-hint">目录为空</div>
      <div
        v-for="row in rows"
        :key="row.entry.path"
        class="tree-row"
        :class="[
          { dir: row.entry.isDir, dragging: draggingPath === row.entry.path },
          rowGitState(row.entry)?.cls ?? '',
        ]"
        :style="{ paddingLeft: 8 + row.depth * 14 + 'px' }"
        :title="row.entry.path"
        draggable="true"
        @click="openEntry(row.entry)"
        @contextmenu.prevent.stop="openEntryMenu($event, row.entry)"
        @dragstart="onDragStart($event, row.entry)"
        @dragend="onDragEnd"
      >
        <span v-if="row.entry.isDir" class="chevron" :class="{ open: expanded[row.entry.path] }">
          <svg width="10" height="10" viewBox="0 0 10 10">
            <path d="M3 1.5L7 5 3 8.5" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round" />
          </svg>
        </span>
        <span v-else class="file-icon" :style="{ color: fileIcon(row.entry).color }">{{ fileIcon(row.entry).char }}</span>
        <span class="row-name ellipsis">{{ row.entry.name }}</span>
        <span
          v-if="rowGitState(row.entry)"
          class="git-badge"
          :class="rowGitState(row.entry)!.cls"
          :title="rowGitState(row.entry)!.isDir ? '目录包含 Git 变更' : 'Git 状态'"
        >{{ rowGitState(row.entry)!.isDir ? '•' : rowGitState(row.entry)!.code }}</span>
      </div>
    </div>

    <ContextMenu v-if="menu" :x="menu.x" :y="menu.y" :items="menuItems" @close="menu = null" />
  </div>
</template>

<style scoped>
.file-tree {
  display: flex;
  flex-direction: column;
  height: 100%;
  min-height: 0;
}
.tree-toolbar {
  height: 32px;
  flex-shrink: 0;
  display: flex;
  align-items: center;
  gap: 2px;
  padding: 0 6px 0 10px;
  border-bottom: 1px solid var(--border-subtle);
  background: var(--bg-sidebar);
}
.ws-label {
  flex: 1;
  min-width: 0;
  font-size: 12px;
  font-weight: 600;
  color: var(--text-dim);
  text-transform: uppercase;
  letter-spacing: 0.4px;
}
.tree-body {
  flex: 1;
  min-height: 0;
  overflow: auto;
  padding: 4px 0 12px;
}
.tree-row {
  display: flex;
  align-items: center;
  gap: 4px;
  height: 24px;
  padding-right: 8px;
  cursor: pointer;
  color: var(--text-dim);
  font-size: 12.5px;
  white-space: nowrap;
}
.tree-row:hover {
  background: var(--bg-hover);
  color: var(--text);
}
.tree-row.dragging {
  opacity: 0.45;
}
.chevron {
  width: 14px;
  height: 14px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  color: var(--text-muted);
  transition: transform 0.12s;
  flex-shrink: 0;
}
.chevron.open {
  transform: rotate(90deg);
}
.file-icon {
  width: 14px;
  height: 14px;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  font-family: 'Seti';
  font-size: 14px;
  font-weight: normal;
  font-style: normal;
  line-height: 1;
  flex-shrink: 0;
  -webkit-font-smoothing: antialiased;
  -moz-osx-font-smoothing: grayscale;
}
.row-name {
  min-width: 0;
}
.git-badge {
  margin-left: auto;
  padding: 0 4px;
  flex-shrink: 0;
  font-family: var(--font-mono);
  font-size: 10.5px;
  font-weight: 700;
  line-height: 16px;
}
.git-badge.git-modified,
.tree-row.git-modified .row-name {
  color: var(--yellow);
}
.git-badge.git-added,
.tree-row.git-added .row-name {
  color: var(--green);
}
.git-badge.git-deleted,
.tree-row.git-deleted .row-name {
  color: var(--red);
}
.git-badge.git-renamed,
.tree-row.git-renamed .row-name {
  color: var(--cyan);
}
.git-badge.git-conflict,
.tree-row.git-conflict .row-name {
  color: var(--red-text);
}
.git-badge.git-dir-changed {
  color: var(--text-muted);
}
.tree-error {
  color: var(--red-text);
  font-size: 12px;
  padding: 12px;
  word-break: break-all;
}
</style>
