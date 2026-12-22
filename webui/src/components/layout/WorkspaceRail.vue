<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, reactive, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { rpc } from '@/bridge/rpc'
import { formatRelativeTime } from '@/utils/format'
import { useWorkspacesStore, applyTreeMove } from '@/stores/workspaces'
import { useTerminalsStore } from '@/stores/terminals'
import { useFilesStore } from '@/stores/files'
import { useGitStore } from '@/stores/git'
import { useLayoutStore } from '@/stores/layout'
import type { Workspace, WorkspaceIconCandidate } from '@/bridge/contracts'

const workspaces = useWorkspacesStore()
const terminals = useTerminalsStore()
const files = useFilesStore()
const git = useGitStore()
const layout = useLayoutStore()

const railListRef = ref<HTMLElement | null>(null)
const rowsPerColumn = ref(1)
let listResizeObserver: ResizeObserver | null = null

const ITEM_SIZE = 40
const ITEM_GAP = 8
const RAIL_PADDING_X = 6
// 列表布局：固定宽度，行内是 16px 小图标 + 项目名
const ITEM_SIZE_LIST = 26
const ITEM_GAP_LIST = 2
const RAIL_LIST_WIDTH = 170

const listMode = computed(() => layout.workspaceRailMode === 'list')

const COLLAPSED_KEY = 'termwork.collapsedWorkspaces'
function loadCollapsed(): string[] {
  try {
    const raw = localStorage.getItem(COLLAPSED_KEY)
    if (!raw) return []
    const parsed = JSON.parse(raw)
    return Array.isArray(parsed) ? parsed.filter((x): x is string => typeof x === 'string') : []
  } catch {
    return []
  }
}
const collapsedIds = ref<string[]>(loadCollapsed())

function isCollapsed(id: string): boolean {
  return collapsedIds.value.includes(id)
}
function setCollapsed(id: string, value: boolean) {
  const index = collapsedIds.value.indexOf(id)
  if (value) {
    if (index < 0) collapsedIds.value.push(id)
  } else if (index >= 0) {
    collapsedIds.value.splice(index, 1)
  }
  try {
    localStorage.setItem(COLLAPSED_KEY, JSON.stringify(collapsedIds.value))
  } catch {
    // 无痕/受限环境下忽略
  }
}
function toggleCollapse(id: string) {
  setCollapsed(id, !isCollapsed(id))
}

interface TreeRow {
  ws: Workspace
  depth: number
  hasChildren: boolean
  collapsed: boolean
}

const childrenMap = computed(() => {
  const ids = new Set(workspaces.workspaces.map((w) => w.id))
  const map = new Map<string, Workspace[]>()
  for (const w of [...workspaces.workspaces].sort((a, b) => a.order - b.order)) {
    const key = w.parentId && w.parentId !== w.id && ids.has(w.parentId) ? w.parentId : ''
    const bucket = map.get(key)
    if (bucket) bucket.push(w)
    else map.set(key, [w])
  }
  return map
})

const displayRows = computed<TreeRow[]>(() => {
  // 依赖折叠状态变化以触发重新计算
  void collapsedIds.value
  const map = childrenMap.value
  const withTree = listMode.value
  const rows: TreeRow[] = []
  const visited = new Set<string>()
  // 把某节点整棵子树标记为已处理但不生成显示行（用于折叠或环路保护），
  // 避免被下方孤立节点兜底循环重新补到列表末尾
  const markVisited = (id: string) => {
    for (const child of map.get(id) ?? []) {
      if (visited.has(child.id)) continue
      visited.add(child.id)
      markVisited(child.id)
    }
  }
  const visit = (parentKey: string, depth: number) => {
    const children = map.get(parentKey) ?? []
    for (const ws of children) {
      if (visited.has(ws.id)) continue
      visited.add(ws.id)
      const hasChildren = (map.get(ws.id)?.length ?? 0) > 0
      // 列表布局下所有父节点可折叠；图标布局下只有分类可折叠（分类没有工作目录，点击只展开/收起）
      const collapsible = hasChildren && (withTree || !!ws.isCategory)
      const collapsed = collapsible && isCollapsed(ws.id)
      rows.push({ ws, depth: withTree ? depth : 0, hasChildren, collapsed })
      if (collapsed) markVisited(ws.id)
      else visit(ws.id, depth + 1)
    }
  }
  visit('', 0)
  for (const ws of workspaces.workspaces) {
    if (visited.has(ws.id)) continue
    rows.push({ ws, depth: 0, hasChildren: false, collapsed: false })
  }
  return rows
})

const columnCount = computed(() =>
  listMode.value
    ? 1
    : Math.max(1, Math.ceil(workspaces.workspaces.length / Math.max(1, rowsPerColumn.value))),
)
const railWidth = computed(() => {
  if (listMode.value) return RAIL_LIST_WIDTH
  const columns = columnCount.value
  return Math.max(
    ITEM_SIZE + RAIL_PADDING_X * 2 + 1,
    columns * ITEM_SIZE + (columns - 1) * ITEM_GAP + RAIL_PADDING_X * 2 + 1,
  )
})

function measureRows() {
  const el = railListRef.value
  if (!el) return
  if (listMode.value) {
    rowsPerColumn.value = 1
    return
  }
  const height = el.clientHeight
  const rows = Math.max(1, Math.floor((height + ITEM_GAP) / (ITEM_SIZE + ITEM_GAP)))
  rowsPerColumn.value = rows
}

const menu = reactive({ visible: false, x: 0, y: 0, workspaceId: '' })
const menuWs = computed(() => workspaces.workspaces.find((w) => w.id === menu.workspaceId))
const iconEditor = reactive({
  visible: false,
  workspaceId: '',
  icon: '',
  color: '#4c8dff',
  saving: false,
  picking: false,
  /** 本次对话框内新导入、尚未保存的图片图标引用，取消或替换时需清理。 */
  pendingImage: '',
})
const iconEditorWs = computed(() =>
  workspaces.workspaces.find((w) => w.id === iconEditor.workspaceId),
)
const drag = reactive({
  id: '',
  targetId: '',
  pos: '' as '' | 'before' | 'after' | 'inside' | 'end',
})
let suppressClick = false

const HOVER_DELAY = 220
const hover = reactive({
  visible: false,
  workspaceId: '',
  x: 0,
  y: 0,
})
const hoverCardRef = ref<HTMLElement | null>(null)
let hoverTimer: number | null = null

const hoverWs = computed(() => workspaces.workspaces.find((w) => w.id === hover.workspaceId))
const hoverChildCount = computed(() =>
  hoverWs.value
    ? workspaces.workspaces.filter((w) => w.parentId === hoverWs.value!.id).length
    : 0,
)
const hoverParent = computed(() =>
  hoverWs.value?.parentId
    ? workspaces.workspaces.find((w) => w.id === hoverWs.value!.parentId)
    : undefined,
)
const hoverGitState = computed(() => git.byWorkspace[hover.workspaceId])
const hoverGit = computed(() => hoverGitState.value?.status ?? null)
const hoverTerminalTabs = computed(() => terminals.byWorkspace[hover.workspaceId]?.tabs.length ?? 0)
const hoverClaudeState = computed(() =>
  hoverWs.value ? terminals.workspaceClaudeState(hoverWs.value.id) : undefined,
)
const hoverCodexState = computed(() =>
  hoverWs.value ? terminals.workspaceCodexState(hoverWs.value.id) : undefined,
)

