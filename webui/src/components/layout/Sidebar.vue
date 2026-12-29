<script setup lang="ts">
import { computed, onBeforeUnmount, watch } from 'vue'
import { useLayoutStore } from '@/stores/layout'
import { useWorkspacesStore } from '@/stores/workspaces'
import { useGitStore } from '@/stores/git'
import FileTree from '@/components/files/FileTree.vue'
import GitPanel from '@/components/git/GitPanel.vue'
import ClaudeSessionsPanel from '@/components/sessions/ClaudeSessionsPanel.vue'
import CodexSessionsPanel from '@/components/sessions/CodexSessionsPanel.vue'
import MakefilePanel from '@/components/make/MakefilePanel.vue'
import NpmPanel from '@/components/npm/NpmPanel.vue'
import TerminalHistoryPanel from '@/components/terminal/TerminalHistoryPanel.vue'
import ClaudeSkillsPanel from '@/components/skills/ClaudeSkillsPanel.vue'

const layout = useLayoutStore()
const workspaces = useWorkspacesStore()
const git = useGitStore()

const wsId = computed(() => workspaces.activeId)
// 路径变化时通过 key 重建文件树，避免残留旧路径的目录缓存
const wsPath = computed(() => workspaces.workspaces.find((w) => w.id === wsId.value)?.path ?? '')

const gitChangeCount = computed(() => {
  if (!wsId.value) return 0
  const status = git.byWorkspace[wsId.value]?.status
  if (!status?.isRepo) return 0
  return status.files.length
})

// Git 面板未打开时保持低频静默刷新，供角标展示；面板打开时由面板自行轮询
let pollTimer = 0
watch(
  () => [wsId.value, layout.sidebarTab] as const,
  ([id, tab]) => {
    if (pollTimer) {
      window.clearInterval(pollTimer)
      pollTimer = 0
    }
    if (!id || tab === 'git') return
    void git.refresh(id, true)
    pollTimer = window.setInterval(() => {
      const state = git.byWorkspace[id]
      if (state && !state.loading) void git.refresh(id, true)
    }, 6000)
  },
  { immediate: true },
)

onBeforeUnmount(() => {
  if (pollTimer) window.clearInterval(pollTimer)
})
</script>

