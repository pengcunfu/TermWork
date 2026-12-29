<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { rpc } from '@/bridge/rpc'
import { useAppStore } from '@/stores/app'
import { useWorkspacesStore } from '@/stores/workspaces'
import { insertPaneText, useTerminalsStore } from '@/stores/terminals'
import { useFilesStore } from '@/stores/files'
import { useLayoutStore } from '@/stores/layout'
import { useGitStore } from '@/stores/git'
import { useUpdateStore } from '@/stores/update'
import { loadSession, saveSessionNow, scheduleSessionSave } from '@/utils/session'
import { applyDocumentTheme } from '@/utils/theme'
import { applyMonacoTheme } from '@/utils/monaco'
import { installWindowResize } from '@/utils/windowResize'
import { formatDroppedPaths } from '@/utils/droppedPaths'
import TitleBar from '@/components/layout/TitleBar.vue'
import BrandLogo from '@/components/common/BrandLogo.vue'
import WorkspaceRail from '@/components/layout/WorkspaceRail.vue'
import Sidebar from '@/components/layout/Sidebar.vue'
import StatusBar from '@/components/layout/StatusBar.vue'
import Splitter from '@/components/layout/Splitter.vue'
import TerminalWorkspace from '@/components/terminal/TerminalWorkspace.vue'
import EditorPanel from '@/components/files/EditorPanel.vue'
import SettingsDialog from '@/components/settings/SettingsDialog.vue'
import RunningTerminalsDialog from '@/components/terminal/RunningTerminalsDialog.vue'
import ResourceMonitorDialog from '@/components/resources/ResourceMonitorDialog.vue'

const app = useAppStore()
const workspaces = useWorkspacesStore()
const terminals = useTerminalsStore()
const files = useFilesStore()
const layout = useLayoutStore()
const git = useGitStore()
const update = useUpdateStore()

const ready = ref(false)
const settingsOpen = ref(false)
const runningTerminalsOpen = ref(false)
const resourceMonitorOpen = ref(false)

const activeWsId = computed(() => workspaces.activeId)
const showSidebar = computed(() => !layout.sidebarCollapsed && !!activeWsId.value)
const showEditor = computed(() => {
  if (!layout.editorVisible || !activeWsId.value) return false
  const wsFiles = files.byWorkspace[activeWsId.value]
  return (wsFiles?.openFiles.length ?? 0) > 0 || (wsFiles?.diffTabs.length ?? 0) > 0
})

async function activateWorkspace(id: string) {
  const ws = workspaces.workspaces.find((w) => w.id === id)
  if (!ws || ws.isCategory) return
  terminals.mountWorkspace(id)
  const tstate = terminals.ensure(id)
  if (tstate.tabs.length === 0 && !tstate.started) {
    terminals.createTab(id, {
      shellId: ws?.shellId,
      command: ws?.startupCommand || undefined,
    })
    terminals.setFocusedPane(id, terminals.firstLeafId(id))
  }
  try {
    await files.restoreIfNeeded(id)
  } catch {
    // 单个文件恢复失败不影响整体
  }
  terminals.touchActiveTab(id)
  const g = git.ensure(id)
  void git.refresh(id, g.status != null)
  terminals.acknowledgeVisible(id)
}

async function addWorkspace() {
  try {
    const ws = await workspaces.addFromFolder()
    if (ws) workspaces.setActive(ws.id)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : String(error))
  }
}

function newTabForActive() {
  const id = workspaces.activeId
  if (!id) return
  terminals.createTab(id, { shellId: workspaces.active?.shellId })
  terminals.setFocusedPane(id, terminals.firstLeafId(id))
}

function closeActiveTab() {
  const id = workspaces.activeId
  if (!id) return
  const tab = terminals.activeTab(id)
  if (tab) terminals.closeTab(id, tab.id)
}

function splitFocused(dir: 'row' | 'col') {
  const id = workspaces.activeId
  if (!id) return
  const paneId = terminals.focusedPane[id] || terminals.firstLeafId(id)
  if (!paneId) return
  const newLeaf = terminals.splitPane(id, paneId, dir)
  if (newLeaf) terminals.setFocusedPane(id, newLeaf)
}