const colorPresets = [
  '#4c8dff', '#3fb950', '#d29922', '#a371f7',
  '#f778ba', '#39c5cf', '#f85149', '#e3853a',
]

const IMAGE_ICON_PREFIX = 'img:'

function isImageIcon(icon?: string): boolean {
  return !!icon && icon.startsWith(IMAGE_ICON_PREFIX) && icon.length > IMAGE_ICON_PREFIX.length
}

function iconImageUrl(icon?: string): string {
  if (!isImageIcon(icon)) return ''
  const name = icon!.slice(IMAGE_ICON_PREFIX.length)
  return `https://files.local/icon?name=${encodeURIComponent(name)}`
}

function initial(name: string): string {
  return (name || '?').trim().slice(0, 1).toUpperCase()
}

function normalizeIcon(raw: string): string {
  const trimmed = (raw || '').trim()
  if (!trimmed) return ''
  if (isImageIcon(trimmed)) return trimmed
  try {
    const Segmenter = (Intl as unknown as {
      Segmenter?: new (locale: string, options: { granularity: 'grapheme' }) => {
        segment(input: string): Iterable<{ segment: string }>
      }
    }).Segmenter
    if (Segmenter) {
      const segments = Array.from(new Segmenter('zh', { granularity: 'grapheme' }).segment(trimmed), (s) => s.segment)
      return segments.slice(0, 4).join('')
    }
  } catch {
    // 退化为按码点截断
  }
  return Array.from(trimmed).slice(0, 4).join('')
}

const iconScan = reactive({
  loading: false,
  icons: [] as WorkspaceIconCandidate[],
  truncated: false,
  error: '',
  selectedPath: '',
})
let iconScanSeq = 0

function workspaceIconPreviewUrl(path: string): string {
  return `https://files.local/get?workspaceId=${encodeURIComponent(iconEditor.workspaceId)}&path=${encodeURIComponent(path)}`
}

function clearHoverTimer() {
  if (hoverTimer !== null) {
    window.clearTimeout(hoverTimer)
    hoverTimer = null
  }
}

function hideHover() {
  clearHoverTimer()
  hover.visible = false
}

function ensureGitInfo(wsId: string) {
  const ws = workspaces.workspaces.find((w) => w.id === wsId)
  if (!ws || ws.isCategory) return
  const state = git.byWorkspace[wsId]
  if (!state || (!state.status && !state.loading)) {
    void git.refresh(wsId)
  }
}

function onItemMouseEnter(event: MouseEvent, ws: Workspace) {
  if (drag.id) return
  const el = event.currentTarget as HTMLElement
  clearHoverTimer()
  hoverTimer = window.setTimeout(() => {
    hoverTimer = null
    showHover(el, ws)
  }, HOVER_DELAY)
}

async function showHover(el: HTMLElement, ws: Workspace) {
  if (drag.id) return
  const rect = el.getBoundingClientRect()
  const anchorTop = rect.top
  hover.workspaceId = ws.id
  hover.x = rect.right + 10
  hover.y = anchorTop
  hover.visible = true
  ensureGitInfo(ws.id)
  await nextTick()
  const height = hoverCardRef.value?.offsetHeight ?? 0
  const maxTop = Math.max(8, window.innerHeight - height - 8)
  hover.y = Math.max(8, Math.min(anchorTop, maxTop))
}

function onItemMouseLeave() {
  clearHoverTimer()
  hover.visible = false
}

function gitHoverSummary(): { text: string; tone: 'normal' | 'dirty' | 'muted' } {
  const status = hoverGit.value
  if (!status) {
    return hoverGitState.value?.loading
      ? { text: '正在读取…', tone: 'muted' }
      : { text: '非 Git 仓库', tone: 'muted' }
  }
  if (!status.isRepo) return { text: '非 Git 仓库', tone: 'muted' }
  if (status.error) return { text: status.error, tone: 'muted' }
  const branch = status.detached
    ? status.oid
      ? `游离 HEAD ${status.oid.slice(0, 7)}`
      : '游离 HEAD'
    : status.branch || (status.hasHead ? '未知分支' : '尚无提交')
  return { text: branch, tone: 'normal' }
}

function gitHoverChanges(): string {
  const status = hoverGit.value
  if (!status?.isRepo) return ''
  const count = status.files.length
  return count > 0 ? `${count} 个变更` : '工作区干净'
}

function gitHoverSync(): string {
  const status = hoverGit.value
  if (!status?.isRepo) return ''
  const parts: string[] = []
  if (status.ahead > 0) parts.push(`领先 ${status.ahead}`)
  if (status.behind > 0) parts.push(`落后 ${status.behind}`)
  return parts.join(' · ')
}

function claudeLabel(wsId: string): string {
  switch (terminals.workspaceClaudeState(wsId)) {
    case 'running':
      return 'Claude Code 运行中'
    case 'attention':
      return 'Claude Code 需要确认'
    case 'done':
      return 'Claude Code 运行完成'
    default:
      return ''
  }
}

function codexLabel(wsId: string): string {
  switch (terminals.workspaceCodexState(wsId)) {
    case 'running':
      return 'Codex 运行中'
    case 'attention':
      return 'Codex 需要确认'
    case 'done':
      return 'Codex 运行完成'
    default:
      return ''
  }
}

function wsTitle(ws: Workspace): string {
  const status = [claudeLabel(ws.id), codexLabel(ws.id)].filter(Boolean).join(' · ')
  if (ws.isCategory) {
    const count = workspaces.workspaces.filter((w) => w.parentId === ws.id).length
    return `${ws.name}\n分类 · ${count} 个工作空间${status ? `\n${status}` : ''}`
  }
  const missing = workspaces.pathExists[ws.id] === false ? '\n工作目录不存在' : ''
  return `${ws.name}\n${ws.path}${status ? `\n${status}` : ''}${missing}`
}function onDragStart(event: DragEvent, ws: Workspace) {
  drag.id = ws.id
  drag.targetId = ''
  drag.pos = ''
  suppressClick = true
  closeMenu()
  hideHover()
  if (event.dataTransfer) {
    event.dataTransfer.effectAllowed = 'move'
    // WebView2 必须写入数据才会开始拖拽
    event.dataTransfer.setData('text/plain', ws.id)
  }
}

function onDragOver(event: DragEvent, ws: Workspace) {
  if (!drag.id) return
  if (ws.id === drag.id || workspaces.descendantIds(drag.id).includes(ws.id)) {
    drag.targetId = ''
    drag.pos = ''
    return
  }
  event.preventDefault()
  if (event.dataTransfer) event.dataTransfer.dropEffect = 'move'
  const rect = (event.currentTarget as HTMLElement).getBoundingClientRect()
  drag.targetId = ws.id
  if (ws.isCategory) {
    // 分类：上下边缘调整同级顺序，中间区域移入分类
    const ratio = (event.clientY - rect.top) / Math.max(1, rect.height)
    drag.pos = ratio < 0.25 ? 'before' : ratio > 0.75 ? 'after' : 'inside'
  } else {
    const before = event.clientY < rect.top + rect.height / 2
    drag.pos = before ? 'before' : 'after'
  }
}

