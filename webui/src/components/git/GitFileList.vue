<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import type { GitFileChange } from '@/bridge/contracts'
import { gitStatusLetter } from '@/utils/format'
import {
  fileKey,
  splitGitPath,
  statusLetterClass,
  statusLetterOf,
  type GitFileListMode,
} from './gitUtils'

const props = defineProps<{
  files: GitFileChange[]
  staged: boolean
  mode: GitFileListMode
  selected: string[]
}>()

const emit = defineEmits<{
  (e: 'open-diff', file: GitFileChange): void
  (e: 'open-merge', file: GitFileChange): void
  (e: 'stage', file: GitFileChange): void
  (e: 'unstage', file: GitFileChange): void
  (e: 'discard', file: GitFileChange): void
  (e: 'select', payload: { file: GitFileChange; event: MouseEvent }): void
  (e: 'context', payload: { event: MouseEvent; file: GitFileChange }): void
}>()

interface TreeNode {
  name: string
  path: string
  folder: boolean
  children: TreeNode[]
  file?: GitFileChange
}

type Row =
  | { kind: 'folder'; key: string; name: string; path: string; depth: number; collapsed: boolean }
  | { kind: 'file'; key: string; file: GitFileChange; name: string; dir: string; depth: number }

type VisibleRow = Row & { top: number; height: number }

const FOLDER_HEIGHT = 24
const FILE_HEIGHT = 26
// 变更数量较少时直接全部渲染，超过阈值后只渲染滚动窗口附近的行
const VIRTUAL_THRESHOLD = 120
const OVERSCAN = 10

const collapsed = ref<Set<string>>(new Set())

const selectedSet = computed(() => new Set(props.selected))

function letterFor(file: GitFileChange): string {
  return statusLetterOf(file, props.staged, gitStatusLetter)
}

function sortTree(nodes: TreeNode[]) {
  nodes.sort((a, b) => {
    if (a.folder !== b.folder) return a.folder ? -1 : 1
    return a.name.localeCompare(b.name, 'zh-CN', { numeric: true, sensitivity: 'base' })
  })
  for (const node of nodes) {
    if (node.folder && node.children.length > 0) sortTree(node.children)
  }
}

const treeRoots = computed<TreeNode[]>(() => {
  const roots: TreeNode[] = []
  const folderMap = new Map<string, TreeNode>()
  for (const file of props.files) {
    const segments = file.path.replace(/\\/g, '/').split('/').filter((segment) => segment.length > 0)
    if (segments.length === 0) continue
    let siblings = roots
    let currentPath = ''
    for (let i = 0; i < segments.length - 1; i++) {
      const segment = segments[i]
      currentPath = currentPath ? `${currentPath}/${segment}` : segment
      let folder = folderMap.get(currentPath)
      if (!folder) {
        folder = { name: segment, path: currentPath, folder: true, children: [] }
        folderMap.set(currentPath, folder)
        siblings.push(folder)
      }
      siblings = folder.children
    }
    siblings.push({
      name: segments[segments.length - 1],
      path: file.path,
      folder: false,
      children: [],
      file,
    })
  }
  sortTree(roots)
  return roots
})

const rows = computed<Row[]>(() => {
  if (props.mode === 'list') {
    return props.files.map((file) => {
      const { name, dir } = splitGitPath(file.path)
      return {
        kind: 'file' as const,
        key: fileKey(file, props.staged),
        file,
        name,
        dir,
        depth: 0,
      }
    })
  }

  const result: Row[] = []
  const walk = (nodes: TreeNode[], depth: number) => {
    for (const node of nodes) {
      if (node.folder) {
        const isCollapsed = collapsed.value.has(node.path)
        result.push({
          kind: 'folder',
          key: `f:${node.path}`,
          name: node.name,
          path: node.path,
          depth,
          collapsed: isCollapsed,
        })
        if (!isCollapsed) walk(node.children, depth + 1)
      } else if (node.file) {
        result.push({
          kind: 'file',
          key: fileKey(node.file, props.staged),
          file: node.file,
          name: node.name,
          dir: '',
          depth,
        })
      }
    }
  }
  walk(treeRoots.value, 0)
  return result
})

// 每行的顶部偏移与总高度：行高固定（文件夹 24px / 文件 26px），可直接按像素窗口虚拟化
const layout = computed(() => {
  const list = rows.value
  const tops = new Array<number>(list.length)
  const heights = new Array<number>(list.length)
  let y = 0
  for (let i = 0; i < list.length; i++) {
    const h = list[i].kind === 'folder' ? FOLDER_HEIGHT : FILE_HEIGHT
    tops[i] = y
    heights[i] = h
    y += h
  }
  return { tops, heights, total: y }
})

const listEl = ref<HTMLElement | null>(null)
let scroller: HTMLElement | null = null
let resizeObserver: ResizeObserver | null = null
let rafId = 0
const range = ref({ start: 0, end: 0 })

