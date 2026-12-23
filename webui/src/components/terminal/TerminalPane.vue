<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Terminal } from '@xterm/xterm'
import { FitAddon } from '@xterm/addon-fit'
import { WebglAddon } from '@xterm/addon-webgl'
import '@xterm/xterm/css/xterm.css'
import { rpc } from '@/bridge/rpc'
import { useTerminalsStore, registerTerminalWriter, registerPaneInput, type PaneLeaf } from '@/stores/terminals'
import { useWorkspacesStore } from '@/stores/workspaces'
import { useFilesStore } from '@/stores/files'
import { useGitStore } from '@/stores/git'
import { useAppStore } from '@/stores/app'
import { utf8ToBase64 } from '@/utils/base64'
import { formatDroppedPaths } from '@/utils/droppedPaths'
import { useLayoutStore } from '@/stores/layout'
import { xtermTheme } from '@/utils/theme'
import { isClaudeCommand, prepareClaudeCommand } from '@/utils/claude'
import { isCodexCommand, prepareCodexCommand } from '@/utils/codex'
import { createTerminalLinkProvider } from '@/utils/terminalLinks'
import ContextMenu from '@/components/common/ContextMenu.vue'

const props = defineProps<{ workspaceId: string; leaf: PaneLeaf; focused: boolean }>()
const emit = defineEmits<{
  (e: 'focus', paneId: string): void
  (e: 'split', payload: { paneId: string; dir: 'row' | 'col' }): void
}>()

const terminals = useTerminalsStore()
const workspaces = useWorkspacesStore()
const files = useFilesStore()
const git = useGitStore()
const app = useAppStore()
const layout = useLayoutStore()
const host = ref<HTMLDivElement>()
const menu = ref<{ x: number; y: number } | null>(null)
const menuHasSelection = ref(false)
const localDragOver = ref(false)
/** 页面内拖拽（文件树等）或宿主上报的外部文件拖拽悬停在本窗格时都显示释放提示。 */
const dragOver = computed(() => localDragOver.value || terminals.externalDragPaneId === props.leaf.id)

let term: Terminal | null = null
let fitAddon: FitAddon | null = null
let resizeObserver: ResizeObserver | null = null
let unregister: (() => void) | null = null
let unregisterInput: (() => void) | null = null
let inputBuffer = ''
let inputTimer = 0
let resizeTimer = 0
let lastCols = 0
let lastRows = 0
let disposed = false
let webglAddon: WebglAddon | null = null
let webglRetryTimer = 0
let webglRetryCount = 0
const MAX_WEBGL_RETRIES = 2

const title = computed(() => {
  if (props.leaf.title) return props.leaf.title
  if (props.leaf.command) return props.leaf.command
  const shell = workspaces.shells.find((s) => s.id === props.leaf.shellId)
  return shell?.name ?? '终端'
})

const showPending = computed(() => props.leaf.status === 'pending' && !props.leaf.sessionId)
const showExited = computed(() => props.leaf.status === 'exited' || props.leaf.status === 'error')

/** 当前窗格的 agent 运行状态（Codex 优先，同一窗格同一时间只会运行一个）。 */
const loadState = computed(() => props.leaf.codexState ?? props.leaf.claudeState)
const loadMessage = computed(() => (props.leaf.codexState ? props.leaf.codexMessage : props.leaf.claudeMessage))

const claudeStatusText = computed(() => {
  switch (loadState.value) {
    case 'running':
      return '运行中'
    case 'attention':
      return '需要确认'
    case 'done':
      return '已完成'
    default:
      return ''
  }
})

