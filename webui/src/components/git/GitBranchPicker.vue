<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { useGitStore } from '@/stores/git'
import type { GitBranch, GitTag } from '@/bridge/contracts'
import { formatRelativeTime } from '@/utils/format'

const props = defineProps<{ workspaceId: string }>()
const git = useGitStore()

const open = ref(false)
const query = ref('')
const searchInput = ref<HTMLInputElement>()

const state = computed(() => git.byWorkspace[props.workspaceId])
const status = computed(() => state.value?.status)

const displayName = computed(() => {
  const s = status.value
  if (!s) return ''
  if (s.detached) return s.oid ? `HEAD (${s.oid.slice(0, 7)})` : 'HEAD (分离)'
  return s.branch || 'HEAD'
})

const localBranches = computed(() => (state.value?.branches ?? []).filter((b) => !b.remote))
const remoteBranches = computed(() => (state.value?.branches ?? []).filter((b) => b.remote))
const tags = computed(() => state.value?.tags ?? [])
const remotes = computed(() => state.value?.remotes ?? [])

function matches(text: string): boolean {
  const q = query.value.trim().toLowerCase()
  if (!q) return true
  return text.toLowerCase().includes(q)
}

const filteredLocal = computed(() => localBranches.value.filter((b) => matches(b.name) || matches(b.subject)))
const filteredRemote = computed(() => remoteBranches.value.filter((b) => matches(b.name) || matches(b.subject)))
const filteredTags = computed(() => tags.value.filter((t) => matches(t.name) || matches(t.subject)))

const totalMatches = computed(
  () => filteredLocal.value.length + filteredRemote.value.length + filteredTags.value.length,
)

function trackText(branch: GitBranch): string {
  if (branch.upstreamGone) return '上游已删除'
  const ahead = branch.current ? status.value?.ahead ?? branch.ahead ?? 0 : branch.ahead ?? 0
  const behind = branch.current ? status.value?.behind ?? branch.behind ?? 0 : branch.behind ?? 0
  const parts: string[] = []
  if (ahead > 0) parts.push(`↑ ${ahead}`)
  if (behind > 0) parts.push(`↓ ${behind}`)
  return parts.join(' ')
}

function timeText(date?: string): string {
  return date ? formatRelativeTime(date) : ''
}

function onShow() {
  query.value = ''
  void nextTick(() => searchInput.value?.focus())
}

function closePicker() {
  open.value = false
}

watch(
  () => props.workspaceId,
  () => {
    open.value = false
  },
)

function warnConflict(result: { ok: boolean; message: string }, fallback: string): boolean {
  if (result.ok) return false
  if (/conflict|冲突/i.test(result.message)) {
    ElMessage.warning('操作因冲突暂停，请在“合并的更改”中解决冲突，或使用顶部的中止操作')
  } else {
    ElMessage.error(result.message || fallback)
  }
  return true
}

async function checkoutLocal(branch: GitBranch) {
  if (branch.current) {
    closePicker()
    return
  }
  closePicker()
  const result = await git.checkout(props.workspaceId, branch.name)
  if (!result.ok) ElMessage.error(result.message || '切换分支失败')
}

async function checkoutRemote(branch: GitBranch) {
  closePicker()
  const result = await git.checkoutBranch(props.workspaceId, branch)
  if (!result.ok) ElMessage.error(result.message || '切换分支失败')
}