function onListDragOver(event: DragEvent) {
  if (!drag.id) return
  event.preventDefault()
  if (event.dataTransfer) event.dataTransfer.dropEffect = 'move'
  drag.targetId = ''
  drag.pos = 'end'
}

function resetDrag() {
  drag.id = ''
  drag.targetId = ''
  drag.pos = ''
}

async function onDrop(event: DragEvent) {
  if (!drag.id) return
  const moveId = drag.id
  const targetId = drag.targetId
  const pos = drag.pos
  resetDrag()
  if (!targetId && pos !== 'end') return

  let parentId: string | null = null
  let beforeId: string | null = null
  if (targetId) {
    const target = workspaces.workspaces.find((w) => w.id === targetId)
    if (!target) return
    if (pos === 'inside' && target.isCategory) {
      parentId = target.id
      beforeId = null
    } else {
      parentId = target.parentId || null
      if (pos === 'before') {
        beforeId = target.id
      } else {
        const siblings = workspaces.workspaces
          .filter((w) => (w.parentId || '') === (parentId || ''))
          .sort((a, b) => a.order - b.order)
        const index = siblings.findIndex((w) => w.id === target.id)
        beforeId = index >= 0 ? siblings[index + 1]?.id ?? null : null
      }
    }
  }

  const prev = workspaces.workspaces.slice()
  const next = applyTreeMove(workspaces.workspaces, moveId, parentId, beforeId)
  if (
    next.length === prev.length &&
    next.every(
      (w, index) =>
        w.id === prev[index]?.id && (w.parentId || null) === (prev[index]?.parentId || null),
    )
  ) {
    return
  }
  // 先本地重排保证跟手，失败再回滚
  workspaces.workspaces = next
  if (parentId) setCollapsed(parentId, false)
  try {
    await workspaces.move(moveId, parentId, beforeId)
  } catch (error) {
    workspaces.workspaces = prev
    ElMessage.error(error instanceof Error ? error.message : String(error))
  }
}

function onDragEnd() {
  resetDrag()
  // 拖拽结束后浏览器可能补发一次 click，短暂忽略
  window.setTimeout(() => {
    suppressClick = false
  }, 0)
}

function onItemClick(ws: Workspace) {
  if (suppressClick) return
  if (ws.isCategory) {
    toggleCollapse(ws.id)
    return
  }
  workspaces.setActive(ws.id)
}

async function addCategory(parentId?: string | null) {
  let name = ''
  try {
    const result = await ElMessageBox.prompt('分类名称（只用于归拢项目，不需要目录）', parentId ? '新建子分类' : '新建分类', {
      confirmButtonText: '创建',
      cancelButtonText: '取消',
      inputValidator: (value) => (value && value.trim() ? true : '名称不能为空'),
    })
    name = result.value.trim()
  } catch {
    return
  }
  try {
    await workspaces.addCategory(name, parentId ?? null)
    if (parentId) setCollapsed(parentId, false)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : String(error))
  }
}

async function addSubCategory() {
  const parent = menuWs.value
  closeMenu()
  if (!parent) return
  await addCategory(parent.id)
}

async function addWorkspace() {
  try {
    const ws = await workspaces.addFromFolder()
    if (!ws) return
    terminals.ensure(ws.id)
    workspaces.setActive(ws.id)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : String(error))
  }
}

async function addTempWorkspace() {
  try {
    const ws = await workspaces.addTemp()
    terminals.ensure(ws.id)
    workspaces.setActive(ws.id)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : String(error))
  }
}

async function addSubWorkspace() {
  const parent = menuWs.value
  closeMenu()
  if (!parent) return
  try {
    const ws = await workspaces.addFromFolder(parent.id)
    if (!ws) return
    setCollapsed(parent.id, false)
    terminals.ensure(ws.id)
    workspaces.setActive(ws.id)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : String(error))
  }
}

async function moveToRoot() {
  const ws = menuWs.value
  closeMenu()
  if (!ws || !ws.parentId) return
  try {
    await workspaces.move(ws.id, null, null)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : String(error))
  }
}

function openMenu(event: MouseEvent, ws: Workspace) {
  hideHover()
  menu.visible = true
  menu.x = event.clientX
  menu.y = event.clientY
  menu.workspaceId = ws.id
}

function closeMenu() {
  menu.visible = false
}

function openIconEditor() {
  const ws = workspaces.workspaces.find((w) => w.id === menu.workspaceId)
  closeMenu()
  if (!ws) return
  iconEditor.workspaceId = ws.id
  iconEditor.icon = ws.icon || ''
  iconEditor.color = ws.color || '#4c8dff'
  iconEditor.pendingImage = ''
  iconEditor.visible = true
  iconScan.icons = []
  iconScan.truncated = false
  iconScan.error = ''
  iconScan.selectedPath = ''
  if (!ws.isCategory) void scanWorkspaceIcons(ws.id)
}

async function scanWorkspaceIcons(workspaceId: string) {
  const seq = ++iconScanSeq
  iconScan.loading = true
  iconScan.error = ''
  try {
    const res = await rpc.invoke('workspace.scanIcons', { workspaceId })
    if (seq !== iconScanSeq) return
    iconScan.icons = res.icons || []
    iconScan.truncated = !!res.truncated
  } catch (error) {
    if (seq !== iconScanSeq) return
    iconScan.icons = []
    iconScan.truncated = false
    iconScan.error = error instanceof Error ? error.message : String(error)
  } finally {
    if (seq === iconScanSeq) iconScan.loading = false
  }
}

async function discardPendingImage() {
  const pending = iconEditor.pendingImage
  iconEditor.pendingImage = ''
  if (!pending) return
  const ws = workspaces.workspaces.find((w) => w.id === iconEditor.workspaceId)
  if (pending === (ws?.icon || '')) return
  await rpc.invoke('workspace.discardIcon', { icon: pending }).catch(() => {})
}

async function pickIconImage() {
  if (iconEditor.picking) return
  iconEditor.picking = true
  try {
    // 原生文件对话框是阻塞交互，用户可能停留任意长时间，不能走默认 RPC 超时
    const res = await rpc.invoke(
      'workspace.pickIcon',
      { workspaceId: iconEditor.workspaceId },
      { timeoutMs: 0 },
    )
    if (!res.icon) return
    await discardPendingImage()
    iconEditor.pendingImage = res.icon
    iconEditor.icon = res.icon
    iconScan.selectedPath = ''
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : String(error))
  } finally {
    iconEditor.picking = false
  }
}

async function selectScannedIcon(item: WorkspaceIconCandidate) {
  if (iconEditor.picking) return
  iconEditor.picking = true
  try {
    const res = await rpc.invoke('workspace.importIcon', {
      workspaceId: iconEditor.workspaceId,
      path: item.path,
    })
    if (!res.icon) return
    await discardPendingImage()
    iconEditor.pendingImage = res.icon
    iconEditor.icon = res.icon
    iconScan.selectedPath = item.path
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : String(error))
  } finally {
    iconEditor.picking = false
  }
}

function clearIcon() {
  iconEditor.icon = ''
  iconScan.selectedPath = ''
}

