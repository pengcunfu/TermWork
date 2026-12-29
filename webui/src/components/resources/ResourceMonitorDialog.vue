<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { rpc } from '@/bridge/rpc'
import type { ResourceSnapshot, TerminalResourceUsage } from '@/bridge/contracts'
import { useTerminalsStore } from '@/stores/terminals'
import { useWorkspacesStore } from '@/stores/workspaces'

const props = defineProps<{ modelValue: boolean }>()
const emit = defineEmits<{
  'update:modelValue': [value: boolean]
  jump: [payload: { wsId: string; tabId: string; paneId: string }]
}>()

const terminals = useTerminalsStore()
const workspaces = useWorkspacesStore()

const snapshot = ref<ResourceSnapshot | null>(null)
const loading = ref(false)
const error = ref('')
const autoRefresh = ref(true)
const trimming = ref(false)
const reclaiming = ref(false)

let pollTimer: number | undefined
let fastTimers: number[] = []
let inFlight = false

const POLL_MS = 2000

function clearTimers() {
  if (pollTimer !== undefined) {
    window.clearInterval(pollTimer)
    pollTimer = undefined
  }
  for (const timer of fastTimers) window.clearTimeout(timer)
  fastTimers = []
}

async function refresh(showSpinner = false) {
  if (inFlight) return
  inFlight = true
  if (showSpinner) loading.value = true
  try {
    const result = await rpc.invoke('resources.snapshot')
    snapshot.value = result
    error.value = ''
  } catch (err) {
    error.value = err instanceof Error ? err.message : String(err)
  } finally {
    inFlight = false
    loading.value = false
  }
}

function startPolling() {
  clearTimers()
  void refresh(true)
  // 第一次采样没有 CPU 差值，稍后快速补采一次，让 CPU 数字尽快有意义
  fastTimers.push(
    window.setTimeout(() => {
      void refresh()
    }, 500),
  )
  if (autoRefresh.value) {
    pollTimer = window.setInterval(() => {
      void refresh()
    }, POLL_MS)
  }
}

watch(
  () => props.modelValue,
  (open) => {
    if (open) {
      error.value = ''
      startPolling()
    } else {
      clearTimers()
    }
  },
)

watch(autoRefresh, (enabled) => {
  if (!props.modelValue) return
  if (pollTimer !== undefined) {
    window.clearInterval(pollTimer)
    pollTimer = undefined
  }
  if (enabled) {
    pollTimer = window.setInterval(() => {
      void refresh()
    }, POLL_MS)
  }
})

onBeforeUnmount(clearTimers)

function formatMem(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return '0 MB'
  if (bytes >= 1024 * 1024 * 1024) return `${(bytes / 1024 / 1024 / 1024).toFixed(2)} GB`
  return `${(bytes / 1024 / 1024).toFixed(1)} MB`
}

function formatCpu(value: number): string {
  if (!Number.isFinite(value) || value <= 0) return '0%'
  return value >= 10 ? `${value.toFixed(0)}%` : `${value.toFixed(1)}%`
}

function share(bytes: number): string {
  const total = snapshot.value?.memoryBytes ?? 0
  if (total <= 0) return '0%'
  return `${Math.max(0, Math.min(100, (bytes / total) * 100)).toFixed(1)}%`
}

function clampPercent(value: number): string {
  return `${Math.max(0, Math.min(100, value)).toFixed(1)}%`
}

const updatedTime = computed(() => {
  if (!snapshot.value) return ''
  const date = new Date(snapshot.value.timestamp)
  if (Number.isNaN(date.getTime())) return ''
  return date.toLocaleTimeString('zh-CN', { hour12: false })
})

const visibleGroups = computed(() =>
  (snapshot.value?.groups ?? []).filter((g) => g.key === 'host' || g.processCount > 0),
)

const busyTerminalCount = computed(
  () => (snapshot.value?.terminals ?? []).filter((t) => t.busy).length,
)

