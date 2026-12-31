<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { useGitStore } from '@/stores/git'
import { useFilesStore } from '@/stores/files'
import type { GitOperationResult } from '@/bridge/contracts'
import { showGitError } from './gitError'

const props = defineProps<{ workspaceId: string }>()
const emit = defineEmits<{
  (e: 'show-output'): void
  (e: 'committed'): void
  (e: 'identity-error'): void
}>()

const git = useGitStore()
const files = useFilesStore()

const state = computed(() => git.byWorkspace[props.workspaceId])
const status = computed(() => state.value?.status)
const busy = ref(false)

const commitMessage = computed({
  get: () => state.value?.commitMessage ?? '',
  set: (value: string) => {
    if (state.value) state.value.commitMessage = value
  },
})

const stagedFiles = computed(() => (status.value?.files ?? []).filter((f) => f.staged))
const allFiles = computed(() => status.value?.files ?? [])
const operation = computed(() => status.value?.operation ?? '')

const subject = computed(() => commitMessage.value.split('\n')[0] ?? '')
const bodyLines = computed(() => commitMessage.value.split('\n').slice(1))
const subjectTooLong = computed(() => subject.value.length > 50)
const bodyLineTooLong = computed(() => bodyLines.value.some((line) => line.length > 72))
const warnings = computed(() => {
  const list: string[] = []
  if (subject.value.length > 0 && subjectTooLong.value) list.push('提交主题超过 50 个字符')
  if (bodyLineTooLong.value) list.push('正文存在超过 72 个字符的行')
  return list
})

const hasStaged = computed(() => stagedFiles.value.length > 0)
const hasMessage = computed(() => commitMessage.value.trim().length > 0)
const hasChanges = computed(() => allFiles.value.length > 0)
const hasHead = computed(() => !!status.value?.hasHead)

const canPrimary = computed(
  () => !!status.value?.isRepo && !busy.value && !operation.value && hasMessage.value && hasStaged.value,
)

const primaryTitle = computed(() => {
  if (operation.value) return '有进行中的 Git 操作，请先继续或中止操作'
  if (!status.value?.isRepo) return '当前工作空间不是 Git 仓库'
  if (!hasMessage.value) return '请输入提交信息'
  if (!hasStaged.value) return '没有已暂存的更改，可使用下拉菜单中的“提交全部更改”'
  return '提交已暂存的更改 (Ctrl+Enter)'
})

const placeholder = computed(() => {
  if (operation.value) return '解决冲突后在此编辑提交信息，并使用上方的“继续”按钮完成操作'
  const branch = status.value?.detached
    ? status.value?.oid?.slice(0, 7) ?? 'HEAD'
    : status.value?.branch ?? '当前分支'
  return `提交信息（Ctrl+Enter 提交到 ${branch}，↑↓ 取回历史）`
})

// 合并 / 变基 / 拣选进行中时，自动把 Git 保存的提交信息填入提交框
watch(
  () => [status.value?.operation, status.value?.mergeMessage] as const,
  ([op, message]) => {
    if (op && message && !commitMessage.value.trim()) {
      commitMessage.value = message
    }
  },
  { immediate: true },
)

// 仓库配置了 commit.template 时，在提交信息为空时自动套用模板
let templateRepo = ''
watch(
  () => status.value?.repoRoot,
  async (repoRoot) => {
    if (!repoRoot || repoRoot === templateRepo) return
    templateRepo = repoRoot
    if (commitMessage.value.trim()) return
    const template = await git.getCommitTemplate(props.workspaceId)
    if (template && !commitMessage.value.trim()) commitMessage.value = template
  },
  { immediate: true },
)

const commitInput = ref<HTMLTextAreaElement>()
let historyCursor = -1
let historyDraft = ''

function onCommitInput() {
  historyCursor = -1
  historyDraft = ''
}

function setCommitText(value: string) {
  commitMessage.value = value
  void nextTick(() => {
    const el = commitInput.value
    if (!el) return
    el.focus()
    const end = el.value.length
    el.setSelectionRange(end, end)
  })
}

function clearMessage() {
  commitMessage.value = ''
  historyCursor = -1
  historyDraft = ''
  void nextTick(() => commitInput.value?.focus())
}