const visibleRows = computed<VisibleRow[]>(() => {
  const list = rows.value
  const { tops, heights } = layout.value
  const start = Math.max(0, range.value.start)
  const end = Math.min(list.length, range.value.end)
  const out: VisibleRow[] = []
  for (let i = start; i < end; i++) {
    const row = list[i]
    if (!row) continue
    out.push({ ...row, top: tops[i], height: heights[i] } as VisibleRow)
  }
  return out
})

function updateRange() {
  const count = rows.value.length
  if (count === 0) {
    if (range.value.start !== 0 || range.value.end !== 0) range.value = { start: 0, end: 0 }
    return
  }
  if (count <= VIRTUAL_THRESHOLD || !scroller || !listEl.value) {
    if (range.value.start !== 0 || range.value.end !== count) range.value = { start: 0, end: count }
    return
  }
  const scrollRect = scroller.getBoundingClientRect()
  const listRect = listEl.value.getBoundingClientRect()
  const visibleTop = Math.max(0, scrollRect.top - listRect.top)
  const visibleBottom = visibleTop + Math.max(scrollRect.height, 1)
  const { tops, heights } = layout.value

  // 二分查找第一条底部仍在可视区下方的行
  let lo = 0
  let hi = count - 1
  while (lo < hi) {
    const mid = (lo + hi) >> 1
    if (tops[mid] + heights[mid] <= visibleTop) lo = mid + 1
    else hi = mid
  }
  let start = lo
  let end = start
  while (end < count && tops[end] < visibleBottom) end++
  start = Math.max(0, start - OVERSCAN)
  end = Math.min(count, end + OVERSCAN)
  if (range.value.start !== start || range.value.end !== end) range.value = { start, end }
}

function onScroll() {
  if (rafId) return
  rafId = window.requestAnimationFrame(() => {
    rafId = 0
    updateRange()
  })
}

function attachScroller() {
  const next = listEl.value?.closest('.git-scroll') as HTMLElement | null
  if (next === scroller) return
  if (scroller) scroller.removeEventListener('scroll', onScroll)
  scroller = next
  if (scroller) {
    scroller.addEventListener('scroll', onScroll, { passive: true })
    resizeObserver?.observe(scroller)
  }
}

watch(rows, async () => {
  await nextTick()
  attachScroller()
  updateRange()
})

onMounted(() => {
  resizeObserver = new ResizeObserver(() => updateRange())
  if (listEl.value) resizeObserver.observe(listEl.value)
  attachScroller()
  updateRange()
})

onBeforeUnmount(() => {
  if (scroller) scroller.removeEventListener('scroll', onScroll)
  scroller = null
  resizeObserver?.disconnect()
  resizeObserver = null
  if (rafId) window.cancelAnimationFrame(rafId)
  rafId = 0
})

function toggleFolder(path: string) {
  const next = new Set(collapsed.value)
  if (next.has(path)) next.delete(path)
  else next.add(path)
  collapsed.value = next
}

function isSelected(file: GitFileChange): boolean {
  return selectedSet.value.has(fileKey(file, props.staged))
}

function onRowClick(event: MouseEvent, file: GitFileChange) {
  if (event.ctrlKey || event.metaKey || event.shiftKey) {
    emit('select', { file, event })
    return
  }
  if (file.conflicted) emit('open-merge', file)
  else emit('open-diff', file)
}

function onRowEnter(file: GitFileChange) {
  if (file.conflicted) emit('open-merge', file)
  else emit('open-diff', file)
}

function onRowContext(event: MouseEvent, file: GitFileChange) {
  event.preventDefault()
  event.stopPropagation()
  emit('context', { event, file })
}

function stop(event: MouseEvent) {
  event.stopPropagation()
}
</script>

