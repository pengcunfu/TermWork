<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { useGitStore } from '@/stores/git'
import { showGitError } from './gitError'

const props = defineProps<{ workspaceId: string }>()
const emit = defineEmits<{ (e: 'close'): void }>()

const git = useGitStore()
const state = computed(() => git.byWorkspace[props.workspaceId])
const remotes = computed(() => state.value?.remotes ?? [])

const newName = ref('')
const newUrl = ref('')
const saving = ref(false)
const loading = ref(false)

async function load() {
  loading.value = true
  try {
    await git.loadRemotes(props.workspaceId)
  } finally {
    loading.value = false
  }
}

async function addRemote() {
  const name = newName.value.trim()
  const url = newUrl.value.trim()
  if (!name) {
    ElMessage.warning('请输入远端名称')
    return
  }
  if (!url) {
    ElMessage.warning('请输入远端地址')
    return
  }
  if (saving.value) return
  saving.value = true
  try {
    const result = await git.addRemote(props.workspaceId, name, url)
    if (result.ok) {
      ElMessage.success(`已添加远端 ${name}`)
      newName.value = ''
      newUrl.value = ''
    } else {
      showGitError(result.message, '添加远端失败')
    }
  } finally {
    saving.value = false
  }
}

async function removeRemote(name: string) {
  try {
    await ElMessageBox.confirm(`移除远端「${name}」？本地分支与提交不受影响。`, '移除远端', {
      confirmButtonText: '移除',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  const result = await git.removeRemote(props.workspaceId, name)
  if (result.ok) ElMessage.success(`已移除远端 ${name}`)
  else showGitError(result.message, '移除远端失败')
}

onMounted(() => {
  void load()
})
</script>

<template>
  <el-dialog
    :model-value="true"
    title="管理远端仓库"
    width="520px"
    append-to-body
    :close-on-click-modal="false"
    @update:model-value="(value: boolean) => { if (!value) emit('close') }"
  >
    <div class="remotes-body">
      <div v-if="loading" class="remotes-state">正在读取远端列表…</div>
      <div v-else-if="remotes.length === 0" class="remotes-state">当前仓库尚未配置远端</div>
      <div v-for="remote in remotes" :key="remote.name" class="remote-row">
        <i class="codicon codicon-cloud"></i>
        <span class="remote-name">{{ remote.name }}</span>
        <span class="remote-url ellipsis" :title="remote.url">{{ remote.url }}</span>
        <button class="icon-btn danger" title="移除远端" @click="removeRemote(remote.name)">
          <i class="codicon codicon-trash"></i>
        </button>
      </div>

      <div class="add-section">
        <div class="add-title">添加远端</div>
        <div class="add-row">
          <input
            v-model="newName"
            class="field name"
            type="text"
            placeholder="名称（如 origin）"
            spellcheck="false"
            @keydown.enter.prevent="addRemote"
          />
          <input
            v-model="newUrl"
            class="field url"
            type="text"
            placeholder="地址（HTTPS / SSH / 本地路径）"
            spellcheck="false"
            @keydown.enter.prevent="addRemote"
          />
          <button class="primary-btn" :disabled="saving" @click="addRemote">
            {{ saving ? '添加中…' : '添加' }}
          </button>
        </div>
      </div>
    </div>
    <template #footer>
      <div class="footer">
        <button class="plain-btn" @click="emit('close')">关闭</button>
      </div>
    </template>
  </el-dialog>
</template>

<style scoped>
.remotes-body {
  display: flex;
  flex-direction: column;
  gap: 6px;
  min-height: 120px;
}
.remotes-state {
  padding: 18px 8px;
  text-align: center;
  color: var(--text-muted);
  font-size: 12.5px;
}
.remote-row {
  display: flex;
  align-items: center;
  gap: 8px;
  min-height: 30px;
  padding: 0 6px;
  border-radius: 5px;
  font-size: 12.5px;
  color: var(--text-dim);
}
.remote-row:hover {
  background: var(--bg-hover);
}
.remote-row > .codicon {
  color: var(--cyan);
  font-size: 13px;
  flex-shrink: 0;
}
.remote-name {
  width: 72px;
  flex-shrink: 0;
  color: var(--text);
  font-weight: 500;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.remote-url {
  flex: 1;
  min-width: 0;
  font-family: var(--font-mono);
  font-size: 11.5px;
  color: var(--text-muted);
}
.icon-btn {
  width: 22px;
  height: 22px;
  border: none;
  border-radius: 4px;
  background: transparent;
  color: var(--text-dim);
  cursor: pointer;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  padding: 0;
  flex-shrink: 0;
}
.icon-btn:hover {
  background: var(--bg-active);
  color: var(--text);
}
.icon-btn.danger:hover {
  background: var(--danger-soft);
  color: var(--red-text);
}
.add-section {
  margin-top: 10px;
  padding-top: 10px;
  border-top: 1px solid var(--border-subtle);
}
.add-title {
  font-size: 12px;
  font-weight: 600;
  color: var(--text-dim);
  margin-bottom: 6px;
}
.add-row {
  display: flex;
  align-items: center;
  gap: 6px;
}
.field {
  height: 28px;
  padding: 0 8px;
  border: 1px solid var(--border-strong);
  border-radius: 5px;
  background: var(--bg-input);
  color: var(--text);
  font-size: 12px;
  font-family: inherit;
  outline: none;
}
.field:focus {
  border-color: var(--focus);
}
.field.name {
  width: 110px;
  flex-shrink: 0;
}
.field.url {
  flex: 1;
  min-width: 0;
}
.primary-btn,
.plain-btn {
  height: 28px;
  padding: 0 14px;
  border-radius: 6px;
  font-size: 12.5px;
  cursor: pointer;
}
.primary-btn {
  border: none;
  background: var(--btn-primary);
  color: var(--on-accent);
  flex-shrink: 0;
}
.primary-btn:hover:not(:disabled) {
  background: var(--btn-primary-hover);
}
.primary-btn:disabled {
  opacity: 0.6;
  cursor: default;
}
.plain-btn {
  border: 1px solid var(--border-strong);
  background: transparent;
  color: var(--text-dim);
}
.plain-btn:hover {
  background: var(--bg-hover);
  color: var(--text);
}
.footer {
  display: flex;
  justify-content: flex-end;
}
</style>