async function saveIcon() {
  const ws = workspaces.workspaces.find((w) => w.id === iconEditor.workspaceId)
  if (!ws) {
    iconEditor.visible = false
    return
  }
  const icon = normalizeIcon(iconEditor.icon)
  if ((ws.icon || '') === icon && (ws.color || '#4c8dff') === iconEditor.color) {
    iconEditor.visible = false
    return
  }
  iconEditor.saving = true
  try {
    await workspaces.update(ws.id, { icon, color: iconEditor.color })
    if (iconEditor.pendingImage && iconEditor.pendingImage !== icon) {
      const pending = iconEditor.pendingImage
      iconEditor.pendingImage = ''
      await rpc.invoke('workspace.discardIcon', { icon: pending }).catch(() => {})
    } else {
      iconEditor.pendingImage = ''
    }
    iconEditor.visible = false
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : String(error))
  } finally {
    iconEditor.saving = false
  }
}

function onIconEditorClose() {
  void discardPendingImage()
}

async function startRename() {
  const ws = workspaces.workspaces.find((w) => w.id === menu.workspaceId)
  closeMenu()
  if (!ws) return
  try {
    const result = await ElMessageBox.prompt(ws.isCategory ? '分类名称' : '工作空间名称', ws.isCategory ? '重命名分类' : '重命名', {
      inputValue: ws.name,
      confirmButtonText: '保存',
      cancelButtonText: '取消',
      inputValidator: (value) => (value && value.trim() ? true : '名称不能为空'),
    })
    await workspaces.update(ws.id, { name: result.value.trim() })
  } catch {
    // 取消
  }
}

async function openWorkspaceInExplorer() {
  const ws = workspaces.workspaces.find((w) => w.id === menu.workspaceId)
  closeMenu()
  if (!ws || ws.isCategory) return
  try {
    await rpc.invoke('system.openExternal', { target: ws.path })
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : String(error))
  }
}

async function copyWorkspacePath() {
  const ws = workspaces.workspaces.find((w) => w.id === menu.workspaceId)
  closeMenu()
  if (!ws || ws.isCategory) return
  try {
    await navigator.clipboard.writeText(ws.path)
    ElMessage.success('已复制工作空间路径')
  } catch {
    ElMessage.error('复制路径失败')
  }
}

async function changeWorkspacePath() {
  const ws = workspaces.workspaces.find((w) => w.id === menu.workspaceId)
  closeMenu()
  if (!ws || ws.isCategory) return
  let next = ''
  try {
    const result = await ElMessageBox.prompt(
      `修改后文件面板与 Git 面板会按新路径重新加载；已打开的编辑器标签与终端不会自动切换。当前路径：${ws.path}`,
      '修改工作空间路径',
      {
        inputValue: ws.path,
        confirmButtonText: '保存',
        cancelButtonText: '取消',
        inputValidator: (value) => (value && value.trim() ? true : '路径不能为空'),
      },
    )
    next = result.value.trim()
  } catch {
    return
  }
  if (next === ws.path) return
  try {
    await workspaces.update(ws.id, { path: next })
    // 旧路径下的文件树、打开的标签与 Git 状态全部作废，按新路径重新加载
    delete files.byWorkspace[ws.id]
    delete git.byWorkspace[ws.id]
    files.ensure(ws.id)
    void git.refresh(ws.id)
    ElMessage.success('工作空间路径已更新')
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : String(error))
  }
}

