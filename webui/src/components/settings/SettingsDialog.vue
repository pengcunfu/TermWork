<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useAppStore } from '@/stores/app'
import {
  useLayoutStore,
  parseHiddenDirs,
  RECLAIM_MINUTES_DEFAULT,
  RECLAIM_MINUTES_MIN,
  RECLAIM_MINUTES_MAX,
} from '@/stores/layout'
import { useUpdateStore } from '@/stores/update'

const props = defineProps<{ modelValue: boolean }>()
const emit = defineEmits<{ 'update:modelValue': [value: boolean] }>()

const app = useAppStore()
const layout = useLayoutStore()
const update = useUpdateStore()

type SettingsCategory = 'appearance' | 'files' | 'editor' | 'terminal' | 'update' | 'about'

const categories: { key: SettingsCategory; label: string; icon: string }[] = [
  { key: 'appearance', label: '外观', icon: 'M12 3a9 9 0 1 0 9 9c0-.8-.7-1.5-1.5-1.5H17a2 2 0 0 1-2-2V6.5C15 5.1 13.9 3 12 3Z' },
  { key: 'files', label: '文件', icon: 'M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V7Z' },
  { key: 'editor', label: '编辑器', icon: 'M4 6h16M4 12h10M4 18h13' },
  { key: 'terminal', label: '终端', icon: 'M4 5h16v14H4zM7.5 10l2.5 2-2.5 2M12.5 14h4' },
  { key: 'update', label: '更新', icon: 'M12 4v10m0 0-4-4m4 4 4-4M5 19h14' },
  { key: 'about', label: '关于', icon: 'M12 8h.01M11 12h1v5h1M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18Z' },
]

const activeCategory = ref<SettingsCategory>('appearance')
const hiddenDirsText = ref(layout.hiddenDirs.join(', '))
const reclaimMinutesText = ref(String(layout.terminalReclaimMinutes))

function commitReclaimMinutes() {
  const parsed = Number(reclaimMinutesText.value)
  if (!Number.isFinite(parsed) || parsed <= 0) {
    reclaimMinutesText.value = String(layout.terminalReclaimMinutes)
    return
  }
  layout.setTerminalReclaimMinutes(parsed)
  reclaimMinutesText.value = String(layout.terminalReclaimMinutes)
}

function commitHiddenDirs() {
  layout.setHiddenDirs(parseHiddenDirs(hiddenDirsText.value))
  hiddenDirsText.value = layout.hiddenDirs.join(', ')
}

const updateDesc = computed(() => {
  if (update.checking) return '正在获取最新版本信息…'
  if (update.error) return update.error
  if (update.hasUpdate && update.info?.version) {
    return `发现新版本 v${update.info.version}（当前 v${update.info.currentVersion}）`
  }
  if (update.checkedOnce) return `当前已是最新版本（v${update.info?.currentVersion || app.info?.version || '-'}）`
  return '检查 GitHub Releases 是否有新版本'
})

// 打开设置时静默刷新一次更新状态（同时获取可回滚状态），不打扰用户
watch(
  () => props.modelValue,
  (open) => {
    if (!open) {
      commitHiddenDirs()
      commitReclaimMinutes()
      return
    }
    hiddenDirsText.value = layout.hiddenDirs.join(', ')
    reclaimMinutesText.value = String(layout.terminalReclaimMinutes)
    if (!update.checkedOnce && !update.checking && !update.downloading) {
      void update.check(true)
    }
  },
)

function close() {
  emit('update:modelValue', false)
}
</script>

