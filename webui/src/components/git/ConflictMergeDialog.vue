<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { useGitStore } from '@/stores/git'
import { showGitError } from './gitError'
import type { GitConflictFile } from '@/bridge/contracts'
import { detectLanguage } from '@/utils/fileIcons'
import CodeEditor from '@/components/files/CodeEditor.vue'

const props = defineProps<{
  workspaceId: string
  path: string
}>()
const emit = defineEmits<{
  (e: 'close'): void
  (e: 'resolved'): void
}>()

const git = useGitStore()
const loading = ref(true)
const error = ref('')

async function copyError() {
  try {
    await navigator.clipboard.writeText(error.value)
    ElMessage.success('已复制错误信息')
  } catch {
    ElMessage.error('复制失败')
  }
}
const data = ref<GitConflictFile | null>(null)
const result = ref('')
const saving = ref(false)
const currentIndex = ref(0)
const revealLine = ref(0)

interface ConflictBlock {
  index: number
  startLine: number
  endLine: number
  ours: string[]
  theirs: string[]
  base: string[]
}

function plainLine(line: string): string {
  return line.endsWith('\r') ? line.slice(0, -1) : line
}

function parseConflicts(text: string): ConflictBlock[] {
  const lines = text.split('\n')
  const blocks: ConflictBlock[] = []
  for (let i = 0; i < lines.length; i++) {
    if (!plainLine(lines[i]).startsWith('<<<<<<<')) continue
    const startLine = i + 1
    const ours: string[] = []
    const theirs: string[] = []
    const base: string[] = []
    let j = i + 1
    while (j < lines.length) {
      const current = plainLine(lines[j])
      if (current.startsWith('|||||||') || current.startsWith('=======')) break
      ours.push(lines[j])
      j++
    }
    if (j < lines.length && plainLine(lines[j]).startsWith('|||||||')) {
      j++
      while (j < lines.length && !plainLine(lines[j]).startsWith('=======')) {
        base.push(lines[j])
        j++
      }
    }
    if (j >= lines.length) break
    j++
    while (j < lines.length && !plainLine(lines[j]).startsWith('>>>>>>>')) {
      theirs.push(lines[j])
      j++
    }
    if (j >= lines.length) break
    const endLine = j + 1
    blocks.push({ index: blocks.length, startLine, endLine, ours, theirs, base })
    i = j
  }
  return blocks
}

const conflicts = computed(() => parseConflicts(result.value))
const currentConflict = computed(() => {
  const list = conflicts.value
  if (list.length === 0) return null
  return list[Math.min(currentIndex.value, list.length - 1)] ?? null
})

const language = computed(() => {
  const name = props.path.split(/[\\/]/).pop() ?? ''
  const raw = detectLanguage(name)
  const aliases: Record<string, string> = {
    shellscript: 'shell',
    jsonc: 'json',
    bat: 'bat',
    'c#': 'csharp',
    csharp: 'csharp',
  }
  return aliases[raw] ?? raw
})

const eol = computed(() => (data.value?.working.includes('\r\n') ? 'crlf' : 'lf'))

function reveal(line: number) {
  revealLine.value = 0
  window.setTimeout(() => {
    revealLine.value = line
  }, 0)
}

function focusConflict(index: number) {
  const list = conflicts.value
  if (list.length === 0) return
  const target = ((index % list.length) + list.length) % list.length
  currentIndex.value = target
  reveal(list[target].startLine)
}

watch(
  () => conflicts.value.length,
  (count) => {
    if (count === 0) currentIndex.value = 0
    else if (currentIndex.value >= count) currentIndex.value = count - 1
  },
)

function acceptConflict(kind: 'ours' | 'theirs' | 'both') {
  const block = currentConflict.value
  if (!block) return
  const lines = result.value.split('\n')
  const replacement =
    kind === 'ours'
      ? [...block.ours]
      : kind === 'theirs'
        ? [...block.theirs]
        : [...block.ours, ...block.theirs]
  lines.splice(block.startLine - 1, block.endLine - block.startLine + 1, ...replacement)
  result.value = lines.join('\n')
  window.setTimeout(() => {
    const list = conflicts.value
    if (list.length === 0) return
    const next = list[Math.min(currentIndex.value, list.length - 1)]
    if (next) reveal(next.startLine)
  }, 0)
}

