<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { ElMessage } from 'element-plus'
import { useGitStore } from '@/stores/git'
import { showGitError } from './gitError'

const props = defineProps<{ workspaceId: string }>()
const emit = defineEmits<{ (e: 'close'): void }>()

const git = useGitStore()
const loading = ref(true)
const saving = ref(false)
const name = ref('')
const email = ref('')
const globalScope = ref(false)

async function load() {
  loading.value = true
  try {
    const identity = await git.getIdentity(props.workspaceId)
    name.value = identity.name
    email.value = identity.email
  } catch (error) {
    showGitError(error instanceof Error ? error.message : String(error))
  } finally {
    loading.value = false
  }
}

async function save() {
  if (saving.value) return
  if (!name.value.trim() || !email.value.trim()) {
    ElMessage.warning('请填写提交者名称与邮箱')
    return
  }
  saving.value = true
  try {
    const result = await git.setIdentity(props.workspaceId, name.value.trim(), email.value.trim(), globalScope.value)
    if (result.ok) {
      ElMessage.success(globalScope.value ? '已保存全局 Git 身份' : '已保存仓库本地 Git 身份')
      emit('close')
    } else {
      showGitError(result.message, '保存失败')
    }
  } finally {
    saving.value = false
  }
}

onMounted(() => {
  void load()
})
</script>

<template>
  <el-dialog
    :model-value="true"
    title="Git 提交身份"
    width="460px"
    append-to-body
    :close-on-click-modal="false"
    @update:model-value="(value: boolean) => { if (!value) emit('close') }"
  >
    <div class="identity-body">
      <div class="identity-tip">
        用于记录提交的作者信息。默认仅写入当前仓库的本地配置（<code>.git/config</code>）；勾选全局配置后会影响本机所有仓库。
      </div>
      <div v-if="loading" class="identity-state">正在读取当前配置…</div>
      <template v-else>
        <label class="field-row">
          <span class="field-label">名称</span>
          <input
            v-model="name"
            class="field"
            type="text"
            placeholder="例如 Zhang San"
            spellcheck="false"
            @keydown.enter.prevent="save"
          />
        </label>
        <label class="field-row">
          <span class="field-label">邮箱</span>
          <input
            v-model="email"
            class="field"
            type="email"
            placeholder="例如 zhangsan@example.com"
            spellcheck="false"
            @keydown.enter.prevent="save"
          />
        </label>
        <label class="scope-toggle">
          <input v-model="globalScope" type="checkbox" />
          <span>写入全局 Git 配置（--global，影响本机所有仓库）</span>
        </label>
      </template>
    </div>
    <template #footer>
      <div class="footer">
        <button class="plain-btn" @click="emit('close')">取消</button>
        <button class="primary-btn" :disabled="saving || loading" @click="save">
          {{ saving ? '保存中…' : '保存' }}
        </button>
      </div>
    </template>
  </el-dialog>
</template>

<style scoped>
.identity-body {
  display: flex;
  flex-direction: column;
  gap: 10px;
}
.identity-tip {
  font-size: 12px;
  line-height: 1.6;
  color: var(--text-muted);
}
.identity-tip code {
  font-family: var(--font-mono);
  font-size: 11px;
  color: var(--text-dim);
}
.identity-state {
  padding: 16px 0;
  text-align: center;
  color: var(--text-muted);
  font-size: 12.5px;
}
.field-row {
  display: flex;
  align-items: center;
  gap: 10px;
}
.field-label {
  width: 44px;
  flex-shrink: 0;
  font-size: 12.5px;
  color: var(--text-dim);
}
.field {
  flex: 1;
  min-width: 0;
  height: 30px;
  padding: 0 9px;
  border: 1px solid var(--border-strong);
  border-radius: 5px;
  background: var(--bg-input);
  color: var(--text);
  font-size: 12.5px;
  font-family: inherit;
  outline: none;
}
.field:focus {
  border-color: var(--focus);
}
.scope-toggle {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  font-size: 12px;
  color: var(--text-dim);
  cursor: pointer;
  user-select: none;
}
.scope-toggle input {
  margin: 0;
  accent-color: var(--accent);
  cursor: pointer;
}
.footer {
  display: flex;
  justify-content: flex-end;
  gap: 8px;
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
</style>