<template>
  <el-dialog
    :model-value="modelValue"
    title="系统设置"
    width="720px"
    append-to-body
    :close-on-click-modal="true"
    @update:model-value="emit('update:modelValue', $event)"
  >
    <div class="settings-layout">
      <nav class="settings-nav">
        <button
          v-for="item in categories"
          :key="item.key"
          type="button"
          class="nav-item"
          :class="{ active: activeCategory === item.key }"
          @click="activeCategory = item.key"
        >
          <svg class="nav-icon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round">
            <path :d="item.icon" />
          </svg>
          <span>{{ item.label }}</span>
        </button>
      </nav>

      <div class="settings-body">
        <template v-if="activeCategory === 'appearance'">
          <div class="section-title">外观</div>
          <div class="setting-row">
            <div class="setting-text">
              <div class="setting-label">主题</div>
              <div class="setting-desc">切换深色或浅色界面</div>
            </div>
            <div class="segmented">
              <button
                type="button"
                :class="{ active: layout.theme === 'dark' }"
                @click="layout.applyTheme('dark')"
              >
                深色
              </button>
              <button
                type="button"
                :class="{ active: layout.theme === 'light' }"
                @click="layout.applyTheme('light')"
              >
                浅色
              </button>
            </div>
          </div>
          <div class="setting-row">
            <div class="setting-text">
              <div class="setting-label">工作空间栏布局</div>
              <div class="setting-desc">图标竖排或列表显示项目</div>
            </div>
            <div class="segmented">
              <button
                type="button"
                :class="{ active: layout.workspaceRailMode === 'icons' }"
                @click="layout.setWorkspaceRailMode('icons')"
              >
                图标
              </button>
              <button
                type="button"
                :class="{ active: layout.workspaceRailMode === 'list' }"
                @click="layout.setWorkspaceRailMode('list')"
              >
                列表
              </button>
            </div>
          </div>
        </template>

        <template v-else-if="activeCategory === 'files'">
          <div class="section-title">文件</div>
          <div class="setting-row column">
            <div class="setting-text">
              <div class="setting-label">隐藏目录</div>
              <div class="setting-desc">
                资源管理器中按目录名隐藏这些文件夹，多个用逗号或空格分隔；留空则不隐藏任何目录
              </div>
            </div>
            <input
              v-model="hiddenDirsText"
              class="text-input"
              type="text"
              placeholder="例如 node_modules, .git, dist"
              spellcheck="false"
              @change="commitHiddenDirs"
              @keydown.enter.prevent="commitHiddenDirs"
            />
          </div>
        </template>

        <template v-else-if="activeCategory === 'editor'">
          <div class="section-title">编辑器</div>
          <div class="setting-row">
            <div class="setting-text">
              <div class="setting-label">自动换行</div>
              <div class="setting-desc">超出宽度的长行自动折行显示</div>
            </div>
            <button
              type="button"
              class="switch"
              :class="{ on: layout.wordWrap }"
              role="switch"
              :aria-checked="layout.wordWrap"
              :title="layout.wordWrap ? '关闭自动换行' : '开启自动换行'"
              @click="layout.toggleWordWrap()"
            >
              <span class="switch-knob"></span>
            </button>
          </div>
        </template>

        <template v-else-if="activeCategory === 'terminal'">
          <div class="section-title">终端</div>
          <div class="setting-row">
            <div class="setting-text">
              <div class="setting-label">自动回收空闲终端</div>
              <div class="setting-desc">
                长时间未查看且没有任务运行的终端会自动关闭并移入侧栏「历史终端」，释放内存；正在运行的终端不会被回收
              </div>
            </div>
            <button
              type="button"
              class="switch"
              :class="{ on: layout.autoReclaimTerminals }"
              role="switch"
              :aria-checked="layout.autoReclaimTerminals"
              :title="layout.autoReclaimTerminals ? '关闭自动回收空闲终端' : '开启自动回收空闲终端'"
              @click="layout.toggleAutoReclaimTerminals()"
            >
              <span class="switch-knob"></span>
            </button>
          </div>
          <div class="setting-row">
            <div class="setting-text">
              <div class="setting-label">空闲回收时间（分钟）</div>
              <div class="setting-desc">
                超过该时间未被查看的终端才允许回收，默认 {{ RECLAIM_MINUTES_DEFAULT }} 分钟，范围
                {{ RECLAIM_MINUTES_MIN }}–{{ RECLAIM_MINUTES_MAX }} 分钟
              </div>
            </div>
            <input
              v-model="reclaimMinutesText"
              class="text-input minutes-input"
              type="number"
              :min="RECLAIM_MINUTES_MIN"
              :max="RECLAIM_MINUTES_MAX"
              :disabled="!layout.autoReclaimTerminals"
              spellcheck="false"
              @change="commitReclaimMinutes"
              @keydown.enter.prevent="commitReclaimMinutes"
              @blur="commitReclaimMinutes"
            />
          </div>
        </template>

        <template v-else-if="activeCategory === 'update'">
          <div class="section-title">更新</div>
          <div class="setting-row">
            <div class="setting-text">
              <div class="setting-label">
                <template v-if="update.downloading && update.applying">正在安装并重启…</template>
                <template v-else-if="update.downloading">正在下载更新 {{ update.progress }}%</template>
                <template v-else-if="update.hasUpdate && update.info?.version">发现新版本 v{{ update.info.version }}</template>
                <template v-else-if="update.checking">正在检查更新…</template>
                <template v-else>当前版本 v{{ app.info?.version || '-' }}</template>
              </div>
              <div class="setting-desc" :class="{ 'update-error': !!update.error }">{{ updateDesc }}</div>
            </div>
            <button
              type="button"
              class="dialog-btn"
              :disabled="update.checking || update.downloading"
              @click="update.check(false)"
            >
              {{ update.checking ? '检查中…' : '检查更新' }}
            </button>
          </div>

          <div v-if="update.downloading" class="update-progress">
            <div class="update-progress-track">
              <div class="update-progress-bar" :style="{ width: update.progress + '%' }"></div>
            </div>
            <span class="update-progress-text">
              {{ update.applying ? '下载完成，正在安装并重启…' : `${update.progress}%` }}
            </span>
          </div>

          <div v-if="update.hasUpdate && !update.downloading" class="update-card">
            <div v-if="update.info?.notes" class="update-notes">{{ update.info.notes }}</div>
            <div class="update-actions">
              <button type="button" class="dialog-btn primary" @click="update.downloadAndApply()">
                下载并安装 v{{ update.info?.version }}
              </button>
            </div>
          </div>

          <div class="setting-row">
            <div class="setting-text">
              <div class="setting-label">启动时自动检查更新</div>
              <div class="setting-desc">后台静默检查，发现新版本时提示；安装前仍会征求确认</div>
            </div>
            <button
              type="button"
              class="switch"
              :class="{ on: update.autoCheck }"
              role="switch"
              :aria-checked="update.autoCheck"
              :title="update.autoCheck ? '关闭启动时自动检查更新' : '开启启动时自动检查更新'"
              @click="update.toggleAutoCheck()"
            >
              <span class="switch-knob"></span>
            </button>
          </div>

          <div v-if="update.canRollback" class="setting-row">
            <div class="setting-text">
              <div class="setting-label">回滚到上一版本</div>
              <div class="setting-desc">恢复更新前备份的程序文件并重启应用</div>
            </div>
            <button type="button" class="dialog-btn" @click="update.rollback()">回滚</button>
          </div>
        </template>

        <template v-else>
          <div class="section-title">关于</div>
          <div class="about-row">
            <span class="about-label">应用</span>
            <span class="about-value">{{ app.info?.name || '燧岚工作台' }}</span>
          </div>
          <div class="about-row">
            <span class="about-label">版本</span>
            <span class="about-value">v{{ app.info?.version || '-' }}</span>
          </div>
          <div class="about-row">
            <span class="about-label">运行模式</span>
            <span class="about-value">
              <span v-if="app.info?.devMode" class="dev-tag">开发模式（Debug 构建）</span>
              <span v-else>正式版</span>
            </span>
          </div>
          <div class="about-row">
            <span class="about-label">数据目录</span>
            <span class="about-value selectable mono" :title="app.info?.dataDir">
              {{ app.info?.dataDir || '-' }}
            </span>
          </div>
        </template>
      </div>
    </div>
    <template #footer>
      <button type="button" class="dialog-btn primary" @click="close">完成</button>
    </template>
  </el-dialog>