async function checkoutTag(tag: GitTag) {
  closePicker()
  try {
    await ElMessageBox.confirm(`切出到标签「${tag.name}」（分离头指针状态）？`, '切换标签', {
      confirmButtonText: '切出',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  const result = await git.checkoutRef(props.workspaceId, tag.name)
  if (!result.ok) ElMessage.error(result.message || '切换标签失败')
}

async function mergeBranch(branch: GitBranch) {
  closePicker()
  try {
    await ElMessageBox.confirm(`将「${branch.name}」合并到当前分支 ${status.value?.branch}？`, '合并分支', {
      confirmButtonText: '合并',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  const result = await git.mergeBranch(props.workspaceId, branch.name)
  if (result.ok) ElMessage.success(`已合并 ${branch.name}`)
  else warnConflict(result, '合并失败')
}

async function rebaseBranch(branch: GitBranch) {
  closePicker()
  try {
    await ElMessageBox.confirm(`将当前分支 ${status.value?.branch} 变基到「${branch.name}」？`, '变基', {
      confirmButtonText: '变基',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  const result = await git.rebaseBranch(props.workspaceId, branch.name)
  if (result.ok) ElMessage.success(`已变基到 ${branch.name}`)
  else warnConflict(result, '变基失败')
}

async function renameBranch(branch: GitBranch) {
  closePicker()
  try {
    const result = await ElMessageBox.prompt('新分支名称', `重命名分支 ${branch.name}`, {
      confirmButtonText: '重命名',
      cancelButtonText: '取消',
      inputValue: branch.name,
      inputValidator: (value) => (value && value.trim() ? true : '分支名不能为空'),
    })
    const newName = result.value.trim()
    if (newName === branch.name) return
    const outcome = await git.renameBranch(props.workspaceId, branch.name, newName)
    if (!outcome.ok) ElMessage.error(outcome.message || '重命名分支失败')
  } catch {
    // 取消
  }
}

async function removeBranch(branch: GitBranch) {
  closePicker()
  try {
    await ElMessageBox.confirm(`删除本地分支「${branch.name}」？`, '删除分支', {
      confirmButtonText: '删除',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  let result = await git.deleteBranch(props.workspaceId, branch.name, false)
  if (!result.ok && /not fully merged|未完全合并/i.test(result.message)) {
    try {
      await ElMessageBox.confirm(`分支「${branch.name}」尚未完全合并，仍要强制删除吗？`, '强制删除分支', {
        confirmButtonText: '强制删除',
        cancelButtonText: '取消',
        type: 'warning',
      })
    } catch {
      return
    }
    result = await git.deleteBranch(props.workspaceId, branch.name, true)
  }
  if (!result.ok) ElMessage.error(result.message || '删除分支失败')
}

async function removeRemoteBranch(branch: GitBranch) {
  closePicker()
  try {
    await ElMessageBox.confirm(`删除远端分支「${branch.name}」？此操作会推送到远端仓库。`, '删除远端分支', {
      confirmButtonText: '删除',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  const result = await git.deleteRemoteBranch(props.workspaceId, branch.name)
  if (!result.ok) ElMessage.error(result.message || '删除远端分支失败')
}

async function removeTag(tag: GitTag) {
  closePicker()
  try {
    await ElMessageBox.confirm(`删除标签「${tag.name}」？`, '删除标签', {
      confirmButtonText: '删除',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  const result = await git.deleteTag(props.workspaceId, tag.name)
  if (!result.ok) ElMessage.error(result.message || '删除标签失败')
}

async function removeRemoteTag(tag: GitTag) {
  closePicker()
  const list = remotes.value
  if (list.length === 0) {
    ElMessage.warning('当前仓库尚未配置远端')
    return
  }
  let remote = list[0].name
  if (list.length > 1) {
    try {
      const result = await ElMessageBox.prompt(
        `要删除远端标签的远端名称（${list.map((r) => r.name).join('、')}）`,
        '删除远端标签',
        {
          confirmButtonText: '下一步',
          cancelButtonText: '取消',
          inputValue: remote,
          inputValidator: (value) => (value && value.trim() ? true : '请输入远端名称'),
        },
      )
      remote = result.value.trim()
    } catch {
      return
    }
  }
  try {
    await ElMessageBox.confirm(`从远端「${remote}」删除标签「${tag.name}」？此操作会推送到远端仓库。`, '删除远端标签', {
      confirmButtonText: '删除',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  const result = await git.deleteRemoteTag(props.workspaceId, remote, tag.name)
  if (!result.ok) ElMessage.error(result.message || '删除远端标签失败')
}

async function createBranch() {
  closePicker()
  try {
    const result = await ElMessageBox.prompt('新分支名称（从当前 HEAD 创建）', '新建分支', {
      confirmButtonText: '创建',
      cancelButtonText: '取消',
      inputValidator: (value) => (value && value.trim() ? true : '分支名不能为空'),
    })
    const outcome = await git.createBranch(props.workspaceId, result.value.trim())
    if (!outcome.ok) ElMessage.error(outcome.message || '创建分支失败')
  } catch {
    // 取消
  }
}

async function createTag() {
  closePicker()
  let name = ''
  try {
    const result = await ElMessageBox.prompt('标签名称', '新建标签', {
      confirmButtonText: '下一步',
      cancelButtonText: '取消',
      inputValidator: (value) => (value && value.trim() ? true : '标签名不能为空'),
    })
    name = result.value.trim()
  } catch {
    return
  }
  let message = ''
  try {
    const result = await ElMessageBox.prompt('标签说明（留空或点击“跳过”创建轻量标签）', '标签说明', {
      confirmButtonText: '创建附注标签',
      cancelButtonText: '跳过',
      inputValue: '',
      inputValidator: () => true,
    })
    message = result.value.trim()
  } catch {
    message = ''
  }
  const outcome = await git.createTag(props.workspaceId, name, undefined, message)
  if (outcome.ok) ElMessage.success(message ? '附注标签已创建' : '标签已创建')
  else ElMessage.error(outcome.message || '创建标签失败')
}
</script>

<template>
  <el-popover
    v-model:visible="open"
    trigger="click"
    placement="bottom-start"
    :width="336"
    :show-arrow="false"
    popper-class="git-branch-popper"
    @show="onShow"
  >
    <template #reference>
      <button
        class="branch-btn"
        :title="status?.upstream ? `当前分支 ${displayName}，上游 ${status.upstream}` : '切换分支 / 标签'"
      >
        <i class="codicon" :class="status?.detached ? 'codicon-git-commit' : 'codicon-git-branch'"></i>
        <span class="branch-name ellipsis">{{ displayName }}</span>
        <span v-if="(status?.ahead ?? 0) > 0 || (status?.behind ?? 0) > 0" class="ab">
          <span v-if="(status?.ahead ?? 0) > 0">↑ {{ status?.ahead }}</span>
          <span v-if="(status?.behind ?? 0) > 0">↓ {{ status?.behind }}</span>
        </span>
        <i class="codicon codicon-chevron-down caret"></i>
      </button>
    </template>

    <div class="picker" @click.stop>
      <input
        ref="searchInput"
        v-model="query"
        class="picker-search"
        type="text"
        placeholder="搜索分支或标签…"
        spellcheck="false"
      />

      <div class="picker-list">
        <template v-if="filteredLocal.length > 0">
          <div class="picker-section">分支</div>
          <div
            v-for="b in filteredLocal"
            :key="'l:' + b.name"
            class="picker-item"
            :class="{ current: b.current }"
            :title="b.name"
            @click="checkoutLocal(b)"
          >
            <i class="codicon item-icon" :class="b.current ? 'codicon-check' : 'codicon-git-branch'"></i>
            <div class="item-main">
              <div class="item-line">
                <span class="item-name ellipsis">{{ b.name }}</span>
                <span
                  v-if="trackText(b)"
                  class="item-track"
                  :class="{ warn: b.upstreamGone }"
                >{{ trackText(b) }}</span>
              </div>
              <div v-if="b.subject" class="item-sub ellipsis">
                {{ b.subject }}<template v-if="b.date"> · {{ timeText(b.date) }}</template>
              </div>
            </div>
            <span class="item-actions" @click.stop>
              <button v-if="!b.current" class="icon-mini" title="合并到当前分支" @click="mergeBranch(b)">
                <i class="codicon codicon-git-merge"></i>
              </button>
              <button v-if="!b.current" class="icon-mini" title="将当前分支变基到该分支" @click="rebaseBranch(b)">
                <i class="codicon codicon-sync"></i>
              </button>
              <button class="icon-mini" title="重命名分支" @click="renameBranch(b)">
                <i class="codicon codicon-edit"></i>
              </button>
              <button v-if="!b.current" class="icon-mini danger" title="删除本地分支" @click="removeBranch(b)">
                <i class="codicon codicon-trash"></i>
              </button>
            </span>
          </div>
        </template>

        <template v-if="filteredRemote.length > 0">
          <div class="picker-section">远端分支</div>
          <div
            v-for="b in filteredRemote"
            :key="'r:' + b.name"
            class="picker-item"
            :title="b.name"
            @click="checkoutRemote(b)"
          >
            <i class="codicon codicon-cloud item-icon"></i>
            <div class="item-main">
              <div class="item-line">
                <span class="item-name ellipsis">{{ b.name }}</span>
              </div>
              <div v-if="b.subject" class="item-sub ellipsis">
                {{ b.subject }}<template v-if="b.date"> · {{ timeText(b.date) }}</template>
              </div>
            </div>
            <span class="item-actions" @click.stop>
              <button class="icon-mini danger" title="删除远端分支" @click="removeRemoteBranch(b)">
                <i class="codicon codicon-trash"></i>
              </button>
            </span>
          </div>
        </template>

        <template v-if="filteredTags.length > 0">
          <div class="picker-section">标签</div>
          <div
            v-for="t in filteredTags"
            :key="'t:' + t.name"
            class="picker-item"
            :title="`切出到标签 ${t.name}`"
            @click="checkoutTag(t)"
          >
            <i class="codicon codicon-tag item-icon"></i>
            <div class="item-main">
              <div class="item-line">
                <span class="item-name ellipsis">{{ t.name }}</span>
                <span v-if="t.date" class="item-track">{{ timeText(t.date) }}</span>
              </div>
              <div v-if="t.subject" class="item-sub ellipsis">{{ t.subject }}</div>
            </div>
            <span class="item-actions" @click.stop>
              <button
                v-if="remotes.length > 0"
                class="icon-mini danger"
                title="删除远端标签"
                @click="removeRemoteTag(t)"
              >
                <i class="codicon codicon-cloud"></i>
              </button>
              <button class="icon-mini danger" title="删除标签" @click="removeTag(t)">
                <i class="codicon codicon-trash"></i>
              </button>
            </span>
          </div>
        </template>

        <div v-if="totalMatches === 0" class="picker-empty">没有匹配的分支或标签</div>
      </div>

      <div class="picker-footer">
        <button class="footer-action" @click="createBranch">
          <i class="codicon codicon-plus"></i>
          <span>新建分支…</span>
        </button>
        <button class="footer-action" @click="createTag">
          <i class="codicon codicon-tag"></i>
          <span>新建标签…</span>
        </button>
      </div>
    </div>
  </el-popover>
</template>

<style scoped>
.branch-btn {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  height: 24px;
  max-width: 100%;
  min-width: 0;
  flex: 1;
  border: none;
  background: transparent;
  color: var(--text);
  font-size: 12.5px;
  cursor: pointer;
  padding: 0 6px;
  border-radius: 5px;
}
.branch-btn:hover {
  background: var(--bg-hover);
}
.branch-btn > .codicon:first-child {
  color: var(--purple);
  font-size: 14px;
  flex-shrink: 0;
}
.branch-name {
  min-width: 0;
  font-weight: 500;
}
.ab {
  display: inline-flex;
  gap: 4px;
  color: var(--text-muted);
  font-size: 12px;
  font-variant-numeric: tabular-nums;
  flex-shrink: 0;
}
.caret {
  color: var(--text-muted);
  font-size: 11px;
  flex-shrink: 0;
}

.picker {
  display: flex;
  flex-direction: column;
  min-width: 0;
}
.picker-search {
  width: 100%;
  height: 28px;
  padding: 0 8px;
  border: 1px solid var(--border-strong);
  border-radius: 5px;
  background: var(--bg-input);
  color: var(--text);
  font-size: 12px;
  font-family: inherit;
  outline: none;
  margin-bottom: 6px;
}
.picker-search:focus {
  border-color: var(--focus);
}
.picker-list {
  max-height: 340px;
  overflow: auto;
  margin: 0 -4px;
}
.picker-section {
  padding: 5px 6px 3px;
  font-size: 11px;
  font-weight: 600;
  color: var(--text-muted);
  letter-spacing: 0.2px;
}
.picker-item {
  display: flex;
  align-items: center;
  gap: 6px;
  min-height: 38px;
  padding: 4px 6px;
  border-radius: 5px;
  cursor: pointer;
}
.picker-item:hover {
  background: var(--bg-hover);
}
.picker-item.current .item-icon {
  color: var(--green);
}
.item-icon {
  flex-shrink: 0;
  width: 16px;
  font-size: 13px;
  color: var(--text-muted);
}
.item-main {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  gap: 1px;
}
.item-line {
  display: flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
}
.item-name {
  min-width: 0;
  font-size: 12.5px;
  color: var(--text);
}
.item-track {
  flex-shrink: 0;
  font-size: 10.5px;
  color: var(--text-muted);
}
.item-track.warn {
  color: var(--red-text);
}
.item-sub {
  font-size: 11px;
  color: var(--text-muted);
}
.item-actions {
  display: inline-flex;
  align-items: center;
  gap: 1px;
  flex-shrink: 0;
  opacity: 0;
}
.picker-item:hover .item-actions,
.picker-item:focus-within .item-actions {
  opacity: 1;
}
.icon-mini {
  width: 20px;
  height: 20px;
  border: none;
  border-radius: 4px;
  background: transparent;
  color: var(--text-dim);
  cursor: pointer;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  padding: 0;
  font-size: 12px;
}
.icon-mini:hover {
  background: var(--bg-active);
  color: var(--text);
}
.icon-mini.danger:hover {
  background: var(--danger-soft);
  color: var(--red-text);
}
.picker-empty {
  padding: 16px 8px;
  text-align: center;
  color: var(--text-muted);
  font-size: 12px;
}
.picker-footer {
  display: flex;
  align-items: center;
  gap: 4px;
  margin-top: 6px;
  padding-top: 6px;
  border-top: 1px solid var(--border-subtle);
}
.footer-action {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  height: 26px;
  padding: 0 8px;
  border: none;
  border-radius: 5px;
  background: transparent;
  color: var(--accent-hover);
  font-size: 12px;
  cursor: pointer;
}
.footer-action:hover {
  background: var(--bg-hover);
}
</style>

<style>
.git-branch-popper.el-popover.el-popper {
  padding: 8px;
  background: var(--bg-overlay);
  border: 1px solid var(--border-strong);
  border-radius: 8px;
  box-shadow: 0 8px 24px var(--shadow);
  color: var(--text);
}
</style>
