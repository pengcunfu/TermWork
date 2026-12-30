<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { useClaudeSessionsStore } from '@/stores/claudeSessions'
import { useTerminalsStore, type PaneNode } from '@/stores/terminals'
import type { ClaudeSessionInfo } from '@/bridge/contracts'
import { formatDateTime, formatRelativeTime } from '@/utils/format'

const props = defineProps<{ workspaceId: string }>()
const store = useClaudeSessionsStore()
const terminals = useTerminalsStore()

const state = computed(() => store.byWorkspace[props.workspaceId])
const sessions = computed(() => state.value?.sessions ?? [])
const query = computed({
  get: () => state.value?.query ?? '',
  set: (value: string) => {
    store.ensure(props.workspaceId).query = value
  },
})

const vscodeSessions = computed(() => sessions.value.filter((s) => s.entrypoint === 'claude-vscode'))

const filteredSessions = computed(() => {
  const s = state.value
  if (!s) return []
  const base = s.filter === 'vscode' ? vscodeSessions.value : sessions.value
  const query = s.query.trim().toLowerCase()
  if (!query) return base
  return base.filter((item) =>
    [item.title, item.prompt ?? '', item.branch ?? '', item.sessionId].some((text) =>
      text.toLowerCase().includes(query),
    ),
  )
})

/** 当前工作空间终端里已经打开（运行中）的 Claude 会话 id -> 所在标签与窗格。 */
const openSessionIds = computed(() => {
  const result = new Map<string, { tabId: string; paneId: string }>()
  const ws = terminals.byWorkspace[props.workspaceId]
  if (!ws) return result
  const walk = (node: PaneNode, tabId: string) => {
    if (node.type === 'leaf') {
      if (node.status === 'exited' || node.status === 'error') return
      if (node.claudeSessionId) result.set(node.claudeSessionId, { tabId, paneId: node.id })
      const match = node.command?.match(/--resume\s+([A-Za-z0-9_-]+)/)
      if (match) result.set(match[1], { tabId, paneId: node.id })
      return
    }
    walk(node.first, tabId)
    walk(node.second, tabId)
  }
  for (const tab of ws.tabs) walk(tab.root, tab.id)
  return result
})

function sourceLabel(entrypoint?: string): string {
  switch (entrypoint) {
    case 'claude-vscode':
      return 'VS Code'
    case 'cli':
      return '终端'
    case 'claude-desktop-3p':
      return 'Desktop'
    case 'sdk-cli':
      return 'SDK'
    default:
      return entrypoint || '未知'
  }
}

function sourceClass(entrypoint?: string): string {
  switch (entrypoint) {
    case 'claude-vscode':
      return 'src-vscode'
    case 'cli':
      return 'src-cli'
    case 'claude-desktop-3p':
      return 'src-desktop'
    default:
      return 'src-other'
  }
}

function shortTitle(title: string): string {
  const trimmed = title.trim()
  return trimmed.length > 26 ? `${trimmed.slice(0, 26)}…` : trimmed
}

function isOpen(session: ClaudeSessionInfo): boolean {
  return openSessionIds.value.has(session.sessionId)
}

function focusOpenSession(session: ClaudeSessionInfo) {
  const open = openSessionIds.value.get(session.sessionId)
  if (!open) return false
  terminals.setActiveTab(props.workspaceId, open.tabId)
  terminals.setFocusedPane(props.workspaceId, open.paneId)
  return true
}

function resume(session: ClaudeSessionInfo) {
  if (focusOpenSession(session)) {
    ElMessage.info('已切换到该会话所在的终端')
    return
  }
  terminals.createTab(props.workspaceId, {
    command: `claude --resume ${session.sessionId}`,
    title: `Claude · ${shortTitle(session.title)}`,
  })
  terminals.setFocusedPane(props.workspaceId, terminals.firstLeafId(props.workspaceId))
}

async function copyId(session: ClaudeSessionInfo) {
  try {
    await navigator.clipboard.writeText(session.sessionId)
    ElMessage.success('已复制会话 ID')
  } catch {
    ElMessage.warning('复制失败')
  }
}

async function remove(session: ClaudeSessionInfo) {
  if (isOpen(session)) return
  try {
    await ElMessageBox.confirm(
      `删除会话「${session.title}」？会话记录与子代理数据将被永久删除，无法恢复。`,
      '删除会话',
      { confirmButtonText: '删除', cancelButtonText: '取消', type: 'warning' },
    )
  } catch {
    return
  }
  try {
    const ok = await store.remove(props.workspaceId, session.sessionId)
    if (ok) ElMessage.success('已删除会话')
    else ElMessage.warning('会话不存在或已被删除')
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : String(error))
  }
}