async function removeWorkspace() {
  const ws = workspaces.workspaces.find((w) => w.id === menu.workspaceId)
  closeMenu()
  if (!ws) return
  const descendantCount = workspaces.descendantIds(ws.id).length
  let message: string
  let title: string
  if (ws.isCategory) {
    title = '移除分类'
    message =
      descendantCount > 0
        ? `移除分类「${ws.name}」及其下 ${descendantCount} 个工作空间？不会删除磁盘上的文件，但会关闭这些工作空间的所有终端。`
        : `移除分类「${ws.name}」？`
  } else if (ws.temporary) {
    title = '移除临时工作区'
    message =
      descendantCount > 0
        ? `移除临时工作区「${ws.name}」及其 ${descendantCount} 个子工作区？数据目录中的临时文件夹会被删除，并关闭这些工作空间的所有终端。`
        : `移除临时工作区「${ws.name}」？数据目录中的临时文件夹会被删除，并关闭该工作空间的所有终端。`
  } else {
    title = '移除工作空间'
    message =
      descendantCount > 0
        ? `移除工作空间「${ws.name}」及其 ${descendantCount} 个子工作区？不会删除磁盘上的文件，但会关闭这些工作空间的所有终端。`
        : `移除工作空间「${ws.name}」？不会删除磁盘上的文件，但会关闭该工作空间的所有终端。`
  }
  try {
    await ElMessageBox.confirm(message, title, {
      confirmButtonText: '移除',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  try {
    const removedIds = await workspaces.remove(ws.id)
    for (const id of removedIds) {
      terminals.dropWorkspace(id)
      delete files.byWorkspace[id]
      delete git.byWorkspace[id]
    }
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : String(error))
  }
}

onMounted(() => {
  window.addEventListener('mousedown', closeMenu)
  measureRows()
  if (railListRef.value) {
    listResizeObserver = new ResizeObserver(measureRows)
    listResizeObserver.observe(railListRef.value)
  }
})
onBeforeUnmount(() => {
  window.removeEventListener('mousedown', closeMenu)
  clearHoverTimer()
  listResizeObserver?.disconnect()
  listResizeObserver = null
})
</script>

<template>
  <aside class="rail" :class="{ list: listMode }" :style="{ width: railWidth + 'px' }">
    <div
      ref="railListRef"
      class="rail-list"
      :style="listMode ? undefined : { gridTemplateRows: `repeat(${rowsPerColumn}, ${ITEM_SIZE}px)` }"
      @dragover="onListDragOver"
      @drop.prevent="onDrop"
    >
      <div
        v-for="(row, index) in displayRows"
        :key="row.ws.id"
        class="ws-item"
        :class="{
          active: row.ws.id === workspaces.activeId,
          dragging: drag.id === row.ws.id,
          'is-child': listMode && row.depth > 0,
          'drop-before': drag.id && drag.targetId === row.ws.id && drag.pos === 'before',
          'drop-after':
            drag.id &&
            ((drag.targetId === row.ws.id && drag.pos === 'after') ||
              (!drag.targetId &&
                drag.pos === 'end' &&
                index === displayRows.length - 1)),
          'drop-inside': drag.id && drag.targetId === row.ws.id && drag.pos === 'inside',
        }"
        :style="listMode ? { paddingLeft: 7 + row.depth * 13 + 'px' } : undefined"
        :aria-label="wsTitle(row.ws)"
        draggable="true"
        @click="onItemClick(row.ws)"
        @contextmenu.prevent="openMenu($event, row.ws)"
        @mouseenter="onItemMouseEnter($event, row.ws)"
        @mouseleave="onItemMouseLeave"
        @dragstart="onDragStart($event, row.ws)"
        @dragover.stop="onDragOver($event, row.ws)"
        @drop.prevent.stop="onDrop"
        @dragend="onDragEnd"
      >
        <template v-if="listMode">
          <button
            v-if="row.hasChildren"
            type="button"
            class="tree-toggle"
            :class="{ open: !row.collapsed }"
            :title="row.collapsed ? '展开子工作区' : '折叠子工作区'"
            :aria-label="row.collapsed ? '展开子工作区' : '折叠子工作区'"
            @click.stop="toggleCollapse(row.ws.id)"
            @mousedown.stop
          >
            <svg width="8" height="8" viewBox="0 0 8 8">
              <path
                d="M2 1l3.5 3L2 7"
                fill="none"
                stroke="currentColor"
                stroke-width="1.2"
                stroke-linecap="round"
                stroke-linejoin="round"
              />
            </svg>
          </button>
          <span v-else class="tree-toggle placeholder" />
        </template>
        <span
          class="avatar"
          :class="{
            emoji: !isImageIcon(row.ws.icon) && !!row.ws.icon,
            image: isImageIcon(row.ws.icon),
          }"
          :style="row.ws.icon ? undefined : { background: row.ws.color || '#4c8dff' }"
        >
          <img
            v-if="isImageIcon(row.ws.icon)"
            class="avatar-img"
            :src="iconImageUrl(row.ws.icon)"
            alt=""
            draggable="false"
          />
          <template v-else>{{ row.ws.icon || initial(row.ws.name) }}</template>
        </span>
        <span v-if="listMode" class="ws-name">{{ row.ws.name }}</span>
        <span
          v-if="terminals.workspaceClaudeState(row.ws.id)"
          class="ws-claude-badge"
          :class="terminals.workspaceClaudeState(row.ws.id)"
        >
          <template v-if="terminals.workspaceClaudeState(row.ws.id) === 'attention'">!</template>
          <template v-else-if="terminals.workspaceClaudeState(row.ws.id) === 'done'">✓</template>
        </span>
        <span
          v-if="terminals.workspaceCodexState(row.ws.id)"
          class="ws-claude-badge ws-codex-badge"
          :class="[terminals.workspaceCodexState(row.ws.id), { second: !!terminals.workspaceClaudeState(row.ws.id) }]"
        >
          <template v-if="terminals.workspaceCodexState(row.ws.id) === 'attention'">!</template>
          <template v-else-if="terminals.workspaceCodexState(row.ws.id) === 'done'">✓</template>
        </span>
        <span
          v-if="!row.ws.isCategory && workspaces.pathExists[row.ws.id] === false"
          class="ws-missing-dot"
          title="工作目录不存在"
          aria-label="工作目录不存在"
        ></span>
      </div>
    </div>
    <div class="rail-actions">
      <button
        class="mode-btn"
        :title="listMode ? '切换为图标布局' : '切换为列表布局'"
        @click="layout.toggleWorkspaceRailMode()"
      >
        <svg v-if="listMode" width="16" height="16" viewBox="0 0 16 16">
          <rect x="2" y="2" width="5" height="5" rx="1" fill="currentColor" />
          <rect x="9" y="2" width="5" height="5" rx="1" fill="currentColor" />
          <rect x="2" y="9" width="5" height="5" rx="1" fill="currentColor" />
          <rect x="9" y="9" width="5" height="5" rx="1" fill="currentColor" />
        </svg>
        <svg v-else width="16" height="16" viewBox="0 0 16 16">
          <rect x="2" y="3" width="3" height="3" rx="1" fill="currentColor" />
          <rect x="7" y="3.5" width="7" height="2" rx="1" fill="currentColor" />
          <rect x="2" y="9" width="3" height="3" rx="1" fill="currentColor" />
          <rect x="7" y="9.5" width="7" height="2" rx="1" fill="currentColor" />
        </svg>
      </button>
      <button class="add-btn" title="添加项目文件夹" @click="addWorkspace">
        <svg width="16" height="16" viewBox="0 0 16 16">
          <path d="M8 2v12M2 8h12" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" />
        </svg>
      </button>
      <button class="add-btn" title="新建分类（只用于分组，不需要目录）" @click="addCategory()">
        <svg width="16" height="16" viewBox="0 0 16 16">
          <path
            d="M2 4.2c0-.66.54-1.2 1.2-1.2h2.9l1.3 1.5h4.4c.66 0 1.2.54 1.2 1.2v5.6c0 .66-.54 1.2-1.2 1.2H3.2c-.66 0-1.2-.54-1.2-1.2V4.2Z"
            fill="none"
            stroke="currentColor"
            stroke-width="1.3"
            stroke-linejoin="round"
          />
          <path d="M8 6.6v3.6M6.2 8.4h3.6" stroke="currentColor" stroke-width="1.3" stroke-linecap="round" />
        </svg>
      </button>
      <button class="add-btn temp-btn" title="新建临时工作区（保存在数据目录）" @click="addTempWorkspace">
        <svg width="16" height="16" viewBox="0 0 16 16">
          <circle cx="8" cy="8" r="5.8" fill="none" stroke="currentColor" stroke-width="1.4" />
          <path
            d="M8 4.8V8l2.3 1.5"
            fill="none"
            stroke="currentColor"
            stroke-width="1.4"
            stroke-linecap="round"
            stroke-linejoin="round"
          />
        </svg>
      </button>
    </div>

    <div v-if="menu.visible" class="ctx-menu" :style="{ left: menu.x + 'px', top: menu.y + 'px' }" @mousedown.stop>
      <button @click="openIconEditor">设置图标</button>
      <button @click="startRename">{{ menuWs?.isCategory ? '重命名分类' : '重命名' }}</button>
      <template v-if="!menuWs?.isCategory">
        <button @click="openWorkspaceInExplorer">在资源管理器中打开</button>
        <button @click="copyWorkspacePath">复制路径</button>
        <button @click="changeWorkspacePath">修改路径</button>
      </template>
      <button @click="addSubWorkspace">添加子工作区</button>
      <button @click="addSubCategory">添加子分类</button>
      <button v-if="menuWs?.parentId" @click="moveToRoot">移出父级</button>
      <button class="danger" @click="removeWorkspace">
        {{ menuWs?.isCategory ? '移除分类' : '移除工作空间' }}
      </button>
    </div>

    <el-dialog
      v-model="iconEditor.visible"
      title="工作空间图标"
      width="400px"
      append-to-body
      :close-on-click-modal="true"
      @close="onIconEditorClose"
    >
      <div class="icon-editor">
        <div class="icon-preview-row">
          <span
            class="avatar preview"
            :class="{
              emoji: !isImageIcon(iconEditor.icon) && !!normalizeIcon(iconEditor.icon),
              image: isImageIcon(iconEditor.icon),
            }"
            :style="iconEditor.icon ? undefined : { background: iconEditor.color || '#4c8dff' }"
          >
            <img
              v-if="isImageIcon(iconEditor.icon)"
              class="avatar-img"
              :src="iconImageUrl(iconEditor.icon)"
              alt=""
            />
            <template v-else>{{
              normalizeIcon(iconEditor.icon) ||
              initial(workspaces.workspaces.find((w) => w.id === iconEditor.workspaceId)?.name || '?')
            }}</template>
          </span>
          <div class="icon-preview-info">
            <div class="icon-preview-name">
              {{ workspaces.workspaces.find((w) => w.id === iconEditor.workspaceId)?.name || '' }}
            </div>
            <div class="icon-preview-hint">未设置图标时显示名称首字母并使用背景颜色</div>
          </div>
        </div>

        <div class="editor-label">工作空间图标</div>
        <div class="icon-scan-box">
          <div v-if="iconEditorWs?.isCategory" class="icon-scan-state">
            分类没有工作目录，可点击下方「选择图片…」设置图标
          </div>
          <div v-else-if="iconScan.loading" class="icon-scan-state">正在扫描工作空间图标…</div>
          <div v-else-if="iconScan.error" class="icon-scan-state error">{{ iconScan.error }}</div>
          <div v-else-if="!iconScan.icons.length" class="icon-scan-state">
            工作空间下没有找到 png、jpg、ico、svg 图标
          </div>
          <div v-else class="icon-scan-grid">
            <button
              v-for="item in iconScan.icons"
              :key="item.path"
              type="button"
              class="icon-scan-cell"
              :class="{ selected: iconScan.selectedPath === item.path }"
              :title="item.path"
              :disabled="iconEditor.picking"
              @click="selectScannedIcon(item)"
            >
              <img
                :src="workspaceIconPreviewUrl(item.path)"
                alt=""
                loading="lazy"
                draggable="false"
              />
            </button>
          </div>
          <div v-if="iconScan.truncated" class="icon-scan-hint">
            图标较多，仅显示前 {{ iconScan.icons.length }} 个，可用「选择图片…」手动查找
          </div>
        </div>
        <div class="icon-image-row">
          <button type="button" class="ghost-btn" :disabled="iconEditor.picking" @click="pickIconImage">
            {{ iconEditor.picking ? '选择中…' : '选择图片…' }}
          </button>
          <button type="button" class="ghost-btn" @click="clearIcon">使用首字母</button>
          <span class="icon-image-hint">
            {{
              isImageIcon(iconEditor.icon)
                ? '已选择图片'
                : '支持 png、jpg、ico、svg 图片'
            }}
          </span>
        </div>

        <div class="editor-label">背景颜色（仅未设置图标时的首字母底色）</div>
        <div class="color-row">
          <button
            v-for="item in colorPresets"
            :key="item"
            type="button"
            class="color-cell"
            :class="{ selected: iconEditor.color.toLowerCase() === item }"
            :style="{ background: item }"
            :title="item"
            @click="iconEditor.color = item"
          />
          <label class="color-custom" title="自定义颜色">
            <input v-model="iconEditor.color" type="color" />
            <span :style="{ background: iconEditor.color }" />
          </label>
        </div>
      </div>
      <template #footer>
        <button type="button" class="dialog-btn" @click="iconEditor.visible = false">取消</button>
        <button type="button" class="dialog-btn primary" :disabled="iconEditor.saving" @click="saveIcon">
          {{ iconEditor.saving ? '保存中…' : '保存' }}
        </button>
      </template>
    </el-dialog>

    <transition name="ws-hover">
      <div
        v-if="hover.visible && hoverWs"
        ref="hoverCardRef"
        class="ws-hover-card"
        :style="{ left: hover.x + 'px', top: hover.y + 'px' }"
      >
        <div class="ws-hover-head">
          <span
            class="avatar ws-hover-avatar"
            :class="{
              emoji: !isImageIcon(hoverWs.icon) && !!hoverWs.icon,
              image: isImageIcon(hoverWs.icon),
            }"
            :style="hoverWs.icon ? undefined : { background: hoverWs.color || '#4c8dff' }"
          >
            <img
              v-if="isImageIcon(hoverWs.icon)"
              class="avatar-img"
              :src="iconImageUrl(hoverWs.icon)"
              alt=""
            />
            <template v-else>{{ hoverWs.icon || initial(hoverWs.name) }}</template>
          </span>
          <div class="ws-hover-heading">
            <div class="ws-hover-name">
              <span class="ellipsis">{{ hoverWs.name }}</span>
              <span v-if="hoverWs.id === workspaces.activeId" class="ws-hover-active-tag">当前</span>
            </div>
            <div class="ws-hover-path">
              {{
                hoverWs.isCategory
                  ? `分类 · ${hoverChildCount} 个工作空间`
                  : hoverWs.path
              }}
            </div>
          </div>
        </div>

        <div class="ws-hover-divider" />

        <div class="ws-hover-rows">
          <div v-if="!hoverWs.isCategory" class="ws-hover-row">
            <span class="ws-hover-key">Git</span>
            <span class="ws-hover-val ws-hover-git">
              <span class="ws-hover-branch" :class="{ muted: gitHoverSummary().tone === 'muted' }">
                {{ gitHoverSummary().text }}
              </span>
              <span v-if="gitHoverChanges()" class="ws-hover-dot">·</span>
              <span
                v-if="gitHoverChanges()"
                class="ws-hover-changes"
                :class="{ dirty: (hoverGit?.files.length ?? 0) > 0 }"
              >
                {{ gitHoverChanges() }}
              </span>
              <span v-if="gitHoverSync()" class="ws-hover-sync">{{ gitHoverSync() }}</span>
            </span>
          </div>
          <div v-if="hoverClaudeState" class="ws-hover-row">
            <span class="ws-hover-key">Claude</span>
            <span class="ws-hover-val">
              <span class="ws-hover-state-dot" :class="hoverClaudeState" />
              {{ claudeLabel(hoverWs.id) }}
            </span>
          </div>
          <div v-if="hoverCodexState" class="ws-hover-row">
            <span class="ws-hover-key">Codex</span>
            <span class="ws-hover-val">
              <span class="ws-hover-state-dot" :class="hoverCodexState" />
              {{ codexLabel(hoverWs.id) }}
            </span>
          </div>
          <div class="ws-hover-row">
            <span class="ws-hover-key">终端</span>
            <span class="ws-hover-val">
              {{ hoverTerminalTabs > 0 ? `${hoverTerminalTabs} 个标签` : '未打开终端' }}
            </span>
          </div>
          <div v-if="hoverWs.parentId" class="ws-hover-row">
            <span class="ws-hover-key">父级</span>
            <span class="ws-hover-val">{{ hoverParent?.name || '未知' }}</span>
          </div>
          <div v-if="hoverWs.lastOpenedAt" class="ws-hover-row">
            <span class="ws-hover-key">打开</span>
            <span class="ws-hover-val">{{ formatRelativeTime(hoverWs.lastOpenedAt) }}</span>
          </div>
        </div>
      </div>
    </transition>
  </aside>