function onCommitKeydown(event: KeyboardEvent) {
  const el = event.target as HTMLTextAreaElement
  if (event.key === 'Enter' && (event.ctrlKey || event.metaKey)) {
    event.preventDefault()
    void primaryCommit()
    return
  }
  if (event.shiftKey || event.altKey || event.ctrlKey || event.metaKey) return
  if (event.key !== 'ArrowUp' && event.key !== 'ArrowDown') return
  if (el.selectionStart !== el.selectionEnd) return
  const value = el.value
  const history = git.commitHistory
  if (event.key === 'ArrowUp') {
    // 仅当光标位于第一行时才切换历史，避免干扰多行编辑
    if (value.lastIndexOf('\n', el.selectionStart - 1) !== -1) return
    if (history.length === 0) return
    if (historyCursor === -1) {
      historyDraft = value
      historyCursor = 0
    } else if (historyCursor < history.length - 1) {
      historyCursor++
    } else {
      return
    }
    event.preventDefault()
    setCommitText(history[historyCursor])
    return
  }
  // ArrowDown：仅当光标位于最后一行时才切换历史
  if (value.indexOf('\n', el.selectionStart) !== -1) return
  if (historyCursor === -1) return
  event.preventDefault()
  if (historyCursor > 0) {
    historyCursor--
    setCommitText(history[historyCursor])
  } else {
    historyCursor = -1
    setCommitText(historyDraft)
  }
}

async function confirmUnsaved(): Promise<boolean> {
  const wsFiles = files.byWorkspace[props.workspaceId]
  const dirty = (wsFiles?.openFiles ?? []).filter((file) => file.origin !== 'skill' && files.isDirty(file))
  if (dirty.length === 0) return true
  try {
    await ElMessageBox.confirm(
      `有 ${dirty.length} 个文件尚未保存，未保存的内容不会被提交。仍要继续吗？`,
      '存在未保存的文件',
      {
        confirmButtonText: '仍然提交',
        cancelButtonText: '取消',
        type: 'warning',
      },
    )
    return true
  } catch {
    return false
  }
}

function reportFailure(result: GitOperationResult, fallback: string) {
  showGitError(result.message, fallback)
  emit('show-output')
  if (/author identity unknown|please tell me who you are|unable to auto-detect email|user\.email|user\.name/i.test(result.message)) {
    emit('identity-error')
  }
}

type CommitAction =
  | 'commit'
  | 'commit-all'
  | 'commit-signoff'
  | 'commit-signed'
  | 'commit-empty'
  | 'commit-noverify'
  | 'amend'
  | 'undo'
  | 'commit-push'
  | 'commit-sync'

async function run(action: CommitAction) {
  if (busy.value) return
  if (!status.value?.isRepo) return

  if (action === 'undo') {
    if (!hasHead.value) {
      ElMessage.warning('当前分支还没有可撤销的提交')
      return
    }
    busy.value = true
    try {
      const result = await git.undoLastCommit(props.workspaceId)
      if (result.ok) {
        ElMessage.success('已撤销上次提交，原提交信息已填回提交框')
        emit('committed')
      } else {
        reportFailure(result, '撤销上次提交失败')
      }
    } finally {
      busy.value = false
    }
    return
  }

  if (!hasMessage.value) {
    ElMessage.warning('请输入提交信息')
    return
  }

  if (action === 'commit' || action === 'commit-signoff' || action === 'commit-signed' || action === 'commit-push' || action === 'commit-sync' || action === 'commit-noverify') {
    if (!hasStaged.value) {
      ElMessage.warning('没有已暂存的更改')
      return
    }
  } else if (action === 'commit-all') {
    if (!hasChanges.value) {
      ElMessage.warning('工作区没有可提交的更改')
      return
    }
  } else if (action === 'commit-empty') {
    // 空提交只需要提交信息
  } else if (action === 'amend') {
    if (!hasHead.value) {
      ElMessage.warning('当前分支还没有可修补的提交')
      return
    }
  }

  if (action === 'commit-noverify') {
    try {
      await ElMessageBox.confirm('本次提交将跳过 pre-commit / commit-msg 等 Git 钩子，确定继续吗？', '跳过提交钩子', {
        confirmButtonText: '跳过钩子提交',
        cancelButtonText: '取消',
        type: 'warning',
      })
    } catch {
      return
    }
  }

  if (!(await confirmUnsaved())) return

  const message = commitMessage.value.trim()
  busy.value = true
  try {
    let result: GitOperationResult
    let successText = '提交成功'
    if (action === 'commit') {
      result = await git.commit(props.workspaceId, message)
    } else if (action === 'commit-all') {
      result = await git.commit(props.workspaceId, message, { stageAll: true })
    } else if (action === 'commit-signoff') {
      result = await git.commit(props.workspaceId, message, { signoff: true })
    } else if (action === 'commit-signed') {
      result = await git.commit(props.workspaceId, message, { sign: true })
      successText = '已创建签名提交'
    } else if (action === 'commit-empty') {
      result = await git.commit(props.workspaceId, message, { allowEmpty: true })
      successText = '已创建空提交'
    } else if (action === 'commit-noverify') {
      result = await git.commit(props.workspaceId, message, { noVerify: true })
      successText = '已跳过钩子提交'
    } else if (action === 'amend') {
      result = await git.commit(props.workspaceId, message, { amend: true })
      successText = '已修补上次提交'
    } else if (action === 'commit-push') {
      result = await git.commitAndPush(props.workspaceId, message)
      successText = '提交并推送成功'
    } else {
      result = await git.commitAndSync(props.workspaceId, message)
      successText = '提交并同步成功'
    }
    if (result.ok) {
      ElMessage.success(successText)
      emit('committed')
    } else {
      reportFailure(
        result,
        action === 'commit-push' ? '提交并推送失败' : action === 'commit-sync' ? '提交并同步失败' : '提交失败',
      )
    }
  } finally {
    busy.value = false
  }
}

