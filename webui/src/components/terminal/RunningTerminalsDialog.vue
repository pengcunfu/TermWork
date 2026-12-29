<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import {
  useTerminalsStore,
  type ClaudeState,
  type PaneLeaf,
  type PaneNode,
} from '@/stores/terminals'
import { useWorkspacesStore } from '@/stores/workspaces'

const props = defineProps<{ modelValue: boolean }>()
const emit = defineEmits<{
  'update:modelValue': [value: boolean]
  jump: [payload: { wsId: string; tabId: string; paneId: string }]
}>()

const terminals = useTerminalsStore()
const workspaces = useWorkspacesStore()

/** 状态筛选维度；普通终端（没有 Claude 状态上报）归入「运行中」。 */
type StateFilter = 'all' | 'running' | 'attention' | 'done'

const STATE_FILTERS: { key: StateFilter; label: string }[] = [
  { key: 'all', label: '全部' },
  { key: 'running', label: '运行中' },
  { key: 'attention', label: '需要确认' },
  { key: 'done', label: '已完成' },
]

const activeFilter = ref<StateFilter>('all')

// 每次打开回到「全部」，避免上次筛选让列表看起来是空的
watch(
  () => props.modelValue,
  (open) => {
    if (open) activeFilter.value = 'all'
  },
)

interface RunningTerminal {
  key: string
  wsId: string
  wsName: string
  wsPath: string
  wsColor: string
  tabId: string
  tabTitle: string
  paneId: string
  paneTitle: string
  claudeState?: ClaudeState
  claudeMessage?: string
  current: boolean
}

function walkLeaves(node: PaneNode, visit: (leaf: PaneLeaf) => void) {
  if (node.type === 'leaf') {
    visit(node)
  } else {
    walkLeaves(node.first, visit)
    walkLeaves(node.second, visit)
  }
}

const allItems = computed<RunningTerminal[]>(() => {
  const result: RunningTerminal[] = []
  for (const ws of workspaces.workspaces) {
    const state = terminals.byWorkspace[ws.id]
    if (!state) continue
    const activeTabId = terminals.activeTab(ws.id)?.id
    for (const tab of state.tabs) {
      walkLeaves(tab.root, (leaf) => {
        if (leaf.status !== 'running' || !leaf.sessionId) return
        if (!terminals.busySessions[leaf.sessionId]) return
        const shell = workspaces.shells.find((s) => s.id === leaf.shellId)
        result.push({
          key: `${ws.id}:${tab.id}:${leaf.id}`,
          wsId: ws.id,
          wsName: ws.name,
          wsPath: ws.path,
          wsColor: ws.color || 'var(--accent)',
          tabId: tab.id,
          tabTitle: tab.title,
          paneId: leaf.id,
          paneTitle: leaf.title || leaf.command || shell?.name || '终端',
          claudeState: leaf.claudeState,
          claudeMessage: leaf.claudeMessage,
          current: ws.id === workspaces.activeId && tab.id === activeTabId,
        })
      })
    }
  }
  return result
})

function claudeLabel(state: ClaudeState): string {
  switch (state) {
    case 'running':
      return '运行中'
    case 'attention':
      return '需要确认'
    case 'done':
      return '已完成'
  }
}

function itemState(item: RunningTerminal): ClaudeState | undefined {
  return item.claudeState
}

/** 筛选归属：没有状态上报的普通终端按「运行中」算。 */
function itemFilterState(item: RunningTerminal): StateFilter {
  return itemState(item) ?? 'running'
}

const filterCounts = computed<Record<StateFilter, number>>(() => {
  const counts: Record<StateFilter, number> = {
    all: allItems.value.length,
    running: 0,
    attention: 0,
    done: 0,
  }
  for (const item of allItems.value) counts[itemFilterState(item)] += 1
  return counts
})

const items = computed<RunningTerminal[]>(() => {
  if (activeFilter.value === 'all') return allItems.value
  return allItems.value.filter((item) => itemFilterState(item) === activeFilter.value)
})

const activeFilterLabel = computed(
  () => STATE_FILTERS.find((f) => f.key === activeFilter.value)?.label ?? '',
)

function itemMessage(item: RunningTerminal): string | undefined {
  return item.claudeMessage
}

function itemStateLabel(item: RunningTerminal): string {
  const state = itemState(item)
  return state ? claudeLabel(state) : ''
}

function jump(item: RunningTerminal) {
  emit('jump', { wsId: item.wsId, tabId: item.tabId, paneId: item.paneId })
}
</script>

