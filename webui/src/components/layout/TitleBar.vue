<script setup lang="ts">
import { computed } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { rpc } from '@/bridge/rpc'
import { useAppStore } from '@/stores/app'
import { useWorkspacesStore } from '@/stores/workspaces'
import { useTerminalsStore } from '@/stores/terminals'
import { useLayoutStore } from '@/stores/layout'
import { useUpdateStore } from '@/stores/update'
import BrandLogo from '@/components/common/BrandLogo.vue'

const emit = defineEmits<{ 'open-settings': []; 'open-terminals': []; 'open-resources': [] }>()

const app = useAppStore()
const workspaces = useWorkspacesStore()
const terminals = useTerminalsStore()
const layout = useLayoutStore()
const update = useUpdateStore()
const active = computed(() => workspaces.active)
const runningCount = computed(() => terminals.runningCount)
const listMode = computed(() => layout.workspaceRailMode === 'list')

async function addCategory() {
  let name = ''
  try {
    const result = await ElMessageBox.prompt('分类名称（只用于归拢项目，不需要目录）', '新建分类', {
      confirmButtonText: '创建',
      cancelButtonText: '取消',
      inputValidator: (value) => (value && value.trim() ? true : '名称不能为空'),
    })
    name = result.value.trim()
  } catch {
    return
  }
  try {
    await workspaces.addCategory(name, null)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : String(error))
  }
}

async function addWorkspace() {
  try {
    const ws = await workspaces.addFromFolder()
    if (!ws) return
    terminals.ensure(ws.id)
    workspaces.setActive(ws.id)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : String(error))
  }
}

async function addTempWorkspace() {
  try {
    const ws = await workspaces.addTemp()
    terminals.ensure(ws.id)
    workspaces.setActive(ws.id)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : String(error))
  }
}

function onMouseDown(event: MouseEvent) {
  if (event.button !== 0) return
  const target = event.target as HTMLElement
  if (target.closest('.win-buttons') || target.closest('.title-actions')) return
  void rpc.invoke('window.drag').catch(() => {})
}

function onDoubleClick(event: MouseEvent) {
  const target = event.target as HTMLElement
  if (target.closest('.win-buttons') || target.closest('.title-actions')) return
  void app.toggleMaximize()
}

function minimize() {
  void rpc.invoke('window.minimize').catch(() => {})
}

function close() {
  void rpc.invoke('window.close').catch(() => {})
}
</script>

