<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { ElMessageBox } from 'element-plus'
import {
  agentKindOfNode,
  claudeStateOfNode,
  codexStateOfNode,
  useTerminalsStore,
  type ClaudeState,
  type PaneNode,
  type TerminalTab,
} from '@/stores/terminals'
import { useWorkspacesStore } from '@/stores/workspaces'
import SplitTree from './SplitTree.vue'
import ContextMenu from '@/components/common/ContextMenu.vue'
import ClaudeIcon from '@/components/common/ClaudeIcon.vue'
import CodexIcon from '@/components/common/CodexIcon.vue'

const props = defineProps<{ workspaceId: string }>()

const terminals = useTerminalsStore()
const workspaces = useWorkspacesStore()
const tabMenu = ref<{ x: number; y: number; tab: TerminalTab } | null>(null)
const dragTabId = ref('')
const dropIndicator = ref<{ id: string; side: 'before' | 'after' } | null>(null)

const state = computed(() => terminals.byWorkspace[props.workspaceId])
const tabs = computed(() => state.value?.tabs ?? [])
const activeTab = computed(() => {
  const list = tabs.value
  if (list.length === 0) return undefined
  return list.find((t) => t.id === state.value?.activeTabId) ?? list[0]
})
const focusedPaneId = computed(() => {
  const stored = terminals.focusedPane[props.workspaceId]
  const tab = activeTab.value
  if (!tab) return ''
  let exists = false
  const walk = (node: PaneNode | undefined) => {
    if (!node) return
    if (node.type === 'leaf') {
      if (node.id === stored) exists = true
    } else {
      walk(node.first)
      walk(node.second)
    }
  }
  walk(tab.root)
  return exists && stored ? stored : terminals.firstLeafId(props.workspaceId)
})

function focusPane(paneId: string) {
  terminals.setFocusedPane(props.workspaceId, paneId)
  terminals.acknowledgePane(paneId)
}

function selectTab(tabId: string) {
  terminals.setActiveTab(props.workspaceId, tabId)
  terminals.setFocusedPane(props.workspaceId, terminals.firstLeafId(props.workspaceId))
  terminals.acknowledgeVisible(props.workspaceId)
}

const stateRank: Record<ClaudeState, number> = { attention: 3, running: 2, done: 1 }

function tabAgentStatus(tab: TerminalTab): { kind: 'claude' | 'codex'; state: ClaudeState } | undefined {
  const claude = claudeStateOfNode(tab.root)
  const codex = codexStateOfNode(tab.root)
  if (!claude && !codex) return undefined
  if (claude && codex) {
    return stateRank[codex] > stateRank[claude]
      ? { kind: 'codex', state: codex }
      : { kind: 'claude', state: claude }
  }
  return claude ? { kind: 'claude', state: claude } : { kind: 'codex', state: codex! }
}

function tabClaudeState(tab: TerminalTab) {
  return tabAgentStatus(tab)?.state
}

function tabClaudeLabel(tab: TerminalTab): string {
  const status = tabAgentStatus(tab)
  if (!status) return ''
  const name = status.kind === 'claude' ? 'Claude Code' : 'Codex'
  switch (status.state) {
    case 'running':
      return `${name} 运行中`
    case 'attention':
      return `${name} 需要确认`
    case 'done':
      return `${name} 运行完成`
    default:
      return ''
  }
}

function tabDotClass(tab: TerminalTab) {
  const state = tabClaudeState(tab)
  if (state) return `claude-${state}`
  return tab.root.type === 'leaf' && tab.root.status === 'running' ? 'running' : ''
}

/** 标签是否运行 AI 助手：用于给标签加不同的背景色，区分普通命令终端。 */
function tabAgentKind(tab: TerminalTab) {
  return agentKindOfNode(tab.root)
}

function tabAgentClass(tab: TerminalTab) {
  const kind = tabAgentKind(tab)
  return kind ? `agent-${kind}` : ''
}

function newTab(shellId?: string) {
  const ws = workspaces.active
  terminals.createTab(props.workspaceId, { shellId: shellId || ws?.shellId })
  terminals.setFocusedPane(props.workspaceId, terminals.firstLeafId(props.workspaceId))
}

function newClaudeTab() {
  terminals.createTab(props.workspaceId, { command: 'claude', title: 'Claude' })
  terminals.setFocusedPane(props.workspaceId, terminals.firstLeafId(props.workspaceId))
}