</template>

<style scoped>
.rail {
  min-width: 53px;
  box-sizing: border-box;
  background: var(--bg-activity);
  border-right: 1px solid var(--border-subtle);
  display: flex;
  flex-direction: column;
  align-items: center;
  padding: 8px 6px;
  gap: 8px;
  flex-shrink: 0;
  position: relative;
}
.rail-list {
  display: grid;
  grid-auto-flow: column;
  grid-auto-columns: 40px;
  gap: 8px;
  justify-content: center;
  align-content: start;
  flex: 1;
  min-height: 0;
  width: 100%;
  overflow: hidden;
}
.ws-item {
  position: relative;
  width: 40px;
  height: 40px;
  border-radius: 10px;
  display: flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
  flex-shrink: 0;
  transition: background-color 0.14s ease;
}
.ws-item:hover {
  background: rgba(128, 128, 128, 0.2);
}
.ws-item:hover .avatar {
  opacity: 1;
  transform: scale(1.06);
}
.ws-item:not(.active):hover .avatar {
  box-shadow: 0 3px 10px rgba(0, 0, 0, 0.28);
}
.ws-item:active .avatar {
  transform: scale(0.98);
}
.ws-item.dragging {
  opacity: 0.35;
  cursor: grabbing;
}
.ws-item.drop-before::before,
.ws-item.drop-after::after {
  content: '';
  position: absolute;
  left: 5px;
  right: 5px;
  height: 2px;
  border-radius: 1px;
  background: var(--accent);
  pointer-events: none;
}
.ws-item.drop-before::before {
  top: 1px;
}
.ws-item.drop-after::after {
  bottom: 1px;
}
.ws-item.drop-inside {
  background: var(--accent-soft);
  box-shadow: inset 0 0 0 1px var(--accent);
}
.avatar {
  width: 30px;
  height: 30px;
  border-radius: 8px;
  color: #fff;
  font-weight: 700;
  font-size: 13px;
  display: flex;
  align-items: center;
  justify-content: center;
  opacity: 0.85;
  transition: transform 0.15s ease, box-shadow 0.15s ease, opacity 0.15s ease;
}
.avatar.emoji {
  font-weight: 400;
  font-size: 17px;
  line-height: 1;
  font-family: 'Segoe UI Emoji', 'Apple Color Emoji', 'Noto Color Emoji', sans-serif;
}
.avatar.image {
  padding: 2px;
  box-sizing: border-box;
  overflow: hidden;
}
.avatar-img {
  width: 100%;
  height: 100%;
  object-fit: contain;
  border-radius: 6px;
  display: block;
  pointer-events: none;
  user-select: none;
}
.ws-item.active .avatar {
  opacity: 1;
  box-shadow: 0 0 0 2px var(--bg-activity), 0 0 0 3.5px var(--accent);
}
.ws-claude-badge {
  position: absolute;
  top: 0;
  right: 0;
  width: 11px;
  height: 11px;
  padding: 0;
  border-radius: 50%;
  border: 1.5px solid var(--bg-activity);
  box-sizing: content-box;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  font-size: 7px;
  font-weight: 700;
  line-height: 1;
  color: #fff;
  pointer-events: none;
}
.ws-claude-badge.running {
  background: var(--icon-blue);
  animation: ws-badge-pulse 1.1s ease-in-out infinite;
}
.ws-claude-badge.attention {
  background: var(--yellow);
  color: #1f1f1f;
  animation: ws-badge-pulse 0.9s ease-in-out infinite;
}
.ws-claude-badge.done {
  background: var(--green);
}
.rail:not(.list) .ws-claude-badge.second {
  right: 13px;
}
.ws-missing-dot {
  width: 7px;
  height: 7px;
  border-radius: 50%;
  background: var(--red);
  flex-shrink: 0;
  pointer-events: none;
}
.rail:not(.list) .ws-missing-dot {
  position: absolute;
  right: 3px;
  bottom: 3px;
  box-shadow: 0 0 0 1.5px var(--bg-activity);
}
@keyframes ws-badge-pulse {
  0%,
  100% {
    opacity: 1;
  }
  50% {
    opacity: 0.45;
  }
}
.add-btn {
  width: 34px;
  height: 34px;
  border-radius: 9px;
  border: 1px dashed var(--border-strong);
  background: transparent;
  color: var(--text-dim);
  display: flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
  flex-shrink: 0;
}
.add-btn:hover {
  color: var(--accent-hover);
  border-color: var(--accent);
  background: var(--accent-soft);
}
.rail-actions {
  display: flex;
  align-items: center;
  justify-content: center;
  flex-wrap: wrap;
  gap: 8px;
  width: 100%;
  flex-shrink: 0;
}
.mode-btn {
  width: 34px;
  height: 34px;
  border-radius: 9px;
  border: none;
  background: transparent;
  color: var(--text-dim);
  display: flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
  flex-shrink: 0;
}
.mode-btn:hover {
  color: var(--text);
  background: var(--bg-hover);
}