<template>
  <header class="titlebar" @mousedown="onMouseDown" @dblclick="onDoubleClick">
    <div class="brand">
      <BrandLogo :size="20" />
      <span class="app-name">燧岚工作台</span>
      <span v-if="app.info?.devMode" class="dev-badge" title="开发模式（Debug 构建），与正式版区分">DEV</span>
    </div>
    <div v-if="active" class="title-info">
      <span class="dot" :style="{ background: active.color || 'var(--accent)' }"></span>
      <span class="ws-name ellipsis">{{ active.name }}</span>
      <span class="ws-path ellipsis">{{ active.path }}</span>
    </div>
    <div class="spacer"></div>
    <div class="title-actions">
      <button
        class="action-btn"
        :title="listMode ? '切换为图标布局' : '切换为列表布局'"
        @click="layout.toggleWorkspaceRailMode()"
      >
        <svg v-if="listMode" width="15" height="15" viewBox="0 0 16 16">
          <rect x="2" y="2" width="5" height="5" rx="1" fill="currentColor" />
          <rect x="9" y="2" width="5" height="5" rx="1" fill="currentColor" />
          <rect x="2" y="9" width="5" height="5" rx="1" fill="currentColor" />
          <rect x="9" y="9" width="5" height="5" rx="1" fill="currentColor" />
        </svg>
        <svg v-else width="15" height="15" viewBox="0 0 16 16">
          <rect x="2" y="3" width="3" height="3" rx="1" fill="currentColor" />
          <rect x="7" y="3.5" width="7" height="2" rx="1" fill="currentColor" />
          <rect x="2" y="9" width="3" height="3" rx="1" fill="currentColor" />
          <rect x="7" y="9.5" width="7" height="2" rx="1" fill="currentColor" />
        </svg>
      </button>
      <button
        class="action-btn sidebar-toggle-btn"
        :class="{ active: !layout.sidebarCollapsed }"
        title="折叠/展开侧栏 (Ctrl+B)"
        @click="layout.toggleSidebar()"
      >
        <svg width="15" height="15" viewBox="0 0 14 14">
          <path d="M2 3.5h10M2 7h10M2 10.5h10" stroke="currentColor" stroke-width="1.3" stroke-linecap="round" />
        </svg>
      </button>
      <button
        v-if="update.hasUpdate"
        class="action-btn update-btn"
        :title="`发现新版本 v${update.info?.version}，点击查看更新`"
        @click="emit('open-settings')"
      >
        <svg width="15" height="15" viewBox="0 0 16 16">
          <path
            d="M8 2.5v7.2M5.2 7l2.8 2.8L10.8 7M3 12.5h10"
            fill="none"
            stroke="currentColor"
            stroke-width="1.4"
            stroke-linecap="round"
            stroke-linejoin="round"
          />
        </svg>
        <span class="update-dot"></span>
      </button>
      <button class="action-btn" title="添加项目文件夹" @click="addWorkspace">
        <svg width="15" height="15" viewBox="0 0 16 16">
          <path d="M8 2v12M2 8h12" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" />
        </svg>
      </button>
      <button class="action-btn" title="新建分类（只用于分组，不需要目录）" @click="addCategory">
        <svg width="15" height="15" viewBox="0 0 16 16">
          <path
            d="M2 4.2c0-.66.54-1.2 1.2-1.2h2.9l1.3 1.5h4.4c.66 0 1.2.54 1.2 1.2v5.6c0 .66-.54 1.2-1.2 1.2H3.2c-.66 0-1.2-.54-1.2-1.2V4.2Z"
            fill="none"
            stroke="currentColor"
            stroke-width="1.3"
            stroke-linejoin="round"
          />
          <path d="M8 6.6v3.6M6.2 8.4h3.6" stroke="currentColor" stroke-width="1.3" stroke-linecap="round" />
        </svg>
      </button>
      <button class="action-btn" title="新建临时工作区（保存在数据目录）" @click="addTempWorkspace">
        <svg width="15" height="15" viewBox="0 0 16 16">
          <circle cx="8" cy="8" r="5.8" fill="none" stroke="currentColor" stroke-width="1.4" />
          <path
            d="M8 4.8V8l2.3 1.5"
            fill="none"
            stroke="currentColor"
            stroke-width="1.4"
            stroke-linecap="round"
            stroke-linejoin="round"
          />
        </svg>
      </button>
    </div>
    <div class="win-buttons">
      <button class="win-btn resource-btn" title="资源占用（监控与优化）" @click="emit('open-resources')">
        <svg width="15" height="15" viewBox="0 0 16 16">
          <path
            d="M1.2 8.6h2.7l1.7-4.4 2.8 7.8 1.7-4.6h4.7"
            fill="none"
            stroke="currentColor"
            stroke-width="1.3"
            stroke-linecap="round"
            stroke-linejoin="round"
          />
        </svg>
      </button>
      <button
        class="win-btn running-btn"
        :title="runningCount > 0 ? `运行中的终端（${runningCount} 个任务）` : '运行中的终端'"
        @click="emit('open-terminals')"
      >
        <svg width="15" height="15" viewBox="0 0 16 16">
          <rect x="1.5" y="2.5" width="13" height="11" rx="2" fill="none" stroke="currentColor" stroke-width="1.2" />
          <path
            d="M4.5 6l2.2 2-2.2 2M8.5 10h3"
            fill="none"
            stroke="currentColor"
            stroke-width="1.3"
            stroke-linecap="round"
            stroke-linejoin="round"
          />
        </svg>
        <span v-if="runningCount > 0" class="running-badge">{{ runningCount > 99 ? '99+' : runningCount }}</span>
      </button>
      <button class="win-btn settings-btn" title="系统设置 (Ctrl+,)" @click="emit('open-settings')">
        <svg width="14" height="14" viewBox="0 0 16 16">
          <circle cx="8" cy="8" r="2.1" fill="none" stroke="currentColor" stroke-width="1.3" />
          <path d="M8 1.5v1.6M8 12.9v1.6M1.5 8h1.6M12.9 8h1.6M3.4 3.4l1.1 1.1M11.5 11.5l1.1 1.1M12.6 3.4l-1.1 1.1M4.5 11.5l-1.1 1.1" stroke="currentColor" stroke-width="1.3" stroke-linecap="round" />
          <circle cx="8" cy="8" r="4.3" fill="none" stroke="currentColor" stroke-width="1.1" stroke-dasharray="1.6 1.9" />
        </svg>
      </button>
      <button class="win-btn" title="最小化" @click="minimize">
        <svg width="10" height="10" viewBox="0 0 10 10"><path d="M0 5h10" stroke="currentColor" stroke-width="1.2" /></svg>
      </button>
      <button class="win-btn" :title="app.maximized ? '还原' : '最大化'" @click="app.toggleMaximize()">
        <svg v-if="!app.maximized" width="10" height="10" viewBox="0 0 10 10">
          <rect x="0.6" y="0.6" width="8.8" height="8.8" fill="none" stroke="currentColor" stroke-width="1.2" />
        </svg>
        <svg v-else width="10" height="10" viewBox="0 0 10 10">
          <rect x="0.6" y="2.6" width="6.8" height="6.8" fill="none" stroke="currentColor" stroke-width="1.2" />
          <path d="M2.6 2.6V0.6h6.8v6.8H7.4" fill="none" stroke="currentColor" stroke-width="1.2" />
        </svg>
      </button>
      <button class="win-btn close" title="关闭" @click="close">
        <svg width="10" height="10" viewBox="0 0 10 10">
          <path d="M1 1l8 8M9 1l-8 8" stroke="currentColor" stroke-width="1.2" />
        </svg>
      </button>
    </div>
  </header>