function newCodexTab() {
  terminals.createTab(props.workspaceId, { command: 'codex', title: 'Codex' })
  terminals.setFocusedPane(props.workspaceId, terminals.firstLeafId(props.workspaceId))
}

function onSplit(payload: { paneId: string; dir: 'row' | 'col' }) {
  const newLeafId = terminals.splitPane(props.workspaceId, payload.paneId, payload.dir)
  if (newLeafId) focusPane(newLeafId)
}

function openTabMenu(event: MouseEvent, tab: TerminalTab) {
  tabMenu.value = { x: event.clientX, y: event.clientY, tab }
}

function closeTabMenu() {
  tabMenu.value = null
}

async function renameTab(tab: TerminalTab) {
  try {
    const result = await ElMessageBox.prompt('终端标签名称', '重命名标签', {
      inputValue: tab.title,
      confirmButtonText: '保存',
      cancelButtonText: '取消',
      inputValidator: (value: string) => (value ?? '').trim().length > 0 || '名称不能为空',
    })
    terminals.renameTab(props.workspaceId, tab.id, result.value)
  } catch {
    // 取消
  }
}

function cloneTab(tab: TerminalTab) {
  const id = terminals.duplicateTab(props.workspaceId, tab.id)
  if (id) terminals.setFocusedPane(props.workspaceId, terminals.firstLeafId(props.workspaceId))
}

const tabMenuItems = computed(() => {
  const current = tabMenu.value
  if (!current) return []
  const list = tabs.value
  const index = list.findIndex((t) => t.id === current.tab.id)
  const idleCount = list.filter((t) => !terminals.isTabActive(props.workspaceId, t.id)).length
  return [
    { label: '重命名标签', action: () => void renameTab(current.tab) },
    { label: '复制标签', action: () => cloneTab(current.tab) },
    { separator: true },
    { label: '关闭标签', action: () => terminals.closeTab(props.workspaceId, current.tab.id) },
    {
      label: '关闭其他标签',
      disabled: list.length <= 1,
      action: () => terminals.closeOtherTabs(props.workspaceId, current.tab.id),
    },
    {
      label: '关闭右侧标签',
      disabled: index >= list.length - 1,
      action: () => terminals.closeTabsToRight(props.workspaceId, current.tab.id),
    },
    {
      label: '关闭左侧标签',
      disabled: index <= 0,
      action: () => terminals.closeTabsToLeft(props.workspaceId, current.tab.id),
    },
    { label: '关闭所有标签', action: () => terminals.closeAllTabs(props.workspaceId) },
    { separator: true },
    {
      label: '关闭未运行的标签',
      disabled: idleCount === 0,
      action: () => void terminals.closeIdleTabs(props.workspaceId),
    },
  ]
})

function onTabDragStart(event: DragEvent, tab: TerminalTab) {
  dragTabId.value = tab.id
  if (event.dataTransfer) {
    event.dataTransfer.effectAllowed = 'move'
    event.dataTransfer.setData('text/plain', tab.title)
  }
}

function onTabDragOver(event: DragEvent, tab: TerminalTab) {
  if (!dragTabId.value || dragTabId.value === tab.id) return
  event.preventDefault()
  if (event.dataTransfer) event.dataTransfer.dropEffect = 'move'
  const rect = (event.currentTarget as HTMLElement).getBoundingClientRect()
  const side = event.clientX < rect.left + rect.width / 2 ? 'before' : 'after'
  if (!dropIndicator.value || dropIndicator.value.id !== tab.id || dropIndicator.value.side !== side) {
    dropIndicator.value = { id: tab.id, side }
  }
}

function onTabDrop(event: DragEvent, tab: TerminalTab) {
  event.preventDefault()
  const srcId = dragTabId.value
  const indicator = dropIndicator.value
  dragTabId.value = ''
  dropIndicator.value = null
  if (!srcId || srcId === tab.id) return
  const list = tabs.value
  const srcIndex = list.findIndex((t) => t.id === srcId)
  const targetIndex = list.findIndex((t) => t.id === tab.id)
  if (srcIndex < 0 || targetIndex < 0) return
  let finalIndex = indicator?.side === 'after' ? targetIndex + 1 : targetIndex
  if (srcIndex < finalIndex) finalIndex--
  if (finalIndex !== srcIndex) terminals.moveTab(props.workspaceId, srcId, finalIndex)
}