<template>
  <div ref="listEl" class="git-file-list" :style="{ height: `${layout.total}px` }">
    <template v-for="row in visibleRows" :key="row.key">
      <div
        v-if="row.kind === 'folder'"
        class="folder-row"
        :style="{
          top: `${row.top}px`,
          height: `${row.height}px`,
          paddingLeft: `${8 + row.depth * 12}px`,
        }"
        :title="row.path"
        @click="toggleFolder(row.path)"
      >
        <i class="codicon" :class="row.collapsed ? 'codicon-chevron-right' : 'codicon-chevron-down'"></i>
        <i class="codicon" :class="row.collapsed ? 'codicon-folder' : 'codicon-folder-opened'"></i>
        <span class="folder-name ellipsis">{{ row.name }}</span>
      </div>
      <div
        v-else
        class="file-row"
        :class="{ selected: isSelected(row.file), conflicted: row.file.conflicted }"
        :style="{
          top: `${row.top}px`,
          height: `${row.height}px`,
          paddingLeft: `${8 + row.depth * 12}px`,
        }"
        :title="row.file.origPath ? `${row.file.origPath} → ${row.file.path}` : row.file.path"
        tabindex="0"
        @click="onRowClick($event, row.file)"
        @contextmenu="onRowContext($event, row.file)"
        @keydown.enter.prevent="onRowEnter(row.file)"
      >
        <span class="status-letter" :class="statusLetterClass(letterFor(row.file))">{{ letterFor(row.file) }}</span>
        <span class="file-name ellipsis">
          <span class="file-base">{{ row.name }}</span>
          <span v-if="row.dir" class="file-dir"> {{ row.dir }}</span>
          <span v-if="row.file.origPath" class="orig"> ← {{ row.file.origPath }}</span>
        </span>
        <span class="row-actions" @click="stop">
          <template v-if="row.file.conflicted">
            <button class="icon-mini" title="打开合并编辑器" @click="emit('open-merge', row.file)">
              <i class="codicon codicon-git-merge"></i>
            </button>
            <button class="icon-mini" title="暂存（标记为已解决）" @click="emit('stage', row.file)">
              <i class="codicon codicon-plus"></i>
            </button>
          </template>
          <template v-else-if="staged">
            <button class="icon-mini" title="打开差异" @click="emit('open-diff', row.file)">
              <i class="codicon codicon-diff"></i>
            </button>
            <button class="icon-mini" title="取消暂存" @click="emit('unstage', row.file)">
              <i class="codicon codicon-remove"></i>
            </button>
          </template>
          <template v-else>
            <button class="icon-mini" title="打开差异" @click="emit('open-diff', row.file)">
              <i class="codicon codicon-diff"></i>
            </button>
            <button class="icon-mini" title="暂存" @click="emit('stage', row.file)">
              <i class="codicon codicon-plus"></i>
            </button>
            <button
              class="icon-mini danger"
              :title="row.file.untracked ? '删除未跟踪文件' : '放弃更改'"
              @click="emit('discard', row.file)"
            >
              <i class="codicon codicon-discard"></i>
            </button>
          </template>
        </span>
      </div>
    </template>
  </div>
</template>

<style scoped>
.git-file-list {
  position: relative;
  width: 100%;
}
.folder-row {
  position: absolute;
  left: 0;
  right: 0;
  box-sizing: border-box;
  display: flex;
  align-items: center;
  gap: 4px;
  padding-right: 8px;
  font-size: 12px;
  color: var(--text-dim);
  cursor: pointer;
  user-select: none;
}
.folder-row:hover {
  background: var(--bg-hover);
  color: var(--text);
}
.folder-row .codicon {
  font-size: 12px;
  flex-shrink: 0;
  color: var(--text-muted);
}
.folder-name {
  min-width: 0;
  font-weight: 500;
}
.file-row {
  position: absolute;
  left: 0;
  right: 0;
  box-sizing: border-box;
  display: flex;
  align-items: center;
  gap: 6px;
  padding-right: 8px;
  cursor: pointer;
  font-size: 12.5px;
  color: var(--text-dim);
  outline: none;
}
.file-row:hover,
.file-row:focus-visible {
  background: var(--bg-hover);
  color: var(--text);
}
.file-row.selected {
  background: var(--accent-soft);
  color: var(--text);
}
.file-row.conflicted .file-base {
  color: var(--red-text);
}
.status-letter {
  width: 14px;
  flex-shrink: 0;
  text-align: center;
  font-family: var(--font-mono);
  font-size: 11.5px;
  font-weight: 700;
}
.s-yellow {
  color: var(--yellow);
}
.s-green {
  color: var(--green);
}
.s-red {
  color: var(--red);
}
.s-cyan {
  color: var(--cyan);
}
.s-gray {
  color: var(--text-muted);
}
.file-name {
  flex: 1;
  min-width: 0;
  white-space: nowrap;
}
.file-base {
  color: var(--text);
}
.file-dir {
  color: var(--text-muted);
  font-size: 11.5px;
}
.orig {
  color: var(--text-muted);
  font-size: 11px;
}
.row-actions {
  display: inline-flex;
  align-items: center;
  gap: 1px;
  flex-shrink: 0;
  opacity: 0;
}
.file-row:hover .row-actions,
.file-row:focus-visible .row-actions,
.file-row.selected .row-actions {
  opacity: 1;
}
.icon-mini {
  width: 20px;
  height: 20px;
  border: none;
  border-radius: 4px;
  background: transparent;
  color: var(--text-dim);
  cursor: pointer;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  padding: 0;
  font-size: 12px;
}
.icon-mini:hover {
  background: var(--bg-active);
  color: var(--text);
}
.icon-mini.danger:hover {
  background: var(--danger-soft);
  color: var(--red-text);
}
</style>
