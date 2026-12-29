<script setup lang="ts">
import { computed } from 'vue'
import { ElMessage } from 'element-plus'
import { useAppStore } from '@/stores/app'
import { useWorkspacesStore } from '@/stores/workspaces'
import { useTerminalsStore, type PaneNode } from '@/stores/terminals'
import { useGitStore } from '@/stores/git'
import { useLayoutStore } from '@/stores/layout'

const app = useAppStore()
const workspaces = useWorkspacesStore()
const terminals = useTerminalsStore()
const git = useGitStore()
const layout = useLayoutStore()

const active = computed(() => workspaces.active)

function countLeaves(node: PaneNode | undefined): number {
  if (!node) return 0
  if (node.type === 'leaf') return 1
  return countLeaves(node.first) + countLeaves(node.second)
}

const terminalCount = computed(() => {
  const wsId = workspaces.activeId
  if (!wsId) return 0
  const state = terminals.byWorkspace[wsId]
  if (!state) return 0
  return state.tabs.reduce((sum, tab) => sum + countLeaves(tab.root), 0)
})

const activeWsId = computed(() => workspaces.activeId)
const gitState = computed(() => (activeWsId.value ? git.byWorkspace[activeWsId.value] : undefined))
const gitStatus = computed(() => gitState.value?.status)

const gitBranchLabel = computed(() => {
  const s = gitStatus.value
  if (!s?.isRepo) return ''
  if (s.detached) return '分离头指针'
  return s.branch || 'HEAD'
})

const gitChangeCount = computed(() => (gitStatus.value?.isRepo ? gitStatus.value.files.length : 0))
const gitAhead = computed(() => gitStatus.value?.ahead ?? 0)
const gitBehind = computed(() => gitStatus.value?.behind ?? 0)
const gitBusy = computed(() => {
  const s = gitState.value
  return !!s && (s.pushing || s.pulling || s.syncing)
})

const gitBranchTitle = computed(() => {
  const s = gitStatus.value
  if (!s?.isRepo) return ''
  const lines = [`当前分支：${gitBranchLabel.value}`]
  if (s.upstream) lines.push(`上游分支：${s.upstream}`)
  if (gitChangeCount.value > 0) lines.push(`${gitChangeCount.value} 处未提交的更改`)
  lines.push('点击打开 Git 面板')
  return lines.join('\n')
})

const gitSyncTitle = computed(() => {
  const s = gitStatus.value
  if (!s?.isRepo) return ''
  if (!s.upstream) return `发布当前分支 ${s.branch || ''}（推送并设置上游）`
  if (s.ahead > 0 && s.behind > 0) return `分支已分叉：领先 ${s.ahead}，落后 ${s.behind}，点击同步`
  if (s.ahead > 0) return `待推送 ↑${s.ahead} 到 ${s.upstream}，点击同步`
  if (s.behind > 0) return `待拉取 ↓${s.behind} 自 ${s.upstream}，点击同步`
  return `与 ${s.upstream} 已同步，点击同步`
})

const canGitSync = computed(() => {
  const s = gitStatus.value
  if (!s?.isRepo || s.detached || !s.hasHead) return false
  if (s.upstream) return true
  return (gitState.value?.remotes.length ?? 0) > 0
})

const gitSyncLabel = computed(() => {
  const s = gitStatus.value
  if (!s?.isRepo) return ''
  if (!s.upstream) return '发布分支'
  if (gitBusy.value) return '同步中…'
  const parts: string[] = []
  if (s.ahead > 0) parts.push(`↑${s.ahead}`)
  if (s.behind > 0) parts.push(`↓${s.behind}`)
  return parts.length > 0 ? `同步 ${parts.join(' ')}` : '同步'
})

function openGitPanel() {
  layout.sidebarCollapsed = false
  layout.sidebarTab = 'git'
}

async function onGitSync() {
  const id = activeWsId.value
  const s = gitStatus.value
  if (!id || !s?.isRepo) {
    openGitPanel()
    return
  }
  if (s.upstream) {
    const result = await git.sync(id)
    if (result.ok) ElMessage.success('同步成功')
    else ElMessage.error(result.message || '同步失败')
  } else {
    const result = await git.push(id)
    if (result.ok) ElMessage.success('已发布分支并设置上游')
    else ElMessage.error(result.message || '发布分支失败')
  }
}
</script>