interface TerminalRow extends TerminalResourceUsage {
  wsName: string
  wsColor: string
  located: { wsId: string; tabId: string; paneId: string } | null
}

const rows = computed<TerminalRow[]>(() =>
  (snapshot.value?.terminals ?? []).map((t) => {
    const ws = workspaces.workspaces.find((w) => w.id === t.workspaceId)
    return {
      ...t,
      wsName: ws?.name ?? '未知工作区',
      wsColor: ws?.color || 'var(--accent)',
      located: terminals.locateSession(t.sessionId),
    }
  }),
)

const idleTabCount = computed(() => terminals.reclaimableTabCount())

function processTooltip(row: TerminalRow): string {
  if (row.processes.length === 0) return row.title || '终端'
  return row.processes
    .map((p) => `${p.name} (PID ${p.pid})  ${formatMem(p.memoryBytes)}  CPU ${formatCpu(p.cpuPercent)}`)
    .join('\n')
}

function jump(row: TerminalRow) {
  if (!row.located) return
  emit('jump', row.located)
}

async function closeTerminal(row: TerminalRow) {
  if (!row.located) return
  const target = row.located
  await terminals.closePane(target.wsId, target.paneId)
  window.setTimeout(() => {
    void refresh()
    void terminals.refreshRunningTasks()
  }, 300)
}

async function reclaimIdle() {
  if (reclaiming.value) return
  reclaiming.value = true
  try {
    await terminals.refreshRunningTasks()
    const count = terminals.reclaimableTabCount()
    if (count === 0) {
      ElMessage.info('没有可回收的空闲终端')
      return
    }
    try {
      await ElMessageBox.confirm(
        `将回收 ${count} 个空闲终端（当前可见的标签与正在运行任务的终端会保留），回收后可在侧栏「历史终端」中恢复。`,
        '回收空闲终端',
        { confirmButtonText: '回收', cancelButtonText: '取消', type: 'info' },
      )
    } catch {
      return
    }
    const reclaimed = await terminals.reclaimIdleTabsNow()
    if (reclaimed > 0) {
      window.setTimeout(() => void refresh(), 300)
    }
  } finally {
    reclaiming.value = false
  }
}

async function trimMemory() {
  if (trimming.value) return
  trimming.value = true
  try {
    const result = await rpc.invoke('resources.trimMemory')
    if (result.ok) {
      ElMessage.success(
        `已回收约 ${formatMem(result.freedBytes)} 工作集内存（${result.trimmedProcesses} 个进程）`,
      )
    } else {
      ElMessage.warning('未能回收内存')
    }
    window.setTimeout(() => void refresh(), 300)
  } catch (err) {
    ElMessage.error(err instanceof Error ? err.message : String(err))
  } finally {
    trimming.value = false
  }
}
</script>

