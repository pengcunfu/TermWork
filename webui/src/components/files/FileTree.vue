<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { rpc } from '@/bridge/rpc'
import type { FileEntry, GitFileChange } from '@/bridge/contracts'
import { useFilesStore } from '@/stores/files'
import { useGitStore } from '@/stores/git'
import { useWorkspacesStore } from '@/stores/workspaces'
import { dirname, gitStatusLabel, gitStatusLetter } from '@/utils/format'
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
const selectedPaths = ref<string[]>([])
const anchorPath = ref('')
const dragPaths = ref<string[]>([])
const dropTarget = ref<{ rowPath: string; dir: string } | null>(null)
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

/** 文件树行点击：普通点击单选并打开；Ctrl 点击增减选中；Shift 点击按可见行区间多选。 */
function onRowClick(event: MouseEvent, entry: FileEntry) {
  if (event.shiftKey && anchorPath.value) {
    const start = rows.value.findIndex((r) => r.entry.path === anchorPath.value)
    const end = rows.value.findIndex((r) => r.entry.path === entry.path)
    if (start >= 0 && end >= 0) {
      const [from, to] = start <= end ? [start, end] : [end, start]
      selectedPaths.value = rows.value.slice(from, to + 1).map((r) => r.entry.path)
      return
    }
  }
  if (event.ctrlKey || event.metaKey) {
    const set = new Set(selectedPaths.value)
    if (set.has(entry.path)) set.delete(entry.path)
    else set.add(entry.path)
    selectedPaths.value = [...set]
    anchorPath.value = entry.path
    return
  }
  selectedPaths.value = [entry.path]
  anchorPath.value = entry.path
  openEntry(entry)
}

const rows = ref<{ entry: FileEntry; depth: number }[]>([])

/** 设置中配置的隐藏目录名（小写），只过滤目录条目，默认为空不隐藏。 */
const hiddenDirSet = computed(() => new Set(layout.hiddenDirs.map((name) => name.toLowerCase())))

function rebuildRows() {
  const out: { entry: FileEntry; depth: number }[] = []
  const hidden = hiddenDirSet.value
  const walk = (dir: string, depth: number) => {
    const listing = listings[dir]
    if (!listing) return
    for (const entry of listing.entries) {
      if (entry.isDir && hidden.has(entry.name.toLowerCase())) continue
      out.push({ entry, depth })
      if (entry.isDir && expanded[entry.path]) walk(entry.path, depth + 1)
    }
  }
  walk('', 0)
  rows.value = out
  // 行集合变化后清理已经不存在的选中项
  const visible = new Set(out.map((r) => r.entry.path))
  if (selectedPaths.value.some((p) => !visible.has(p))) {
    selectedPaths.value = selectedPaths.value.filter((p) => visible.has(p))
  }
  if (anchorPath.value && !visible.has(anchorPath.value)) anchorPath.value = ''
}