function primaryCommit() {
  if (busy.value) return
  if (!hasMessage.value) {
    ElMessage.warning('请输入提交信息')
    return
  }
  if (!hasStaged.value) {
    ElMessage.warning('没有已暂存的更改，可使用下拉菜单中的“提交全部更改”')
    return
  }
  void run('commit')
}

function onCommand(command: string) {
  if (command === 'commit-sync' && !status.value?.upstream) {
    ElMessage.warning('当前分支尚未设置上游分支')
    return
  }
  void run(command as CommitAction)
}

const menuDisabled = computed(() => busy.value || !!operation.value || !status.value?.isRepo)
</script>

<template>
  <div class="commit-box">
    <div class="commit-input-wrap">
      <textarea
        ref="commitInput"
        v-model="commitMessage"
        class="commit-input"
        rows="3"
        :placeholder="placeholder"
        spellcheck="false"
        @input="onCommitInput"
        @keydown="onCommitKeydown"
      ></textarea>
      <button
        v-if="commitMessage"
        class="clear-btn"
        title="清空提交信息"
        @click="clearMessage"
      >
        <i class="codicon codicon-close"></i>
      </button>
    </div>

    <div v-if="warnings.length > 0 || commitMessage" class="commit-hint-row">
      <span v-if="commitMessage" class="counter" :class="{ warn: subjectTooLong }">
        主题 {{ subject.length }}/50
      </span>
      <span v-if="warnings.length > 0" class="commit-warning" :title="warnings.join('；')">
        <i class="codicon codicon-warning"></i>
        <span class="ellipsis">{{ warnings[0] }}</span>
      </span>
      <span v-if="operation" class="operation-lock">进行中的操作请先完成或中止</span>
    </div>

    <div class="commit-actions">
      <span class="commit-tip ellipsis">
        <template v-if="stagedFiles.length > 0">{{ stagedFiles.length }} 个文件已暂存</template>
        <template v-else-if="allFiles.length > 0">尚未暂存更改</template>
      </span>
      <div class="commit-btn-group">
        <button
          class="commit-btn"
          :disabled="!canPrimary"
          :title="primaryTitle"
          @click="primaryCommit"
        >
          <i class="codicon codicon-check"></i>
          <span>{{ busy ? '处理中…' : '提交' }}</span>
        </button>
        <el-dropdown trigger="click" @command="onCommand">
          <button class="commit-more" :disabled="menuDisabled" title="更多提交操作">
            <i class="codicon codicon-chevron-down"></i>
          </button>
          <template #dropdown>
            <el-dropdown-menu>
              <el-dropdown-item command="commit" :disabled="!hasMessage || !hasStaged">
                提交已暂存的更改
              </el-dropdown-item>
              <el-dropdown-item command="commit-all" :disabled="!hasMessage || !hasChanges">
                提交全部更改（自动暂存）
              </el-dropdown-item>
              <el-dropdown-item command="commit-signoff" :disabled="!hasMessage || !hasStaged">
                提交并签收（Signed Off）
              </el-dropdown-item>
              <el-dropdown-item command="commit-signed" :disabled="!hasMessage || !hasStaged">
                提交并签名（GPG / SSH -S）
              </el-dropdown-item>
              <el-dropdown-item command="commit-noverify" :disabled="!hasMessage || !hasStaged">
                提交（跳过 Git 钩子）…
              </el-dropdown-item>
              <el-dropdown-item command="commit-empty" divided :disabled="!hasMessage">
                创建空提交（Allow Empty）
              </el-dropdown-item>
              <el-dropdown-item command="amend" :disabled="!hasMessage || !hasHead">
                修补上次提交（Amend）
              </el-dropdown-item>
              <el-dropdown-item command="undo" :disabled="!hasHead">
                撤销上次提交
              </el-dropdown-item>
              <el-dropdown-item command="commit-push" divided :disabled="!hasMessage || !hasStaged">
                提交并推送
              </el-dropdown-item>
              <el-dropdown-item command="commit-sync" :disabled="!hasMessage || !hasStaged || !status?.upstream">
                提交并同步
              </el-dropdown-item>
            </el-dropdown-menu>
          </template>
        </el-dropdown>
      </div>
    </div>
  </div>