function initTerminal() {
  if (!host.value || term) return
  term = new Terminal({
    fontFamily: "'Cascadia Mono', 'JetBrains Mono', Consolas, 'Courier New', monospace",
    fontSize: 13,
    lineHeight: 1.25,
    cursorBlink: true,
    scrollback: 8000,
    allowProposedApi: true,
    // 后端使用 ConPTY，告知 xterm 按 ConPTY 语义处理换行与回滚，避免 Windows 下重排错位
    windowsPty: { backend: 'conpty' },
    // 浅色主题下自动把对比度不足的前景色调深，保证白底可读
    minimumContrastRatio: layout.theme === 'dark' ? 1 : 4.5,
    theme: xtermTheme(layout.theme === 'dark'),
  })
  fitAddon = new FitAddon()
  term.loadAddon(fitAddon)
  term.registerLinkProvider(createTerminalLinkProvider(term, openTarget))
  term.open(host.value)
  setupCompositionFix(term)
  loadWebglAddon()

  term.onData((data) => {
    if (
      props.leaf.claudeState === 'attention' ||
      props.leaf.claudeState === 'done' ||
      props.leaf.codexState === 'attention' ||
      props.leaf.codexState === 'done'
    ) {
      terminals.acknowledgePane(props.leaf.id)
    }
    inputBuffer += data
    if (!inputTimer) inputTimer = window.setTimeout(flushInput, 8)
  })

  term.attachCustomKeyEventHandler((event) => {
    if (event.type !== 'keydown') return true
    const ctrl = event.ctrlKey && !event.altKey && !event.metaKey
    const shift = event.shiftKey
    // Windows 终端惯例：Ctrl+C 在有选区时复制，没有选区时发送 SIGINT；
    // Ctrl+Shift+C 始终复制，Ctrl+Insert 复制，Shift+Insert 粘贴
    if (event.code === 'KeyC' && ((ctrl && shift) || (ctrl && !shift && !!term?.hasSelection()))) {
      event.preventDefault()
      copySelectionText()
      return false
    }
    if (event.code === 'KeyV' && ctrl) {
      // Ctrl+V / Ctrl+Shift+V 交给统一粘贴逻辑：纯图片剪贴板在 Claude Code 中发送 Alt+V；
      // preventDefault 阻止浏览器默认 paste 事件，避免文本被粘贴两次
      event.preventDefault()
      void pasteFromClipboard()
      return false
    }
    if (event.code === 'Insert' && shift && !event.ctrlKey && !event.altKey && !event.metaKey) {
      event.preventDefault()
      void pasteFromClipboard()
      return false
    }
    if (event.code === 'Insert' && ctrl && !shift) {
      event.preventDefault()
      copySelectionText()
      return false
    }
    return true
  })

  resizeObserver = new ResizeObserver(() => scheduleFit())
  resizeObserver.observe(host.value)
}

// xterm 的 IME 组合串（composition-view）固定显示在光标处且单行不换行，
// 光标靠近右缘或底缘时会溢出面板：这里在组合期间把整个组合串平移回
// 面板可视范围内，保持单行完整显示（不换行，避免折行后被裁剪）
function setupCompositionFix(t: Terminal) {
  const textarea = t.textarea
  if (!textarea) return
  const getView = () => host.value?.querySelector<HTMLElement>('.composition-view') ?? null
  const reposition = () => {
    const view = getView()
    const hostEl = host.value
    if (!view || !hostEl) return
    view.style.transform = ''
    const hostRect = hostEl.getBoundingClientRect()
    const viewRect = view.getBoundingClientRect()
    const dx = Math.max(hostRect.left - viewRect.left, Math.min(0, hostRect.right - 6 - viewRect.right))
    const dy = Math.min(0, hostRect.bottom - 2 - viewRect.bottom)
    if (dx < 0 || dy < 0) {
      view.style.transform = `translate(${dx}px, ${dy}px)`
    }
  }
  const scheduleReposition = () => requestAnimationFrame(reposition)
  const resetTransform = () => {
    const view = getView()
    if (view) view.style.transform = ''
  }
  textarea.addEventListener('compositionstart', scheduleReposition)
  textarea.addEventListener('compositionupdate', scheduleReposition)
  textarea.addEventListener('compositionend', resetTransform)
  textarea.addEventListener('blur', resetTransform)
}

function loadWebglAddon() {
  if (disposed || !term || webglAddon) return
  try {
    const addon = new WebglAddon()
    addon.onContextLoss(() => {
      // 上下文丢失后销毁并回退 DOM 渲染；稍后尝试重新加载 WebGL（限制次数，避免反复丢失时死循环）
      addon.dispose()
      if (webglAddon === addon) webglAddon = null
      if (disposed || !term || webglAddon || webglRetryCount >= MAX_WEBGL_RETRIES) return
      webglRetryCount++
      if (webglRetryTimer) window.clearTimeout(webglRetryTimer)
      webglRetryTimer = window.setTimeout(
        () => {
          webglRetryTimer = 0
          loadWebglAddon()
        },
        800 * webglRetryCount,
      )
    })
    term.loadAddon(addon)
    webglAddon = addon
  } catch {
    webglAddon = null
    // WebGL 不可用时 xterm 自动退回 DOM 渲染
  }
}