function onGlobalKeyDown(event: KeyboardEvent) {
  if (!ready.value) return
  const ctrl = event.ctrlKey || event.metaKey
  if (!ctrl || event.altKey) return
  const key = event.key.toLowerCase()
  if (!event.shiftKey && key === 't') {
    event.preventDefault()
    event.stopPropagation()
    newTabForActive()
  } else if (!event.shiftKey && key === 'w') {
    event.preventDefault()
    event.stopPropagation()
    closeActiveTab()
  } else if (event.shiftKey && event.code === 'Digit5') {
    event.preventDefault()
    event.stopPropagation()
    splitFocused('row')
  } else if (event.shiftKey && (event.code === 'Quote' || key === "'" || key === '"')) {
    event.preventDefault()
    event.stopPropagation()
    splitFocused('col')
  } else if (!event.shiftKey && key === 'b') {
    event.preventDefault()
    event.stopPropagation()
    layout.toggleSidebar()
  } else if (event.shiftKey && key === 'g') {
    event.preventDefault()
    event.stopPropagation()
    layout.sidebarCollapsed = false
    layout.sidebarTab = 'git'
  } else if (!event.shiftKey && key === ',') {
    event.preventDefault()
    event.stopPropagation()
    settingsOpen.value = true
  }
}

let saveWatcherReady = false
let disposeWindowResize: (() => void) | null = null
let closePromptOpen = false
let runningTasksTimer: number | undefined
let pathStatusTimer: number | undefined
let idleReclaimTimer: number | undefined
/** 前端尚未完成初始化时收到的打开目录请求，就绪后再处理。 */
const pendingOpenPaths: string[] = []

/** 打开指定目录为工作空间并切换过去（右键菜单「在燧岚工作台打开」）。 */
async function openPathInWorkspace(path: string) {
  if (!ready.value) {
    pendingOpenPaths.push(path)
    return
  }
  try {
    const ws = await rpc.invoke('workspace.openPath', { path })
    await workspaces.reload()
    workspaces.pathExists[ws.id] = true
    terminals.ensure(ws.id)
    const wasActive = workspaces.activeId === ws.id
    if (!wasActive) workspaces.setActive(ws.id)
    if (wasActive) await activateWorkspace(ws.id)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : String(error))
  }
}

async function onCloseRequested(payload: { runningCount: number }) {
  if (closePromptOpen) return
  closePromptOpen = true
  try {
    await ElMessageBox.confirm(
      `当前有 ${payload.runningCount} 个终端正在运行，关闭后这些终端进程将被终止。确定要关闭吗？`,
      '确认关闭',
      {
        confirmButtonText: '关闭',
        cancelButtonText: '取消',
        type: 'warning',
      },
    )
    await rpc.invoke('window.close', { force: true })
  } catch {
    // 用户取消关闭
  } finally {
    closePromptOpen = false
  }
}

function onWindowFocus() {
  if (workspaces.activeId) terminals.acknowledgeVisible(workspaces.activeId)
  void workspaces.refreshPathStatus()
}

/** 跳转到指定终端窗格（切换工作空间与标签，并聚焦该窗格）。 */
async function jumpToPane(wsId: string, tabId: string, paneId: string) {
  if (!workspaces.workspaces.some((w) => w.id === wsId)) return
  if (workspaces.activeId !== wsId) workspaces.setActive(wsId)
  terminals.setActiveTab(wsId, tabId)
  terminals.setFocusedPane(wsId, paneId)
  await activateWorkspace(wsId)
  terminals.acknowledgePane(paneId)
  await nextTick()
  const pane = document.querySelector<HTMLElement>(
    `.term-pane[data-pane-id="${CSS.escape(paneId)}"]`,
  )
  pane?.querySelector<HTMLElement>('.xterm-helper-textarea')?.focus()
}

/** 点击系统通知后跳转到对应的终端窗格。 */
async function jumpToSession(sessionId: string) {
  const target = terminals.locateSession(sessionId)
  if (!target) return
  await jumpToPane(target.wsId, target.tabId, target.paneId)
}

function jumpToRunningTerminal(payload: { wsId: string; tabId: string; paneId: string }) {
  runningTerminalsOpen.value = false
  void jumpToPane(payload.wsId, payload.tabId, payload.paneId)
}

function openRunningTerminals() {
  runningTerminalsOpen.value = true
  void terminals.refreshRunningTasks()
}

function openResourceMonitor() {
  resourceMonitorOpen.value = true
  void terminals.refreshRunningTasks()
}

function jumpFromResource(payload: { wsId: string; tabId: string; paneId: string }) {
  resourceMonitorOpen.value = false
  void jumpToPane(payload.wsId, payload.tabId, payload.paneId)
}

/** 视口坐标（CSS 像素）所在的终端窗格 id，不在任何终端窗格上时返回空字符串。 */
function terminalPaneAt(x: number, y: number): string {
  const element = document.elementFromPoint(x, y)
  const pane = element?.closest<HTMLElement>('.term-pane')
  return pane?.dataset.paneId ?? ''
}