function refresh() {
  void store.refresh(props.workspaceId)
}

function switchFilter(filter: 'vscode' | 'all') {
  store.ensure(props.workspaceId).filter = filter
}

let pollTimer = 0

watch(
  () => props.workspaceId,
  () => {
    void store.refresh(props.workspaceId, !!state.value?.loaded)
  },
  { immediate: true },
)

onMounted(() => {
  pollTimer = window.setInterval(() => {
    const s = store.byWorkspace[props.workspaceId]
    if (s && !s.loading) void store.refresh(props.workspaceId, true)
  }, 12000)
})

onBeforeUnmount(() => {
  if (pollTimer) window.clearInterval(pollTimer)
})
</script>

<template>
  <div class="sessions-panel">
    <div class="sessions-header">
      <span class="sessions-title">VS Code 会话</span>
      <span class="total-badge">{{ vscodeSessions.length }}</span>
      <span class="spacer"></span>
      <button class="icon-btn" title="刷新会话列表" @click="refresh">
        <svg width="13" height="13" viewBox="0 0 14 14">
          <path d="M12 7a5 5 0 1 1-1.5-3.5M12 2.5v2.6H9.4" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round" />
        </svg>
      </button>
    </div>

    <div class="seg">
      <button class="seg-btn" :class="{ active: state?.filter === 'all' }" @click="switchFilter('all')">
        全部
        <span class="badge">{{ sessions.length }}</span>
      </button>
      <button class="seg-btn" :class="{ active: (state?.filter ?? 'all') === 'vscode' }" @click="switchFilter('vscode')">
        VS Code
        <span class="badge">{{ vscodeSessions.length }}</span>
      </button>
    </div>

    <div class="search-wrap">
      <input
        v-model="query"
        class="search-input"
        type="text"
        placeholder="搜索标题、分支或会话 ID"
        spellcheck="false"
      />
      <button v-if="query" class="clear-btn" title="清空搜索" @click="query = ''">×</button>
    </div>

    <div v-if="state?.error" class="sessions-error">{{ state.error }}</div>

    <div class="sessions-body">
      <div v-if="!state?.loaded && state?.loading" class="empty-hint">正在读取会话…</div>
      <div v-else-if="!state?.loaded && !state?.error" class="empty-hint">等待会话列表…</div>
      <div v-else-if="filteredSessions.length === 0" class="sessions-empty">
        <template v-if="query.trim()">
          <div class="empty-title">没有匹配的会话</div>
          <div class="empty-tip">换个关键词，或清空搜索后再看看。</div>
        </template>
        <template v-else-if="(state?.filter ?? 'all') === 'vscode'">
          <div class="empty-title">当前工作空间还没有 VS Code 会话</div>
          <div class="empty-tip">在 VS Code 中使用 Claude Code 对话后，会话会自动出现在这里。</div>
          <button v-if="sessions.length > 0" class="link-btn" @click="switchFilter('all')">
            查看全部 {{ sessions.length }} 个会话
          </button>
        </template>
        <template v-else>
          <div class="empty-title">当前工作空间还没有 Claude Code 会话</div>
          <div class="empty-tip">在 VS Code 或终端中运行 Claude Code 后，会话会自动出现在这里。</div>
        </template>
      </div>

      <div v-for="session in filteredSessions" :key="session.sessionId" class="session-card" @click="resume(session)">
        <div class="session-title" :title="session.title">{{ session.title }}</div>
        <div v-if="session.prompt && session.prompt !== session.title" class="session-prompt" :title="session.prompt">
          {{ session.prompt }}
        </div>
        <div class="session-meta">
          <span v-if="(state?.filter ?? 'all') === 'all'" class="source-tag" :class="sourceClass(session.entrypoint)">
            {{ sourceLabel(session.entrypoint) }}
          </span>
          <span v-if="session.branch" class="meta-item branch" :title="`分支 ${session.branch}`">
            <span class="branch-icon">⑂</span>{{ session.branch }}
          </span>
          <span class="meta-item" :title="formatDateTime(session.updatedAt)">{{ formatRelativeTime(session.updatedAt) }}</span>
          <span class="spacer"></span>
          <span class="meta-id" :title="session.sessionId">{{ session.sessionId.slice(0, 8) }}</span>
        </div>
        <div class="session-actions">
          <button
            class="act-btn primary"
            :class="{ opened: isOpen(session) }"
            :title="isOpen(session) ? '切换到已打开的终端' : '在 SigxorWorkbench 终端中继续该会话'"
            @click.stop="resume(session)"
          >
            <svg v-if="!isOpen(session)" width="11" height="11" viewBox="0 0 12 12">
              <path d="M3 2l7 4-7 4V2z" fill="currentColor" />
            </svg>
            <span class="opened-dot" v-else></span>
            {{ isOpen(session) ? '已打开' : '继续' }}
          </button>
          <span class="spacer"></span>
          <button class="act-btn icon" title="复制会话 ID" @click.stop="copyId(session)">
            <svg width="12" height="12" viewBox="0 0 12 12">
              <rect x="4" y="4" width="6" height="6" rx="1" fill="none" stroke="currentColor" />
              <path d="M8 4V3a1 1 0 0 0-1-1H3a1 1 0 0 0-1 1v4a1 1 0 0 0 1 1h1" fill="none" stroke="currentColor" />
            </svg>
          </button>
          <button
            class="act-btn icon danger"
            :disabled="isOpen(session)"
            :title="isOpen(session) ? '请先关闭对应的终端再删除' : '删除会话'"
            @click.stop="remove(session)"
          >
            <svg width="12" height="12" viewBox="0 0 12 12">
              <path d="M2.5 3.5h7M5 3.5V2.5h2v1M3.5 3.5l.4 6h4.2l.4-6M5 5.5v2.5M7 5.5v2.5" fill="none" stroke="currentColor" stroke-linecap="round" />
            </svg>
          </button>
        </div>
      </div>
    </div>
  </div>
