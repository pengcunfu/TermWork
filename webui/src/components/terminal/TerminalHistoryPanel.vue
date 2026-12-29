<script setup lang="ts">
import { computed } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { useTerminalHistoryStore, type TerminalHistoryEntry } from '@/stores/terminalHistory'
import { useTerminalsStore } from '@/stores/terminals'
import { useWorkspacesStore } from '@/stores/workspaces'
import { formatRelativeTime } from '@/utils/format'

const props = defineProps<{ workspaceId: string }>()

const history = useTerminalHistoryStore()
const terminals = useTerminalsStore()
const workspaces = useWorkspacesStore()

/** 当前工作空间的历史终端排在前面，其余按回收时间倒序。 */
const entries = computed(() => {
  const current = props.workspaceId
  return [...history.entries].sort((a, b) => {
    const aCurrent = a.workspaceId === current ? 0 : 1
    const bCurrent = b.workspaceId === current ? 0 : 1
    if (aCurrent !== bCurrent) return aCurrent - bCurrent
    return b.reclaimedAt - a.reclaimedAt
  })
})

function workspaceExists(entry: TerminalHistoryEntry): boolean {
  return workspaces.workspaces.some((w) => w.id === entry.workspaceId && !w.isCategory)
}

function workspaceLabel(entry: TerminalHistoryEntry): string {
  const ws = workspaces.workspaces.find((w) => w.id === entry.workspaceId)
  return ws?.name || entry.workspaceName || '未知工作空间'
}

function reclaimedText(entry: TerminalHistoryEntry): string {
  return formatRelativeTime(new Date(entry.reclaimedAt).toISOString())
}

function restore(entry: TerminalHistoryEntry) {
  if (!workspaceExists(entry)) {
    ElMessage.warning('该终端所属的工作空间已被移除，无法恢复')
    return
  }
  terminals.restoreHistoryEntry(entry)
  terminals.mountWorkspace(entry.workspaceId)
  history.remove(entry.id)
  if (workspaces.activeId !== entry.workspaceId) {
    workspaces.setActive(entry.workspaceId)
  }
  ElMessage.success(`已恢复终端「${entry.title}」`)
}

function remove(entry: TerminalHistoryEntry) {
  history.remove(entry.id)
}

async function clearAll() {
  if (history.entries.length === 0) return
  try {
    await ElMessageBox.confirm(
      `清空全部 ${history.entries.length} 条历史终端记录？清空后无法再恢复这些终端。`,
      '清空历史终端',
      { confirmButtonText: '清空', cancelButtonText: '取消', type: 'warning' },
    )
  } catch {
    return
  }
  history.clear()
}
</script>

<template>
  <div class="history-panel">
    <div class="history-header">
      <span class="history-title">历史终端</span>
      <span class="total-badge">{{ entries.length }}</span>
      <span class="spacer"></span>
      <button
        class="icon-btn"
        title="清空历史终端"
        :disabled="entries.length === 0"
        @click="clearAll"
      >
        <svg width="13" height="13" viewBox="0 0 14 14">
          <path
            d="M3 4h8M5.5 4V2.8h3V4M4.2 4l.5 7.2h4.6l.5-7.2M6 6v3.4M8 6v3.4"
            fill="none"
            stroke="currentColor"
            stroke-width="1.2"
            stroke-linecap="round"
            stroke-linejoin="round"
          />
        </svg>
      </button>
    </div>

    <div class="history-tip">
      超过设定时间未查看且没有任务运行的终端会自动回收到这里，点击即可恢复；Claude / Codex 终端会接回原会话。
    </div>

    <div class="history-body">
      <div v-if="entries.length === 0" class="history-empty">
        <div class="empty-title">暂无历史终端</div>
        <div class="empty-tip">
          回收后的终端会保留在这里。可在「设置 → 终端」中调整空闲回收时间或关闭自动回收。
        </div>
      </div>

      <div
        v-for="entry in entries"
        :key="entry.id"
        class="history-card"
        :class="{ missing: !workspaceExists(entry) }"
        @click="restore(entry)"
      >
        <div class="card-title-row">
          <span class="card-title" :title="entry.title">{{ entry.title }}</span>
          <span v-if="entry.agentKind" class="agent-tag" :class="entry.agentKind">
            {{ entry.agentKind === 'claude' ? 'Claude' : 'Codex' }}
          </span>
        </div>
        <div class="card-meta">
          <span class="meta-ws" :title="workspaceLabel(entry)">{{ workspaceLabel(entry) }}</span>
          <span v-if="entry.paneCount > 1" class="meta-item">{{ entry.paneCount }} 个窗格</span>
          <span class="spacer"></span>
          <span class="meta-item" :title="`回收于 ${new Date(entry.reclaimedAt).toLocaleString('zh-CN', { hour12: false })}`">
            {{ reclaimedText(entry) }}回收
          </span>
        </div>
        <div class="card-actions">
          <button
            class="act-btn primary"
            :disabled="!workspaceExists(entry)"
            :title="workspaceExists(entry) ? '恢复该终端' : '所属工作空间已被移除，无法恢复'"
            @click.stop="restore(entry)"
          >
            <svg width="11" height="11" viewBox="0 0 12 12">
              <path
                d="M2.5 6a3.5 3.5 0 1 0 1-2.5M2.5 2v2h2"
                fill="none"
                stroke="currentColor"
                stroke-width="1.2"
                stroke-linecap="round"
                stroke-linejoin="round"
              />
            </svg>
            {{ workspaceExists(entry) ? '恢复' : '工作空间已移除' }}
          </button>
          <span class="spacer"></span>
          <button class="act-btn icon danger" title="删除这条记录" @click.stop="remove(entry)">
            <svg width="12" height="12" viewBox="0 0 12 12">
              <path
                d="M2.5 3.5h7M5 3.5V2.5h2v1M3.5 3.5l.4 6h4.2l.4-6M5 5.5v2.5M7 5.5v2.5"
                fill="none"
                stroke="currentColor"
                stroke-linecap="round"
              />
            </svg>
          </button>
        </div>
      </div>
    </div>
  </div>