onMounted(async () => {
  terminals.bindEvents()
  files.bindEvents()
  update.bindEvents()
  void terminals.refreshRunningTasks()
  runningTasksTimer = window.setInterval(() => {
    void terminals.refreshRunningTasks()
  }, 1200)
  idleReclaimTimer = window.setInterval(() => {
    void terminals.reclaimIdleTabs()
  }, 30000)
  pathStatusTimer = window.setInterval(() => {
    void workspaces.refreshPathStatus()
  }, 5000)
  disposeWindowResize = installWindowResize(() => !app.maximized)
  rpc.on('window.stateChanged', ({ maximized }) => {
    app.maximized = maximized
  })
  rpc.on('window.closeRequested', (payload) => {
    void onCloseRequested(payload)
  })
  rpc.on('window.notificationClicked', ({ sessionId }) => {
    if (sessionId) void jumpToSession(sessionId)
  })
  rpc.on('workspace.openRequested', ({ path }) => {
    if (path) void openPathInWorkspace(path)
  })
  // 宿主接管的外部文件拖放：按视口坐标定位终端窗格，悬停高亮并在释放时插入真实路径
  rpc.on('terminal.externalDragOver', ({ x, y }) => {
    terminals.externalDragPaneId = terminalPaneAt(x, y)
  })
  rpc.on('terminal.externalDragLeave', () => {
    terminals.externalDragPaneId = ''
  })
  rpc.on('terminal.filesDropped', ({ paths, x, y }) => {
    terminals.externalDragPaneId = ''
    const paneId = terminalPaneAt(x, y)
    if (!paneId) return
    const text = formatDroppedPaths(paths)
    if (text) insertPaneText(paneId, text)
  })
  window.addEventListener('focus', onWindowFocus)
  window.addEventListener('keydown', onGlobalKeyDown, true)
  layout.applyTheme(layout.theme)
  applyMonacoTheme(layout.theme)
  watch(
    () => layout.theme,
    (theme) => {
      applyDocumentTheme(theme)
      applyMonacoTheme(theme)
    },
  )

  watch(
    () => workspaces.activeId,
    (id) => {
      if (ready.value && id) void activateWorkspace(id)
    },
  )

  try {
    await app.init()
    const notice = app.info?.notice
    if (notice) {
      if (notice.kind === 'updated') {
        ElMessage.success(`已更新到 v${notice.to || app.info?.version || ''}`)
      } else if (notice.kind === 'rollback') {
        ElMessage.warning(`新版本启动失败，已自动回滚到 v${notice.to || notice.from || '上一版本'}`)
      } else {
        ElMessage.success('已回滚到上一版本')
      }
    }
    await workspaces.load()
    const session = await loadSession()
    if (session?.layout) {
      if (typeof session.layout.sidebarWidth === 'number') layout.setSidebarWidth(session.layout.sidebarWidth)
      if (typeof session.layout.editorWidth === 'number') layout.setEditorWidth(session.layout.editorWidth)
      layout.sidebarCollapsed = !!session.layout.sidebarCollapsed
      layout.sidebarTab =
        session.layout.sidebarTab === 'git'
          ? 'git'
          : session.layout.sidebarTab === 'sessions'
            ? 'sessions'
            : session.layout.sidebarTab === 'codex'
              ? 'codex'
              : session.layout.sidebarTab === 'makefile'
                ? 'makefile'
                : session.layout.sidebarTab === 'npm'
                  ? 'npm'
                  : session.layout.sidebarTab === 'history'
                    ? 'history'
                    : session.layout.sidebarTab === 'skills'
                      ? 'skills'
                      : 'files'
      if (typeof session.layout.editorVisible === 'boolean') layout.editorVisible = session.layout.editorVisible
      if (typeof session.layout.wordWrap === 'boolean') layout.setWordWrap(session.layout.wordWrap)
      if (session.layout.theme === 'light' || session.layout.theme === 'dark') layout.applyTheme(session.layout.theme)
    }
    for (const ws of workspaces.workspaces) {
      const wsData = session?.workspaces?.[ws.id]
      terminals.restoreWorkspace(ws.id, wsData?.terminals)
      files.restoreWorkspace(ws.id, wsData?.files)
      terminals.ensure(ws.id)
    }
    const savedActive = session?.activeWorkspaceId
    if (savedActive && workspaces.workspaces.some((w) => w.id === savedActive && !w.isCategory)) {
      workspaces.activeId = savedActive
    }
    ready.value = true
    const startupPath = app.info?.startupPath
    if (startupPath) await openPathInWorkspace(startupPath)
    else if (workspaces.activeId) await activateWorkspace(workspaces.activeId)
    while (pendingOpenPaths.length > 0) {
      const path = pendingOpenPaths.shift()!
      if (path !== startupPath) await openPathInWorkspace(path)
    }

    watch(
      [() => terminals.byWorkspace, () => files.byWorkspace, () => layout.$state, () => workspaces.activeId],
      () => scheduleSessionSave(),
      { deep: true },
    )
    saveWatcherReady = true
    // 启动后静默检查更新，不阻塞界面
    void update.autoCheckOnStartup()
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : String(error))
  }
})