// listings / expanded 变化后重建可见行
watch([listings, expanded], rebuildRows, { deep: true })
watch(
  () => Object.keys(listings).map((k) => listings[k].loaded).join(','),
  rebuildRows,
)
watch(
  () => layout.hiddenDirs.join('\n'),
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
  return clip.items.some((item) => {
    if (item.isDir && (dir === item.path || dir.startsWith(item.path + '/'))) return false
    if (clip.mode === 'cut' && dirname(item.path) === dir) return false
    return true
  })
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
  const paths = selectedPaths.value.includes(entry.path) && selectedPaths.value.length > 1
    ? [...selectedPaths.value]
    : [entry.path]
  const entries = paths.map((p) => findEntry(p)).filter((e): e is FileEntry => !!e)
  const label =
    entries.length > 1
      ? `选中的 ${entries.length} 个文件或文件夹`
      : entry.isDir
        ? `文件夹「${entry.name}」及其中的所有内容`
        : `文件「${entry.name}」`
  try {
    await ElMessageBox.confirm(`确定删除${label}？此操作不可恢复。`, '删除', {
      confirmButtonText: '删除',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  const dirs = new Set<string>()
  for (const item of entries.length > 0 ? entries : [entry]) {
    try {
      await rpc.invoke('files.delete', { workspaceId: props.workspaceId, path: item.path })
      files.handlePathDeleted(props.workspaceId, item.path)
      if (item.isDir) forgetSubtree(item.path)
      dirs.add(dirname(item.path))
    } catch (error) {
      ElMessage.error(errMsg(error))
    }
  }
  selectedPaths.value = selectedPaths.value.filter((p) => !paths.includes(p))
  for (const dir of dirs) await loadDir(dir, true)
}

function findEntry(path: string): FileEntry | undefined {
  return rows.value.find((r) => r.entry.path === path)?.entry
}

/** 目标目录是否与源的父目录相同（同目录拖放无需移动）。 */
function sameParent(path: string, dir: string): boolean {
  return dirname(path) === dir
}

/** 把若干选中项移动到目标目录；跳过目标自身、其后代以及已在目标目录中的项。 */
async function moveInto(targetDir: string, paths: string[]) {
  const affectedDirs = new Set<string>([targetDir])
  let moved = 0
  for (const path of paths) {
    const entry = findEntry(path)
    if (!entry) continue
    if (entry.path === targetDir) continue
    if (entry.isDir && (targetDir === entry.path || targetDir.startsWith(entry.path + '/'))) continue
    if (sameParent(entry.path, targetDir)) continue
    const dest = joinRel(targetDir, entry.name)
    try {
      const res = await rpc.invoke('files.move', {
        workspaceId: props.workspaceId,
        sourcePath: entry.path,
        destPath: dest,
      })
      files.handlePathRenamed(props.workspaceId, entry.path, res.path)
      if (entry.isDir) forgetSubtree(entry.path)
      affectedDirs.add(dirname(entry.path))
      moved++
    } catch (error) {
      ElMessage.error(errMsg(error))
    }
  }
  if (moved === 0) return
  selectedPaths.value = []
  anchorPath.value = ''
  if (targetDir) expanded[targetDir] = true
  for (const dir of affectedDirs) await loadDir(dir, true)
  if (targetDir) await loadDir(targetDir, true)
}

function copyEntry(entry: FileEntry, cut = false) {
  const paths = selectedPaths.value.includes(entry.path) ? [...selectedPaths.value] : [entry.path]
  const entries = paths.map((p) => findEntry(p)).filter((e): e is FileEntry => !!e)
  const items = (entries.length > 0 ? entries : [entry]).map((e) => ({
    path: e.path,
    name: e.name,
    isDir: e.isDir,
  }))
  files.clipboard = { workspaceId: props.workspaceId, mode: cut ? 'cut' : 'copy', items }
  const label = items.length > 1 ? ` ${items.length} 项` : ''
  ElMessage.success(cut ? `已剪切${label}，可在目标文件夹中粘贴` : `已复制${label}，可在目标文件夹中粘贴`)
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
  let entries: FileEntry[]
  try {
    entries = (await rpc.invoke('files.list', { workspaceId: props.workspaceId, path: dir })).entries
  } catch (error) {
    ElMessage.error(errMsg(error))
    return
  }
  const taken = new Set(entries.map((e) => e.name.toLowerCase()))
  const affectedDirs = new Set<string>([dir])
  let done = 0
  for (const item of clip.items) {
    if (item.isDir && (dir === item.path || dir.startsWith(item.path + '/'))) continue
    try {
      if (clip.mode === 'cut') {
        if (dirname(item.path) === dir) continue
        const res = await rpc.invoke('files.move', {
          workspaceId: props.workspaceId,
          sourcePath: item.path,
          destPath: joinRel(dir, item.name),
        })
        files.handlePathRenamed(props.workspaceId, item.path, res.path)
        if (item.isDir) forgetSubtree(item.path)
        affectedDirs.add(dirname(item.path))
        done++
      } else {
        let index = 1
        let candidate = copyCandidate(item.name, item.isDir, index)
        while (taken.has(candidate.toLowerCase())) {
          index++
          candidate = copyCandidate(item.name, item.isDir, index)
        }
        taken.add(candidate.toLowerCase())
        await rpc.invoke('files.copy', {
          workspaceId: props.workspaceId,
          sourcePath: item.path,
          destPath: joinRel(dir, candidate),
        })
        done++
      }
    } catch (error) {
      ElMessage.error(errMsg(error))
    }
  }
  if (clip.mode === 'cut') files.clipboard = null
  if (done === 0) return
  if (dir) expanded[dir] = true
  for (const affected of affectedDirs) await loadDir(affected, true)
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

// ---------------- 键盘快捷键（F2 重命名 / Ctrl+C 复制 / Ctrl+X 剪切 / Ctrl+V 粘贴） ----------------

const treeBody = ref<HTMLElement | null>(null)

function focusTree() {
  treeBody.value?.focus({ preventScroll: true })
}

function activeEntry(): FileEntry | undefined {
  const path = selectedPaths.value.includes(anchorPath.value) ? anchorPath.value : selectedPaths.value[0]
  return path ? findEntry(path) : undefined
}

/** 粘贴目标目录：选中单个文件夹则粘贴到其中，否则粘贴到首个选中项的父目录，未选中则粘贴到根目录。 */
function pasteDir(): string {
  const selected = selectedPaths.value.map((p) => findEntry(p)).filter((e): e is FileEntry => !!e)
  if (selected.length === 1 && selected[0].isDir) return selected[0].path
  if (selected.length > 0) return dirname(selected[0].path)
  return ''
}

function onTreeKeydown(event: KeyboardEvent) {
  if (event.altKey || event.shiftKey) return
  const ctrl = event.ctrlKey || event.metaKey
  const key = event.key.toLowerCase()
  if (!ctrl && key === 'f2') {
    const entry = activeEntry()
    if (!entry) return
    event.preventDefault()
    void renameEntry(entry)
    return
  }
  if (!ctrl) return
  if (key === 'c') {
    const entry = activeEntry()
    if (!entry) return
    event.preventDefault()
    copyEntry(entry)
  } else if (key === 'x') {
    const entry = activeEntry()
    if (!entry) return
    event.preventDefault()
    copyEntry(entry, true)
  } else if (key === 'v') {
    const clip = files.clipboard
    if (!clip || clip.workspaceId !== props.workspaceId) return
    event.preventDefault()
    void pasteInto(pasteDir())
  }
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
  const multi = selectedPaths.value.includes(entry.path) && selectedPaths.value.length > 1
  const selCount = selectedPaths.value.length
  return [
    { label: '新建文件', action: () => void createFile(dir) },
    { label: '新建文件夹', action: () => void createDir(dir) },
    { separator: true },
    { label: '复制', action: () => copyEntry(entry) },
    { label: '剪切', action: () => copyEntry(entry, true) },
    { label: '粘贴', disabled: !canPaste(dir), action: () => void pasteInto(dir) },
    { separator: true },
    { label: '重命名', action: () => void renameEntry(entry) },
    { label: multi ? `删除选中的 ${selCount} 项` : '删除', danger: true, action: () => void deleteEntry(entry) },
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
  const paths = selectedPaths.value.includes(entry.path) ? [...selectedPaths.value] : [entry.path]
  const absPath = fullPath(entry.path)
  // 保留单路径格式供终端插入路径使用；多选时附带全部相对路径供文件树内部移动使用
  const payload = JSON.stringify({ path: absPath, name: entry.name, isDir: entry.isDir })
  event.dataTransfer.setData('application/x-sigxorworkbench-path', payload)
  event.dataTransfer.setData('application/x-sigxorworkbench-tree-paths', JSON.stringify(paths))
  event.dataTransfer.setData('text/plain', absPath)
  event.dataTransfer.effectAllowed = 'copyMove'
  dragPaths.value = paths
}

function onDragEnd() {
  dragPaths.value = []
  dropTarget.value = null
}

function hasTreeDrag(event: DragEvent): boolean {
  const types = event.dataTransfer?.types
  return !!types && Array.from(types).includes('application/x-sigxorworkbench-tree-paths')
}

function onRowDragOver(event: DragEvent, entry: FileEntry) {
  if (!hasTreeDrag(event)) return
  event.preventDefault()
  event.stopPropagation()
  if (event.dataTransfer) event.dataTransfer.dropEffect = 'move'
  const dir = entry.isDir ? entry.path : dirname(entry.path)
  dropTarget.value = { rowPath: entry.path, dir }
}

function onRowDragLeave(event: DragEvent, entry: FileEntry) {
  if (!dropTarget.value || dropTarget.value.rowPath !== entry.path) return
  const related = event.relatedTarget as Node | null
  if (related && (event.currentTarget as HTMLElement).contains(related)) return
  dropTarget.value = null
}

function onRowDrop(event: DragEvent, entry: FileEntry) {
  if (!hasTreeDrag(event)) return
  event.preventDefault()
  event.stopPropagation()
  const dir = entry.isDir ? entry.path : dirname(entry.path)
  const paths = takeDragPaths(event)
  dropTarget.value = null
  dragPaths.value = []
  if (paths.length > 0) void moveInto(dir, paths)
}

function onBodyDragOver(event: DragEvent) {
  if (!hasTreeDrag(event)) return
  event.preventDefault()
  if (event.dataTransfer) event.dataTransfer.dropEffect = 'move'
  dropTarget.value = { rowPath: '', dir: '' }
}

function onBodyDragLeave(event: DragEvent) {
  const related = event.relatedTarget as Node | null
  if (related && (event.currentTarget as HTMLElement).contains(related)) return
  if (dropTarget.value?.rowPath === '') dropTarget.value = null
}

/** 拖放到空白处：移动到工作空间根目录（从子目录移出）。 */
function onBodyDrop(event: DragEvent) {
  if (!hasTreeDrag(event)) return
  event.preventDefault()
  const paths = takeDragPaths(event)
  dropTarget.value = null
  dragPaths.value = []
  if (paths.length > 0) void moveInto('', paths)
}

function takeDragPaths(event: DragEvent): string[] {
  try {
    const raw = event.dataTransfer?.getData('application/x-sigxorworkbench-tree-paths')
    if (raw) {
      const parsed = JSON.parse(raw) as unknown
      if (Array.isArray(parsed)) return parsed.filter((p): p is string => typeof p === 'string')
    }
  } catch {
    // 忽略无法解析的拖拽数据
  }
  return dragPaths.value
}

// ---------------- 文件图标（VS Code Seti 图标主题） ----------------

function fileIcon(entry: FileEntry): FileIcon {
  return resolveFileIcon(entry.name, layout.theme === 'light')
}

// ---------------- Git 状态着色 ----------------

/** 把仓库根相对路径映射成工作空间相对路径；工作空间不在仓库范围内时返回 null。 */
const repoPathMapper = computed<((path: string) => string | null) | null>(() => {
  const status = git.byWorkspace[props.workspaceId]?.status
  if (!status?.isRepo) return null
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
  return (value: string) => {
    let path = normalize(value)
    if (prefix) {
      if (!path.toLowerCase().startsWith(prefix.toLowerCase())) return null
      path = path.slice(prefix.length)
    } else if (prepend) {
      path = prepend + path
    }
    return path
  }
})

const gitStatusMap = computed<Map<string, GitFileChange>>(() => {
  const map = new Map<string, GitFileChange>()
  const mapper = repoPathMapper.value
  if (!mapper) return map
  const status = git.byWorkspace[props.workspaceId]?.status
  for (const change of status?.files ?? []) {
    const path = mapper(change.path)
    if (path !== null) map.set(path, change)
  }
  return map
})

/** 被 .gitignore 忽略的路径集合（工作空间相对路径）；其子项通过祖先匹配一并置灰。 */
const gitIgnoredSet = computed<Set<string>>(() => {
  const set = new Set<string>()
  const mapper = repoPathMapper.value
  if (!mapper) return set
  const status = git.byWorkspace[props.workspaceId]?.status
  for (const raw of status?.ignoredPaths ?? []) {
    const path = mapper(raw)
    if (path) set.add(path)
  }
  return set
})

function isGitIgnored(path: string): boolean {
  const set = gitIgnoredSet.value
  if (set.size === 0) return false
  let current = path
  for (;;) {
    if (set.has(current)) return true
    const index = current.lastIndexOf('/')
    if (index < 0) return false
    current = current.slice(0, index)
  }
}

interface GitRowState {
  code: string
  cls: string
  isDir: boolean
  label: string
  rank: number
}

function gitRank(code: string): number {
  switch (code) {
    case '!':
      return 6
    case 'D':
      return 5
    case 'M':
      return 4
    case 'R':
    case 'C':
      return 3
    case 'A':
    case 'U':
      return 2
    default:
      return 1
  }
}

function stateFromChange(change: GitFileChange): GitRowState {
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
  const label = change.conflicted ? '冲突' : change.untracked ? '未跟踪' : gitStatusLabel(code)
  return { code, cls, isDir: false, label, rank: gitRank(code) }
}

function ignoredState(isDir: boolean): GitRowState {
  return { code: '', cls: 'git-ignored', isDir, label: '已被 Git 忽略', rank: 0 }
}

/** 目录聚合状态：取子项中优先级最高的 Git 状态（冲突 > 删除 > 修改 > 重命名 > 新增/未跟踪）。 */
const dirGitState = computed<Map<string, GitRowState>>(() => {
  const result = new Map<string, GitRowState>()
  for (const [path, change] of gitStatusMap.value) {
    const state = stateFromChange(change)
    let index = path.lastIndexOf('/')
    while (index > 0) {
      const dir = path.slice(0, index)
      const existing = result.get(dir)
      if (!existing || state.rank > existing.rank) {
        result.set(dir, { ...state, isDir: true, label: `包含${state.label}的文件` })
      }
      index = path.lastIndexOf('/', index - 1)
    }
  }
  return result
})

function rowGitState(entry: FileEntry): GitRowState | null {
  if (entry.isDir) {
    const dirState = dirGitState.value.get(entry.path)
    if (dirState) return dirState
    if (isGitIgnored(entry.path)) return ignoredState(true)
    return null
  }
  const change = gitStatusMap.value.get(entry.path)
  if (change) return stateFromChange(change)
  if (isGitIgnored(entry.path)) return ignoredState(false)
  return null
}

function rowTitle(entry: FileEntry): string {
  const state = rowGitState(entry)
  return state?.cls === 'git-ignored' ? `${entry.path}\n已被 Git 忽略` : entry.path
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

    <div
      ref="treeBody"
      class="tree-body"
      tabindex="-1"
      :class="{ 'drop-root': dropTarget?.rowPath === '' }"
      @mousedown="focusTree"
      @keydown="onTreeKeydown"
      @contextmenu.prevent="openBlankMenu"
      @dragover="onBodyDragOver"
      @dragleave="onBodyDragLeave"
      @drop="onBodyDrop"
    >
      <div v-if="rootLoading" class="empty-hint">正在读取目录…</div>
      <div v-else-if="listings['']?.error" class="tree-error">{{ listings[''].error }}</div>
      <div v-else-if="rows.length === 0" class="empty-hint">目录为空</div>
      <div
        v-for="row in rows"
        :key="row.entry.path"
        class="tree-row"
        :class="[
          {
            dir: row.entry.isDir,
            selected: selectedPaths.includes(row.entry.path),
            dragging: dragPaths.includes(row.entry.path),
            cut:
              files.clipboard?.mode === 'cut' &&
              files.clipboard.workspaceId === props.workspaceId &&
              files.clipboard.items.some((item) => item.path === row.entry.path),
            'drop-target': dropTarget?.rowPath === row.entry.path,
          },
          rowGitState(row.entry)?.cls ?? '',
        ]"
        :style="{ paddingLeft: 8 + row.depth * 14 + 'px' }"
        :title="rowTitle(row.entry)"
        draggable="true"
        @click="onRowClick($event, row.entry)"
        @contextmenu.prevent.stop="openEntryMenu($event, row.entry)"
        @dragstart="onDragStart($event, row.entry)"
        @dragend="onDragEnd"
        @dragover="onRowDragOver($event, row.entry)"
        @dragleave="onRowDragLeave($event, row.entry)"
        @drop="onRowDrop($event, row.entry)"
      >
        <span v-if="row.entry.isDir" class="chevron" :class="{ open: expanded[row.entry.path] }">
          <svg width="10" height="10" viewBox="0 0 10 10">
            <path d="M3 1.5L7 5 3 8.5" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round" />
          </svg>
        </span>
        <span v-else class="file-icon" :style="{ color: fileIcon(row.entry).color }">{{ fileIcon(row.entry).char }}</span>
        <span class="row-name ellipsis">{{ row.entry.name }}</span>
        <span
          v-if="rowGitState(row.entry)?.code"
          class="git-badge"
          :class="rowGitState(row.entry)!.cls"
          :title="rowGitState(row.entry)!.label"
        >{{ rowGitState(row.entry)!.code }}</span>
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
.tree-body.drop-root {
  box-shadow: inset 0 0 0 1px var(--accent);
}
.tree-body:focus {
  outline: none;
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
.tree-row.selected {
  background: var(--accent-soft);
  color: var(--text);
}
.tree-row.drop-target {
  background: var(--accent-soft);
  box-shadow: inset 0 0 0 1px var(--accent);
}
.tree-row.dragging {
  opacity: 0.45;
}
.tree-row.cut {
  opacity: 0.5;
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
.tree-row.git-ignored .row-name {
  color: var(--text-muted);
}
.tree-row.git-ignored .file-icon,
.tree-row.git-ignored .chevron {
  opacity: 0.55;
}
.tree-error {
  color: var(--red-text);
  font-size: 12px;
  padding: 12px;
  word-break: break-all;
}
</style>