<template>
  <el-dialog
    :model-value="modelValue"
    :title="allItems.length > 0 ? `运行中的终端（${allItems.length}）` : '运行中的终端'"
    width="560px"
    append-to-body
    :close-on-click-modal="true"
    @update:model-value="emit('update:modelValue', $event)"
  >
    <div class="rt-body">
      <div class="seg">
        <button
          v-for="filter in STATE_FILTERS"
          :key="filter.key"
          type="button"
          class="seg-btn"
          :class="{ active: activeFilter === filter.key }"
          @click="activeFilter = filter.key"
        >
          {{ filter.label }}
          <span class="badge">{{ filterCounts[filter.key] }}</span>
        </button>
      </div>
      <div v-if="allItems.length === 0" class="rt-empty">当前没有正在执行任务的终端</div>
      <div v-else-if="items.length === 0" class="rt-empty">没有状态为「{{ activeFilterLabel }}」的终端</div>
      <div v-else class="rt-list">
        <button
          v-for="item in items"
          :key="item.key"
          type="button"
          class="rt-item"
          :class="{ current: item.current }"
          :title="`${item.wsName} · ${item.tabTitle} · ${item.paneTitle}\n${item.wsPath}`"
          @click="jump(item)"
        >
          <span class="rt-dot" :style="{ background: item.wsColor }"></span>
          <div class="rt-main">
            <div class="rt-line">
              <span class="rt-pane ellipsis">{{ item.paneTitle }}</span>
              <span
                v-if="itemState(item)"
                class="rt-chip"
                :class="itemState(item)"
                :title="itemMessage(item) || itemStateLabel(item)"
              >
                {{ itemStateLabel(item) }}
              </span>
              <span v-if="item.current" class="rt-current">当前</span>
            </div>
            <div class="rt-sub">
              <span class="ellipsis">{{ item.wsName }}</span>
              <span class="rt-sep">/</span>
              <span class="ellipsis">{{ item.tabTitle }}</span>
            </div>
          </div>
          <span class="rt-go">跳转</span>
        </button>
      </div>
    </div>
    <template #footer>
      <button type="button" class="dialog-btn" @click="emit('update:modelValue', false)">关闭</button>
    </template>
  </el-dialog>
</template>

<style scoped>
.rt-body {
  display: flex;
  flex-direction: column;
  max-height: 60vh;
  min-height: 80px;
}
.seg {
  display: flex;
  align-items: center;
  gap: 2px;
  margin-bottom: 8px;
  flex-shrink: 0;
}
.seg-btn {
  flex: 1;
  height: 26px;
  padding: 0 8px;
  border: 1px solid transparent;
  border-radius: 6px;
  background: transparent;
  color: var(--text-dim);
  font-family: inherit;
  font-size: 12px;
  cursor: pointer;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 5px;
  transition: background 0.12s ease, border-color 0.12s ease, color 0.12s ease;
}
.seg-btn:hover {
  background: var(--bg-hover);
  color: var(--text);
}
.seg-btn.active {
  background: var(--bg-panel-2);
  border-color: var(--border-strong);
  color: var(--text);
}
.badge {
  background: var(--bg-active);
  color: var(--text-muted);
  border-radius: 8px;
  font-size: 10.5px;
  padding: 0 6px;
  line-height: 15px;
}
.seg-btn.active .badge {
  color: var(--text);
}
.rt-empty {
  padding: 34px 12px;
  text-align: center;
  font-size: 12.5px;
  color: var(--text-muted);
}
.rt-list {
  display: flex;
  flex-direction: column;
  gap: 6px;
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  padding-right: 2px;
}
.rt-item {
  display: flex;
  align-items: center;
  gap: 10px;
  width: 100%;
  padding: 9px 12px;
  border-radius: 8px;
  border: 1px solid var(--border-subtle);
  background: var(--bg-panel-2);
  color: var(--text);
  font-family: inherit;
  text-align: left;
  cursor: pointer;
  transition: background 0.12s ease, border-color 0.12s ease;
}
.rt-item:hover {
  background: var(--bg-hover);
  border-color: var(--border-strong);
}
.rt-item.current {
  border-color: var(--accent-border);
  background: var(--accent-soft);
}
.rt-dot {
  width: 9px;
  height: 9px;
  border-radius: 50%;
  flex-shrink: 0;
}
.rt-main {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 3px;
}
.rt-line {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
}
.rt-pane {
  font-size: 13px;
  font-weight: 500;
  min-width: 0;
}
.rt-chip {
  font-size: 10.5px;
  line-height: 1;
  padding: 2px 6px;
  border-radius: 4px;
  flex-shrink: 0;
  background: var(--bg-active);
  color: var(--text-dim);
}
.rt-chip.running {
  color: var(--icon-blue);
  background: rgba(79, 156, 249, 0.16);
}
.rt-chip.attention {
  color: var(--yellow);
  background: var(--warn-bg);
}
.rt-chip.done {
  color: var(--green);
  background: rgba(115, 201, 145, 0.16);
}
.rt-current {
  font-size: 10.5px;
  line-height: 1;
  padding: 2px 6px;
  border-radius: 4px;
  flex-shrink: 0;
  color: var(--accent-text);
  background: var(--accent-soft);
}
.rt-sub {
  display: flex;
  align-items: center;
  gap: 5px;
  min-width: 0;
  font-size: 11.5px;
  color: var(--text-muted);
}
.rt-sub .ellipsis {
  min-width: 0;
}
.rt-sep {
  flex-shrink: 0;
  opacity: 0.6;
}
.rt-go {
  flex-shrink: 0;
  font-size: 11.5px;
  color: var(--accent-text);
  opacity: 0;
  transition: opacity 0.12s ease;
}
.rt-item:hover .rt-go,
.rt-item.current .rt-go {
  opacity: 1;
}
.dialog-btn {
  height: 30px;
  padding: 0 16px;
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
</style>