<template>
  <aside class="sidebar">
    <div class="sidebar-tabs">
      <button
        class="sidebar-tab"
        :class="{ active: layout.sidebarTab === 'files' }"
        title="文件"
        @click="layout.sidebarTab = 'files'"
      >
        <i class="codicon codicon-files"></i>
      </button>
      <button
        class="sidebar-tab"
        :class="{ active: layout.sidebarTab === 'git' }"
        title="Git"
        @click="layout.sidebarTab = 'git'"
      >
        <i class="codicon codicon-source-control"></i>
        <span v-if="gitChangeCount > 0" class="tab-badge">
          {{ gitChangeCount > 99 ? '99+' : gitChangeCount }}
        </span>
      </button>
      <button
        class="sidebar-tab"
        :class="{ active: layout.sidebarTab === 'sessions' }"
        title="会话（管理 VS Code 中的 Claude Code 会话）"
        @click="layout.sidebarTab = 'sessions'"
      >
        <i class="codicon codicon-comment-discussion"></i>
      </button>
      <button
        class="sidebar-tab"
        :class="{ active: layout.sidebarTab === 'codex' }"
        title="Codex 会话（管理 Codex 会话）"
        @click="layout.sidebarTab = 'codex'"
      >
        <i class="codicon codicon-hubot"></i>
      </button>
      <button
        class="sidebar-tab"
        :class="{ active: layout.sidebarTab === 'makefile' }"
        title="Makefile（识别并执行 Makefile 中的命令）"
        @click="layout.sidebarTab = 'makefile'"
      >
        <i class="codicon codicon-tools"></i>
      </button>
      <button
        class="sidebar-tab"
        :class="{ active: layout.sidebarTab === 'npm' }"
        title="npm 脚本（识别并执行 package.json 中的 scripts）"
        @click="layout.sidebarTab = 'npm'"
      >
        <i class="codicon codicon-package"></i>
      </button>
      <button
        class="sidebar-tab"
        :class="{ active: layout.sidebarTab === 'history' }"
        title="历史终端（回收后的终端可在此恢复）"
        @click="layout.sidebarTab = 'history'"
      >
        <i class="codicon codicon-history"></i>
      </button>
      <button
        class="sidebar-tab"
        :class="{ active: layout.sidebarTab === 'skills' }"
        title="技能（查看 Claude Code 技能内容并同步备份）"
        @click="layout.sidebarTab = 'skills'"
      >
        <i class="codicon codicon-book"></i>
      </button>
    </div>
    <div class="sidebar-body">
      <template v-if="wsId">
        <FileTree v-show="layout.sidebarTab === 'files'" :key="'ft-' + wsId + '-' + wsPath" :workspace-id="wsId" />
        <GitPanel v-if="layout.sidebarTab === 'git'" :key="'git-' + wsId" :workspace-id="wsId" />
        <ClaudeSessionsPanel
          v-if="layout.sidebarTab === 'sessions'"
          :key="'sessions-' + wsId"
          :workspace-id="wsId"
        />
        <CodexSessionsPanel
          v-if="layout.sidebarTab === 'codex'"
          :key="'codex-' + wsId"
          :workspace-id="wsId"
        />
        <MakefilePanel
          v-if="layout.sidebarTab === 'makefile'"
          :key="'make-' + wsId"
          :workspace-id="wsId"
        />
        <NpmPanel
          v-if="layout.sidebarTab === 'npm'"
          :key="'npm-' + wsId"
          :workspace-id="wsId"
        />
        <TerminalHistoryPanel
          v-if="layout.sidebarTab === 'history'"
          :key="'history-' + wsId"
          :workspace-id="wsId"
        />
        <ClaudeSkillsPanel
          v-if="layout.sidebarTab === 'skills'"
          :key="'skills-' + wsId"
          :workspace-id="wsId"
        />
      </template>
      <div v-else class="empty-hint">点击左侧 + 添加项目文件夹作为工作空间</div>
    </div>
  </aside>
</template>

<style scoped>
.sidebar {
  width: 100%;
  height: 100%;
  display: flex;
  flex-direction: column;
  min-width: 0;
  min-height: 0;
  background: var(--bg-sidebar);
}
.sidebar-tabs {
  display: flex;
  align-items: center;
  height: 36px;
  flex-shrink: 0;
  border-bottom: 1px solid var(--border-subtle);
  background: var(--bg-sidebar);
}
.sidebar-tab {
  position: relative;
  width: 36px;
  height: 28px;
  padding: 0;
  display: flex;
  align-items: center;
  justify-content: center;
  border: none;
  background: transparent;
  color: var(--text-muted);
  font-size: 16px;
  cursor: pointer;
  border-radius: var(--radius);
  margin: 0 2px;
  flex-shrink: 0;
}
.sidebar-tab:hover {
  color: var(--text-dim);
  background: var(--bg-hover);
}
.sidebar-tab.active {
  color: var(--text);
  background: var(--bg-active);
}
.tab-badge {
  position: absolute;
  top: 0;
  right: 0;
  min-width: 14px;
  height: 14px;
  padding: 0 3px;
  border-radius: 999px;
  background: var(--accent);
  color: #fff;
  font-size: 9px;
  font-weight: 700;
  line-height: 14px;
  text-align: center;
  box-sizing: border-box;
  pointer-events: none;
}
.sidebar-body {
  flex: 1;
  min-height: 0;
  position: relative;
  display: flex;
  flex-direction: column;
}
.sidebar-body > * {
  flex: 1;
  min-height: 0;
}
</style>