</template>

<style scoped>
.titlebar {
  height: var(--titlebar-h);
  display: flex;
  align-items: center;
  gap: 14px;
  padding-left: 12px;
  background: var(--bg-titlebar);
  border-bottom: 1px solid var(--border-subtle);
  flex-shrink: 0;
}
.brand {
  display: flex;
  align-items: center;
  gap: 8px;
  flex-shrink: 0;
}
.app-name {
  font-weight: 600;
  font-size: 12.5px;
  letter-spacing: 0.3px;
  color: var(--titlebar-text);
}
.dev-badge {
  padding: 1px 5px;
  border-radius: 4px;
  background: #d97706;
  color: #fff;
  font-size: 9.5px;
  font-weight: 700;
  letter-spacing: 0.5px;
  line-height: 1.35;
  flex-shrink: 0;
}
.title-info {
  display: flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
  font-size: 12px;
  color: var(--titlebar-text-dim);
  overflow: hidden;
}
.dot {
  width: 7px;
  height: 7px;
  border-radius: 50%;
  flex-shrink: 0;
}
.ws-name {
  color: var(--titlebar-text);
  font-weight: 500;
  flex-shrink: 0;
  max-width: 160px;
}
.ws-path {
  color: var(--titlebar-text-dim);
  opacity: 0.8;
  font-size: 11.5px;
}
.spacer {
  flex: 1;
  height: 100%;
}
.title-actions {
  display: flex;
  align-items: center;
  gap: 2px;
  flex-shrink: 0;
  margin-right: 4px;
}
.action-btn {
  width: 28px;
  height: 26px;
  padding: 0;
  border: none;
  border-radius: 6px;
  background: transparent;
  color: var(--titlebar-text-dim);
  display: inline-flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
}
.action-btn:hover {
  background: rgba(128, 128, 128, 0.25);
  color: var(--titlebar-text);
}
.sidebar-toggle-btn.active {
  color: var(--titlebar-text);
}
.update-btn {
  position: relative;
  color: #3fb950;
}
.update-btn:hover {
  color: #56d364;
}
.update-dot {
  position: absolute;
  top: 4px;
  right: 4px;
  width: 6px;
  height: 6px;
  border-radius: 50%;
  background: #3fb950;
}
.win-buttons {
  display: flex;
  height: 100%;
  flex-shrink: 0;
}
.win-btn {
  width: 44px;
  height: 100%;
  border: none;
  background: transparent;
  color: var(--titlebar-text);
  display: inline-flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
}
.win-btn:hover {
  background: rgba(128, 128, 128, 0.25);
  color: var(--titlebar-text);
}
.win-btn.settings-btn,
.win-btn.running-btn,
.win-btn.resource-btn {
  width: 36px;
  position: relative;
}
.running-badge {
  position: absolute;
  top: 5px;
  right: 3px;
  min-width: 13px;
  height: 13px;
  padding: 0 3px;
  border-radius: 999px;
  background: var(--accent);
  color: #fff;
  font-size: 9px;
  font-weight: 600;
  line-height: 13px;
  text-align: center;
  pointer-events: none;
}
.win-btn.close:hover {
  background: #c42b1c;
  color: #fff;
}
</style>
