<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { ensureMonacoTheme, monaco } from '@/utils/monaco'
import { useLayoutStore } from '@/stores/layout'
import type { GitHunk } from '@/bridge/contracts'

const props = defineProps<{
  modelValue: string
  language: string
  eol: string
  readOnly: boolean
  hunks?: GitHunk[]
  allAdded?: boolean
  blameText?: string
  blameLine?: number
  revealLine?: number
  showGitDecorations?: boolean
  showBlame?: boolean
}>()
const emit = defineEmits<{
  (e: 'update:modelValue', value: string): void
  (e: 'cursor-line', line: number): void
  (e: 'blame-click'): void
}>()
const layout = useLayoutStore()

const container = ref<HTMLDivElement>()
let editor: monaco.editor.IStandaloneCodeEditor | null = null
let model: monaco.editor.ITextModel | null = null
let internalChange = false
let resizeObserver: ResizeObserver | null = null
let gitDecorationCollection: monaco.editor.IEditorDecorationsCollection | null = null
let blameWidget: monaco.editor.IContentWidget | null = null
let blameWidgetNode: HTMLDivElement | null = null
let blameWidgetVisible = false

function buildGitDecorations(): monaco.editor.IModelDeltaDecoration[] {
  if (!editor || props.showGitDecorations === false) return []
  const currentModel = editor.getModel()
  if (!currentModel) return []
  const maxLine = currentModel.getLineCount()
  const decorations: monaco.editor.IModelDeltaDecoration[] = []
  if (props.allAdded) {
    for (let line = 1; line <= maxLine; line++) {
      decorations.push({
        range: new monaco.Range(line, 1, line, 1),
        options: { isWholeLine: true, className: 'git-line-added', linesDecorationsClassName: 'git-gutter-added' },
      })
    }
    return decorations
  }
  for (const hunk of props.hunks ?? []) {
    const hasDel = hunk.lines.some((line) => line.kind === 'del')
    const adds = hunk.lines.filter((line) => line.kind === 'add' && line.newLine)
    if (adds.length === 0 && hasDel) {
      const anchor = Math.max(1, Math.min(maxLine, hunk.newStart || 1))
      decorations.push({
        range: new monaco.Range(anchor, 1, anchor, 1),
        options: { isWholeLine: true, className: 'git-line-deleted', linesDecorationsClassName: 'git-gutter-deleted' },
      })
      continue
    }
    for (const line of adds) {
      const lineNumber = Math.max(1, Math.min(maxLine, line.newLine!))
      decorations.push({
        range: new monaco.Range(lineNumber, 1, lineNumber, 1),
        options: {
          isWholeLine: true,
          className: hasDel ? 'git-line-modified' : 'git-line-added',
          linesDecorationsClassName: hasDel ? 'git-gutter-modified' : 'git-gutter-added',
        },
      })
    }
  }
  return decorations
}

function refreshGitDecorations() {
  if (!gitDecorationCollection) return
  gitDecorationCollection.set(buildGitDecorations())
}

// blame 用浮动 content widget 显示在光标行行尾，不参与排版，
// 避免开自动换行时把 blame 折到下一行、顶推正文内容
function createBlameWidget(): monaco.editor.IContentWidget {
  const domNode = document.createElement('div')
  domNode.className = 'git-blame-float'
  domNode.style.display = 'none'
  domNode.title = '点击查看提交详情'
  domNode.addEventListener('mousedown', (event) => {
    event.preventDefault()
    event.stopPropagation()
  })
  domNode.addEventListener('click', (event) => {
    event.preventDefault()
    event.stopPropagation()
    emit('blame-click')
  })
  blameWidgetNode = domNode
  return {
    getId: () => 'sigxorworkbench.git.blameFloat',
    getDomNode: () => domNode,
    getPosition: () => {
      if (!blameWidgetVisible || !editor) return null
      const position = editor.getPosition()
      const currentModel = editor.getModel()
      if (!position || !currentModel) return null
      const line = Math.min(position.lineNumber, currentModel.getLineCount())
      return {
        position: { lineNumber: line, column: currentModel.getLineMaxColumn(line) },
        preference: [monaco.editor.ContentWidgetPositionPreference.EXACT],
      }
    },
  }
}

function refreshBlameWidget() {
  if (!blameWidget || !editor || !blameWidgetNode) return
  const position = editor.getPosition()
  const currentModel = editor.getModel()
  const text = props.blameText ?? ''
  const show =
    !!text &&
    props.showBlame !== false &&
    !!position &&
    !!currentModel &&
    position.lineNumber === props.blameLine
  if (show) {
    blameWidgetNode.textContent = text
    blameWidgetNode.style.display = 'block'
    blameWidgetVisible = true
  } else {
    blameWidgetNode.style.display = 'none'
    blameWidgetVisible = false
  }
  editor.layoutContentWidget(blameWidget)
}