</template>

<style scoped>
.settings-layout {
  display: flex;
  gap: 20px;
  min-height: 360px;
}
.settings-nav {
  display: flex;
  flex-direction: column;
  gap: 2px;
  width: 140px;
  flex-shrink: 0;
  padding-right: 14px;
  border-right: 1px solid var(--border-subtle);
}
.nav-item {
  display: flex;
  align-items: center;
  gap: 8px;
  height: 34px;
  padding: 0 10px;
  border: none;
  border-radius: 7px;
  background: transparent;
  color: var(--text-dim);
  font-size: 13px;
  text-align: left;
  cursor: pointer;
  transition: background 0.15s ease, color 0.15s ease;
}
.nav-item:hover {
  background: var(--bg-hover);
  color: var(--text);
}
.nav-item.active {
  background: var(--accent-soft, rgba(64, 158, 255, 0.14));
  color: var(--accent);
  font-weight: 500;
}
.nav-icon {
  width: 16px;
  height: 16px;
  flex-shrink: 0;
}
.settings-body {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 8px;
  max-height: 460px;
  overflow-y: auto;
  padding-right: 4px;
}
.settings-body > .section-title {
  margin-bottom: 2px;
}
.section-title {
  font-size: 11.5px;
  font-weight: 600;
  letter-spacing: 0.4px;
  color: var(--text-muted);
  text-transform: uppercase;
  margin-bottom: 2px;
}
.setting-row {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 16px;
  padding: 10px 12px;
  border-radius: 8px;
  background: var(--bg-panel-2);
  border: 1px solid var(--border-subtle);
}
.setting-text {
  min-width: 0;
}
.setting-row.column {
  flex-direction: column;
  align-items: stretch;
  gap: 8px;
}
.text-input {
  width: 100%;
  height: 30px;
  padding: 0 10px;
  border-radius: 6px;
  border: 1px solid var(--border);
  background: var(--bg-input);
  color: var(--text);
  font-size: 12.5px;
  outline: none;
  box-sizing: border-box;
}
.text-input:focus {
  border-color: var(--accent);
}
.text-input::placeholder {
  color: var(--text-muted);
}
.minutes-input {
  width: 84px;
  flex-shrink: 0;
}
.minutes-input:disabled {
  opacity: 0.55;
  cursor: default;
}
.setting-label {
  font-size: 13px;
  font-weight: 500;
  color: var(--text);
}
.setting-desc {
  margin-top: 1px;
  font-size: 11.5px;
  color: var(--text-dim);
}
.segmented {
  display: inline-flex;
  padding: 2px;
  border-radius: 7px;
  background: var(--bg-input);
  border: 1px solid var(--border);
  flex-shrink: 0;
}
.segmented button {
  height: 26px;
  min-width: 52px;
  padding: 0 10px;
  border: none;
  border-radius: 5px;
  background: transparent;
  color: var(--text-dim);
  font-size: 12px;
  cursor: pointer;
}
.segmented button:hover {
  color: var(--text);
  background: var(--bg-hover);
}
.segmented button.active {
  background: var(--accent);
  color: var(--on-accent);
}
.segmented button.active:hover {
  background: var(--accent);
}
.switch {
  position: relative;
  width: 38px;
  height: 22px;
  padding: 0;
  border-radius: 999px;
  border: 1px solid var(--border-strong);
  background: var(--bg-input);
  cursor: pointer;
  flex-shrink: 0;
  transition: background 0.15s ease, border-color 0.15s ease;
}
.switch-knob {
  position: absolute;
  top: 2px;
  left: 2px;
  width: 16px;
  height: 16px;
  border-radius: 50%;
  background: var(--text-dim);
  transition: transform 0.15s ease, background 0.15s ease;
}
.switch.on {
  background: var(--accent);
  border-color: var(--accent);
}
.switch.on .switch-knob {
  transform: translateX(16px);
  background: var(--on-accent);
}
.about-row {
  display: flex;
  align-items: baseline;
  gap: 12px;
  padding: 5px 12px;
  font-size: 12.5px;
}
.about-label {
  width: 60px;
  flex-shrink: 0;
  color: var(--text-dim);
}
.about-value {
  min-width: 0;
  color: var(--text);
  overflow-wrap: anywhere;
}
.dev-tag {
  padding: 1px 6px;
  border-radius: 4px;
  background: #d97706;
  color: #fff;
  font-size: 11px;
  font-weight: 600;
}
.mono {
  font-family: var(--font-mono);
  font-size: 12px;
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
.dialog-btn:disabled {
  opacity: 0.55;
  cursor: default;
}
.dialog-btn:disabled:hover {
  background: transparent;
}
.dialog-btn.primary {
  border-color: var(--accent);
  background: var(--accent);
  color: #fff;
}
.dialog-btn.primary:hover {
  background: var(--accent-hover);
}
.update-error {
  color: #e06c75;
}
.update-card {
  margin-top: 2px;
  padding: 10px 12px;
  border-radius: 8px;
  background: var(--bg-panel-2);
  border: 1px solid var(--border-subtle);
  display: flex;
  flex-direction: column;
  gap: 10px;
}
.update-notes {
  max-height: 160px;
  overflow: auto;
  white-space: pre-wrap;
  font-size: 12px;
  line-height: 1.55;
  color: var(--text-dim);
}
.update-actions {
  display: flex;
  justify-content: flex-end;
}
.update-progress {
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 8px 12px;
}
.update-progress-track {
  flex: 1;
  height: 6px;
  border-radius: 999px;
  background: var(--bg-input);
  border: 1px solid var(--border-subtle);
  overflow: hidden;
}
.update-progress-bar {
  height: 100%;
  background: var(--accent);
  transition: width 0.2s ease;
}
.update-progress-text {
  flex-shrink: 0;
  font-size: 11.5px;
  color: var(--text-dim);
}
</style>