function openTarget(target: string) {
  void rpc.invoke('system.openExternal', { target }).catch((error) => {
    const message = error instanceof Error ? error.message : String(error)
    ElMessage.warning(`无法打开 ${target}：${message}`)
  })
}

function flushInput() {
  inputTimer = 0
  const data = inputBuffer
  inputBuffer = ''
  if (!data) return
  const sessionId = props.leaf.sessionId
  if (!sessionId) {
    // 会话还没创建好：稍后重试，避免丢掉早期输入；进入错误/退出态或已销毁后直接丢弃
    if (disposed || props.leaf.status !== 'pending') return
    inputBuffer = data + inputBuffer
    inputTimer = window.setTimeout(flushInput, 40)
    return
  }
  void rpc.invoke('terminal.write', { sessionId, data: utf8ToBase64(data) }).catch(() => {})
}

function clearPendingInput() {
  if (inputTimer) {
    window.clearTimeout(inputTimer)
    inputTimer = 0
  }
  inputBuffer = ''
}

function scheduleFit(immediate = false) {
  if (resizeTimer) {
    if (!immediate) return
    window.clearTimeout(resizeTimer)
  }
  resizeTimer = window.setTimeout(
    () => {
      resizeTimer = 0
      doFit()
    },
    immediate ? 0 : 50,
  )
}

function doFit() {
  if (disposed || !term || !fitAddon || !host.value) return
  const rect = host.value.getBoundingClientRect()
  if (rect.width < 24 || rect.height < 24) return
  try {
    fitAddon.fit()
  } catch {
    return
  }
  const cols = term.cols
  const rows = term.rows
  if (cols === lastCols && rows === lastRows) return
  lastCols = cols
  lastRows = rows
  const sessionId = props.leaf.sessionId
  if (sessionId) {
    void rpc.invoke('terminal.resize', { sessionId, cols, rows }).catch(() => {})
  }
}

async function spawn() {
  if (!term || disposed) return
  await nextTick()
  doFit()
  const cols = term.cols || 80
  const rows = term.rows || 24
  lastCols = cols
  lastRows = rows
  const claude = props.leaf.command
    ? prepareClaudeCommand(
        props.leaf.command,
        props.leaf.claudeSessionId,
        !!props.leaf.restored,
        app.info?.claudeHooksSettings,
      )
    : null
  const codex =
    props.leaf.command && !claude && isCodexCommand(props.leaf.command)
      ? prepareCodexCommand(
          props.leaf.command,
          props.leaf.codexSessionId,
          !!props.leaf.restored,
          !!app.info?.codexHooksInstalled,
        )
      : null
  try {
    const info = await rpc.invoke('terminal.create', {
      workspaceId: props.workspaceId,
      shellId: props.leaf.shellId,
      cols,
      rows,
      command: claude?.command || codex?.command || props.leaf.command || undefined,
      title: props.leaf.title || undefined,
      historyId: props.leaf.historyId,
    })
    if (disposed) {
      void rpc.invoke('terminal.close', { sessionId: info.sessionId }).catch(() => {})
      return
    }
    terminals.setSession(props.leaf.id, info)
    unregister?.()
    unregister = registerTerminalWriter(info.sessionId, (bytes) => {
      term?.write(bytes)
    })
    scheduleFit(true)
  } catch (error) {
    terminals.setPaneError(props.leaf.id, error instanceof Error ? error.message : String(error))
    // 目录被删除等情况下同步侧栏的路径红点提示
    void workspaces.refreshPathStatus()
  }
}

