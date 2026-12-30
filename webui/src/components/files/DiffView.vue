<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { ensureMonacoTheme, monaco } from '@/utils/monaco'
import { useLayoutStore } from '@/stores/layout'
import type { GitHunk } from '@/bridge/contracts'

type HunkAction = 'stage' | 'unstage' | 'discard'

const props = defineProps<{
  original: string
  modified: string
  language: string
  sideBySide: boolean
  hunks?: GitHunk[]
  hunkActions?: HunkAction[]
}>()

const emit = defineEmits<{
  (e: 'hunk-action', payload: { action: HunkAction; hunkIndex: number }): void
  (e: 'line-selection', payload: LineSelection | null): void
}>()

interface LineSelection {
  oldStart: number
  oldEnd: number
  newStart: number
  newEnd: number
}

const layout = useLayoutStore()
const container = ref<HTMLDivElement>()
let diffEditor: monaco.editor.IStandaloneDiffEditor | null = null
let originalModel: monaco.editor.ITextModel | null = null
let modifiedModel: monaco.editor.ITextModel | null = null
let resizeObserver: ResizeObserver | null = null
let zoneIds: string[] = []
let selectionDisposables: monaco.IDisposable[] = []

const ACTION_LABELS: Record<HunkAction, string> = {
  stage: '暂存此更改',
  unstage: '取消暂存此更改',
  discard: '放弃此更改',
}

function clearHunkZones() {
  if (!diffEditor || zoneIds.length === 0) return
  const ids = zoneIds
  zoneIds = []
  const editor = diffEditor.getModifiedEditor()
  editor.changeViewZones((accessor) => {
    for (const id of ids) accessor.removeZone(id)
  })
}

function renderHunkZones() {
  if (!diffEditor) return
  clearHunkZones()
  const hunks = props.hunks ?? []
  const actions = props.hunkActions ?? []
  if (hunks.length === 0 || actions.length === 0) return
  const editor = diffEditor.getModifiedEditor()
  const model = editor.getModel()
  if (!model) return
  const maxLine = model.getLineCount()
  editor.changeViewZones((accessor) => {
    hunks.forEach((hunk, index) => {
      const node = document.createElement('div')
      node.className = 'git-hunk-actions'
      for (const action of actions) {
        const button = document.createElement('button')
        button.className = action === 'discard' ? 'git-hunk-btn danger' : 'git-hunk-btn'
        button.textContent = ACTION_LABELS[action]
        button.addEventListener('click', (event) => {
          event.preventDefault()
          event.stopPropagation()
          emit('hunk-action', { action, hunkIndex: index })
        })
        node.appendChild(button)
      }
      // 纯删除的 hunk 在 newLines 为 0 时 newStart 指向删除位置之前的一行
      const anchor = hunk.newLines === 0 ? hunk.newStart : Math.max(0, hunk.newStart - 1)
      const afterLineNumber = Math.max(0, Math.min(maxLine, anchor))
      const id = accessor.addZone({
        afterLineNumber,
        heightInPx: 24,
        domNode: node,
      })
      zoneIds.push(id)
    })
  })
}

function selectedRange(editor: monaco.editor.ICodeEditor): { start: number; end: number } | null {
  const selection = editor.getSelection()
  if (!selection || selection.isEmpty()) return null
  let endLine = selection.endLineNumber
  if (selection.endColumn === 1 && endLine > selection.startLineNumber) endLine--
  if (endLine < selection.startLineNumber) return null
  return { start: selection.startLineNumber, end: endLine }
}

function emitLineSelection() {
  if (!diffEditor) return
  const oldRange = selectedRange(diffEditor.getOriginalEditor())
  const newRange = selectedRange(diffEditor.getModifiedEditor())
  if (!oldRange && !newRange) {
    emit('line-selection', null)
    return
  }
  emit('line-selection', {
    oldStart: oldRange?.start ?? 0,
    oldEnd: oldRange?.end ?? 0,
    newStart: newRange?.start ?? 0,
    newEnd: newRange?.end ?? 0,
  })
}