</template>

<style scoped>
.commit-box {
  flex-shrink: 0;
  padding: 8px 10px 8px;
  border-bottom: 1px solid var(--border-subtle);
  background: var(--bg-sidebar);
}
.commit-input-wrap {
  position: relative;
}
.commit-input {
  width: 100%;
  resize: vertical;
  min-height: 58px;
  background: var(--bg-input);
  border: 1px solid var(--border-strong);
  border-radius: 6px;
  color: var(--text);
  padding: 7px 26px 7px 9px;
  font-size: 12.5px;
  font-family: inherit;
  outline: none;
}
.commit-input:focus {
  border-color: var(--focus);
}
.clear-btn {
  position: absolute;
  top: 5px;
  right: 5px;
  width: 18px;
  height: 18px;
  border: none;
  border-radius: 4px;
  background: transparent;
  color: var(--text-muted);
  cursor: pointer;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  padding: 0;
  font-size: 11px;
}
.clear-btn:hover {
  background: var(--bg-hover);
  color: var(--text);
}
.commit-hint-row {
  display: flex;
  align-items: center;
  gap: 8px;
  margin-top: 4px;
  font-size: 11px;
  color: var(--text-muted);
  min-width: 0;
}
.counter.warn {
  color: var(--yellow);
}
.commit-warning {
  display: inline-flex;
  align-items: center;
  gap: 3px;
  color: var(--yellow);
  min-width: 0;
}
.operation-lock {
  margin-left: auto;
  color: var(--yellow);
  flex-shrink: 0;
}
.commit-actions {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  margin-top: 7px;
}
.commit-tip {
  font-size: 11.5px;
  color: var(--text-muted);
  min-width: 0;
}
.commit-btn-group {
  display: inline-flex;
  align-items: stretch;
  flex-shrink: 0;
}
.commit-btn {
  height: 28px;
  padding: 0 12px;
  border: none;
  border-radius: 6px 0 0 6px;
  background: var(--btn-primary);
  color: var(--on-accent);
  font-size: 12.5px;
  font-weight: 500;
  cursor: pointer;
  display: inline-flex;
  align-items: center;
  gap: 5px;
}
.commit-btn:hover:not(:disabled) {
  background: var(--btn-primary-hover);
}
.commit-btn:disabled {
  background: var(--bg-active);
  color: var(--text-muted);
  cursor: default;
}
.commit-btn .codicon {
  font-size: 13px;
}
.commit-more {
  height: 28px;
  width: 24px;
  border: none;
  border-left: 1px solid var(--border-subtle);
  border-radius: 0 6px 6px 0;
  background: var(--btn-primary);
  color: var(--on-accent);
  font-size: 11px;
  cursor: pointer;
  padding: 0;
  display: inline-flex;
  align-items: center;
  justify-content: center;
}
.commit-more:hover:not(:disabled) {
  background: var(--btn-primary-hover);
}
.commit-more:disabled {
  background: var(--bg-active);
  color: var(--text-muted);
  cursor: default;
}
</style>