onMounted(() => {
  if (!container.value) return
  ensureMonacoTheme()
  model = monaco.editor.createModel(props.modelValue, props.language || 'plaintext')
  if (props.eol === 'crlf') {
    model.setEOL(monaco.editor.EndOfLineSequence.CRLF)
  } else {
    model.setEOL(monaco.editor.EndOfLineSequence.LF)
  }
  editor = monaco.editor.create(container.value, {
    model,
    theme: layout.theme === 'light' ? 'sigxorworkbench-light' : 'sigxorworkbench-dark',
    readOnly: props.readOnly,
    automaticLayout: false,
    minimap: { enabled: false },
    fontSize: 13,
    lineHeight: 20,
    fontFamily: "'Cascadia Mono', 'JetBrains Mono', Consolas, 'Courier New', monospace",
    scrollBeyondLastLine: false,
    smoothScrolling: true,
    tabSize: 4,
    wordWrap: layout.wordWrap ? 'on' : 'off',
    renderWhitespace: 'selection',
    padding: { top: 10, bottom: 10 },
    scrollbar: { verticalScrollbarSize: 10, horizontalScrollbarSize: 10, useShadows: false },
    overviewRulerLanes: 0,
    hideCursorInOverviewRuler: true,
    contextmenu: true,
    fixedOverflowWidgets: true,
  })
  editor.onDidChangeModelContent(() => {
    if (internalChange || !editor) return
    emit('update:modelValue', editor.getValue())
  })
  gitDecorationCollection = editor.createDecorationsCollection(buildGitDecorations())
  blameWidget = createBlameWidget()
  editor.addContentWidget(blameWidget)
  editor.onDidChangeCursorPosition((event) => {
    emit('cursor-line', event.position.lineNumber)
    refreshBlameWidget()
  })
  emit('cursor-line', editor.getPosition()?.lineNumber ?? 1)
  resizeObserver = new ResizeObserver(() => editor?.layout())
  resizeObserver.observe(container.value)
})

watch(
  () => props.modelValue,
  (value) => {
    if (!editor || !model) return
    if (editor.getValue() === value) return
    internalChange = true
    try {
      const position = editor.getPosition()
      editor.setValue(value)
      if (position) editor.setPosition(position)
    } finally {
      internalChange = false
    }
    refreshGitDecorations()
    refreshBlameWidget()
  },
)

watch(
  () => [props.hunks, props.allAdded],
  () => refreshGitDecorations(),
)

watch(
  () => props.showGitDecorations,
  () => refreshGitDecorations(),
)

watch(
  () => props.showBlame,
  () => refreshBlameWidget(),
)

watch(
  () => [props.blameText, props.blameLine],
  () => refreshBlameWidget(),
)

watch(
  () => props.revealLine,
  (line) => {
    if (!editor || !line) return
    const currentModel = editor.getModel()
    if (!currentModel) return
    const target = Math.max(1, Math.min(line, currentModel.getLineCount()))
    editor.revealLineInCenter(target)
    editor.setPosition({ lineNumber: target, column: 1 })
  },
)

watch(
  () => props.language,
  (language) => {
    if (model) monaco.editor.setModelLanguage(model, language || 'plaintext')
  },
)

watch(
  () => layout.theme,
  (theme) => {
    monaco.editor.setTheme(theme === 'light' ? 'sigxorworkbench-light' : 'sigxorworkbench-dark')
  },
)

watch(
  () => props.readOnly,
  (readOnly) => {
    editor?.updateOptions({ readOnly })
  },
)

watch(
  () => layout.wordWrap,
  (enabled) => {
    editor?.updateOptions({ wordWrap: enabled ? 'on' : 'off' })
  },
)

onBeforeUnmount(() => {
  resizeObserver?.disconnect()
  resizeObserver = null
  gitDecorationCollection?.clear()
  gitDecorationCollection = null
  if (blameWidget && editor) {
    editor.removeContentWidget(blameWidget)
    blameWidgetVisible = false
  }
  blameWidget = null
  blameWidgetNode = null
  editor?.dispose()
  editor = null
  model?.dispose()
  model = null
})
</script>

<template>
  <div ref="container" class="code-editor"></div>
</template>

<style scoped>
.code-editor {
  width: 100%;
  height: 100%;
  min-height: 0;
  background: var(--bg-editor);
}
</style>

<style>
/* Monaco 装饰类由编辑器动态渲染，使用全局样式 */
.git-line-added {
  background: rgba(46, 160, 67, 0.14);
}
.git-line-modified {
  background: rgba(56, 139, 253, 0.14);
}
.git-line-deleted {
  background: rgba(248, 81, 73, 0.14);
}
.git-gutter-added {
  border-left: 3px solid #3fb950;
}
.git-gutter-modified {
  border-left: 3px solid #388bfd;
}
.git-gutter-deleted {
  border-left: 3px solid #f85149;
}
.git-blame-float {
  pointer-events: auto;
  cursor: pointer;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
  max-width: 480px;
  padding: 0 4px;
  color: var(--text-muted);
  font-style: italic;
  font-size: 11.5px;
  background: color-mix(in srgb, var(--bg-editor) 72%, transparent);
  border-radius: 3px;
}
.git-blame-float:hover {
  color: var(--accent-hover);
  background: color-mix(in srgb, var(--bg-editor) 90%, transparent);
}
</style>