function setModels() {
  if (!diffEditor) return
  clearHunkZones()
  const oldOriginal = originalModel
  const oldModified = modifiedModel
  originalModel = monaco.editor.createModel(props.original, props.language || 'plaintext')
  modifiedModel = monaco.editor.createModel(props.modified, props.language || 'plaintext')
  diffEditor.setModel({ original: originalModel, modified: modifiedModel })
  oldOriginal?.dispose()
  oldModified?.dispose()
}

onMounted(() => {
  if (!container.value) return
  ensureMonacoTheme()
  diffEditor = monaco.editor.createDiffEditor(container.value, {
    theme: layout.theme === 'light' ? 'sigxorworkbench-light' : 'sigxorworkbench-dark',
    automaticLayout: false,
    readOnly: true,
    originalEditable: false,
    renderSideBySide: props.sideBySide,
    fontSize: 13,
    lineHeight: 20,
    fontFamily: "'Cascadia Mono', 'JetBrains Mono', Consolas, 'Courier New', monospace",
    minimap: { enabled: false },
    scrollBeyondLastLine: false,
    scrollbar: { verticalScrollbarSize: 10, horizontalScrollbarSize: 10, useShadows: false },
    renderOverviewRuler: false,
    diffWordWrap: 'off',
  })
  diffEditor.onDidUpdateDiff(() => renderHunkZones())
  selectionDisposables = [
    diffEditor.getOriginalEditor().onDidChangeCursorSelection(() => emitLineSelection()),
    diffEditor.getModifiedEditor().onDidChangeCursorSelection(() => emitLineSelection()),
  ]
  setModels()
  renderHunkZones()
  resizeObserver = new ResizeObserver(() => diffEditor?.layout())
  resizeObserver.observe(container.value)
})

watch(
  () => [props.original, props.modified, props.language],
  () => {
    if (!diffEditor) return
    if (originalModel && modifiedModel) {
      const same =
        originalModel.getValue() === props.original && modifiedModel.getValue() === props.modified
      if (same) {
        monaco.editor.setModelLanguage(originalModel, props.language || 'plaintext')
        monaco.editor.setModelLanguage(modifiedModel, props.language || 'plaintext')
        return
      }
    }
    setModels()
  },
)

watch(
  () => props.hunks,
  () => renderHunkZones(),
)

watch(
  () => (props.hunkActions ?? []).join(','),
  () => renderHunkZones(),
)

watch(
  () => layout.theme,
  (theme) => {
    monaco.editor.setTheme(theme === 'light' ? 'sigxorworkbench-light' : 'sigxorworkbench-dark')
  },
)

watch(
  () => props.sideBySide,
  (sideBySide) => {
    diffEditor?.updateOptions({ renderSideBySide: sideBySide })
  },
)

onBeforeUnmount(() => {
  resizeObserver?.disconnect()
  resizeObserver = null
  for (const disposable of selectionDisposables) disposable.dispose()
  selectionDisposables = []
  clearHunkZones()
  diffEditor?.dispose()
  diffEditor = null
  originalModel?.dispose()
  modifiedModel?.dispose()
  originalModel = null
  modifiedModel = null
})
</script>

<template>
  <div ref="container" class="diff-editor"></div>
</template>

<style scoped>
.diff-editor {
  width: 100%;
  height: 100%;
  min-height: 0;
  background: var(--bg-editor);
}
</style>

<style>
/* 视图区域由脚本动态创建，拿不到 scoped 属性，因此使用全局样式并加前缀 */
.git-hunk-actions {
  display: flex;
  align-items: center;
  gap: 6px;
  height: 24px;
  padding: 0 8px 0 54px;
  background: var(--bg-panel-2);
  border-top: 1px solid var(--border-subtle);
  border-bottom: 1px solid var(--border-subtle);
  box-sizing: border-box;
}
.git-hunk-btn {
  height: 18px;
  padding: 0 8px;
  border: 1px solid var(--border-strong);
  border-radius: 4px;
  background: var(--bg-input);
  color: var(--text-dim);
  font-size: 11px;
  line-height: 16px;
  cursor: pointer;
  white-space: nowrap;
}
.git-hunk-btn:hover {
  background: var(--bg-hover);
  color: var(--text);
  border-color: var(--focus);
}
.git-hunk-btn.danger:hover {
  background: var(--danger-soft);
  color: var(--red-text);
  border-color: var(--red);
}
</style>