async function load() {
  loading.value = true
  error.value = ''
  try {
    const res = await git.loadConflictFile(props.workspaceId, props.path)
    data.value = res
    result.value = res.working
    currentIndex.value = 0
    if (!res.isBinary) {
      window.setTimeout(() => {
        const list = conflicts.value
        if (list.length > 0) reveal(list[0].startLine)
      }, 60)
    }
  } catch (err) {
    error.value = err instanceof Error ? err.message : String(err)
  } finally {
    loading.value = false
  }
}

async function saveResolved() {
  if (saving.value || !data.value) return
  const remaining = conflicts.value.length
  if (remaining > 0) {
    try {
      await ElMessageBox.confirm(
        `结果中仍有 ${remaining} 处冲突标记，仍要保存并标记为已解决吗？`,
        '仍有冲突标记',
        {
          confirmButtonText: '仍然保存',
          cancelButtonText: '取消',
          type: 'warning',
        },
      )
    } catch {
      return
    }
  }
  saving.value = true
  try {
    const res = await git.saveConflictResolution(props.workspaceId, props.path, result.value)
    if (res.ok) {
      ElMessage.success('冲突已解决并暂存')
      emit('resolved')
      emit('close')
    } else {
      showGitError(res.message, '保存失败')
    }
  } finally {
    saving.value = false
  }
}

onMounted(() => {
  void load()
})

watch(
  () => [props.workspaceId, props.path],
  () => {
    if (props.path) void load()
  },
)
</script>

<template>
  <el-dialog
    :model-value="true"
    :title="`合并冲突 · ${path}`"
    width="92vw"
    top="4vh"
    append-to-body
    :close-on-click-modal="false"
    class="conflict-merge-dialog"
    @update:model-value="(value: boolean) => { if (!value) emit('close') }"
  >
    <div class="merge-body">
      <div v-if="loading" class="merge-state">正在读取冲突文件…</div>
      <div v-else-if="error" class="merge-state error">
        <span class="selectable">{{ error }}</span>
        <button class="link-btn" @click="copyError">复制</button>
      </div>
      <div v-else-if="data?.isBinary" class="merge-state">
        二进制文件冲突无法在合并编辑器中处理，请在终端解决，或使用文件行的「当 / 传」操作。
      </div>
      <template v-else-if="data">
        <div class="merge-toolbar">
          <span v-if="conflicts.length > 0" class="conflict-counter">
            冲突 {{ currentIndex + 1 }} / {{ conflicts.length }}
          </span>
          <span v-else class="conflict-counter ok">没有冲突标记，可直接保存</span>
          <button class="tool-btn" :disabled="conflicts.length === 0" @click="focusConflict(currentIndex - 1)">上一处</button>
          <button class="tool-btn" :disabled="conflicts.length === 0" @click="focusConflict(currentIndex + 1)">下一处</button>
          <span class="spacer"></span>
          <button class="tool-btn accept" :disabled="!currentConflict" @click="acceptConflict('ours')">接受当前</button>
          <button class="tool-btn accept" :disabled="!currentConflict" @click="acceptConflict('theirs')">接受传入</button>
          <button class="tool-btn accept" :disabled="!currentConflict" @click="acceptConflict('both')">接受两者</button>
        </div>

        <div class="merge-panes">
          <div class="pane">
            <div class="pane-head">
              <span>当前（ours）</span>
              <span v-if="!data.hasOurs" class="pane-note">当前分支无此文件</span>
            </div>
            <div class="pane-editor">
              <CodeEditor :model-value="data.ours" :language="language" :eol="eol" :read-only="true" />
            </div>
          </div>
          <div class="pane">
            <div class="pane-head">
              <span>传入（theirs）</span>
              <span v-if="!data.hasTheirs" class="pane-note">传入分支无此文件</span>
            </div>
            <div class="pane-editor">
              <CodeEditor :model-value="data.theirs" :language="language" :eol="eol" :read-only="true" />
            </div>
          </div>
        </div>

        <div class="pane result-pane">
          <div class="pane-head">
            <span>结果（可编辑）</span>
            <span class="pane-note">可直接编辑，保存后自动暂存并标记为已解决</span>
          </div>
          <div class="pane-editor">
            <CodeEditor
              v-model="result"
              :language="language"
              :eol="eol"
              :read-only="false"
              :reveal-line="revealLine"
            />
          </div>
        </div>
      </template>
    </div>

    <template #footer>
      <div class="merge-footer">
        <button class="footer-btn" :disabled="loading" @click="load">重新读取</button>
        <span class="spacer"></span>
        <button class="footer-btn" @click="emit('close')">取消</button>
        <button
          class="footer-btn primary"
          :disabled="saving || loading || !data || data.isBinary"
          @click="saveResolved"
        >
          {{ saving ? '保存中…' : '保存并标记为已解决' }}
        </button>
      </div>
    </template>
  </el-dialog>