function onTabDragEnd() {
  dragTabId.value = ''
  dropIndicator.value = null
}

function tabDropClass(tabId: string): string {
  const indicator = dropIndicator.value
  return indicator && indicator.id === tabId ? `drop-${indicator.side}` : ''
}

function shellName(shellId?: string) {
  return workspaces.shells.find((s) => s.id === shellId)?.name ?? '终端'
}

const tabsEl = ref<HTMLElement | null>(null)

// 标签过多超出宽度时，鼠标滚轮横向滚动标签栏
function onTabsWheel(event: WheelEvent) {
  const el = tabsEl.value
  if (!el) return
  const delta = Math.abs(event.deltaX) > Math.abs(event.deltaY) ? event.deltaX : event.deltaY
  if (delta === 0) return
  const max = el.scrollWidth - el.clientWidth
  if (max <= 0) return
  event.preventDefault()
  el.scrollLeft += delta
}

// 记录标签最后查看时间：切换标签 / 切换工作空间以及停留查看期间持续刷新，
// 空闲回收只回收超过设定时间没有被查看的标签
let touchTimer = 0
function touchVisibleTab() {
  if (workspaces.activeId !== props.workspaceId) return
  const tab = activeTab.value
  if (tab) terminals.touchTab(props.workspaceId, tab.id)
}
watch(
  () => [workspaces.activeId, activeTab.value?.id, tabs.value.length] as const,
  () => touchVisibleTab(),
  { immediate: true },
)
onMounted(() => {
  touchTimer = window.setInterval(touchVisibleTab, 20000)
})
onBeforeUnmount(() => {
  if (touchTimer) window.clearInterval(touchTimer)
})

// 切换标签 / 关闭标签后，让激活标签滚入可视区
watch(
  () => activeTab.value?.id,
  (id) => {
    if (!id) return
    void nextTick(() => {
      const el = tabsEl.value?.querySelector<HTMLElement>(`[data-tab-id="${id}"]`)
      el?.scrollIntoView({ block: 'nearest', inline: 'nearest' })
    })
  },
  { immediate: true },
)

</script>

<template>
  <div class="term-ws">
    <div class="tab-bar">
      <div ref="tabsEl" class="tabs" @wheel="onTabsWheel">
        <div
          v-for="tab in tabs"
          :key="tab.id"
          class="tab"
          :data-tab-id="tab.id"
          :class="[
            { active: tab.id === activeTab?.id, dragging: dragTabId === tab.id },
            tabDropClass(tab.id),
            tabAgentClass(tab),
          ]"
          :title="tabClaudeLabel(tab) ? `${tab.title} · ${tabClaudeLabel(tab)}` : tab.title"
          draggable="true"
          @click="selectTab(tab.id)"
          @mousedown.middle.prevent="terminals.closeTab(workspaceId, tab.id)"
          @contextmenu.prevent="openTabMenu($event, tab)"
          @dragstart="onTabDragStart($event, tab)"
          @dragover="onTabDragOver($event, tab)"
          @drop="onTabDrop($event, tab)"
          @dragend="onTabDragEnd"
        >
          <span class="tab-dot" :class="tabDotClass(tab)"></span>
          <span class="tab-title ellipsis">{{ tab.title }}</span>
          <button class="tab-close" title="关闭标签" @click.stop="terminals.closeTab(workspaceId, tab.id)">
            <svg width="10" height="10" viewBox="0 0 10 10">
              <path d="M1.5 1.5l7 7M8.5 1.5l-7 7" stroke="currentColor" stroke-width="1.2" />
            </svg>
          </button>
        </div>
      </div>
      <div class="tab-actions">
        <button class="icon-btn" title="新建终端标签 (Ctrl+T)" @click="newTab()">
          <svg width="14" height="14" viewBox="0 0 14 14">
            <path d="M7 2v10M2 7h10" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" />
          </svg>
        </button>
        <button class="claude-btn" title="新建 Claude Code 终端" aria-label="新建 Claude Code 终端" @click="newClaudeTab()">
          <ClaudeIcon :size="14" />
        </button>
        <button class="codex-btn" title="新建 Codex 终端" aria-label="新建 Codex 终端" @click="newCodexTab()">
          <CodexIcon :size="14" />
        </button>
        <el-dropdown trigger="click" @command="(cmd: string) => newTab(cmd)">
          <button class="icon-btn" title="按 Shell 新建终端">
            <svg width="12" height="12" viewBox="0 0 12 12">
              <path d="M2.5 4.5L6 8l3.5-3.5" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" />
            </svg>
          </button>
          <template #dropdown>
            <el-dropdown-menu>
              <el-dropdown-item v-for="s in workspaces.availableShells" :key="s.id" :command="s.id">
                {{ s.name }}
              </el-dropdown-item>
            </el-dropdown-menu>
          </template>
        </el-dropdown>
      </div>
    </div>

    <div class="term-body">
      <template v-if="tabs.length > 0">
        <div v-for="tab in tabs" v-show="tab.id === activeTab?.id" :key="tab.id" class="tab-pane">
          <SplitTree
            :workspace-id="workspaceId"
            :node="tab.root"
            :focused-pane-id="focusedPaneId"
            @focus="focusPane"
            @split="onSplit"
          />
        </div>
      </template>
      <div v-else class="term-empty">
        <div class="empty-logo">
          <svg width="44" height="44" viewBox="0 0 44 44">
            <rect x="4" y="8" width="36" height="28" rx="5" fill="none" stroke="var(--border-strong)" stroke-width="2" />
            <path d="M12 18l6 5-6 5M23 28h9" fill="none" stroke="var(--accent)" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round" />
          </svg>
        </div>
        <div class="empty-title">还没有终端</div>
        <div class="empty-actions">
          <button class="btn primary" @click="newTab()">新建终端（{{ shellName(workspaces.active?.shellId) }}）</button>
          <button class="btn" @click="newClaudeTab()"><ClaudeIcon :size="14" class="btn-icon" />启动 Claude Code</button>
          <button class="btn" @click="newCodexTab()"><CodexIcon :size="14" class="btn-icon" />启动 Codex</button>
        </div>
        <div class="empty-tip">工作目录：{{ workspaces.active?.path }}</div>
      </div>
    </div>
    <ContextMenu
      v-if="tabMenu"
      :x="tabMenu.x"
      :y="tabMenu.y"
      :items="tabMenuItems"
      @close="closeTabMenu"
    />
  </div>