async function restart() {
  const ws = workspaces.workspaces.find((w) => w.id === props.workspaceId)
  if (ws) {
    await workspaces.refreshPathStatus()
    if (workspaces.pathExists[ws.id] === false) {
      let picked: { path?: string }
      try {
        picked = await rpc.invoke(
          'workspace.pickFolder',
          { title: '工作目录不存在，请重新选择工作目录' },
          { timeoutMs: 0 },
        )
      } catch (error) {
        ElMessage.error(error instanceof Error ? error.message : String(error))
        return
      }
      if (!picked.path) return
      try {
        await workspaces.update(ws.id, { path: picked.path })
      } catch (error) {
        ElMessage.error(error instanceof Error ? error.message : String(error))
        return
      }
      // 新路径下的文件树 / 已打开标签 / Git 状态全部按新工作目录重新加载
      delete files.byWorkspace[ws.id]
      delete git.byWorkspace[ws.id]
      files.ensure(ws.id)
      void git.refresh(ws.id)
    }
  }
  terminals.restartPane(props.workspaceId, props.leaf.id)
}

async function renameTerminal() {
  try {
    const result = await ElMessageBox.prompt('终端名称', '重命名终端', {
      inputValue: title.value,
      confirmButtonText: '保存',
      cancelButtonText: '取消',
    })
    terminals.renamePane(props.workspaceId, props.leaf.id, result.value)
  } catch {
    // 取消
  }
}

function openMenu(event: MouseEvent) {
  menuHasSelection.value = !!term?.hasSelection()
  menu.value = { x: event.clientX, y: event.clientY }
}

function closeMenu() {
  menu.value = null
}

function copySelectionText(): boolean {
  const selection = term?.getSelection()
  if (!selection) return false
  void navigator.clipboard.writeText(selection).catch(() => {})
  return true
}

function copySelection() {
  copySelectionText()
  term?.focus()
}

/** 当前终端是否运行 Claude Code（启动命令是 claude，或已绑定 Claude 会话）。 */
function isClaudePane(): boolean {
  return !!props.leaf.claudeSessionId || isClaudeCommand(props.leaf.command)
}

/** 剪贴板里有图片时，Claude Code 用 Alt+V 粘贴图片；否则按文本粘贴。 */
async function pasteFromClipboard() {
  term?.focus()
  let text = ''
  try {
    text = await navigator.clipboard.readText()
  } catch {
    text = ''
  }
  if (text) {
    term?.paste(text)
    return
  }
  if (isClaudePane()) {
    const hasImage = await rpc
      .invoke('system.clipboardHasImage')
      .then((result) => result.hasImage)
      .catch(() => false)
    if (hasImage) {
      // Alt+V 在 xterm 中对应 ESC 前缀 + v，Claude Code 借此读取剪贴板图片
      term?.input('\x1bv', true)
    }
  }
}

function pasteClipboard() {
  void pasteFromClipboard()
}

function selectAll() {
  term?.selectAll()
  term?.focus()
}

function clearScreen() {
  term?.clear()
  term?.focus()
}

function hasPathDrag(event: DragEvent): boolean {
  const types = event.dataTransfer?.types
  return !!types && Array.from(types).includes('application/x-termwork-path')
}

function hasFileDrop(event: DragEvent): boolean {
  const types = event.dataTransfer?.types
  return !!types && Array.from(types).includes('Files')
}

function onDragOver(event: DragEvent) {
  if (!hasPathDrag(event) && !hasFileDrop(event)) return
  event.preventDefault()
  if (event.dataTransfer) event.dataTransfer.dropEffect = 'copy'
  localDragOver.value = true
}

function onDragLeave(event: DragEvent) {
  if (!localDragOver.value) return
  const related = event.relatedTarget as Node | null
  if (related && (event.currentTarget as HTMLElement).contains(related)) return
  localDragOver.value = false
}