<template>
  <el-dialog
    :model-value="modelValue"
    title="资源占用与优化"
    width="760px"
    append-to-body
    :close-on-click-modal="true"
    @update:model-value="emit('update:modelValue', $event)"
  >
    <div class="rm-body">
      <div v-if="!snapshot && !error" class="rm-empty">正在采集资源占用…</div>
      <div v-else-if="!snapshot && error" class="rm-empty">{{ error }}</div>
      <template v-else-if="snapshot">
        <div class="rm-tiles">
          <div class="rm-tile">
            <div class="rm-tile-label">本软件 CPU</div>
            <div class="rm-tile-value">{{ formatCpu(snapshot.cpuPercent) }}</div>
            <div class="rm-tile-sub">
              {{ snapshot.system.cpuCount }} 核合计 · 系统 {{ formatCpu(snapshot.system.cpuPercent) }}
            </div>
          </div>
          <div class="rm-tile">
            <div class="rm-tile-label">内存占用</div>
            <div class="rm-tile-value">{{ formatMem(snapshot.memoryBytes) }}</div>
            <div class="rm-tile-sub">
              私有 {{ formatMem(snapshot.privateBytes) }} · {{ snapshot.processCount }} 个进程
            </div>
          </div>
          <div class="rm-tile">
            <div class="rm-tile-label">终端会话</div>
            <div class="rm-tile-value">{{ snapshot.terminals.length }}</div>
            <div class="rm-tile-sub">{{ busyTerminalCount }} 个正在运行任务</div>
          </div>
        </div>

        <div class="rm-sys">
          <div class="rm-sys-head">
            <span>系统内存</span>
            <span>
              {{ formatMem(snapshot.system.usedMemoryBytes) }} /
              {{ formatMem(snapshot.system.totalMemoryBytes) }}（{{
                snapshot.system.memoryUsedPercent.toFixed(1)
              }}%）
            </span>
          </div>
          <div class="rm-bar">
            <div
              class="rm-bar-fill"
              :class="{ warn: snapshot.system.memoryUsedPercent >= 85 }"
              :style="{ width: clampPercent(snapshot.system.memoryUsedPercent) }"
            ></div>
          </div>
        </div>

        <div class="rm-toolbar">
          <div class="rm-toolbar-info">
            <span class="rm-updated">更新于 {{ updatedTime }}</span>
            <span v-if="error" class="rm-error">{{ error }}</span>
          </div>
          <div class="rm-toolbar-actions">
            <label class="rm-auto">
              <input v-model="autoRefresh" type="checkbox" />
              自动刷新
            </label>
            <button type="button" class="rm-btn" :disabled="loading" @click="refresh(true)">刷新</button>
            <button
              type="button"
              class="rm-btn"
              :disabled="reclaiming || idleTabCount === 0"
              :title="
                idleTabCount > 0
                  ? '把空闲终端移入历史终端以释放内存，可在侧栏恢复'
                  : '当前没有可回收的空闲终端'
              "
              @click="reclaimIdle"
            >
              回收空闲终端{{ idleTabCount > 0 ? `（${idleTabCount}）` : '' }}
            </button>
            <button type="button" class="rm-btn primary" :disabled="trimming" @click="trimMemory">
              释放内存
            </button>
          </div>
        </div>

        <div class="rm-section-title">占用分组</div>
        <div class="rm-groups">
          <div v-for="g in visibleGroups" :key="g.key" class="rm-group">
            <div class="rm-group-label">
              <span>{{ g.label }}</span>
              <span class="rm-dim">{{ g.processCount }} 个进程</span>
            </div>
            <div class="rm-group-bar">
              <div class="rm-bar-fill" :style="{ width: share(g.memoryBytes) }"></div>
            </div>
            <div class="rm-group-stats">
              <span>CPU {{ formatCpu(g.cpuPercent) }}</span>
              <span>{{ formatMem(g.memoryBytes) }}</span>
            </div>
          </div>
        </div>

        <div class="rm-section-title">
          <span>终端会话</span>
          <span class="rm-dim">按内存占用排序 · 鼠标悬停查看进程明细</span>
        </div>
        <div v-if="rows.length === 0" class="rm-empty small">当前没有运行中的终端会话</div>
        <div v-else class="rm-list">
          <div v-for="row in rows" :key="row.sessionId" class="rm-term" :title="processTooltip(row)">
            <span class="rm-dot" :style="{ background: row.wsColor }"></span>
            <div class="rm-term-main">
              <div class="rm-term-line">
                <span class="rm-term-title ellipsis">{{ row.title || '终端' }}</span>
                <span class="rm-chip" :class="{ busy: row.busy }">{{ row.busy ? '运行中' : '空闲' }}</span>
              </div>
              <div class="rm-term-sub">
                <span class="ellipsis">{{ row.wsName }}</span>
                <span class="rm-sep">·</span>
                <span>PID {{ row.processId }}</span>
                <span class="rm-sep">·</span>
                <span>{{ row.processCount }} 个进程</span>
                <span class="rm-sep">·</span>
                <span>{{ row.shellId }}</span>
              </div>
            </div>
            <div class="rm-metric">
              <span class="rm-metric-label">CPU</span>
              <span class="rm-metric-value">{{ formatCpu(row.cpuPercent) }}</span>
            </div>
            <div class="rm-metric">
              <span class="rm-metric-label">内存</span>
              <span class="rm-metric-value">{{ formatMem(row.memoryBytes) }}</span>
            </div>
            <div class="rm-term-actions">
              <button type="button" class="rm-mini" :disabled="!row.located" @click="jump(row)">跳转</button>
              <button
                type="button"
                class="rm-mini danger"
                :disabled="!row.located"
                @click="closeTerminal(row)"
              >
                关闭
              </button>
            </div>
          </div>
        </div>
      </template>
    </div>
    <template #footer>
      <button type="button" class="dialog-btn" @click="emit('update:modelValue', false)">关闭</button>
    </template>
  </el-dialog>