</template>

<style scoped>
.merge-body {
  height: 72vh;
  min-height: 0;
  display: flex;
  flex-direction: column;
  gap: 8px;
}
.merge-state {
  flex: 1;
  display: flex;
  align-items: center;
  justify-content: center;
  color: var(--text-muted);
  font-size: 12.5px;
  text-align: center;
  padding: 24px;
}
.merge-state.error {
  color: var(--red-text);
  user-select: text;
  white-space: pre-wrap;
  word-break: break-word;
}
.merge-state.error .link-btn {
  flex-shrink: 0;
  border: 1px solid currentColor;
  border-radius: 4px;
  background: transparent;
  color: inherit;
  font-size: 11.5px;
  padding: 1px 8px;
  cursor: pointer;
}
.merge-toolbar {
  display: flex;
  align-items: center;
  gap: 6px;
  flex-shrink: 0;
  font-size: 12px;
}
.conflict-counter {
  color: var(--yellow);
  font-weight: 600;
  margin-right: 4px;
}
.conflict-counter.ok {
  color: var(--green);
}
.spacer {
  flex: 1;
}
.tool-btn {
  height: 24px;
  padding: 0 10px;
  border: 1px solid var(--border-strong);
  border-radius: 5px;
  background: transparent;
  color: var(--text-dim);
  font-size: 11.5px;
  cursor: pointer;
}
.tool-btn:hover:not(:disabled) {
  background: var(--bg-hover);
  color: var(--text);
}
.tool-btn:disabled {
  color: var(--text-muted);
  cursor: default;
  opacity: 0.6;
}
.tool-btn.accept {
  border-color: var(--focus);
  color: var(--text);
}
.merge-panes {
  display: flex;
  gap: 8px;
  flex: 0 0 36%;
  min-height: 0;
}
.pane {
  display: flex;
  flex-direction: column;
  min-width: 0;
  min-height: 0;
  border: 1px solid var(--border);
  border-radius: 6px;
  overflow: hidden;
  background: var(--bg-editor);
}
.merge-panes .pane {
  flex: 1;
}
.result-pane {
  flex: 1;
  min-height: 0;
}
.pane-head {
  display: flex;
  align-items: center;
  gap: 8px;
  height: 26px;
  padding: 0 10px;
  flex-shrink: 0;
  background: var(--bg-panel-2);
  border-bottom: 1px solid var(--border-subtle);
  font-size: 11.5px;
  font-weight: 600;
  color: var(--text-dim);
}
.pane-note {
  font-weight: 400;
  color: var(--text-muted);
  font-size: 11px;
}
.pane-editor {
  flex: 1;
  min-height: 0;
  position: relative;
}
.merge-footer {
  display: flex;
  align-items: center;
  gap: 8px;
}
.footer-btn {
  height: 28px;
  padding: 0 14px;
  border: 1px solid var(--border-strong);
  border-radius: 6px;
  background: transparent;
  color: var(--text-dim);
  font-size: 12.5px;
  cursor: pointer;
}
.footer-btn:hover:not(:disabled) {
  background: var(--bg-hover);
  color: var(--text);
}
.footer-btn.primary {
  border-color: transparent;
  background: var(--btn-primary);
  color: var(--on-accent);
}
.footer-btn.primary:hover:not(:disabled) {
  background: var(--btn-primary-hover);
}
.footer-btn:disabled {
  opacity: 0.55;
  cursor: default;
}
</style>