async function onDrop(event: DragEvent) {
  if (hasPathDrag(event)) {
    event.preventDefault()
    localDragOver.value = false
    // 文件树多选拖拽：附带多个相对路径，转换为绝对路径后一次性插入
    const treeRaw = event.dataTransfer?.getData('application/x-termwork-tree-paths')
    if (treeRaw) {
      try {
        const relPaths = JSON.parse(treeRaw) as unknown
        if (Array.isArray(relPaths) && relPaths.length > 0) {
          const ws = workspaces.workspaces.find((w) => w.id === props.workspaceId)
          const root = (ws?.path ?? '').replace(/[\\/]+$/, '')
          const absPaths = relPaths
            .filter((p): p is string => typeof p === 'string' && p.length > 0)
            .map((p) => (root ? `${root}\\${p.replace(/\//g, '\\')}` : p))
          if (absPaths.length > 0) {
            insertPaths(absPaths)
            return
          }
        }
      } catch {
        // 解析失败时回退到单路径
      }
    }
    const raw = event.dataTransfer?.getData('application/x-termwork-path')
    if (!raw) return
    try {
      const data = JSON.parse(raw) as { path?: string; isDir?: boolean }
      if (data.path) insertPaths([data.path])
    } catch {
      // 忽略无法解析的拖拽数据
    }
    return
  }

  if (!hasFileDrop(event)) return
  event.preventDefault()
  localDragOver.value = false
  const files = event.dataTransfer?.files
  if (!files || files.length === 0) return
  const droppedFiles = Array.from(files)
  try {
    const result = await rpc.invoke(
      'terminal.resolveDroppedPaths',
      { count: droppedFiles.length },
      { additionalObjects: droppedFiles },
    )
    const paths = result?.paths ?? []
    if (paths.length > 0) insertPaths(paths)
  } catch {
    // 无法解析拖入文件路径时忽略
  }
}

/** 把文本直接键入当前终端（粘贴到 xterm，未挂载时写入会话）。 */
function insertText(text: string) {
  if (!text) return
  if (term) {
    term.paste(text)
    term.focus()
    return
  }
  const sessionId = props.leaf.sessionId
  if (!sessionId) return
  void rpc.invoke('terminal.write', { sessionId, data: utf8ToBase64(text) }).catch(() => {})
}

function insertPaths(paths: string[]) {
  insertText(formatDroppedPaths(paths))
}

watch(
  () => props.leaf.status === 'pending' && !props.leaf.sessionId,
  (pending) => {
    if (!pending) return
    // 无论是从退出态还是启动失败态重新启动，都需要重新拉起会话；
    // 启动失败时 sessionId 一直是 undefined，只监听 sessionId 不会触发
    clearPendingInput()
    term?.reset()
    unregister?.()
    unregister = null
    void spawn()
  },
)

watch(
  () => layout.theme,
  (theme) => {
    if (!term) return
    term.options.theme = xtermTheme(theme === 'dark')
    term.options.minimumContrastRatio = theme === 'dark' ? 1 : 4.5
  },
)

watch(
  () => props.focused,
  (focused) => {
    if (focused) {
      nextTick(() => {
        scheduleFit(true)
        term?.focus()
      })
    }
  },
)

onMounted(() => {
  initTerminal()
  unregisterInput = registerPaneInput(props.leaf.id, insertText)
  if (!props.leaf.sessionId && props.leaf.status === 'pending') {
    void spawn()
  } else if (props.leaf.sessionId) {
    unregister = registerTerminalWriter(props.leaf.sessionId, (bytes) => term?.write(bytes))
  }
  // 新建标签 / 分屏 / 切换工作空间后，已聚焦的窗格应立即可输入，而不是停在触发按钮上
  if (props.focused) {
    nextTick(() => {
      if (disposed) return
      scheduleFit(true)
      term?.focus()
    })
  }
})

onBeforeUnmount(() => {
  disposed = true
  clearPendingInput()
  if (resizeTimer) window.clearTimeout(resizeTimer)
  if (webglRetryTimer) window.clearTimeout(webglRetryTimer)
  webglRetryTimer = 0
  unregister?.()
  unregister = null
  unregisterInput?.()
  unregisterInput = null
  resizeObserver?.disconnect()
  resizeObserver = null
  webglAddon?.dispose()
  webglAddon = null
  term?.dispose()
  term = null
})
</script>