</template>

<style scoped>
.rm-body {
  display: flex;
  flex-direction: column;
  max-height: 68vh;
  min-height: 120px;
  overflow-y: auto;
  padding-right: 2px;
}
.rm-empty {
  padding: 34px 12px;
  text-align: center;
  font-size: 12.5px;
  color: var(--text-muted);
}
.rm-empty.small {
  padding: 18px 12px;
}
.rm-tiles {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  gap: 8px;
}
.rm-tile {
  padding: 10px 12px;
  border-radius: 8px;
  border: 1px solid var(--border-subtle);
  background: var(--bg-panel-2);
  min-width: 0;
}
.rm-tile-label {
  font-size: 11px;
  color: var(--text-muted);
}
.rm-tile-value {
  margin-top: 2px;
  font-size: 20px;
  font-weight: 600;
  color: var(--text);
  font-variant-numeric: tabular-nums;
}
.rm-tile-sub {
  margin-top: 2px;
  font-size: 11px;
  color: var(--text-dim);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.rm-sys {
  margin-top: 10px;
  padding: 8px 12px 10px;
  border-radius: 8px;
  border: 1px solid var(--border-subtle);
  background: var(--bg-panel-2);
}
.rm-sys-head {
  display: flex;
  justify-content: space-between;
  align-items: center;
  font-size: 11.5px;
  color: var(--text-dim);
  margin-bottom: 6px;
}
.rm-bar {
  height: 6px;
  border-radius: 999px;
  background: var(--bg-active);
  overflow: hidden;
}
.rm-bar-fill {
  height: 100%;
  border-radius: 999px;
  background: var(--accent-text);
  transition: width 0.25s ease;
}
.rm-bar-fill.warn {
  background: var(--red);
}
.rm-toolbar {
  margin-top: 10px;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  flex-wrap: wrap;
}
.rm-toolbar-info {
  display: flex;
  align-items: center;
  gap: 8px;
  font-size: 11.5px;
  color: var(--text-muted);
  min-width: 0;
}
.rm-error {
  color: var(--red-text);
  font-size: 11.5px;
}
.rm-toolbar-actions {
  display: flex;
  align-items: center;
  gap: 6px;
  flex-wrap: wrap;
}
.rm-auto {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  font-size: 11.5px;
  color: var(--text-dim);
  cursor: pointer;
  user-select: none;
}
.rm-auto input {
  accent-color: var(--accent);
}
.rm-btn {
  height: 26px;
  padding: 0 10px;
  border-radius: 6px;
  border: 1px solid var(--border-strong);
  background: transparent;
  color: var(--text);
  font-family: inherit;
  font-size: 12px;
  cursor: pointer;
  transition: background 0.12s ease, border-color 0.12s ease;
}
.rm-btn:hover:not(:disabled) {
  background: var(--bg-hover);
}
.rm-btn.primary {
  border-color: var(--accent-border);
  color: var(--accent-text);
  background: var(--accent-soft);
}
.rm-btn.primary:hover:not(:disabled) {
  background: var(--accent);
  color: var(--on-accent);
}
.rm-btn:disabled {
  opacity: 0.45;
  cursor: not-allowed;
}
.rm-section-title {
  margin-top: 12px;
  margin-bottom: 6px;
  display: flex;
  align-items: baseline;
  gap: 8px;
  font-size: 11.5px;
  font-weight: 600;
  color: var(--text-dim);
  letter-spacing: 0.2px;
}
.rm-dim {
  font-weight: 400;
  font-size: 11px;
  color: var(--text-muted);
}
.rm-groups {
  display: flex;
  flex-direction: column;
  gap: 6px;
}
.rm-group {
  display: grid;
  grid-template-columns: 190px minmax(0, 1fr) 140px;
  align-items: center;
  gap: 10px;
  padding: 7px 10px;
  border-radius: 8px;
  border: 1px solid var(--border-subtle);
  background: var(--bg-panel-2);
}
.rm-group-label {
  display: flex;
  align-items: baseline;
  gap: 6px;
  font-size: 12px;
  color: var(--text);
  min-width: 0;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.rm-group-bar {
  height: 6px;
  border-radius: 999px;
  background: var(--bg-active);
  overflow: hidden;
}
.rm-group-stats {
  display: flex;
  justify-content: flex-end;
  gap: 10px;
  font-size: 11.5px;
  color: var(--text-dim);
  font-variant-numeric: tabular-nums;
  white-space: nowrap;
}
.rm-list {
  display: flex;
  flex-direction: column;
  gap: 6px;
}
.rm-term {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 8px 10px;
  border-radius: 8px;
  border: 1px solid var(--border-subtle);
  background: var(--bg-panel-2);
}
.rm-term:hover {
  border-color: var(--border-strong);
}
.rm-dot {
  width: 9px;
  height: 9px;
  border-radius: 50%;
  flex-shrink: 0;
}
.rm-term-main {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 3px;
}
.rm-term-line {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
}
.rm-term-title {
  font-size: 13px;
  font-weight: 500;
  color: var(--text);
  min-width: 0;
}
.rm-chip {
  font-size: 10.5px;
  line-height: 1;
  padding: 2px 6px;
  border-radius: 4px;
  flex-shrink: 0;
  background: var(--bg-active);
  color: var(--text-dim);
}
.rm-chip.busy {
  color: var(--icon-blue);
  background: rgba(79, 156, 249, 0.16);
}
.rm-term-sub {
  display: flex;
  align-items: center;
  gap: 5px;
  min-width: 0;
  font-size: 11.5px;
  color: var(--text-muted);
  white-space: nowrap;
  overflow: hidden;
}
.rm-sep {
  flex-shrink: 0;
  opacity: 0.6;
}
.rm-metric {
  display: flex;
  flex-direction: column;
  align-items: flex-end;
  gap: 1px;
  flex-shrink: 0;
  width: 74px;
}
.rm-metric-label {
  font-size: 10px;
  color: var(--text-muted);
}
.rm-metric-value {
  font-size: 12.5px;
  font-weight: 500;
  color: var(--text);
  font-variant-numeric: tabular-nums;
}
.rm-term-actions {
  display: flex;
  align-items: center;
  gap: 4px;
  flex-shrink: 0;
}
.rm-mini {
  height: 24px;
  padding: 0 8px;
  border-radius: 5px;
  border: 1px solid var(--border-strong);
  background: transparent;
  color: var(--text-dim);
  font-family: inherit;
  font-size: 11.5px;
  cursor: pointer;
}
.rm-mini:hover:not(:disabled) {
  background: var(--bg-hover);
  color: var(--text);
}
.rm-mini.danger:hover:not(:disabled) {
  border-color: var(--red);
  color: var(--red-text);
  background: var(--danger-soft);
}
.rm-mini:disabled {
  opacity: 0.4;
  cursor: not-allowed;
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
