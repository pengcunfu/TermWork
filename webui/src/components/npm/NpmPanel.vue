<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { rpc } from '@/bridge/rpc'
import { useNpmStore } from '@/stores/npm'
import { useTerminalsStore } from '@/stores/terminals'
import type { NpmScriptInfo } from '@/bridge/contracts'

const props = defineProps<{ workspaceId: string }>()
const store = useNpmStore()
const terminals = useTerminalsStore()
const query = ref('')

const state = computed(() => store.byWorkspace[props.workspaceId])
const scripts = computed(() => state.value?.scripts ?? [])
const manager = computed(() => state.value?.packageManager || 'npm')

const filteredScripts = computed(() => {
  const q = query.value.trim().toLowerCase()
  if (!q) return scripts.value
  return scripts.value.filter(
    (s) => s.name.toLowerCase().includes(q) || s.command.toLowerCase().includes(q),
  )
})

function refresh() {
  void store.refresh(props.workspaceId, !!state.value?.loaded)
}

function run(script: NpmScriptInfo) {
  terminals.createTab(props.workspaceId, {
    command: `${manager.value} run ${script.name}`,
    title: `${manager.value} · ${script.name}`,
  })
  terminals.setFocusedPane(props.workspaceId, terminals.firstLeafId(props.workspaceId))
}

watch(
  () => props.workspaceId,
  () => {
    query.value = ''
    void store.refresh(props.workspaceId, !!state.value?.loaded)
  },
  { immediate: true },
)

// 根目录文件变化时（编辑 / 新增 / 删除 package.json 或锁文件）静默重新识别
let offFilesChanged: (() => void) | null = null

onMounted(() => {
  offFilesChanged = rpc.on('files.changed', (event) => {
    if (event.workspaceId !== props.workspaceId) return
    if (!event.full && !event.dirs.includes('')) return
    void store.refresh(props.workspaceId, true)
  })
})

onBeforeUnmount(() => {
  offFilesChanged?.()
  offFilesChanged = null
})
</script>

<template>
  <div class="npm-panel">
    <div class="npm-header">
      <span class="npm-title">{{ state?.file || 'package.json' }}</span>
      <span class="total-badge">{{ scripts.length }}</span>
      <span class="manager-tag" :title="`检测到的包管理器：${manager}`">{{ manager }}</span>
      <span class="spacer"></span>
      <button class="icon-btn" title="重新识别 package.json" @click="refresh">
        <svg width="13" height="13" viewBox="0 0 14 14">
          <path d="M12 7a5 5 0 1 1-1.5-3.5M12 2.5v2.6H9.4" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round" />
        </svg>
      </button>
    </div>

    <div v-if="state?.exists && !state?.error" class="search-wrap">
      <input
        v-model="query"
        class="search-input"
        type="text"
        placeholder="搜索脚本或命令"
        spellcheck="false"
      />
      <button v-if="query" class="clear-btn" title="清空搜索" @click="query = ''">×</button>
    </div>

    <div v-if="state?.error" class="npm-error">{{ state.error }}</div>

    <div v-if="state?.exists && !state?.error && scripts.length > 0" class="npm-hint">
      双击脚本在终端中执行 <code>{{ manager }} run &lt;脚本&gt;</code>
    </div>

    <div class="npm-body">
      <div v-if="!state?.loaded && state?.loading" class="empty-hint">正在识别 package.json…</div>
      <div v-else-if="!state?.loaded && !state?.error" class="empty-hint">等待 package.json 识别…</div>
      <div v-else-if="!state?.exists" class="npm-empty">
        <div class="empty-title">当前工作空间根目录没有 package.json</div>
        <div class="empty-tip">在根目录放置 package.json 并定义 scripts 后，脚本会自动显示在这里。</div>
      </div>
      <div v-else-if="state?.error" class="npm-empty">
        <div class="empty-title">package.json 无法解析</div>
        <div class="empty-tip">请检查 {{ state.file || 'package.json' }} 的 JSON 格式。</div>
      </div>
      <div v-else-if="scripts.length === 0" class="npm-empty">
        <div class="empty-title">没有识别到 npm 脚本</div>
        <div class="empty-tip">请检查 {{ state.file || 'package.json' }} 中是否定义了 scripts。</div>
      </div>
      <div v-else-if="filteredScripts.length === 0" class="npm-empty">
        <div class="empty-title">没有匹配的脚本</div>
        <div class="empty-tip">换个关键词，或清空搜索后再看看。</div>
      </div>

      <div
        v-for="script in filteredScripts"
        :key="script.name"
        class="npm-row"
        :title="`双击执行 ${manager} run ${script.name}\n${script.command}`"
        @dblclick="run(script)"
      >
        <span class="npm-name">{{ script.name }}</span>
        <span class="npm-command" :title="script.command">{{ script.command }}</span>
      </div>
    </div>
  </div>
</template>

<style scoped>
.npm-panel {
  display: flex;
  flex-direction: column;
  height: 100%;
  min-height: 0;
  background: var(--bg-sidebar);
}
.npm-header {
  height: 32px;
  flex-shrink: 0;
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 0 6px 0 10px;
  border-bottom: 1px solid var(--border-subtle);
}
.npm-title {
  font-size: 12px;
  font-weight: 600;
  color: var(--text-dim);
  letter-spacing: 0.3px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.total-badge {
  background: var(--bg-panel-2);
  color: var(--text-muted);
  border-radius: 8px;
  font-size: 10.5px;
  padding: 0 6px;
  line-height: 15px;
}
.manager-tag {
  flex-shrink: 0;
  border-radius: 4px;
  padding: 0 5px;
  line-height: 15px;
  font-size: 10px;
  color: var(--accent-hover);
  background: var(--accent-soft);
  border: 1px solid var(--accent-border);
}
.spacer {
  flex: 1;
}
.search-wrap {
  position: relative;
  padding: 8px 8px 4px;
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
  top: 22px;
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
.npm-hint {
  flex-shrink: 0;
  padding: 2px 10px 6px;
  font-size: 11px;
  color: var(--text-muted);
}
.npm-hint code {
  font-family: var(--font-mono);
  font-size: 10.5px;
  color: var(--text-dim);
}
.npm-error {
  margin: 0 8px 6px;
  padding: 6px 8px;
  border-radius: 6px;
  background: var(--danger-soft);
  color: var(--red-text);
  font-size: 11.5px;
  word-break: break-all;
}
.npm-body {
  flex: 1;
  min-height: 0;
  overflow: auto;
  padding: 0 8px 10px;
  display: flex;
  flex-direction: column;
  gap: 6px;
}
.npm-empty {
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
.npm-row {
  display: flex;
  align-items: center;
  gap: 8px;
  min-width: 0;
  border: 1px solid var(--border-subtle);
  border-radius: 8px;
  background: var(--bg-panel-2);
  padding: 6px 9px;
  cursor: pointer;
  user-select: none;
  transition: border-color 0.12s, background 0.12s;
}
.npm-row:hover {
  border-color: var(--border-strong);
  background: var(--bg-hover);
}
.npm-name {
  flex-shrink: 0;
  max-width: 45%;
  overflow: hidden;
  text-overflow: ellipsis;
  font-family: var(--font-mono);
  font-size: 12.5px;
  font-weight: 500;
  color: var(--text);
  white-space: nowrap;
}
.npm-command {
  flex: 1;
  min-width: 0;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
  font-family: var(--font-mono);
  font-size: 11px;
  color: var(--text-muted);
}
</style>