<template>
  <div
    class="term-pane"
    :data-pane-id="leaf.id"
    :class="{
      focused,
      'drag-over': dragOver,
      'claude-running': loadState === 'running',
      'claude-attention': loadState === 'attention',
      'claude-done': loadState === 'done',
    }"
    @mousedown="emit('focus', leaf.id)"
    @contextmenu.capture.prevent.stop="openMenu"
    @dragover="onDragOver"
    @dragleave="onDragLeave"
    @drop="onDrop"
  >
    <div class="pane-bar">
      <span class="pane-title ellipsis">{{ title }}</span>
      <span
        v-if="loadState"
        class="claude-chip"
        :class="loadState"
        :title="loadMessage || claudeStatusText"
      >
        <span class="claude-chip-dot"></span>{{ claudeStatusText }}
      </span>
      <span class="pane-actions">
        <button class="pane-btn" title="左右分屏 (Ctrl+Shift+5)" @click.stop="emit('split', { paneId: leaf.id, dir: 'row' })">
          <svg width="12" height="12" viewBox="0 0 12 12">
            <rect x="1" y="1.5" width="10" height="9" rx="1" fill="none" stroke="currentColor" />
            <path d="M6 1.5v9" stroke="currentColor" />
          </svg>
        </button>
        <button class="pane-btn" title="上下分屏 (Ctrl+Shift+')" @click.stop="emit('split', { paneId: leaf.id, dir: 'col' })">
          <svg width="12" height="12" viewBox="0 0 12 12">
            <rect x="1" y="1.5" width="10" height="9" rx="1" fill="none" stroke="currentColor" />
            <path d="M1 6h10" stroke="currentColor" />
          </svg>
        </button>
        <button class="pane-btn" title="关闭窗格" @click.stop="terminals.closePane(workspaceId, leaf.id)">
          <svg width="12" height="12" viewBox="0 0 12 12">
            <path d="M2.5 2.5l7 7M9.5 2.5l-7 7" stroke="currentColor" stroke-width="1.2" />
          </svg>
        </button>
      </span>
    </div>
    <div class="pane-body">
      <div ref="host" class="term-host"></div>
      <div v-if="dragOver" class="drop-hint">释放以插入文件路径</div>
      <div v-if="showPending" class="term-pending">正在启动终端…</div>
      <div v-if="showExited" class="term-overlay" @mousedown.stop>
        <template v-if="leaf.status === 'error'">
          <span class="overlay-text error">启动失败：{{ leaf.error }}</span>
        </template>
        <template v-else>
          <span class="overlay-text">进程已退出（代码 {{ leaf.exitCode ?? 0 }}）</span>
        </template>
        <button type="button" class="overlay-btn primary" @click.stop="restart">重新启动</button>
        <button type="button" class="overlay-btn" @click.stop="terminals.closePane(workspaceId, leaf.id)">关闭窗格</button>
      </div>
    </div>
    <ContextMenu
      v-if="menu"
      :x="menu.x"
      :y="menu.y"
      :items="[
        { label: '复制', disabled: !menuHasSelection, action: copySelection },
        { label: '粘贴', action: pasteClipboard },
        { label: '全选', action: selectAll },
        { label: '清空屏幕', action: clearScreen },
        { separator: true },
        { label: '重新启动', disabled: leaf.status === 'pending', action: restart },
        { label: '重命名终端', action: () => void renameTerminal() },
        { label: '关闭窗格', danger: true, action: () => terminals.closePane(workspaceId, leaf.id) },
      ]"
      @close="closeMenu"
    />
  </div>
</template>