/* 列表布局：16px 小图标 + 项目名称 */
.rail.list .rail-list {
  display: flex;
  flex-direction: column;
  /* 覆盖基础样式里用于图标布局水平居中的 justify-content，
     纵向 flex 下内容超高时居中会把顶部溢出变成滚不到的空白 */
  justify-content: flex-start;
  gap: 2px;
  overflow-y: auto;
  overflow-x: hidden;
  scrollbar-width: none;
}
.rail.list .rail-list::-webkit-scrollbar {
  display: none;
}
.rail.list .ws-item {
  width: 100%;
  height: 26px;
  border-radius: 6px;
  padding: 0 7px;
  box-sizing: border-box;
  justify-content: flex-start;
  gap: 5px;
}
.tree-toggle {
  width: 12px;
  height: 16px;
  padding: 0;
  border: none;
  background: transparent;
  color: var(--text-dim);
  display: inline-flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
  cursor: pointer;
}
.tree-toggle:hover {
  color: var(--text);
}
.tree-toggle svg {
  transition: transform 0.12s ease;
}
.tree-toggle.open svg {
  transform: rotate(90deg);
}
.tree-toggle.placeholder {
  cursor: default;
  pointer-events: none;
}
.rail.list .ws-item:hover .avatar {
  transform: none;
  box-shadow: none;
}
.rail.list .avatar {
  width: 16px;
  height: 16px;
  border-radius: 4px;
  font-size: 9px;
  opacity: 1;
  flex-shrink: 0;
}
.rail.list .avatar.emoji {
  font-size: 11px;
}
.rail.list .avatar.image {
  padding: 1px;
}
.rail.list .avatar-img {
  border-radius: 3px;
}
.rail.list .ws-item.active .avatar {
  box-shadow: none;
}
.rail.list .ws-name {
  flex: 1;
  min-width: 0;
  font-size: 12px;
  line-height: 1;
  color: var(--text);
  text-align: left;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  pointer-events: none;
}
.rail.list .ws-item.active {
  background: var(--accent-soft);
}
.rail.list .ws-item.active .ws-name {
  color: var(--text);
  font-weight: 600;
}
.rail.list .ws-claude-badge {
  position: static;
  flex-shrink: 0;
}
.rail.list .ws-item.drop-before::before,
.rail.list .ws-item.drop-after::after {
  left: 3px;
  right: 3px;
}
.ctx-menu {
  position: fixed;
  z-index: 3000;
  min-width: 150px;
  background: var(--bg-panel-2);
  border: 1px solid var(--border-strong);
  border-radius: 8px;
  padding: 4px;
  box-shadow: 0 10px 28px var(--shadow);
}
.ctx-menu button {
  display: block;
  width: 100%;
  text-align: left;
  border: none;
  background: transparent;
  color: var(--text);
  padding: 7px 10px;
  border-radius: 5px;
  font-size: 12.5px;
  cursor: pointer;
}
.ctx-menu button:hover {
  background: var(--bg-hover);
}
.ctx-menu button.danger:hover {
  background: var(--danger-soft);
  color: var(--red-text);
}
.icon-editor {
  display: flex;
  flex-direction: column;
  gap: 10px;
}
.icon-preview-row {
  display: flex;
  align-items: center;
  gap: 12px;
  padding: 10px 12px;
  border-radius: 10px;
  background: var(--bg-panel-2);
  border: 1px solid var(--border-subtle);
}
.avatar.preview {
  width: 40px;
  height: 40px;
  border-radius: 10px;
  font-size: 16px;
  opacity: 1;
  flex-shrink: 0;
}
.avatar.preview.emoji {
  font-size: 22px;
}
.avatar.preview.image {
  padding: 3px;
}
.icon-preview-info {
  min-width: 0;
}
.icon-preview-name {
  font-size: 13px;
  font-weight: 600;
  color: var(--text);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.icon-preview-hint {
  margin-top: 2px;
  font-size: 11.5px;
  color: var(--text-dim);
}
.editor-label {
  font-size: 12px;
  color: var(--text-dim);
  margin-top: 2px;
}
.icon-scan-box {
  border: 1px solid var(--border-subtle);
  border-radius: 8px;
  background: var(--bg-panel-2);
  padding: 6px;
}
.icon-scan-state {
  padding: 18px 8px;
  text-align: center;
  font-size: 12px;
  color: var(--text-dim);
}
.icon-scan-state.error {
  color: var(--red-text);
}
.icon-scan-grid {
  display: grid;
  grid-template-columns: repeat(6, 1fr);
  gap: 4px;
  max-height: 220px;
  overflow-y: auto;
}
.icon-scan-cell {
  width: 100%;
  aspect-ratio: 1;
  border: 1px solid transparent;
  border-radius: 7px;
  background: transparent;
  padding: 6px;
  cursor: pointer;
  display: flex;
  align-items: center;
  justify-content: center;
}
.icon-scan-cell img {
  width: 100%;
  height: 100%;
  object-fit: contain;
  display: block;
  pointer-events: none;
}
.icon-scan-cell:hover {
  background: var(--bg-hover);
}
.icon-scan-cell.selected {
  background: var(--accent-soft);
  border-color: var(--accent);
}
.icon-scan-cell:disabled {
  opacity: 0.6;
  cursor: default;
}
.icon-scan-hint {
  margin-top: 4px;
  padding: 0 2px;
  font-size: 11px;
  color: var(--text-dim);
}
.ghost-btn {
  height: 30px;
  padding: 0 10px;
  border-radius: 6px;
  border: 1px solid var(--border-strong);
  background: transparent;
  color: var(--text);
  font-size: 12px;
  cursor: pointer;
  white-space: nowrap;
}
.ghost-btn:hover {
  background: var(--bg-hover);
}
.ghost-btn:disabled {
  opacity: 0.6;
  cursor: default;
}
.icon-image-row {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
}
.icon-image-hint {
  font-size: 11.5px;
  color: var(--text-dim);
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.color-row {
  display: flex;
  align-items: center;
  gap: 8px;
  flex-wrap: wrap;
}
.color-cell {
  width: 24px;
  height: 24px;
  border-radius: 7px;
  border: 2px solid transparent;
  cursor: pointer;
  padding: 0;
  outline: none;
}
.color-cell.selected {
  border-color: var(--text);
  box-shadow: 0 0 0 1px var(--bg-panel-2) inset;
}
.color-custom {
  position: relative;
  width: 24px;
  height: 24px;
  border-radius: 7px;
  overflow: hidden;
  border: 1px dashed var(--border-strong);
  cursor: pointer;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
}
.color-custom input {
  position: absolute;
  inset: 0;
  width: 100%;
  height: 100%;
  opacity: 0;
  cursor: pointer;
  padding: 0;
  border: none;
}
.color-custom span {
  width: 16px;
  height: 16px;
  border-radius: 4px;
  pointer-events: none;
}
.dialog-btn {
  height: 30px;
  padding: 0 14px;
  margin-left: 8px;
  border-radius: 6px;
  border: 1px solid var(--border-strong);
  background: transparent;
  color: var(--text);
  font-size: 12.5px;
  cursor: pointer;
}
.dialog-btn:hover {
  background: var(--bg-hover);
}
.dialog-btn.primary {
  border-color: var(--accent);
  background: var(--accent);
  color: #fff;
}
.dialog-btn.primary:hover {
  background: var(--accent-hover);
}
.dialog-btn:disabled {
  opacity: 0.6;
  cursor: default;
}
.ws-hover-card {
  position: fixed;
  z-index: 2600;
  width: 280px;
  box-sizing: border-box;
  padding: 10px 12px;
  border-radius: 10px;
  background: var(--bg-panel-2);
  border: 1px solid var(--border-strong);
  box-shadow: 0 10px 28px var(--shadow);
  color: var(--text);
  pointer-events: none;
  user-select: none;
}
.ws-hover-enter-active,
.ws-hover-leave-active {
  transition: opacity 0.12s ease, transform 0.12s ease;
}
.ws-hover-enter-from,
.ws-hover-leave-to {
  opacity: 0;
  transform: translateX(-4px);
}
.ws-hover-head {
  display: flex;
  align-items: center;
  gap: 10px;
  min-width: 0;
}
.avatar.ws-hover-avatar {
  width: 36px;
  height: 36px;
  border-radius: 9px;
  font-size: 15px;
  opacity: 1;
  flex-shrink: 0;
}
.avatar.ws-hover-avatar.emoji {
  font-size: 20px;
}
.ws-hover-heading {
  min-width: 0;
  flex: 1;
}
.ws-hover-name {
  display: flex;
  align-items: center;
  gap: 6px;
  font-size: 13px;
  font-weight: 600;
  color: var(--text);
  min-width: 0;
}
.ws-hover-active-tag {
  flex-shrink: 0;
  font-size: 10px;
  font-weight: 500;
  line-height: 1;
  padding: 2px 5px;
  border-radius: 4px;
  color: var(--accent-text);
  background: var(--accent-soft);
}
.ws-hover-path {
  margin-top: 3px;
  font-size: 11px;
  line-height: 1.35;
  color: var(--text-dim);
  word-break: break-all;
  display: -webkit-box;
  -webkit-line-clamp: 2;
  -webkit-box-orient: vertical;
  overflow: hidden;
}
.ws-hover-divider {
  height: 1px;
  margin: 9px 0 8px;
  background: var(--border-subtle);
}
.ws-hover-rows {
  display: flex;
  flex-direction: column;
  gap: 5px;
}
.ws-hover-row {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  font-size: 11.5px;
  line-height: 1.4;
}
.ws-hover-key {
  width: 42px;
  flex-shrink: 0;
  color: var(--text-dim);
}
.ws-hover-val {
  flex: 1;
  min-width: 0;
  color: var(--text);
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 4px;
}
.ws-hover-branch {
  font-weight: 500;
  word-break: break-all;
}
.ws-hover-branch.muted {
  color: var(--text-dim);
  font-weight: 400;
}
.ws-hover-dot {
  color: var(--text-dim);
}
.ws-hover-changes {
  color: var(--text-dim);
}
.ws-hover-changes.dirty {
  color: var(--yellow);
}
.ws-hover-sync {
  color: var(--icon-blue);
}
.ws-hover-state-dot {
  width: 7px;
  height: 7px;
  border-radius: 50%;
  flex-shrink: 0;
  background: var(--text-dim);
}
.ws-hover-state-dot.running {
  background: var(--icon-blue);
}
.ws-hover-state-dot.attention {
  background: var(--yellow);
}
.ws-hover-state-dot.done {
  background: var(--green);
}
</style>