</template>

<style scoped>
.term-ws {
  display: flex;
  flex-direction: column;
  width: 100%;
  height: 100%;
  min-width: 0;
  min-height: 0;
  background: var(--bg-editor);
}
.tab-bar {
  height: 34px;
  flex-shrink: 0;
  display: flex;
  align-items: stretch;
  background: var(--bg-tab-bar);
  border-bottom: 1px solid var(--border-subtle);
}
.tabs {
  display: flex;
  align-items: stretch;
  overflow-x: auto;
  overflow-y: hidden;
  flex: 1;
  min-width: 0;
  scrollbar-width: none;
}
.tabs::-webkit-scrollbar {
  display: none;
}
.tab {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 0 8px 0 12px;
  min-width: 96px;
  max-width: 200px;
  border-right: 1px solid var(--border-subtle);
  color: var(--tab-inactive-text);
  font-size: 12px;
  cursor: pointer;
  position: relative;
  flex-shrink: 0;
}
.tab:hover {
  background: var(--bg-hover);
}
.tab.dragging {
  opacity: 0.5;
}
.tab.drop-before {
  box-shadow: inset 2px 0 0 var(--accent);
}
.tab.drop-after {
  box-shadow: inset -2px 0 0 var(--accent);
}
.tab.active {
  background: var(--bg-editor);
  color: var(--text);
}
/* AI 助手标签背景色：Claude Code 紫色，Codex 绿色，与普通终端标签区分 */
.tab.agent-claude {
  background: rgba(163, 113, 247, 0.12);
}
.tab.agent-claude:hover {
  background: rgba(163, 113, 247, 0.2);
}
.tab.agent-claude.active {
  background: rgba(163, 113, 247, 0.24);
}
.tab.agent-codex {
  background: rgba(115, 201, 145, 0.1);
}
.tab.agent-codex:hover {
  background: rgba(115, 201, 145, 0.18);
}
.tab.agent-codex.active {
  background: rgba(115, 201, 145, 0.22);
}
html[data-theme='light'] .tab.agent-claude {
  background: rgba(91, 33, 182, 0.08);
}
html[data-theme='light'] .tab.agent-claude:hover {
  background: rgba(91, 33, 182, 0.14);
}
html[data-theme='light'] .tab.agent-claude.active {
  background: rgba(91, 33, 182, 0.18);
}
html[data-theme='light'] .tab.agent-codex {
  background: rgba(20, 108, 46, 0.08);
}
html[data-theme='light'] .tab.agent-codex:hover {
  background: rgba(20, 108, 46, 0.14);
}
html[data-theme='light'] .tab.agent-codex.active {
  background: rgba(20, 108, 46, 0.18);
}
.tab-dot {
  width: 6px;
  height: 6px;
  border-radius: 50%;
  background: var(--text-muted);
  flex-shrink: 0;
}
.tab-dot.running {
  background: var(--green);
}
.tab-dot.claude-running {
  background: var(--icon-blue);
  animation: tab-dot-pulse 1.1s ease-in-out infinite;
}
.tab-dot.claude-attention {
  background: var(--yellow);
  animation: tab-dot-pulse 0.9s ease-in-out infinite;
}
.tab-dot.claude-done {
  background: var(--green);
}
@keyframes tab-dot-pulse {
  0%,
  100% {
    opacity: 1;
    transform: scale(1);
  }
  50% {
    opacity: 0.35;
    transform: scale(0.7);
  }
}
.tab-title {
  flex: 1;
  min-width: 0;
}
.tab-close {
  width: 18px;
  height: 18px;
  border: none;
  border-radius: 4px;
  background: transparent;
  color: var(--text-muted);
  display: inline-flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
  padding: 0;
  flex-shrink: 0;
}
.tab-close:hover {
  background: var(--bg-active);
  color: var(--text);
}
.tab-actions {
  display: flex;
  align-items: center;
  gap: 2px;
  padding: 0 6px;
  flex-shrink: 0;
}
.claude-btn {
  width: 26px;
  height: 24px;
  padding: 0;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  border-radius: 6px;
  border: 1px solid rgba(163, 113, 247, 0.45);
  background: rgba(163, 113, 247, 0.12);
  color: var(--purple);
  cursor: pointer;
  margin: 0 2px;
}
.claude-btn:hover {
  background: rgba(163, 113, 247, 0.24);
}
/* 浅色主题下加深 Claude 按钮配色 */
html[data-theme='light'] .claude-btn {
  border-color: rgba(91, 33, 182, 0.55);
  background: rgba(91, 33, 182, 0.14);
}
html[data-theme='light'] .claude-btn:hover {
  background: rgba(91, 33, 182, 0.26);
}
.codex-btn {
  width: 26px;
  height: 24px;
  padding: 0;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  border-radius: 6px;
  border: 1px solid rgba(115, 201, 145, 0.45);
  background: rgba(115, 201, 145, 0.12);
  color: var(--green);
  cursor: pointer;
  margin: 0 2px;
}
.codex-btn:hover {
  background: rgba(115, 201, 145, 0.24);
}
html[data-theme='light'] .codex-btn {
  border-color: rgba(20, 108, 46, 0.55);
  background: rgba(20, 108, 46, 0.14);
  color: rgba(20, 108, 46, 1);
}
html[data-theme='light'] .codex-btn:hover {
  background: rgba(20, 108, 46, 0.26);
}
html[data-theme='light'] .tab-actions {
  opacity: 0.75;
}
.term-body {
  position: relative;
  flex: 1;
  min-height: 0;
  min-width: 0;
}
.tab-pane {
  position: absolute;
  inset: 0;
  display: flex;
}
.term-empty {
  height: 100%;
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 10px;
  color: var(--text-muted);
}
.empty-logo {
  margin-bottom: 4px;
}
.empty-title {
  font-size: 15px;
  color: var(--text-dim);
  font-weight: 500;
}
.empty-actions {
  display: flex;
  gap: 10px;
  margin-top: 4px;
}
.empty-tip {
  font-size: 12px;
  margin-top: 8px;
  max-width: 70%;
  text-align: center;
  word-break: break-all;
}
.btn {
  border: 1px solid var(--border-strong);
  background: var(--bg-panel-2);
  color: var(--text);
  border-radius: 7px;
  padding: 7px 14px;
  font-size: 12.5px;
  cursor: pointer;
  display: inline-flex;
  align-items: center;
  gap: 6px;
}
.btn-icon {
  flex-shrink: 0;
}
.btn:hover {
  background: var(--bg-hover);
}
.btn.primary {
  background: var(--btn-primary);
  border-color: var(--btn-primary);
  color: var(--on-accent);
}
.btn.primary:hover {
  background: var(--btn-primary-hover);
}
</style>