<style scoped>
.term-pane {
  display: flex;
  flex-direction: column;
  width: 100%;
  height: 100%;
  min-width: 0;
  min-height: 0;
  background: var(--terminal-bg);
  border: none;
}
.term-pane.drag-over {
  border-color: var(--accent);
}
.drop-hint {
  position: absolute;
  inset: 0;
  z-index: 5;
  display: flex;
  align-items: center;
  justify-content: center;
  background: var(--accent-soft);
  border: 1px dashed var(--accent);
  color: var(--text);
  font-size: 12.5px;
  pointer-events: none;
}
.pane-bar {
  height: 24px;
  flex-shrink: 0;
  display: flex;
  align-items: center;
  justify-content: space-between;
  padding: 0 4px 0 10px;
  background: var(--bg-panel-2);
  border-bottom: 1px solid var(--border-subtle);
  font-size: 11.5px;
  color: var(--text-muted);
}
.pane-title {
  min-width: 0;
  flex: 1;
}
.claude-chip {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  flex-shrink: 0;
  margin-right: 6px;
  padding: 1px 7px;
  border-radius: 999px;
  font-size: 11px;
  line-height: 16px;
  border: 1px solid transparent;
  white-space: nowrap;
}
.claude-chip-dot {
  width: 6px;
  height: 6px;
  border-radius: 50%;
  background: currentColor;
  flex-shrink: 0;
}
.claude-chip.running {
  color: var(--icon-blue);
  background: rgba(79, 156, 249, 0.12);
  border-color: rgba(79, 156, 249, 0.3);
}
.claude-chip.running .claude-chip-dot {
  animation: claude-pulse 1.1s ease-in-out infinite;
}
.claude-chip.attention {
  color: var(--yellow);
  background: var(--warn-bg);
  border-color: rgba(204, 167, 0, 0.45);
}
.claude-chip.attention .claude-chip-dot {
  animation: claude-pulse 0.9s ease-in-out infinite;
}
.claude-chip.done {
  color: var(--green);
  background: rgba(115, 201, 145, 0.12);
  border-color: rgba(115, 201, 145, 0.35);
}
.term-pane.claude-attention {
  box-shadow: inset 0 0 0 1px var(--yellow);
}
/* 浅色主题下加深状态色背景与边框 */
html[data-theme='light'] .claude-chip.running {
  background: rgba(0, 95, 184, 0.14);
  border-color: rgba(0, 95, 184, 0.5);
}
html[data-theme='light'] .claude-chip.attention {
  border-color: rgba(122, 86, 0, 0.55);
}
html[data-theme='light'] .claude-chip.done {
  background: rgba(20, 108, 46, 0.14);
  border-color: rgba(20, 108, 46, 0.5);
}
html[data-theme='light'] .pane-actions {
  opacity: 0.75;
}
.term-pane.claude-attention .pane-bar {
  background: var(--warn-bg);
  color: var(--warn-text);
}
@keyframes claude-pulse {
  0%,
  100% {
    opacity: 1;
    transform: scale(1);
  }
  50% {
    opacity: 0.35;
    transform: scale(0.75);
  }
}
.pane-actions {
  display: flex;
  gap: 1px;
  opacity: 0.55;
}
.term-pane:hover .pane-actions,
.term-pane.focused .pane-actions {
  opacity: 1;
}
.pane-btn {
  width: 22px;
  height: 20px;
  border: none;
  border-radius: 4px;
  background: transparent;
  color: var(--text-dim);
  display: inline-flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
  padding: 0;
}
.pane-btn:hover {
  background: var(--bg-hover);
  color: var(--text);
}
.pane-body {
  position: relative;
  flex: 1;
  min-height: 0;
  min-width: 0;
  overflow: hidden;
}
.term-host {
  position: absolute;
  inset: 0;
  padding: 4px 0 0 6px;
}
.term-host :deep(.xterm) {
  height: 100%;
}
.term-pending {
  position: absolute;
  inset: 0;
  display: flex;
  align-items: center;
  justify-content: center;
  color: var(--text-muted);
  font-size: 12px;
  pointer-events: none;
}
.term-overlay {
  position: absolute;
  left: 50%;
  bottom: 18px;
  transform: translateX(-50%);
  z-index: 20;
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 8px 12px;
  background: var(--bg-overlay);
  border: 1px solid var(--border-strong);
  border-radius: 10px;
  box-shadow: 0 8px 24px var(--shadow);
  font-size: 12.5px;
  max-width: 90%;
}
.overlay-text {
  color: var(--text-dim);
  white-space: nowrap;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
}
.overlay-text.error {
  color: var(--red-text);
  white-space: normal;
  overflow-wrap: anywhere;
  word-break: break-all;
}
.overlay-btn {
  flex-shrink: 0;
  border: 1px solid var(--border-strong);
  background: transparent;
  color: var(--text);
  border-radius: 6px;
  padding: 4px 10px;
  font-size: 12px;
  cursor: pointer;
  white-space: nowrap;
}
.overlay-btn:hover {
  background: var(--bg-hover);
}
.overlay-btn.primary {
  background: var(--btn-primary);
  border-color: var(--btn-primary);
  color: var(--on-accent);
}
.overlay-btn.primary:hover {
  background: var(--btn-primary-hover);
}
</style>