</template>

<style scoped>
.history-panel {
  display: flex;
  flex-direction: column;
  height: 100%;
  min-height: 0;
  background: var(--bg-sidebar);
}
.history-header {
  height: 32px;
  flex-shrink: 0;
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 0 6px 0 10px;
  border-bottom: 1px solid var(--border-subtle);
}
.history-title {
  font-size: 12px;
  font-weight: 600;
  color: var(--text-dim);
  letter-spacing: 0.3px;
}
.total-badge {
  background: var(--bg-panel-2);
  color: var(--text-muted);
  border-radius: 8px;
  font-size: 10.5px;
  padding: 0 6px;
  line-height: 15px;
}
.spacer {
  flex: 1;
}
.icon-btn {
  width: 24px;
  height: 24px;
  padding: 0;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  border: none;
  border-radius: 5px;
  background: transparent;
  color: var(--text-muted);
  cursor: pointer;
}
.icon-btn:hover:not(:disabled) {
  background: var(--bg-hover);
  color: var(--text);
}
.icon-btn:disabled {
  opacity: 0.4;
  cursor: default;
}
.history-tip {
  flex-shrink: 0;
  padding: 7px 10px;
  font-size: 11px;
  line-height: 1.55;
  color: var(--text-muted);
  border-bottom: 1px solid var(--border-subtle);
}
.history-body {
  flex: 1;
  min-height: 0;
  overflow: auto;
  padding: 8px;
  display: flex;
  flex-direction: column;
  gap: 6px;
}
.history-empty {
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 6px;
  padding: 28px 12px;
  text-align: center;
}
.empty-title {
  font-size: 12.5px;
  color: var(--text-dim);
  font-weight: 500;
}
.empty-tip {
  font-size: 11.5px;
  color: var(--text-muted);
  line-height: 1.6;
}
.history-card {
  border: 1px solid var(--border-subtle);
  border-radius: 8px;
  background: var(--bg-panel-2);
  padding: 8px 9px 6px;
  cursor: pointer;
  transition: border-color 0.12s, background 0.12s;
}
.history-card:hover {
  border-color: var(--border-strong);
  background: var(--bg-hover);
}
.history-card.missing {
  cursor: default;
  opacity: 0.75;
}
.history-card.missing:hover {
  border-color: var(--border-subtle);
  background: var(--bg-panel-2);
}
.card-title-row {
  display: flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
}
.card-title {
  flex: 1;
  min-width: 0;
  font-size: 12.5px;
  font-weight: 500;
  color: var(--text);
  line-height: 1.4;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.agent-tag {
  flex-shrink: 0;
  border-radius: 4px;
  padding: 0 5px;
  line-height: 15px;
  font-size: 10px;
  border: 1px solid transparent;
}
.agent-tag.claude {
  color: var(--icon-purple);
  background: rgba(194, 151, 255, 0.12);
  border-color: rgba(194, 151, 255, 0.3);
}
.agent-tag.codex {
  color: var(--green);
  background: rgba(115, 201, 145, 0.12);
  border-color: rgba(115, 201, 145, 0.3);
}
html[data-theme='light'] .agent-tag.claude {
  color: rgba(109, 40, 217, 1);
  background: rgba(109, 40, 217, 0.12);
  border-color: rgba(109, 40, 217, 0.4);
}
html[data-theme='light'] .agent-tag.codex {
  color: rgba(20, 108, 46, 1);
  background: rgba(20, 108, 46, 0.12);
  border-color: rgba(20, 108, 46, 0.4);
}
.card-meta {
  margin-top: 5px;
  display: flex;
  align-items: center;
  gap: 7px;
  font-size: 11px;
  color: var(--text-muted);
  min-width: 0;
}
.meta-ws {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  color: var(--text-dim);
}
.meta-item {
  flex-shrink: 0;
  white-space: nowrap;
}
.card-actions {
  margin-top: 6px;
  display: flex;
  align-items: center;
  gap: 3px;
  border-top: 1px solid var(--border-subtle);
  padding-top: 5px;
}
.act-btn {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  height: 22px;
  padding: 0 7px;
  border: 1px solid transparent;
  border-radius: 5px;
  background: transparent;
  color: var(--text-dim);
  font-size: 11.5px;
  cursor: pointer;
}
.act-btn:hover:not(:disabled) {
  background: var(--bg-active);
  color: var(--text);
}
.act-btn.primary {
  color: var(--accent-hover);
  border-color: var(--accent-border);
  background: var(--accent-soft);
  font-weight: 500;
}
.act-btn.primary:hover:not(:disabled) {
  background: var(--accent);
  color: var(--on-accent);
}
.act-btn.icon {
  width: 24px;
  padding: 0;
  justify-content: center;
}
.act-btn.danger:hover:not(:disabled) {
  background: var(--danger-soft);
  color: var(--red-text);
}
.act-btn:disabled {
  opacity: 0.5;
  cursor: default;
}
.act-btn:disabled:hover {
  background: transparent;
  color: var(--text-dim);
}
</style>