<template>
  <footer class="statusbar">
    <span class="item path ellipsis" :title="active?.path">{{ active?.path || '未打开工作空间' }}</span>
    <span class="spacer"></span>
    <button
      v-if="gitStatus?.isRepo"
      class="item link git-item"
      :title="gitBranchTitle"
      @click="openGitPanel"
    >
      <i
        class="codicon branch-icon"
        :class="gitStatus.detached ? 'codicon-git-commit' : 'codicon-git-branch'"
      ></i>
      <span>{{ gitBranchLabel }}</span>
      <span v-if="gitStatus.upstream && (gitAhead > 0 || gitBehind > 0)" class="sb-ab">
        <span v-if="gitAhead > 0">↑{{ gitAhead }}</span>
        <span v-if="gitBehind > 0">↓{{ gitBehind }}</span>
      </span>
      <span v-if="gitChangeCount > 0" class="sb-changes" :title="`${gitChangeCount} 处未提交的更改`">
        {{ gitChangeCount }}
      </span>
    </button>
    <button
      v-if="canGitSync"
      class="item link git-item"
      :disabled="gitBusy"
      :title="gitSyncTitle"
      @click="onGitSync"
    >
      <i
        class="codicon"
        :class="
          gitBusy
            ? 'codicon-loading spin'
            : gitStatus?.upstream
              ? 'codicon-sync'
              : 'codicon-cloud-upload'
        "
      ></i>
      <span>{{ gitSyncLabel }}</span>
    </button>
    <button
      v-if="layout.statusBlame"
      class="item link git-item blame-item"
      :title="`${layout.statusBlame}\n点击打开 Git 面板`"
      @click="openGitPanel"
    >
      <i class="codicon codicon-git-commit"></i>
      <span class="ellipsis">{{ layout.statusBlame }}</span>
    </button>
    <span class="item">{{ terminalCount }} 个终端</span>
    <span class="item muted">{{ app.info?.name }} v{{ app.info?.version }}</span>
    <span v-if="app.info?.devMode" class="dev-tag" title="开发模式（Debug 构建）">开发模式</span>
  </footer>
</template>

<style scoped>
.statusbar {
  height: var(--statusbar-h);
  background: var(--statusbar-bg);
  border-top: 1px solid var(--statusbar-border);
  display: flex;
  align-items: center;
  gap: 12px;
  padding: 0 10px;
  font-size: 11.5px;
  color: var(--statusbar-fg);
  flex-shrink: 0;
}
.spacer {
  flex: 1;
}
.item {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  white-space: nowrap;
}
.path {
  max-width: 46vw;
  color: var(--statusbar-fg-strong);
}
.link {
  border: none;
  background: transparent;
  color: inherit;
  cursor: pointer;
  padding: 0 4px;
  height: 100%;
  font-size: 11.5px;
  font-family: inherit;
}
.link:hover {
  background: var(--statusbar-hover);
}
.link:disabled {
  opacity: 0.75;
  cursor: default;
}
.git-item {
  gap: 4px;
}
.git-item .codicon {
  font-size: 12px;
}
.sb-ab {
  display: inline-flex;
  gap: 3px;
  color: var(--statusbar-fg-strong);
  font-size: 10.5px;
}
.sb-changes {
  min-width: 14px;
  height: 14px;
  padding: 0 4px;
  border-radius: 7px;
  background: var(--accent);
  color: #fff;
  font-size: 9.5px;
  font-weight: 600;
  line-height: 14px;
  text-align: center;
}
.blame-item {
  max-width: 36vw;
  min-width: 0;
  overflow: hidden;
}
.blame-item .ellipsis {
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.spin {
  animation: spin 1s linear infinite;
}
@keyframes spin {
  from {
    transform: rotate(0deg);
  }
  to {
    transform: rotate(360deg);
  }
}
.dev-tag {
  padding: 0 5px;
  border-radius: 3px;
  background: #d97706;
  color: #fff;
  font-size: 10px;
  font-weight: 600;
  line-height: 15px;
  flex-shrink: 0;
}
.muted {
  color: var(--statusbar-fg);
}
.branch-icon {
  color: inherit;
  font-size: 12px;
}
</style>