</template>

<style scoped>
.sessions-panel {
  display: flex;
  flex-direction: column;
  height: 100%;
  min-height: 0;
  background: var(--bg-sidebar);
}
.sessions-header {
  height: 32px;
  flex-shrink: 0;
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 0 6px 0 10px;
  border-bottom: 1px solid var(--border-subtle);
}
.sessions-title {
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
.seg {
  display: flex;
  gap: 2px;
  padding: 6px 8px 4px;
  flex-shrink: 0;
}
.seg-btn {
  flex: 1;
  height: 26px;
  border: 1px solid transparent;
  border-radius: 6px;
  background: transparent;
  color: var(--text-dim);
  font-size: 12px;
  cursor: pointer;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 5px;
}
.seg-btn:hover {
  background: var(--bg-hover);
}
.seg-btn.active {
  background: var(--bg-panel-2);
  border-color: var(--border-strong);
  color: var(--text);
}
.badge {
  background: var(--bg-active);
  color: var(--text-dim);
  border-radius: 8px;
  font-size: 10.5px;
  padding: 0 6px;
  line-height: 15px;
}
.search-wrap {
  position: relative;
  padding: 4px 8px 8px;
  flex-shrink: 0;
}
.search-input {
  width: 100%;
  height: 28px;
  background: var(--bg-input);
  border: 1px solid var(--border-strong);
  border-radius: 6px;
  color: var(--text);
  font-size: 12px;
  padding: 0 24px 0 9px;
  outline: none;
}
.search-input:focus {
  border-color: var(--focus);
}
.search-input::placeholder {
  color: var(--text-muted);
}
.clear-btn {
  position: absolute;
  right: 14px;
  top: 18px;
  transform: translateY(-50%);
  width: 18px;
  height: 18px;
  border: none;
  border-radius: 4px;
  background: transparent;
  color: var(--text-muted);
  cursor: pointer;
  font-size: 14px;
  line-height: 1;
  padding: 0;
}
.clear-btn:hover {
  background: var(--bg-hover);
  color: var(--text);
}
.sessions-error {
  margin: 0 8px 6px;
  padding: 6px 8px;
  border-radius: 6px;
  background: var(--danger-soft);
  color: var(--red-text);
  font-size: 11.5px;
  word-break: break-all;
}
.sessions-body {
  flex: 1;
  min-height: 0;
  overflow: auto;
  padding: 0 8px 10px;
  display: flex;
  flex-direction: column;
  gap: 6px;
}
.sessions-empty {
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
.link-btn {
  margin-top: 4px;
  border: none;
  background: transparent;
  color: var(--accent-hover);
  font-size: 11.5px;
  cursor: pointer;
  padding: 0 2px;
}
.link-btn:hover {
  text-decoration: underline;
}
.session-card {
  border: 1px solid var(--border-subtle);
  border-radius: 8px;
  background: var(--bg-panel-2);
  padding: 8px 9px 6px;
  cursor: pointer;
  transition: border-color 0.12s, background 0.12s;
}
.session-card:hover {
  border-color: var(--border-strong);
  background: var(--bg-hover);
}
.session-title {
  font-size: 12.5px;
  font-weight: 500;
  color: var(--text);
  line-height: 1.4;
  display: -webkit-box;
  -webkit-line-clamp: 2;
  -webkit-box-orient: vertical;
  overflow: hidden;
  word-break: break-word;
}
.session-prompt {
  margin-top: 2px;
  font-size: 11.5px;
  color: var(--text-muted);
  line-height: 1.45;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.session-meta {
  margin-top: 5px;
  display: flex;
  align-items: center;
  gap: 7px;
  font-size: 11px;
  color: var(--text-muted);
  min-width: 0;
}
.meta-item {
  display: inline-flex;
  align-items: center;
  gap: 3px;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.meta-item.branch {
  max-width: 110px;
  color: var(--text-dim);
}
.branch-icon {
  color: var(--purple);
  flex-shrink: 0;
}
.meta-id {
  font-family: var(--font-mono);
  font-size: 10.5px;
  flex-shrink: 0;
  opacity: 0.75;
}
.source-tag {
  flex-shrink: 0;
  border-radius: 4px;
  padding: 0 5px;
  line-height: 15px;
  font-size: 10px;
  border: 1px solid transparent;
}
.source-tag.src-vscode {
  color: var(--icon-blue);
  background: rgba(79, 156, 249, 0.12);
  border-color: rgba(79, 156, 249, 0.3);
}
.source-tag.src-cli {
  color: var(--green);
  background: rgba(115, 201, 145, 0.12);
  border-color: rgba(115, 201, 145, 0.3);
}
.source-tag.src-desktop {
  color: var(--icon-purple);
  background: rgba(194, 151, 255, 0.12);
  border-color: rgba(194, 151, 255, 0.3);
}
.source-tag.src-other {
  color: var(--text-muted);
  background: var(--bg-active);
  border-color: var(--border-strong);
}
/* 浅色主题下加深来源标签与状态色 */
html[data-theme='light'] .source-tag.src-vscode {
  background: rgba(0, 95, 184, 0.14);
  border-color: rgba(0, 95, 184, 0.5);
}
html[data-theme='light'] .source-tag.src-cli {
  background: rgba(20, 108, 46, 0.14);
  border-color: rgba(20, 108, 46, 0.5);
}
html[data-theme='light'] .source-tag.src-desktop {
  background: rgba(109, 40, 217, 0.14);
  border-color: rgba(109, 40, 217, 0.5);
}
html[data-theme='light'] .act-btn.primary.opened {
  border-color: rgba(20, 108, 46, 0.5);
  background: rgba(20, 108, 46, 0.14);
}
html[data-theme='light'] .act-btn.primary.opened:hover {
  background: rgba(20, 108, 46, 0.24);
}
html[data-theme='light'] .meta-id {
  opacity: 0.9;
}
.session-actions {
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
.act-btn:hover {
  background: var(--bg-active);
  color: var(--text);
}
.act-btn.primary {
  color: var(--accent-hover);
  border-color: var(--accent-border);
  background: var(--accent-soft);
  font-weight: 500;
}
.act-btn.primary:hover {
  background: var(--accent);
  color: var(--on-accent);
}
.act-btn.primary.opened {
  color: var(--green);
  border-color: rgba(115, 201, 145, 0.35);
  background: rgba(115, 201, 145, 0.12);
}
.act-btn.primary.opened:hover {
  background: rgba(115, 201, 145, 0.22);
  color: var(--green);
}
.opened-dot {
  width: 6px;
  height: 6px;
  border-radius: 50%;
  background: currentColor;
  flex-shrink: 0;
}
.act-btn.icon {
  width: 24px;
  padding: 0;
  justify-content: center;
}
.act-btn.danger:hover {
  background: var(--danger-soft);
  color: var(--red-text);
}
.act-btn:disabled {
  opacity: 0.35;
  cursor: default;
}
.act-btn:disabled:hover {
  background: transparent;
  color: var(--text-dim);
}
</style>