onBeforeUnmount(() => {
  if (runningTasksTimer !== undefined) {
    window.clearInterval(runningTasksTimer)
    runningTasksTimer = undefined
  }
  if (pathStatusTimer !== undefined) {
    window.clearInterval(pathStatusTimer)
    pathStatusTimer = undefined
  }
  if (idleReclaimTimer !== undefined) {
    window.clearInterval(idleReclaimTimer)
    idleReclaimTimer = undefined
  }
  window.removeEventListener('keydown', onGlobalKeyDown, true)
  window.removeEventListener('focus', onWindowFocus)
  disposeWindowResize?.()
  disposeWindowResize = null
  if (saveWatcherReady) void saveSessionNow()
})
</script>

<template>
  <div class="app-shell">
    <TitleBar
      @open-settings="settingsOpen = true"
      @open-terminals="openRunningTerminals"
      @open-resources="openResourceMonitor"
    />
    <div class="app-main">
      <WorkspaceRail />
      <div class="center">
        <template v-if="activeWsId">
          <TerminalWorkspace
            v-for="id in terminals.mounted"
            v-show="id === activeWsId"
            :key="id"
            :workspace-id="id"
          />
        </template>
        <div v-else class="welcome">
          <BrandLogo :size="56" class="welcome-logo" />
          <div class="welcome-title">燧岚工作台</div>
          <div class="welcome-sub">多工作空间 · ConPTY 终端 · 文件预览编辑 · Git 集成</div>
          <button class="welcome-btn" @click="addWorkspace">添加项目文件夹</button>
          <div class="welcome-tip">每个工作空间对应一个项目目录，可同时运行多个终端、Claude Code 与 Codex</div>
        </div>
      </div>

      <template v-if="showEditor">
        <Splitter direction="vertical" @resize="(delta: number) => layout.setEditorWidth(layout.editorWidth - delta)" />
        <div class="editor-wrap" :style="{ width: layout.editorWidth + 'px' }">
          <EditorPanel />
        </div>
      </template>

      <template v-if="showSidebar">
        <Splitter direction="vertical" @resize="(delta: number) => layout.setSidebarWidth(layout.sidebarWidth - delta)" />
        <div class="sidebar-wrap" :style="{ width: layout.sidebarWidth + 'px' }">
          <Sidebar />
        </div>
      </template>
    </div>
    <StatusBar />
    <SettingsDialog v-model="settingsOpen" />
    <RunningTerminalsDialog v-model="runningTerminalsOpen" @jump="jumpToRunningTerminal" />
    <ResourceMonitorDialog v-model="resourceMonitorOpen" @jump="jumpFromResource" />
  </div>
</template>

<style scoped>
.app-shell {
  display: flex;
  flex-direction: column;
  height: 100%;
  width: 100%;
  background: var(--bg-editor);
  overflow: hidden;
}
.app-main {
  flex: 1;
  min-height: 0;
  display: flex;
  overflow: hidden;
}
.sidebar-wrap {
  flex-shrink: 0;
  min-width: 0;
  height: 100%;
  overflow: hidden;
  border-left: 1px solid var(--border);
}
.center {
  flex: 1;
  min-width: 0;
  min-height: 0;
  display: flex;
  position: relative;
  overflow: hidden;
}
.center > * {
  flex: 1;
  min-width: 0;
  min-height: 0;
}
.editor-wrap {
  flex-shrink: 0;
  min-width: 0;
  height: 100%;
  overflow: hidden;
  border-left: 1px solid var(--border);
}
.welcome {
  flex: 1;
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 10px;
  color: var(--text-dim);
}
.welcome-logo {
  margin-bottom: 6px;
}
.welcome-title {
  font-size: 22px;
  font-weight: 600;
  color: var(--text);
}
.welcome-sub {
  font-size: 13px;
  color: var(--text-muted);
}
.welcome-btn {
  margin-top: 14px;
  border: none;
  border-radius: 8px;
  background: var(--btn-primary);
  color: var(--on-accent);
  font-size: 13.5px;
  padding: 9px 22px;
  cursor: pointer;
}
.welcome-btn:hover {
  background: var(--btn-primary-hover);
}
.welcome-tip {
  margin-top: 6px;
  font-size: 12px;
  color: var(--text-muted);
}
</style>
