<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { useGitStore } from '@/stores/git'
import { useFilesStore } from '@/stores/files'
import { useLayoutStore } from '@/stores/layout'
import { useWorkspacesStore } from '@/stores/workspaces'
import { rpc } from '@/bridge/rpc'
import type { GitCommit, GitCommitFile, GitFileChange, GitOperationResult, GitStash } from '@/bridge/contracts'
import { formatDateTime, formatRelativeTime, gitStatusLetter } from '@/utils/format'
import ContextMenu, { type ContextMenuItem } from '@/components/common/ContextMenu.vue'
import GitGraph from './GitGraph.vue'
import ConflictMergeDialog from './ConflictMergeDialog.vue'
import GitBranchPicker from './GitBranchPicker.vue'
import GitCommitBox from './GitCommitBox.vue'
import GitFileList from './GitFileList.vue'
import GitRemotesDialog from './GitRemotesDialog.vue'
import GitIdentityDialog from './GitIdentityDialog.vue'
import { showGitError } from './gitError'
import {
  fileKey,
  formatOperation,
  normalizeGitPath,
  splitGitPath,
  statusLetterClass,
  type GitFileListMode,
} from './gitUtils'

const props = defineProps<{ workspaceId: string }>()
const git = useGitStore()
const files = useFilesStore()
const layout = useLayoutStore()
const workspaces = useWorkspacesStore()

const VIEW_MODE_KEY = 'sigxorworkbench.git.viewMode'
const GROUPS_KEY = 'sigxorworkbench.git.collapsedGroups'

function loadViewMode(): GitFileListMode {
  try {
    return localStorage.getItem(VIEW_MODE_KEY) === 'tree' ? 'tree' : 'list'
  } catch {
    return 'list'
  }
}

function loadCollapsedGroups(): Record<string, boolean> {
  try {
    const raw = localStorage.getItem(GROUPS_KEY)
    if (!raw) return {}
    const parsed = JSON.parse(raw)
    if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
      const result: Record<string, boolean> = {}
      for (const key of ['merge', 'staged', 'changes', 'stashes']) {
        if (typeof (parsed as Record<string, unknown>)[key] === 'boolean') {
          result[key] = Boolean((parsed as Record<string, unknown>)[key])
        }
      }
      return result
    }
  } catch {
    // 忽略损坏的本地存储
  }
  return {}
}

const state = computed(() => git.byWorkspace[props.workspaceId])
const status = computed(() => state.value?.status)

const viewMode = ref<GitFileListMode>(loadViewMode())
const collapsedGroups = ref<Record<string, boolean>>(loadCollapsedGroups())

function toggleViewMode() {
  viewMode.value = viewMode.value === 'tree' ? 'list' : 'tree'
  try {
    localStorage.setItem(VIEW_MODE_KEY, viewMode.value)
  } catch {
    // 忽略存储失败
  }
}

function isGroupCollapsed(name: string): boolean {
  return !!collapsedGroups.value[name]
}

function toggleGroup(name: string) {
  collapsedGroups.value = { ...collapsedGroups.value, [name]: !collapsedGroups.value[name] }
  try {
    localStorage.setItem(GROUPS_KEY, JSON.stringify(collapsedGroups.value))
  } catch {
    // 忽略存储失败
  }
}

const conflictedFiles = computed(() => (status.value?.files ?? []).filter((f) => f.conflicted))
const stagedFiles = computed(() => (status.value?.files ?? []).filter((f) => f.staged))
const changeFiles = computed(() =>
  (status.value?.files ?? []).filter((f) => !f.conflicted && (f.unstaged || f.untracked)),
)

// 提交详情 / 储藏详情的变更文件分页渲染，避免一次提交或储藏包含海量文件时卡住界面
const DETAIL_FILE_PAGE = 200
const detailFileLimit = ref(DETAIL_FILE_PAGE)
watch(
  () => [state.value?.commitDetail?.commit.sha, state.value?.stashDetail?.stash.ref] as const,
  () => {
    detailFileLimit.value = DETAIL_FILE_PAGE
  },
)
const commitDetailVisibleFiles = computed(() => {
  const list = state.value?.commitDetail?.files ?? []
  return list.length <= detailFileLimit.value ? list : list.slice(0, detailFileLimit.value)
})
const stashDetailVisibleFiles = computed(() => {
  const list = state.value?.stashDetail?.files ?? []
  return list.length <= detailFileLimit.value ? list : list.slice(0, detailFileLimit.value)
})
const commitDetailHiddenCount = computed(
  () => (state.value?.commitDetail?.files.length ?? 0) - commitDetailVisibleFiles.value.length,
)
const stashDetailHiddenCount = computed(
  () => (state.value?.stashDetail?.files.length ?? 0) - stashDetailVisibleFiles.value.length,
)
function showMoreDetailFiles() {
  detailFileLimit.value += DETAIL_FILE_PAGE * 5
}
const stashes = computed(() => state.value?.stashes ?? [])
const localBranches = computed(() => (state.value?.branches ?? []).filter((b) => !b.remote))
const remoteBranches = computed(() => (state.value?.branches ?? []).filter((b) => b.remote))
const tags = computed(() => state.value?.tags ?? [])
const localBranchNames = computed(() => localBranches.value.map((b) => b.name))
const activeTab = computed(() => state.value?.panelTab ?? 'changes')

const repositories = computed(() => state.value?.repositories ?? [])
const currentRepo = computed(() => {
  const root = (status.value?.repoRoot ?? state.value?.activeRepoRoot ?? '').toLowerCase()
  return repositories.value.find((repo) => repo.root.toLowerCase() === root) ?? repositories.value[0] ?? null
})

function repoKindLabel(kind: string): string {
  return kind === 'submodule' ? '子模块' : kind === 'worktree' ? '工作树' : '仓库'
}

async function switchRepo(root: string) {
  clearSelection()
  fileMenu.value = null
  graphMenu.value = null
  mergePath.value = ''
  await git.switchRepository(props.workspaceId, root)
  if (activeTab.value === 'history') {
    const s = state.value
    if (s?.status?.isRepo) {
      if (!s.logLoaded) void git.loadLog(props.workspaceId)
      if (!s.graphLoaded) void git.loadGraph(props.workspaceId)
    }
  }
}

// ---------------- 通用提示 ----------------

const showOutput = ref(false)

function reportError(result: GitOperationResult, fallback: string) {
  showGitError(result.message, fallback)
  if (result.message) showOutput.value = true
}

function reportSuccessOrError(result: GitOperationResult, successText: string, fallback: string): boolean {
  if (result.ok) {
    if (successText) ElMessage.success(successText)
    return true
  }
  reportError(result, fallback)
  return false
}

function reportConflictOrError(result: GitOperationResult, fallback: string) {
  if (result.ok) return false
  if (/conflict|冲突/i.test(result.message)) {
    ElMessage.warning('操作因冲突暂停，请在“合并的更改”中解决冲突，或使用顶部的中止操作')
  } else {
    reportError(result, fallback)
  }
  return true
}

async function confirmUnsavedFiles(actionLabel: string): Promise<boolean> {
  const wsFiles = files.byWorkspace[props.workspaceId]
  const dirty = (wsFiles?.openFiles ?? []).filter((file) => file.origin !== 'skill' && files.isDirty(file))
  if (dirty.length === 0) return true
  try {
    await ElMessageBox.confirm(
      `有 ${dirty.length} 个文件尚未保存，未保存的内容不会被${actionLabel}。仍要继续吗？`,
      '存在未保存的文件',
      {
        confirmButtonText: `仍然${actionLabel}`,
        cancelButtonText: '取消',
        type: 'warning',
      },
    )
    return true
  } catch {
    return false
  }
}

// ---------------- 进行中的操作 ----------------

const operationText = computed(() => formatOperation(status.value?.operation, status.value?.operationDetail))
const operationBusy = ref(false)

async function continueOperation() {
  const op = status.value?.operation
  if (!op || operationBusy.value) return
  if (op === 'bisect') {
    ElMessage.info('请在中止操作后使用终端继续二分查找')
    return
  }
  operationBusy.value = true
  try {
    const message = op === 'merge' ? state.value?.commitMessage ?? '' : undefined
    const result = await git.continueOperation(props.workspaceId, op, message)
    if (result.ok) {
      ElMessage.success('已继续操作')
    } else {
      reportError(result, '继续操作失败')
    }
  } finally {
    operationBusy.value = false
  }
}

async function abortOperation() {
  const op = status.value?.operation
  if (!op || operationBusy.value) return
  const label =
    op === 'merge' ? '合并' : op === 'rebase' ? '变基' : op === 'cherry-pick' ? '拣选' : op === 'revert' ? '回滚' : '二分查找'
  try {
    await ElMessageBox.confirm(`中止当前${label}操作并恢复到操作前的状态？`, `中止${label}`, {
      confirmButtonText: '中止',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  operationBusy.value = true
  try {
    const result = await git.abortOperation(props.workspaceId, op)
    if (result.ok) ElMessage.success(`已中止${label}`)
    else reportError(result, `中止${label}失败`)
  } finally {
    operationBusy.value = false
  }
}

// ---------------- 远端操作 ----------------

const fetching = ref(false)
const pushing = computed(() => state.value?.pushing ?? false)
const pulling = computed(() => state.value?.pulling ?? false)
const syncing = computed(() => state.value?.syncing ?? false)
const busyRemote = computed(() => pushing.value || pulling.value || syncing.value || fetching.value)

const syncAction = computed(() => {
  const s = status.value
  if (!s?.isRepo || s.detached || !s.hasHead) {
    return { kind: 'none' as const, label: '', count: '', title: '', tone: 'muted' }
  }
  if (!s.upstream) {
    return {
      kind: 'publish' as const,
      label: '发布',
      count: '',
      title: `发布分支 ${s.branch}（推送到 origin 并设置上游）`,
      tone: 'muted',
    }
  }
  const parts: string[] = []
  if (s.ahead > 0) parts.push(`↑ ${s.ahead}`)
  if (s.behind > 0) parts.push(`↓ ${s.behind}`)
  const count = parts.join(' ')
  if (s.ahead > 0 && s.behind > 0) {
    return {
      kind: 'sync' as const,
      label: '',
      count,
      title: `已分叉：领先 ${s.upstream} ${s.ahead} 个提交，落后 ${s.behind} 个提交，点击同步`,
      tone: 'warn',
    }
  }
  if (s.ahead > 0) {
    return {
      kind: 'sync' as const,
      label: '',
      count,
      title: `待推送 ↑${s.ahead} → ${s.upstream}，点击同步`,
      tone: 'pending',
    }
  }
  if (s.behind > 0) {
    return {
      kind: 'sync' as const,
      label: '',
      count,
      title: `待拉取 ↓${s.behind} ← ${s.upstream}，点击同步`,
      tone: 'behind',
    }
  }
  return {
    kind: 'sync' as const,
    label: '',
    count: '',
    title: `与 ${s.upstream} 已同步，点击同步`,
    tone: 'synced',
  }
})

function guardRemote(): boolean {
  if (busyRemote.value) return false
  if (!status.value?.isRepo) return false
  return true
}

async function pushNow(options: { forceWithLease?: boolean; followTags?: boolean } = {}) {
  if (!guardRemote()) return
  const result = await git.push(props.workspaceId, options)
  const hasUpstreamBefore = !!status.value?.upstream
  reportSuccessOrError(
    result,
    options.forceWithLease ? '强制推送成功' : hasUpstreamBefore ? '推送成功' : '已发布分支并设置上游',
    '推送失败',
  )
}

async function pullNow(rebase = false) {
  if (!guardRemote()) return
  if (!status.value?.upstream) {
    ElMessage.warning('当前分支尚未设置上游分支')
    return
  }
  const result = await git.pull(props.workspaceId, rebase)
  reportSuccessOrError(result, rebase ? '变基拉取成功' : '拉取成功', '拉取失败')
}

async function syncNow(rebase = false) {
  if (!guardRemote()) return
  if (!status.value?.upstream) {
    ElMessage.warning('当前分支尚未设置上游分支')
    return
  }
  const result = await git.sync(props.workspaceId, rebase)
  reportSuccessOrError(result, rebase ? '变基同步成功' : '同步成功', '同步失败')
}

async function fetchRemote(options: { prune?: boolean; all?: boolean } = {}) {
  if (busyRemote.value) return
  if (!status.value?.isRepo) return
  fetching.value = true
  try {
    const result = await git.fetch(props.workspaceId, options)
    reportSuccessOrError(
      result,
      options.all ? '已从所有远端获取更新' : options.prune === false ? '已获取远端更新' : '已获取远端更新（已裁剪）',
      '获取远端更新失败',
    )
  } finally {
    fetching.value = false
  }
}

async function forcePush() {
  if (!guardRemote()) return
  if (!status.value?.upstream) {
    ElMessage.warning('当前分支尚未设置上游分支，无法强制推送')
    return
  }
  try {
    await ElMessageBox.confirm(
      `使用 --force-with-lease 强制推送当前分支到 ${status.value.upstream}？可能覆盖远端提交。`,
      '强制推送',
      {
        confirmButtonText: '强制推送',
        cancelButtonText: '取消',
        type: 'warning',
      },
    )
  } catch {
    return
  }
  await pushNow({ forceWithLease: true })
}

async function pushTagsNow() {
  if (busyRemote.value) return
  const result = await git.pushTags(props.workspaceId)
  reportSuccessOrError(result, '标签已推送', '推送标签失败')
}

const remotesOpen = ref(false)
const identityOpen = ref(false)

async function onMoreCommand(command: string) {
  switch (command) {
    case 'pull':
      await pullNow(false)
      break
    case 'pull-rebase':
      await pullNow(true)
      break
    case 'push':
      await pushNow()
      break
    case 'force-push':
      await forcePush()
      break
    case 'fetch':
      await fetchRemote({ prune: false })
      break
    case 'fetch-prune':
      await fetchRemote({ prune: true })
      break
    case 'fetch-all':
      await fetchRemote({ prune: true, all: true })
      break
    case 'sync':
      await syncNow(false)
      break
    case 'sync-rebase':
      await syncNow(true)
      break
    case 'push-tags':
      await pushTagsNow()
      break
    case 'remotes':
      remotesOpen.value = true
      break
    case 'identity':
      identityOpen.value = true
      break
    case 'create-worktree':
      await createWorktree()
      break
    case 'remove-worktree':
      await removeWorktree()
      break
    case 'submodule-update':
      await updateSubmodules()
      break
    case 'submodule-sync':
      await syncSubmodules()
      break
    case 'submodule-add':
      await addSubmodule()
      break
    case 'worktree-prune':
      await pruneWorktrees()
      break
    case 'toggle-output':
      showOutput.value = !showOutput.value
      break
    case 'refresh':
      await refreshAll()
      break
  }
}

// ---------------- 储藏 ----------------

async function stashCommand(command: string) {
  if (command === 'save') await saveStash(false, false)
  else if (command === 'save-untracked') await saveStash(true, false)
  else if (command === 'save-staged') await saveStash(false, true)
  else if (command === 'pop-latest') {
    const latest = stashes.value[0]
    if (latest) await popStash(latest)
  } else if (command === 'drop-all') await dropAllStashes()
}

async function saveStash(includeUntracked: boolean, stagedOnly: boolean) {
  if (!(await confirmUnsavedFiles('储藏'))) return
  let message = ''
  try {
    const result = await ElMessageBox.prompt(
      '储藏说明（可留空）',
      stagedOnly ? '储藏已暂存的更改' : includeUntracked ? '储藏更改（含未跟踪文件）' : '储藏更改',
      {
        confirmButtonText: '储藏',
        cancelButtonText: '取消',
        inputValue: state.value?.commitMessage?.trim() ?? '',
        inputValidator: () => true,
      },
    )
    message = result.value.trim()
  } catch {
    return
  }
  const result = await git.saveStash(props.workspaceId, message, includeUntracked, stagedOnly)
  reportSuccessOrError(result, '已储藏更改', '储藏失败')
}

async function applyStash(stash: GitStash) {
  const result = await git.applyStash(props.workspaceId, stash.ref)
  if (!result.ok) reportConflictOrError(result, '应用储藏失败')
  else ElMessage.success('已应用储藏')
}

async function popStash(stash: GitStash) {
  const result = await git.popStash(props.workspaceId, stash.ref)
  if (!result.ok) reportConflictOrError(result, '弹出储藏失败')
  else ElMessage.success('已弹出储藏')
}

const stashDetail = computed(() => state.value?.stashDetail ?? null)

async function openStash(stash: GitStash) {
  fileMenu.value = null
  graphMenu.value = null
  try {
    await git.loadStashDetail(props.workspaceId, stash.ref)
  } catch (error) {
    showGitError(error instanceof Error ? error.message : String(error))
  }
}

function closeStashDetail() {
  git.closeStashDetail(props.workspaceId)
}

async function restoreStashFile(file: GitCommitFile) {
  const detail = stashDetail.value
  if (!detail) return
  try {
    await ElMessageBox.confirm(
      `将储藏中的「${file.path}」恢复到工作区？当前文件内容会被覆盖。`,
      '恢复储藏文件',
      {
        confirmButtonText: '恢复',
        cancelButtonText: '取消',
        type: 'warning',
      },
    )
  } catch {
    return
  }
  const result = await git.restoreStashFile(props.workspaceId, detail.stash.ref, file.path)
  if (result.ok) ElMessage.success('已恢复到工作区')
  else reportError(result, '恢复储藏文件失败')
}

function openStashFile(file: GitCommitFile) {
  const detail = stashDetail.value
  if (!detail) return
  void git.openStashFileDiff(props.workspaceId, detail.stash.ref, file)
}

async function openAllStashFiles() {
  const detail = stashDetail.value
  if (!detail || detail.files.length === 0) return
  await git.openStashMultiDiff(props.workspaceId, detail)
}

async function createBranchFromStash(stash: GitStash) {
  let branch = ''
  try {
    const result = await ElMessageBox.prompt(
      '新分支名称（将基于储藏创建时的提交创建分支并弹出该储藏）',
      '从储藏创建分支',
      {
        confirmButtonText: '创建',
        cancelButtonText: '取消',
        inputValue: stash.message.replace(/^On [^:]+:\s*/, '').trim().slice(0, 40) || 'stash-branch',
        inputValidator: (value) => (value && value.trim() ? true : '分支名不能为空'),
      },
    )
    branch = result.value.trim()
  } catch {
    return
  }
  const result = await git.stashBranch(props.workspaceId, stash.ref, branch)
  if (result.ok) ElMessage.success(`已从储藏创建分支 ${branch}`)
  else reportConflictOrError(result, '从储藏创建分支失败')
}

function summarizeFiles(list: GitCommitFile[]) {
  let additions = 0
  let deletions = 0
  let has = false
  for (const file of list) {
    if (typeof file.additions === 'number') {
      additions += file.additions
      has = true
    }
    if (typeof file.deletions === 'number') {
      deletions += file.deletions
      has = true
    }
  }
  return { additions, deletions, has }
}

const stashStats = computed(() => summarizeFiles(stashDetail.value?.files ?? []))

async function dropStash(stash: GitStash) {
  try {
    await ElMessageBox.confirm(`丢弃储藏「${stash.message || stash.ref}」？此操作不可恢复。`, '丢弃储藏', {
      confirmButtonText: '丢弃',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  const result = await git.dropStash(props.workspaceId, stash.ref)
  if (!result.ok) reportError(result, '丢弃储藏失败')
}

async function dropAllStashes() {
  if (stashes.value.length === 0) return
  try {
    await ElMessageBox.confirm(`丢弃全部 ${stashes.value.length} 个储藏？此操作不可恢复。`, '丢弃全部储藏', {
      confirmButtonText: '全部丢弃',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  const result = await git.dropAllStashes(props.workspaceId)
  if (result.ok) ElMessage.success('已丢弃全部储藏')
  else reportError(result, '丢弃储藏失败')
}

// ---------------- 文件列表选择与操作 ----------------

const selectedKeys = ref<string[]>([])
let lastClickedKey: string | null = null

watch(
  () => status.value?.files,
  (list) => {
    const valid = new Set<string>()
    for (const file of list ?? []) {
      if (file.staged) valid.add(fileKey(file, true))
      if (file.unstaged || file.untracked || file.conflicted) valid.add(fileKey(file, false))
    }
    const next = selectedKeys.value.filter((key) => valid.has(key))
    if (next.length !== selectedKeys.value.length) selectedKeys.value = next
  },
)

function handleSelect(
  payload: { file: GitFileChange; event: MouseEvent },
  staged: boolean,
  group: GitFileChange[],
) {
  const { file, event } = payload
  const key = fileKey(file, staged)
  if (event.shiftKey && lastClickedKey) {
    const keys = group.map((item) => fileKey(item, staged))
    const from = keys.indexOf(lastClickedKey)
    const to = keys.indexOf(key)
    if (from >= 0 && to >= 0) {
      const [start, end] = from < to ? [from, to] : [to, from]
      const set = event.ctrlKey || event.metaKey ? new Set(selectedKeys.value) : new Set<string>()
      for (const item of keys.slice(start, end + 1)) set.add(item)
      selectedKeys.value = [...set]
      lastClickedKey = key
      return
    }
  }
  if (event.ctrlKey || event.metaKey) {
    const set = new Set(selectedKeys.value)
    if (set.has(key)) set.delete(key)
    else set.add(key)
    selectedKeys.value = [...set]
    lastClickedKey = key
    return
  }
  selectedKeys.value = [key]
  lastClickedKey = key
}

function clearSelection() {
  selectedKeys.value = []
  lastClickedKey = null
}

async function stageFiles(targets: GitFileChange[]) {
  if (targets.length === 0) return
  const result = await git.stage(props.workspaceId, targets.map((file) => file.path))
  if (!result.ok) reportError(result, '暂存失败')
}

async function unstageFiles(targets: GitFileChange[]) {
  if (targets.length === 0) return
  const result = await git.unstage(props.workspaceId, targets.map((file) => file.path))
  if (!result.ok) reportError(result, '取消暂存失败')
}

async function discardFiles(targets: GitFileChange[]) {
  const list = targets.filter((file) => !file.conflicted)
  if (list.length === 0) return
  const untracked = list.filter((file) => file.untracked)
  const tracked = list.filter((file) => !file.untracked)
  if (untracked.length === 0 && tracked.length === 0) return

  const parts: string[] = []
  if (tracked.length > 0) parts.push(`${tracked.length} 个文件的未暂存修改`)
  if (untracked.length > 0) parts.push(`${untracked.length} 个未跟踪文件`)
  try {
    await ElMessageBox.confirm(
      `放弃${parts.join('与')}？此操作不可恢复。`,
      untracked.length > 0 && tracked.length === 0 ? '删除未跟踪文件' : '放弃更改',
      {
        confirmButtonText: untracked.length > 0 ? '删除/放弃' : '放弃更改',
        cancelButtonText: '取消',
        type: 'warning',
      },
    )
  } catch {
    return
  }

  let ok = true
  if (tracked.length > 0) {
    const result = await git.discard(props.workspaceId, tracked.map((file) => file.path))
    if (!result.ok) {
      ok = false
      reportError(result, '放弃更改失败')
    }
  }
  if (untracked.length > 0) {
    const result = await git.deleteUntracked(props.workspaceId, untracked.map((file) => file.path))
    if (!result.ok) {
      ok = false
      reportError(result, '删除未跟踪文件失败')
    }
  }
  if (ok) {
    ElMessage.success(untracked.length > 0 ? '已删除未跟踪文件/放弃更改' : '已放弃更改')
    clearSelection()
  }
}

async function resolveConflicts(filesToResolve: GitFileChange[], resolution: 'ours' | 'theirs' | 'both') {
  if (filesToResolve.length === 0) return
  let failed = 0
  let lastMessage = ''
  for (const file of filesToResolve) {
    const result = await git.resolveConflict(props.workspaceId, file.path, resolution)
    if (!result.ok) {
      failed++
      lastMessage = result.message
    }
  }
  if (failed === 0) {
    ElMessage.success(filesToResolve.length > 1 ? `已解决 ${filesToResolve.length} 个冲突` : '冲突已解决')
    clearSelection()
  } else {
    showGitError(lastMessage || `有 ${failed} 个冲突解决失败`, '解决冲突失败')
  }
}

async function stageAllMerge() {
  await stageFiles(conflictedFiles.value)
}

async function unstageAllStaged() {
  await unstageFiles(stagedFiles.value)
}

async function stageAllChanges() {
  await stageFiles(changeFiles.value)
}

async function discardAllChanges() {
  await discardFiles(changeFiles.value)
}

async function openAllDiffs(group: GitFileChange[], staged: boolean) {
  const list = group.filter((file) => !file.conflicted)
  if (list.length === 0) return
  await git.openWorktreeMultiDiff(
    props.workspaceId,
    list,
    staged,
    staged ? '已暂存的更改' : '更改',
  )
}

function handleOpenDiff(file: GitFileChange, staged: boolean) {
  clearSelection()
  void git.openWorktreeDiff(props.workspaceId, file, staged)
}

// ---------------- 工作空间路径转换 ----------------

function workspacePathFor(repoPath: string): string | null {
  const wsPath = workspaces.workspaces.find((w) => w.id === props.workspaceId)?.path ?? ''
  const root = status.value?.repoRoot ?? ''
  if (!wsPath || !root) return null
  const ws = normalizeGitPath(wsPath)
  const repo = normalizeGitPath(root)
  const wsLower = ws.toLowerCase()
  const repoLower = repo.toLowerCase()
  if (wsLower === repoLower) return repoPath.replace(/\\/g, '/')
  if (wsLower.startsWith(repoLower + '/')) {
    const wsRel = ws.slice(repo.length + 1)
    const relPrefix = wsRel + '/'
    if (repoPath.toLowerCase().startsWith(relPrefix.toLowerCase())) return repoPath.slice(relPrefix.length)
    return null
  }
  if (repoLower.startsWith(wsLower + '/')) {
    const prefix = repo.slice(ws.length + 1)
    return `${prefix}/${repoPath.replace(/\\/g, '/')}`
  }
  return null
}

async function openFileInEditor(file: GitFileChange) {
  const rel = workspacePathFor(file.path)
  if (!rel) {
    ElMessage.warning('文件不在当前工作空间目录内，无法在编辑器中打开')
    return
  }
  layout.editorVisible = true
  await files.openFile(props.workspaceId, rel)
}

async function revealFile(file: GitFileChange) {
  const rel = workspacePathFor(file.path)
  if (!rel) {
    ElMessage.warning('文件不在当前工作空间目录内，无法在资源管理器中显示')
    return
  }
  try {
    await rpc.invoke('files.openExternal', {
      workspaceId: props.workspaceId,
      path: rel,
      mode: 'reveal',
    })
  } catch (error) {
    showGitError(error instanceof Error ? error.message : String(error))
  }
}

// ---------------- 文件右键菜单 ----------------

const fileMenu = ref<{ x: number; y: number; file: GitFileChange; staged: boolean } | null>(null)
const graphMenu = ref<{ x: number; y: number; commit: GitCommit } | null>(null)

function openFileMenu(event: MouseEvent, file: GitFileChange, staged: boolean) {
  const key = fileKey(file, staged)
  if (!selectedKeys.value.includes(key)) {
    selectedKeys.value = [key]
    lastClickedKey = key
  }
  graphMenu.value = null
  fileMenu.value = { x: event.clientX, y: event.clientY, file, staged }
}

function closeFileMenu() {
  fileMenu.value = null
}

function menuSelection(): GitFileChange[] {
  const current = fileMenu.value
  if (!current) return []
  const prefix = current.staged ? 's:' : 'u:'
  const keys = new Set(selectedKeys.value.filter((key) => key.startsWith(prefix)))
  if (!keys.has(fileKey(current.file, current.staged))) keys.add(fileKey(current.file, current.staged))
  const pool = current.staged
    ? stagedFiles.value
    : [...conflictedFiles.value, ...changeFiles.value]
  const files = pool.filter((file) => keys.has(fileKey(file, current.staged)))
  return files.length > 0 ? files : [current.file]
}

const fileMenuItems = computed<ContextMenuItem[]>(() => {
  const current = fileMenu.value
  if (!current) return []
  const targets = menuSelection()
  const single = targets.length === 1
  const file = current.file
  const staged = current.staged
  const items: ContextMenuItem[] = []

  if (single) {
    items.push(
      { label: '打开差异', action: () => handleOpenDiff(file, staged) },
      { label: '打开文件', action: () => void openFileInEditor(file) },
    )
  }

  if (file.conflicted) {
    items.push(
      { separator: true },
      { label: '打开合并编辑器…', action: () => openMerge(file) },
      { label: '接受当前版本（ours）', action: () => void resolveConflicts(targets, 'ours') },
      { label: '接受传入版本（theirs）', action: () => void resolveConflicts(targets, 'theirs') },
      { label: '接受两者（当前 + 传入）', action: () => void resolveConflicts(targets, 'both') },
    )
  }

  items.push({ separator: true })
  if (staged) {
    items.push({
      label: targets.length > 1 ? `取消暂存所选 ${targets.length} 个文件` : '取消暂存此文件',
      action: () => void unstageFiles(targets),
    })
    if (single && file.unstaged) {
      items.push({
        label: '与工作区比较',
        action: () => handleOpenDiff(file, false),
      })
    }
  } else {
    items.push({
      label: targets.length > 1 ? `暂存所选 ${targets.length} 个文件` : file.conflicted ? '标记为已解决（暂存）' : '暂存此文件',
      action: () => void stageFiles(targets),
    })
    const discardable = targets.filter((item) => !item.conflicted)
    if (discardable.length > 0) {
      const allUntracked = discardable.every((item) => item.untracked)
      items.push({
        label:
          discardable.length > 1
            ? `放弃所选 ${discardable.length} 个文件`
            : allUntracked
              ? '删除未跟踪文件'
              : '放弃更改',
        danger: true,
        action: () => void discardFiles(discardable),
      })
    }
  }

  items.push(
    { separator: true },
    {
      label: targets.length > 1 ? `将 ${targets.length} 个文件添加到 .gitignore` : '添加到 .gitignore',
      action: () => void ignoreFiles(targets.map((item) => item.path)),
    },
  )
  if (single) {
    items.push({ label: '在资源管理器中显示', action: () => void revealFile(file) })
  }
  items.push(
    { separator: true },
    { label: '复制相对路径', action: () => void copyText(file.path, '已复制相对路径') },
    { label: '复制完整路径', action: () => void copyText(fullPathFor(file.path), '已复制完整路径') },
  )
  return items
})

function fullPathFor(relPath: string): string {
  const root = status.value?.repoRoot ?? ''
  if (!root) return relPath
  return `${root.replace(/[\\/]+$/, '')}\\${relPath.replace(/\//g, '\\')}`
}

async function ignoreFiles(paths: string[]) {
  const result = await git.ignoreFiles(props.workspaceId, paths)
  if (result.ok) {
    ElMessage.success('已添加到 .gitignore')
    clearSelection()
  } else {
    reportError(result, '添加到 .gitignore 失败')
  }
}

async function copyText(text: string, successText: string) {
  try {
    await navigator.clipboard.writeText(text)
    ElMessage.success(successText)
  } catch {
    ElMessage.error('复制失败')
  }
}

const mergePath = ref('')

function openMerge(file: GitFileChange) {
  clearSelection()
  mergePath.value = file.path
}

// ---------------- 历史与图表 ----------------

const graphMenuItems = computed<ContextMenuItem[]>(() => {
  const current = graphMenu.value
  if (!current) return []
  const commit = current.commit
  const items: ContextMenuItem[] = [
    { label: '查看提交详情', action: () => openCommit(commit.sha) },
    { separator: true },
    { label: '与当前工作区比较', action: () => void compareCommit(commit.sha, '', '工作区') },
    { label: '与当前 HEAD 比较', action: () => void compareCommit(commit.sha, 'HEAD', 'HEAD') },
    { label: '与合并基（HEAD）比较', action: () => void compareWithMergeBase(commit.sha) },
    { label: '与其他引用比较…', action: () => void compareCommitWithRef(commit.sha) },
    { separator: true },
    { label: '签出此提交（分离头指针）', action: () => void checkoutCommit(commit.sha) },
    { label: '从此提交新建分支…', action: () => void createBranchFromCommit(commit.sha) },
    { label: '在此提交创建标签…', action: () => void createTagAtCommit(commit.sha) },
    { separator: true },
    { label: '拣选此提交（Cherry-Pick）', action: () => void cherryPickCommit(commit.sha) },
    { label: '回滚此提交（Revert）', action: () => void revertCommit(commit.sha) },
    { separator: true },
    { label: '复制提交哈希', action: () => void copyText(commit.sha, '已复制提交哈希') },
    {
      label: '复制提交信息',
      action: () =>
        void copyText(commit.body ? `${commit.subject}\n\n${commit.body}` : commit.subject, '已复制提交信息'),
    },
  ]
  return items
})

function openGraphMenu(payload: { event: MouseEvent; commit: GitCommit }) {
  fileMenu.value = null
  graphMenu.value = { x: payload.event.clientX, y: payload.event.clientY, commit: payload.commit }
}

async function compareCommit(base: string, target: string, targetLabel: string) {
  if (base && target && base.toLowerCase() === target.toLowerCase()) {
    ElMessage.info('不能与自身比较')
    return
  }
  try {
    const result = await git.compareCommits(props.workspaceId, base, target)
    if (!result.files || result.files.length === 0) {
      ElMessage.info('没有差异')
      return
    }
    const title = `${base.slice(0, 7)} ↔ ${targetLabel || target.slice(0, 7)}`
    await git.openCompareMultiDiff(props.workspaceId, base, target, result.files, title)
  } catch (error) {
    showGitError(error instanceof Error ? error.message : String(error))
  }
}

async function compareWithMergeBase(sha: string) {
  try {
    const result = await git.compareWithMergeBase(props.workspaceId, sha, 'HEAD')
    if (!result.base) {
      ElMessage.info('当前提交与 HEAD 没有共同祖先')
      return
    }
    if (!result.files || result.files.length === 0) {
      ElMessage.info('与合并基之间没有差异')
      return
    }
    const title = `合并基 ${result.base.slice(0, 7)} ↔ ${sha.slice(0, 7)}`
    await git.openCompareMultiDiff(props.workspaceId, result.base, sha, result.files, title)
  } catch (error) {
    showGitError(error instanceof Error ? error.message : String(error))
  }
}

async function compareCommitWithRef(sha: string) {
  let ref = ''
  try {
    const result = await ElMessageBox.prompt('要比较的分支、标签或提交', `比较 ${sha.slice(0, 7)} 与…`, {
      confirmButtonText: '比较',
      cancelButtonText: '取消',
      inputValue: 'HEAD',
      inputValidator: (value) => (value && value.trim() ? true : '请输入引用名'),
    })
    ref = result.value.trim()
  } catch {
    return
  }
  await compareCommit(sha, ref, ref)
}

async function checkoutCommit(sha: string) {
  try {
    await ElMessageBox.confirm(`签出到提交 ${sha.slice(0, 7)}（分离头指针状态）？`, '签出提交', {
      confirmButtonText: '签出',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  const result = await git.checkoutRef(props.workspaceId, sha)
  if (result.ok) ElMessage.success('已签出到提交')
  else reportError(result, '签出提交失败')
}

async function createBranchFromCommit(sha: string) {
  try {
    const result = await ElMessageBox.prompt(`从提交 ${sha.slice(0, 7)} 创建并切换到新分支`, '新建分支', {
      confirmButtonText: '创建',
      cancelButtonText: '取消',
      inputValidator: (value) => (value && value.trim() ? true : '分支名不能为空'),
    })
    const outcome = await git.createBranchFrom(props.workspaceId, result.value.trim(), sha)
    if (!outcome.ok) reportError(outcome, '创建分支失败')
    else ElMessage.success('已创建并切换分支')
  } catch {
    // 取消
  }
}

async function createTagAtCommit(sha: string) {
  let name = ''
  try {
    const result = await ElMessageBox.prompt(`在提交 ${sha.slice(0, 7)} 创建标签`, '新建标签', {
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
  const outcome = await git.createTag(props.workspaceId, name, sha, message)
  if (outcome.ok) ElMessage.success(message ? '附注标签已创建' : '标签已创建')
  else reportError(outcome, '创建标签失败')
}

async function revertCommit(sha: string) {
  try {
    await ElMessageBox.confirm(`回滚提交 ${sha.slice(0, 7)}？将创建一个反向提交。`, '回滚提交', {
      confirmButtonText: '回滚',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  const result = await git.revertCommit(props.workspaceId, sha)
  if (result.ok) ElMessage.success('回滚成功')
  else reportConflictOrError(result, '回滚失败')
}

async function cherryPickCommit(sha: string) {
  try {
    await ElMessageBox.confirm(`将提交 ${sha.slice(0, 7)} 拣选到当前分支？`, 'Cherry-Pick', {
      confirmButtonText: '拣选',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  const result = await git.cherryPickCommit(props.workspaceId, sha)
  if (result.ok) ElMessage.success('拣选成功')
  else reportConflictOrError(result, '拣选失败')
}

async function resetCommit(sha: string, mode: 'soft' | 'mixed' | 'hard') {
  const modeLabel =
    mode === 'soft'
      ? 'Soft（保留暂存区和工作区）'
      : mode === 'mixed'
        ? 'Mixed（保留工作区）'
        : 'Hard（丢弃暂存区和工作区修改）'
  try {
    await ElMessageBox.confirm(`将当前分支重置到 ${sha.slice(0, 7)}，模式：${modeLabel}？`, '重置分支', {
      confirmButtonText: mode === 'hard' ? '强制重置' : '重置',
      cancelButtonText: '取消',
      type: 'warning',
    })
  } catch {
    return
  }
  const result = await git.resetCommit(props.workspaceId, sha, mode)
  if (result.ok) ElMessage.success('已重置分支')
  else reportError(result, '重置失败')
}

function resetCommand(command: string) {
  const sha = state.value?.commitDetail?.commit.sha
  if (!sha) return
  if (command === 'soft' || command === 'mixed' || command === 'hard') void resetCommit(sha, command)
}

function openCommit(sha: string) {
  graphMenu.value = null
  void git.loadCommitDetail(props.workspaceId, sha)
}

function backToLog() {
  git.closeCommitDetail(props.workspaceId)
}

function openCommitFile(file: GitCommitFile) {
  const detail = state.value?.commitDetail
  if (!detail) return
  void git.openCommitFileDiff(props.workspaceId, detail.commit.sha, file)
}

async function openAllCommitFiles() {
  const detail = state.value?.commitDetail
  if (!detail || detail.files.length === 0) return
  await git.openCommitMultiDiff(
    props.workspaceId,
    detail.commit.sha,
    `${detail.commit.sha.slice(0, 7)} 更改`,
    detail.files,
  )
}

const commitStats = computed(() => summarizeFiles(state.value?.commitDetail?.files ?? []))

function commitFileLetter(statusCode: string): string {
  return gitStatusLetter(statusCode.slice(0, 1))
}

function commitFileStats(file: GitCommitFile): string {
  if (typeof file.additions !== 'number' && typeof file.deletions !== 'number') return ''
  const add = file.additions ?? 0
  const del = file.deletions ?? 0
  return `+${add} -${del}`
}

function copyCommitSha() {
  const sha = state.value?.commitDetail?.commit.sha
  if (sha) void copyText(sha, '已复制提交 SHA')
}

function copyCommitMessage() {
  const commit = state.value?.commitDetail?.commit
  if (!commit) return
  void copyText(commit.body ? `${commit.subject}\n\n${commit.body}` : commit.subject, '已复制提交信息')
}

// ---------------- 标签页与刷新 ----------------

function switchTab(tab: 'changes' | 'history') {
  const s = git.ensure(props.workspaceId)
  s.panelTab = tab
  if (tab === 'history') {
    if (s.stashDetail) git.closeStashDetail(props.workspaceId)
    if (!s.logLoaded) void git.loadLog(props.workspaceId)
    if (!s.graphLoaded) void git.loadGraph(props.workspaceId)
  }
}

async function loadMoreGraph() {
  await git.loadGraph(props.workspaceId, true)
}

async function refreshHistory() {
  const s = state.value
  if (!s?.status?.isRepo) return
  await Promise.all([git.loadLog(props.workspaceId), git.loadGraph(props.workspaceId)])
}

// ---------------- 图谱过滤与搜索 ----------------

const graphRefLabel = computed(() => {
  const refs = state.value?.graphRefs ?? []
  if (refs.length === 0) return '全部引用'
  if (refs.length === 1) {
    return refs[0] === '__head__' ? '当前分支' : refs[0]
  }
  return `已选 ${refs.length} 个引用`
})

const graphHasFilter = computed(() => {
  const s = state.value
  return !!s && (s.graphRefs.length > 0 || !!s.graphSearch.trim())
})

async function onGraphRefCommand(command: string) {
  const s = git.ensure(props.workspaceId)
  if (command === 'clear') {
    s.graphRefs = []
  } else {
    const value = command === 'head' ? '__head__' : command.startsWith('ref:') ? command.slice(4) : ''
    if (!value) return
    if (s.graphRefs.includes(value)) s.graphRefs = s.graphRefs.filter((ref) => ref !== value)
    else s.graphRefs = [...s.graphRefs, value]
  }
  await git.loadGraph(props.workspaceId, false)
}

const graphSearch = computed({
  get: () => state.value?.graphSearch ?? '',
  set: (value: string) => {
    if (state.value) state.value.graphSearch = value
  },
})

let graphSearchTimer = 0

function applyGraphSearch() {
  if (graphSearchTimer) {
    window.clearTimeout(graphSearchTimer)
    graphSearchTimer = 0
  }
  if (activeTab.value !== 'history') return
  void git.loadGraph(props.workspaceId, false)
}

function onGraphSearchInput() {
  if (graphSearchTimer) window.clearTimeout(graphSearchTimer)
  graphSearchTimer = window.setTimeout(() => {
    graphSearchTimer = 0
    if (activeTab.value === 'history') void git.loadGraph(props.workspaceId, false)
  }, 350)
}

function clearGraphSearch() {
  graphSearch.value = ''
  applyGraphSearch()
}

async function refreshAll() {
  await git.refresh(props.workspaceId, false, true)
  const s = state.value
  if (s?.status?.isRepo && (s.logLoaded || s.panelTab === 'history')) {
    void git.loadLog(props.workspaceId)
    if (s.graphLoaded || s.panelTab === 'history') void git.loadGraph(props.workspaceId)
  }
}

const initializing = ref(false)

async function initRepo() {
  if (initializing.value) return
  initializing.value = true
  try {
    const result = await git.initRepo(props.workspaceId)
    if (result.ok) ElMessage.success('已初始化 Git 仓库')
    else reportError(result, '初始化 Git 仓库失败')
  } finally {
    initializing.value = false
  }
}

function deriveRepoName(url: string): string {
  const clean = url.replace(/\\/g, '/').replace(/\/+$/, '')
  const segment = clean.includes('/') ? clean.slice(clean.lastIndexOf('/') + 1) : clean.includes(':') ? clean.slice(clean.lastIndexOf(':') + 1) : clean
  const name = segment.replace(/\.git$/i, '').trim()
  return name || 'repo'
}

async function cloneRepo() {
  let url = ''
  try {
    const result = await ElMessageBox.prompt('仓库地址（HTTPS / SSH / 本地路径）', '克隆仓库', {
      confirmButtonText: '下一步',
      cancelButtonText: '取消',
      inputValidator: (value) => (value && value.trim() ? true : '请输入仓库地址'),
    })
    url = result.value.trim()
  } catch {
    return
  }
  let directoryName = deriveRepoName(url)
  try {
    const result = await ElMessageBox.prompt('目标目录名（位于当前工作空间下）', '克隆目录', {
      confirmButtonText: '克隆',
      cancelButtonText: '取消',
      inputValue: directoryName,
      inputValidator: (value) => (value && value.trim() ? true : '目录名不能为空'),
    })
    directoryName = result.value.trim()
  } catch {
    return
  }
  ElMessage.info('正在克隆仓库，请稍候…')
  const result = await git.cloneRepository(props.workspaceId, url, directoryName)
  if (result.ok) ElMessage.success('已克隆仓库')
  else reportError(result, '克隆仓库失败')
}

async function createWorktree() {
  const baseName = currentRepo.value?.name ?? 'repo'
  let directoryName = `${baseName}-wt`
  try {
    const result = await ElMessageBox.prompt('新工作树目录名（位于当前工作空间下）', '新建工作树', {
      confirmButtonText: '下一步',
      cancelButtonText: '取消',
      inputValue: directoryName,
      inputValidator: (value) => (value && value.trim() ? true : '目录名不能为空'),
    })
    directoryName = result.value.trim()
  } catch {
    return
  }
  let branch = directoryName
  try {
    const result = await ElMessageBox.prompt('为新工作树创建的分支名', '工作树分支', {
      confirmButtonText: '创建工作树',
      cancelButtonText: '取消',
      inputValue: branch,
      inputValidator: (value) => (value && value.trim() ? true : '分支名不能为空'),
    })
    branch = result.value.trim()
  } catch {
    return
  }
  const result = await git.createWorktree(props.workspaceId, directoryName, branch)
  if (result.ok) ElMessage.success('已创建工作树')
  else reportError(result, '创建工作树失败')
}

async function removeWorktree() {
  if (currentRepo.value?.kind !== 'worktree') return
  try {
    await ElMessageBox.confirm(
      `删除关联工作树「${currentRepo.value.name}」？工作树目录将被移除（未提交的更改会导致失败）。`,
      '删除工作树',
      {
        confirmButtonText: '删除',
        cancelButtonText: '取消',
        type: 'warning',
      },
    )
  } catch {
    return
  }
  const result = await git.removeWorktree(props.workspaceId)
  if (result.ok) ElMessage.success('已删除工作树')
  else reportError(result, '删除工作树失败')
}

async function updateSubmodules() {
  try {
    await ElMessageBox.confirm(
      '初始化并递归更新当前仓库的所有子模块到父仓库记录的提交？该操作可能会访问远端仓库。',
      '更新子模块',
      {
        confirmButtonText: '更新',
        cancelButtonText: '取消',
        type: 'warning',
      },
    )
  } catch {
    return
  }
  const result = await git.updateSubmodules(props.workspaceId, true)
  if (result.ok) {
    ElMessage.success('子模块已更新')
    void git.refresh(props.workspaceId, true, true)
  } else {
    reportError(result, '更新子模块失败')
  }
}

async function syncSubmodules() {
  const result = await git.syncSubmodules(props.workspaceId)
  if (result.ok) ElMessage.success('子模块远端地址已同步')
  else reportError(result, '同步子模块地址失败')
}

async function addSubmodule() {
  let url = ''
  try {
    const result = await ElMessageBox.prompt('子模块仓库地址（HTTPS / SSH / 本地路径）', '添加子模块', {
      confirmButtonText: '下一步',
      cancelButtonText: '取消',
      inputValidator: (value) => (value && value.trim() ? true : '请输入仓库地址'),
    })
    url = result.value.trim()
  } catch {
    return
  }
  let directoryName = deriveRepoName(url)
  try {
    const result = await ElMessageBox.prompt('子模块目录名（位于当前仓库目录下）', '子模块目录', {
      confirmButtonText: '添加',
      cancelButtonText: '取消',
      inputValue: directoryName,
      inputValidator: (value) => (value && value.trim() ? true : '目录名不能为空'),
    })
    directoryName = result.value.trim()
  } catch {
    return
  }
  const result = await git.addSubmodule(props.workspaceId, url, directoryName)
  if (result.ok) ElMessage.success(`已添加子模块 ${directoryName}`)
  else reportError(result, '添加子模块失败')
}

async function pruneWorktrees() {
  const result = await git.pruneWorktrees(props.workspaceId)
  if (result.ok) ElMessage.success('已清理失效的工作树登记')
  else reportError(result, '清理工作树失败')
}

// ---------------- 生命周期 ----------------

let pollTimer = 0
let refreshTimer = 0

watch(
  () => files.byWorkspace[props.workspaceId]?.gitVersion ?? 0,
  () => {
    if (refreshTimer) window.clearTimeout(refreshTimer)
    refreshTimer = window.setTimeout(() => {
      refreshTimer = 0
      void git.refresh(props.workspaceId, true)
    }, 400)
  },
)

// HEAD 变化（例如终端中提交、切换分支）时同步刷新已加载的历史
watch(
  () => status.value?.oid,
  (oid, previous) => {
    if (!oid || previous === undefined || oid === previous) return
    const s = state.value
    if (!s) return
    if (s.logLoaded) void git.loadLog(props.workspaceId)
    if (s.graphLoaded) void git.loadGraph(props.workspaceId)
  },
)

async function loadInitial() {
  const s = git.ensure(props.workspaceId)
  if (!s.status || s.loading === false) {
    await git.refresh(props.workspaceId, s.status != null)
  }
  if (s.status?.isRepo && s.panelTab === 'history') {
    if (!s.logLoaded) void git.loadLog(props.workspaceId)
    if (!s.graphLoaded) void git.loadGraph(props.workspaceId)
  }
}

watch(
  () => props.workspaceId,
  (id, oldId) => {
    if (oldId) {
      git.closeCommitDetail(oldId)
      git.closeStashDetail(oldId)
    }
    clearSelection()
    fileMenu.value = null
    graphMenu.value = null
    mergePath.value = ''
    showOutput.value = false
    void loadInitial()
  },
  { immediate: true },
)

onMounted(() => {
  pollTimer = window.setInterval(() => {
    const s = git.byWorkspace[props.workspaceId]
    if (s && !s.loading) void git.refresh(props.workspaceId, true)
  }, 8000)
})

onBeforeUnmount(() => {
  if (pollTimer) window.clearInterval(pollTimer)
  if (refreshTimer) window.clearTimeout(refreshTimer)
  if (graphSearchTimer) window.clearTimeout(graphSearchTimer)
})
</script>

<template>
  <div class="git-panel">
    <div class="git-header">
      <template v-if="status?.isRepo">
        <GitBranchPicker :workspace-id="workspaceId" />
        <button
          v-if="syncAction.kind !== 'none'"
          class="sync-btn"
          :class="'sync-' + syncAction.tone"
          :disabled="busyRemote"
          :title="syncAction.title"
          @click="syncAction.kind === 'publish' ? pushNow() : syncNow()"
        >
          <i
            class="codicon"
            :class="
              busyRemote
                ? 'codicon-loading codicon-mod-spinning'
                : syncAction.kind === 'publish'
                  ? 'codicon-cloud-upload'
                  : 'codicon-sync'
            "
          ></i>
          <span v-if="syncAction.kind === 'publish'" class="sync-label">{{ syncAction.label }}</span>
          <span v-else-if="syncAction.count" class="sync-count">{{ syncAction.count }}</span>
        </button>
        <button class="icon-btn" title="刷新状态与引用" @click="refreshAll">
          <i class="codicon codicon-refresh"></i>
        </button>
        <el-dropdown trigger="click" @command="onMoreCommand">
          <button class="icon-btn" title="更多 Git 操作">
            <i class="codicon codicon-ellipsis"></i>
          </button>
          <template #dropdown>
            <el-dropdown-menu>
              <el-dropdown-item command="pull">拉取</el-dropdown-item>
              <el-dropdown-item command="pull-rebase">拉取（变基）</el-dropdown-item>
              <el-dropdown-item command="push">推送</el-dropdown-item>
              <el-dropdown-item command="force-push" :disabled="!status?.upstream">
                强制推送（Force with Lease）…
              </el-dropdown-item>
              <el-dropdown-item command="fetch" divided>获取</el-dropdown-item>
              <el-dropdown-item command="fetch-prune">获取（裁剪已被删除的远端分支）</el-dropdown-item>
              <el-dropdown-item command="fetch-all">获取所有远端</el-dropdown-item>
              <el-dropdown-item command="sync" divided :disabled="!status?.upstream">同步</el-dropdown-item>
              <el-dropdown-item command="sync-rebase" :disabled="!status?.upstream">
                同步（变基）
              </el-dropdown-item>
              <el-dropdown-item command="push-tags" divided>推送标签</el-dropdown-item>
              <el-dropdown-item command="remotes">管理远端…</el-dropdown-item>
              <el-dropdown-item command="identity">提交身份设置…</el-dropdown-item>
              <el-dropdown-item command="create-worktree" divided>新建工作树…</el-dropdown-item>
              <el-dropdown-item
                v-if="currentRepo?.kind === 'worktree'"
                command="remove-worktree"
              >
                删除当前工作树…
              </el-dropdown-item>
              <el-dropdown-item command="submodule-update">更新所有子模块</el-dropdown-item>
              <el-dropdown-item command="submodule-sync">同步子模块地址</el-dropdown-item>
              <el-dropdown-item command="submodule-add">添加子模块…</el-dropdown-item>
              <el-dropdown-item command="worktree-prune">清理失效的工作树</el-dropdown-item>
              <el-dropdown-item command="toggle-output" divided>
                {{ showOutput ? '隐藏 Git 输出' : '显示 Git 输出' }}
              </el-dropdown-item>
              <el-dropdown-item command="refresh">刷新状态与历史</el-dropdown-item>
            </el-dropdown-menu>
          </template>
        </el-dropdown>
        <el-dropdown trigger="click" @command="stashCommand">
          <button class="icon-btn" title="储藏更改">
            <i class="codicon codicon-archive"></i>
          </button>
          <template #dropdown>
            <el-dropdown-menu>
              <el-dropdown-item command="save">储藏更改</el-dropdown-item>
              <el-dropdown-item command="save-untracked">储藏更改（含未跟踪文件）</el-dropdown-item>
              <el-dropdown-item command="save-staged" :disabled="stagedFiles.length === 0">
                储藏已暂存的更改
              </el-dropdown-item>
              <el-dropdown-item command="pop-latest" divided :disabled="stashes.length === 0">
                弹出最近储藏
              </el-dropdown-item>
              <el-dropdown-item command="drop-all" :disabled="stashes.length === 0">
                丢弃全部储藏…
              </el-dropdown-item>
            </el-dropdown-menu>
          </template>
        </el-dropdown>
      </template>
      <span v-else class="git-title">SOURCE CONTROL</span>
    </div>

    <div v-if="repositories.length > 1 && currentRepo && status?.isRepo" class="repo-bar">
      <el-dropdown trigger="click" max-height="320px" @command="switchRepo">
        <button class="repo-picker-btn" :title="`当前仓库：${currentRepo.root}`">
          <i class="codicon codicon-repo"></i>
          <span class="repo-name ellipsis">{{ currentRepo.name }}</span>
          <span
            v-if="currentRepo.relativePath && currentRepo.relativePath !== '.'"
            class="repo-rel ellipsis"
          >{{ currentRepo.relativePath }}</span>
          <span v-if="currentRepo.kind !== 'repository'" class="repo-kind">
            {{ repoKindLabel(currentRepo.kind) }}
          </span>
          <span class="spacer"></span>
          <i class="codicon codicon-chevron-down"></i>
        </button>
        <template #dropdown>
          <el-dropdown-menu>
            <el-dropdown-item v-for="repo in repositories" :key="repo.root" :command="repo.root">
              <span class="repo-item">
                <i
                  class="codicon"
                  :class="
                    currentRepo && currentRepo.root.toLowerCase() === repo.root.toLowerCase()
                      ? 'codicon-check'
                      : 'codicon-repo'
                  "
                ></i>
                <span class="ellipsis">{{ repo.name }}</span>
                <span
                  v-if="repo.relativePath && repo.relativePath !== '.'"
                  class="repo-item-rel ellipsis"
                >{{ repo.relativePath }}</span>
                <span v-if="repo.kind !== 'repository'" class="repo-kind">
                  {{ repoKindLabel(repo.kind) }}
                </span>
              </span>
            </el-dropdown-item>
          </el-dropdown-menu>
        </template>
      </el-dropdown>
    </div>

    <template v-if="status?.isRepo">
      <div class="seg">
        <button
          class="seg-btn seg-icon-btn"
          :class="{ active: activeTab === 'changes' }"
          :title="status.files.length > 0 ? `更改（${status.files.length}）` : '更改'"
          aria-label="更改"
          @click="switchTab('changes')"
        >
          <i class="codicon codicon-diff"></i>
          <span v-if="status.files.length > 0" class="badge">{{ status.files.length }}</span>
        </button>
        <button
          class="seg-btn seg-icon-btn"
          :class="{ active: activeTab === 'history' }"
          title="提交图谱"
          aria-label="提交图谱"
          @click="switchTab('history')"
        >
          <i class="codicon codicon-graph"></i>
        </button>
        <button
          v-if="activeTab === 'changes'"
          class="icon-btn seg-view-btn"
          :title="viewMode === 'tree' ? '切换为列表视图' : '切换为树形视图'"
          @click="toggleViewMode"
        >
          <i class="codicon" :class="viewMode === 'tree' ? 'codicon-list-flat' : 'codicon-list-tree'"></i>
        </button>
      </div>

      <div v-if="operationText" class="operation-banner">
        <i class="codicon codicon-git-merge"></i>
        <span class="operation-text ellipsis">{{ operationText }}</span>
        <span class="spacer"></span>
        <button
          v-if="status.operation !== 'bisect'"
          class="banner-btn primary"
          :disabled="operationBusy"
          @click="continueOperation"
        >
          继续
        </button>
        <button class="banner-btn" :disabled="operationBusy" @click="abortOperation">中止</button>
      </div>
      <div v-if="state?.error" class="git-error">
        <span class="git-error-text selectable">{{ state.error }}</span>
        <button class="link-btn" @click="copyText(state.error, '已复制错误信息')">复制</button>
      </div>
      <div v-if="state?.lastOutput" class="output-bar">
        <button class="link-btn" @click="showOutput = !showOutput">
          {{ showOutput ? '收起 Git 输出' : '查看 Git 输出' }}
        </button>
        <button class="link-btn" @click="copyText(state.lastOutput, '已复制 Git 输出')">复制输出</button>
        <pre v-if="showOutput" class="git-output">{{ state.lastOutput }}</pre>
      </div>

      <!-- 更改 -->
      <div v-if="activeTab === 'changes'" class="git-changes">
        <template v-if="state?.stashDetail">
          <div class="git-scroll">
            <div class="detail-head">
              <button class="link-btn back-btn" @click="closeStashDetail">
                <i class="codicon codicon-arrow-left"></i>
                <span>返回更改</span>
              </button>
            </div>
            <div class="commit-meta">
              <div class="commit-subject">
                {{ state.stashDetail.stash.message || state.stashDetail.stash.ref }}
              </div>
              <div class="commit-info">
                <i class="codicon codicon-archive"></i>
                <span>{{ state.stashDetail.stash.ref }}</span>
                <template v-if="state.stashDetail.stash.date">
                  <span>·</span>
                  <span>{{ formatDateTime(state.stashDetail.stash.date) }}</span>
                </template>
              </div>
              <div v-if="stashStats.has" class="commit-stats">
                <span>{{ state.stashDetail.files.length }} 个文件</span>
                <span class="stat-add">+{{ stashStats.additions }}</span>
                <span class="stat-del">-{{ stashStats.deletions }}</span>
              </div>
              <div class="commit-actions-row">
                <button class="link-btn" @click="applyStash(state.stashDetail.stash)">应用储藏</button>
                <button class="link-btn" @click="popStash(state.stashDetail.stash)">弹出储藏</button>
                <button class="link-btn" @click="createBranchFromStash(state.stashDetail.stash)">
                  从储藏创建分支…
                </button>
                <button class="link-btn danger-text" @click="dropStash(state.stashDetail.stash)">
                  丢弃储藏
                </button>
                <button
                  v-if="state.stashDetail.files.length > 0"
                  class="link-btn"
                  @click="openAllStashFiles"
                >
                  打开全部更改
                </button>
              </div>
            </div>
            <div class="section-head">
              <span>变更文件</span>
              <span class="count">{{ state.stashDetail.files.length }}</span>
            </div>
            <div
              v-for="file in stashDetailVisibleFiles"
              :key="file.path"
              class="commit-file-row"
              :title="file.origPath ? `${file.origPath} → ${file.path}` : file.path"
              @click="openStashFile(file)"
            >
              <span class="status-letter" :class="statusLetterClass(commitFileLetter(file.status))">
                {{ commitFileLetter(file.status) }}
              </span>
              <span class="file-name ellipsis">
                <span class="file-base">{{ splitGitPath(file.path).name }}</span>
                <span v-if="splitGitPath(file.path).dir" class="file-dir">
                  {{ splitGitPath(file.path).dir }}</span
                >
                <span v-if="file.origPath" class="orig"> ← {{ file.origPath }}</span>
              </span>
              <span
                v-if="commitFileStats(file)"
                class="file-stats"
                :class="{ binary: typeof file.additions !== 'number' }"
              >
                {{ commitFileStats(file) }}
              </span>
              <button
                class="icon-mini stash-restore-btn"
                title="将此文件从储藏恢复到工作区"
                @click.stop="restoreStashFile(file)"
              >
                <i class="codicon codicon-reply"></i>
              </button>
            </div>
            <div v-if="stashDetailHiddenCount > 0" class="empty-hint">
              <button class="link-btn" @click="showMoreDetailFiles">
                显示更多（还有 {{ stashDetailHiddenCount }} 个文件）
              </button>
            </div>
            <div v-if="state.stashDetail.files.length === 0" class="empty-hint">
              该储藏没有文件变更
            </div>
          </div>
        </template>
        <div v-else-if="state?.stashDetailLoading" class="empty-hint">正在读取储藏内容…</div>
        <template v-else>
        <GitCommitBox
          :workspace-id="workspaceId"
          @show-output="showOutput = true"
          @identity-error="identityOpen = true"
        />
        <div class="git-scroll">
          <div v-if="status.files.length === 0" class="empty-hint">
            <i class="codicon codicon-check"></i>
            <span>工作区干净，没有未提交的更改</span>
          </div>

          <section v-if="conflictedFiles.length > 0" class="group">
            <div class="group-head" @click="toggleGroup('merge')">
              <i class="codicon" :class="isGroupCollapsed('merge') ? 'codicon-chevron-right' : 'codicon-chevron-down'"></i>
              <span class="group-title">合并的更改</span>
              <span class="count">{{ conflictedFiles.length }}</span>
              <span class="spacer"></span>
              <span class="group-actions" @click.stop>
                <button class="icon-mini" title="全部暂存合并更改" @click="stageAllMerge">
                  <i class="codicon codicon-check"></i>
                </button>
              </span>
            </div>
            <GitFileList
              v-show="!isGroupCollapsed('merge')"
              :files="conflictedFiles"
              :staged="false"
              :mode="viewMode"
              :selected="selectedKeys"
              @open-diff="(file) => handleOpenDiff(file, false)"
              @open-merge="openMerge"
              @stage="(file) => stageFiles([file])"
              @discard="(file) => discardFiles([file])"
              @select="(payload) => handleSelect(payload, false, conflictedFiles)"
              @context="(payload) => openFileMenu(payload.event, payload.file, false)"
            />
          </section>

          <section v-if="stagedFiles.length > 0" class="group">
            <div class="group-head" @click="toggleGroup('staged')">
              <i class="codicon" :class="isGroupCollapsed('staged') ? 'codicon-chevron-right' : 'codicon-chevron-down'"></i>
              <span class="group-title">已暂存的更改</span>
              <span class="count">{{ stagedFiles.length }}</span>
              <span class="spacer"></span>
              <span class="group-actions" @click.stop>
                <button class="icon-mini" title="打开已暂存的更改" @click="openAllDiffs(stagedFiles, true)">
                  <i class="codicon codicon-diff"></i>
                </button>
                <button class="icon-mini" title="全部取消暂存" @click="unstageAllStaged">
                  <i class="codicon codicon-remove"></i>
                </button>
              </span>
            </div>
            <GitFileList
              v-show="!isGroupCollapsed('staged')"
              :files="stagedFiles"
              :staged="true"
              :mode="viewMode"
              :selected="selectedKeys"
              @open-diff="(file) => handleOpenDiff(file, true)"
              @open-merge="openMerge"
              @stage="(file) => stageFiles([file])"
              @unstage="(file) => unstageFiles([file])"
              @discard="(file) => discardFiles([file])"
              @select="(payload) => handleSelect(payload, true, stagedFiles)"
              @context="(payload) => openFileMenu(payload.event, payload.file, true)"
            />
          </section>

          <section v-if="changeFiles.length > 0" class="group">
            <div class="group-head" @click="toggleGroup('changes')">
              <i class="codicon" :class="isGroupCollapsed('changes') ? 'codicon-chevron-right' : 'codicon-chevron-down'"></i>
              <span class="group-title">更改</span>
              <span class="count">{{ changeFiles.length }}</span>
              <span class="spacer"></span>
              <span class="group-actions" @click.stop>
                <button class="icon-mini" title="打开更改" @click="openAllDiffs(changeFiles, false)">
                  <i class="codicon codicon-diff"></i>
                </button>
                <button class="icon-mini" title="全部暂存" @click="stageAllChanges">
                  <i class="codicon codicon-plus"></i>
                </button>
                <button class="icon-mini danger" title="放弃全部更改" @click="discardAllChanges">
                  <i class="codicon codicon-discard"></i>
                </button>
              </span>
            </div>
            <GitFileList
              v-show="!isGroupCollapsed('changes')"
              :files="changeFiles"
              :staged="false"
              :mode="viewMode"
              :selected="selectedKeys"
              @open-diff="(file) => handleOpenDiff(file, false)"
              @open-merge="openMerge"
              @stage="(file) => stageFiles([file])"
              @discard="(file) => discardFiles([file])"
              @select="(payload) => handleSelect(payload, false, changeFiles)"
              @context="(payload) => openFileMenu(payload.event, payload.file, false)"
            />
          </section>

          <section v-if="stashes.length > 0" class="group">
            <div class="group-head" @click="toggleGroup('stashes')">
              <i class="codicon" :class="isGroupCollapsed('stashes') ? 'codicon-chevron-right' : 'codicon-chevron-down'"></i>
              <span class="group-title">储藏</span>
              <span class="count">{{ stashes.length }}</span>
              <span class="spacer"></span>
              <span class="group-actions" @click.stop>
                <button class="icon-mini danger" title="丢弃全部储藏" @click="dropAllStashes">
                  <i class="codicon codicon-trash"></i>
                </button>
              </span>
            </div>
            <template v-if="!isGroupCollapsed('stashes')">
              <div
                v-for="stash in stashes"
                :key="stash.ref"
                class="stash-row"
                :title="`${stash.ref} · ${stash.message}`"
                @click="openStash(stash)"
              >
                <i class="codicon codicon-archive stash-icon"></i>
                <span class="stash-message ellipsis">{{ stash.message }}</span>
                <span v-if="stash.date" class="stash-date">{{ formatRelativeTime(stash.date) }}</span>
                <span class="row-actions" @click.stop>
                  <button class="icon-mini" title="应用储藏（保留在列表）" @click="applyStash(stash)">
                    <i class="codicon codicon-reply"></i>
                  </button>
                  <button class="icon-mini" title="弹出储藏（应用并从列表移除）" @click="popStash(stash)">
                    <i class="codicon codicon-arrow-up"></i>
                  </button>
                  <button class="icon-mini danger" title="丢弃储藏" @click="dropStash(stash)">
                    <i class="codicon codicon-trash"></i>
                  </button>
                </span>
              </div>
            </template>
          </section>
        </div>
        </template>
      </div>

      <!-- 图表 / 历史 -->
      <div v-else class="git-history">
        <template v-if="state?.commitDetail">
          <div class="git-scroll">
            <div class="detail-head">
              <button class="link-btn back-btn" @click="backToLog">
                <i class="codicon codicon-arrow-left"></i>
                <span>返回图表</span>
              </button>
            </div>
            <div class="commit-meta">
              <div class="commit-subject">{{ state.commitDetail.commit.subject }}</div>
              <div class="commit-info">
                <i class="codicon codicon-account"></i>
                <span>{{ state.commitDetail.commit.author }}</span>
                <span>·</span>
                <span>{{ formatDateTime(state.commitDetail.commit.date) }}</span>
              </div>
              <div class="commit-sha-row">
                <span class="commit-sha">{{ state.commitDetail.commit.sha }}</span>
                <button class="icon-mini" title="复制提交 SHA" @click="copyCommitSha">
                  <i class="codicon codicon-copy"></i>
                </button>
              </div>
              <div v-if="(state.commitDetail.commit.parents ?? []).length > 0" class="commit-parents">
                <span>父提交：</span>
                <button
                  v-for="parent in state.commitDetail.commit.parents"
                  :key="parent"
                  class="parent-link"
                  :title="parent"
                  @click="openCommit(parent)"
                >
                  {{ parent.slice(0, 7) }}
                </button>
              </div>
              <pre v-if="state.commitDetail.commit.body" class="commit-body">{{ state.commitDetail.commit.body }}</pre>
              <div v-if="commitStats.has" class="commit-stats">
                <span>{{ state.commitDetail.files.length }} 个文件</span>
                <span class="stat-add">+{{ commitStats.additions }}</span>
                <span class="stat-del">-{{ commitStats.deletions }}</span>
              </div>
              <div class="commit-actions-row">
                <button class="link-btn" @click="copyCommitMessage">复制提交信息</button>
                <button class="link-btn" @click="revertCommit(state.commitDetail.commit.sha)">回滚</button>
                <button class="link-btn" @click="cherryPickCommit(state.commitDetail.commit.sha)">Cherry-Pick</button>
                <button class="link-btn" @click="createBranchFromCommit(state.commitDetail.commit.sha)">
                  新建分支…
                </button>
                <button class="link-btn" @click="createTagAtCommit(state.commitDetail.commit.sha)">
                  创建标签…
                </button>
                <el-dropdown trigger="click" @command="resetCommand">
                  <button class="link-btn">重置到此提交 ▾</button>
                  <template #dropdown>
                    <el-dropdown-menu>
                      <el-dropdown-item command="soft">Soft（保留暂存区和工作区）</el-dropdown-item>
                      <el-dropdown-item command="mixed">Mixed（保留工作区）</el-dropdown-item>
                      <el-dropdown-item command="hard" divided>Hard（丢弃所有修改）</el-dropdown-item>
                    </el-dropdown-menu>
                  </template>
                </el-dropdown>
              </div>
            </div>
            <div class="section-head">
              <span>变更文件</span>
              <span class="count">{{ state.commitDetail.files.length }}</span>
              <span class="spacer"></span>
              <button
                v-if="state.commitDetail.files.length > 0"
                class="link-btn"
                @click="openAllCommitFiles"
              >
                打开全部更改
              </button>
            </div>
            <div
              v-for="file in commitDetailVisibleFiles"
              :key="file.path"
              class="commit-file-row"
              :title="file.origPath ? `${file.origPath} → ${file.path}` : file.path"
              @click="openCommitFile(file)"
            >
              <span class="status-letter" :class="statusLetterClass(commitFileLetter(file.status))">
                {{ commitFileLetter(file.status) }}
              </span>
              <span class="file-name ellipsis">
                <span class="file-base">{{ splitGitPath(file.path).name }}</span>
                <span v-if="splitGitPath(file.path).dir" class="file-dir">
                  {{ splitGitPath(file.path).dir }}</span
                >
                <span v-if="file.origPath" class="orig"> ← {{ file.origPath }}</span>
              </span>
              <span
                v-if="commitFileStats(file)"
                class="file-stats"
                :class="{ binary: typeof file.additions !== 'number' }"
              >
                {{ commitFileStats(file) }}
              </span>
            </div>
            <div v-if="commitDetailHiddenCount > 0" class="empty-hint">
              <button class="link-btn" @click="showMoreDetailFiles">
                显示更多（还有 {{ commitDetailHiddenCount }} 个文件）
              </button>
            </div>
          </div>
        </template>
        <template v-else>
          <div class="history-toolbar">
            <span class="history-title">提交图谱</span>
            <span
              v-if="!graphHasFilter && state?.graphHasMore === false && (state?.graph.length ?? 0) > 0"
              class="history-count"
            >
              {{ state?.graph.length }} 个提交
            </span>
            <span class="spacer"></span>
            <el-dropdown trigger="click" max-height="320px" @command="onGraphRefCommand">
              <button class="filter-btn" title="按引用过滤提交历史">
                <i class="codicon codicon-filter"></i>
                <span class="ellipsis">{{ graphRefLabel }}</span>
                <i class="codicon codicon-chevron-down"></i>
              </button>
              <template #dropdown>
                <el-dropdown-menu>
                  <el-dropdown-item command="clear">
                    <span class="graph-ref-item">
                      <i class="codicon" :class="(state?.graphRefs.length ?? 0) === 0 ? 'codicon-check' : ''"></i>
                      <span>全部引用</span>
                    </span>
                  </el-dropdown-item>
                  <el-dropdown-item command="head">
                    <span class="graph-ref-item">
                      <i
                        class="codicon"
                        :class="state?.graphRefs.includes('__head__') ? 'codicon-check' : ''"
                      ></i>
                      <span>当前分支</span>
                    </span>
                  </el-dropdown-item>
                  <el-dropdown-item v-if="localBranches.length > 0" divided disabled>
                    分支
                  </el-dropdown-item>
                  <el-dropdown-item
                    v-for="branch in localBranches"
                    :key="'gb:' + branch.name"
                    :command="'ref:' + branch.name"
                  >
                    <span class="graph-ref-item">
                      <i
                        class="codicon"
                        :class="state?.graphRefs.includes(branch.name) ? 'codicon-check' : ''"
                      ></i>
                      <span class="ellipsis">{{ branch.name }}</span>
                      <span v-if="branch.current" class="graph-ref-current">当前</span>
                    </span>
                  </el-dropdown-item>
                  <el-dropdown-item v-if="remoteBranches.length > 0" divided disabled>
                    远端分支
                  </el-dropdown-item>
                  <el-dropdown-item
                    v-for="branch in remoteBranches"
                    :key="'gr:' + branch.name"
                    :command="'ref:' + branch.name"
                  >
                    <span class="graph-ref-item">
                      <i
                        class="codicon"
                        :class="state?.graphRefs.includes(branch.name) ? 'codicon-check' : ''"
                      ></i>
                      <span class="ellipsis">{{ branch.name }}</span>
                    </span>
                  </el-dropdown-item>
                  <el-dropdown-item v-if="tags.length > 0" divided disabled>标签</el-dropdown-item>
                  <el-dropdown-item
                    v-for="tag in tags"
                    :key="'gt:' + tag.name"
                    :command="'ref:' + tag.name"
                  >
                    <span class="graph-ref-item">
                      <i
                        class="codicon"
                        :class="state?.graphRefs.includes(tag.name) ? 'codicon-check' : ''"
                      ></i>
                      <span class="ellipsis">{{ tag.name }}</span>
                    </span>
                  </el-dropdown-item>
                </el-dropdown-menu>
              </template>
            </el-dropdown>
            <button class="icon-mini" title="刷新提交历史" @click="refreshHistory">
              <i class="codicon codicon-refresh"></i>
            </button>
          </div>
          <div class="history-search-row">
            <i class="codicon codicon-search"></i>
            <input
              v-model="graphSearch"
              class="graph-search-input"
              type="text"
              placeholder="搜索提交信息…"
              spellcheck="false"
              @input="onGraphSearchInput"
              @keydown.enter.prevent="applyGraphSearch"
            />
            <button
              v-if="graphSearch"
              class="icon-mini"
              title="清除搜索"
              @click="clearGraphSearch"
            >
              <i class="codicon codicon-close"></i>
            </button>
          </div>
          <div class="git-scroll">
            <GitGraph
              :commits="state?.graph ?? []"
              :unpushed="state?.unpushed ?? []"
              :local-branches="localBranchNames"
              :loading="state?.graphLoading || (!state?.graphLoaded && (state?.logLoading ?? false))"
              :loading-more="state?.graphLoadingMore ?? false"
              :has-more="state?.graphHasMore ?? false"
              :empty-text="graphHasFilter ? '没有匹配过滤条件的提交' : '暂无提交记录'"
              @select="openCommit"
              @contextmenu="openGraphMenu"
              @load-more="loadMoreGraph"
            />
          </div>
        </template>
      </div>
    </template>

    <div v-else-if="status && !status.isRepo" class="git-empty">
      <i class="codicon codicon-source-control empty-icon"></i>
      <div class="git-empty-title">当前工作空间不是 Git 仓库</div>
      <div class="git-empty-tip">初始化仓库后即可在此管理更改、分支与提交历史。</div>
      <div class="git-empty-actions">
        <button class="primary-btn" :disabled="initializing" @click="initRepo">
          {{ initializing ? '初始化中…' : '初始化仓库' }}
        </button>
        <button class="primary-btn secondary" @click="cloneRepo">克隆仓库…</button>
        <button class="link-btn" @click="refreshAll">重新检测</button>
      </div>
    </div>
    <div v-else-if="state?.loading" class="empty-hint">正在读取 Git 状态…</div>
    <div v-else class="empty-hint">等待 Git 状态…</div>

    <ContextMenu
      v-if="fileMenu"
      :x="fileMenu.x"
      :y="fileMenu.y"
      :items="fileMenuItems"
      @close="closeFileMenu"
    />
    <ContextMenu
      v-if="graphMenu"
      :x="graphMenu.x"
      :y="graphMenu.y"
      :items="graphMenuItems"
      @close="graphMenu = null"
    />

    <ConflictMergeDialog
      v-if="mergePath"
      :workspace-id="workspaceId"
      :path="mergePath"
      @close="mergePath = ''"
      @resolved="mergePath = ''"
    />

    <GitRemotesDialog v-if="remotesOpen" :workspace-id="workspaceId" @close="remotesOpen = false" />
    <GitIdentityDialog v-if="identityOpen" :workspace-id="workspaceId" @close="identityOpen = false" />
  </div>
</template>

<style scoped>
.git-panel {
  display: flex;
  flex-direction: column;
  height: 100%;
  min-height: 0;
  background: var(--bg-sidebar);
}
.git-header {
  height: 32px;
  flex-shrink: 0;
  display: flex;
  align-items: center;
  gap: 2px;
  padding: 0 6px 0 6px;
  border-bottom: 1px solid var(--border-subtle);
}
.git-title {
  font-size: 11px;
  font-weight: 600;
  color: var(--text-muted);
  text-transform: uppercase;
  letter-spacing: 0.5px;
  padding-left: 4px;
}
.icon-btn {
  width: 24px;
  height: 24px;
  border: none;
  border-radius: 5px;
  background: transparent;
  color: var(--text-dim);
  cursor: pointer;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  padding: 0;
  font-size: 14px;
  flex-shrink: 0;
}
.icon-btn:hover:not(:disabled) {
  background: var(--bg-hover);
  color: var(--text);
}
.icon-btn:disabled {
  opacity: 0.5;
  cursor: default;
}
.sync-btn {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  height: 22px;
  padding: 0 6px;
  border: 1px solid var(--border-subtle);
  border-radius: 5px;
  background: transparent;
  color: var(--text-dim);
  font-size: 12px;
  cursor: pointer;
  flex-shrink: 0;
}
.sync-count {
  font-variant-numeric: tabular-nums;
  font-weight: 600;
  letter-spacing: 0.2px;
  white-space: nowrap;
}
.sync-btn:hover:not(:disabled) {
  background: var(--bg-hover);
  color: var(--text);
}
.sync-btn:disabled {
  opacity: 0.6;
  cursor: default;
}
.sync-btn .codicon {
  font-size: 13px;
}
.sync-pending {
  color: var(--yellow);
  border-color: color-mix(in srgb, var(--yellow) 45%, transparent);
}
.sync-behind {
  color: var(--cyan);
  border-color: color-mix(in srgb, var(--cyan) 45%, transparent);
}
.sync-warn {
  color: var(--red-text);
  border-color: color-mix(in srgb, var(--red) 45%, transparent);
}
.sync-synced {
  color: var(--text-dim);
}
.seg {
  display: flex;
  align-items: center;
  gap: 2px;
  padding: 6px 8px;
  flex-shrink: 0;
}
.seg-btn {
  flex: 1;
  height: 26px;
  border: 1px solid transparent;
  border-radius: 6px;
  background: transparent;
  color: var(--text-dim);
  font-size: 12px;
  cursor: pointer;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 5px;
}
.seg-btn:hover {
  background: var(--bg-hover);
}
.seg-btn.active {
  background: var(--bg-panel-2);
  border-color: var(--border-strong);
  color: var(--text);
}
.seg-icon-btn {
  flex: none;
  width: 30px;
  position: relative;
}
.seg-icon-btn .codicon {
  font-size: 15px;
}
.seg-icon-btn .badge {
  position: absolute;
  top: -4px;
  right: -4px;
  min-width: 14px;
  height: 14px;
  padding: 0 3px;
  border-radius: 999px;
  background: var(--accent);
  color: #fff;
  font-size: 9px;
  font-weight: 700;
  line-height: 14px;
  box-sizing: border-box;
  text-align: center;
  pointer-events: none;
}
.seg-view-btn {
  width: 26px;
  height: 26px;
  margin-left: auto;
}
.badge {
  background: var(--bg-active);
  color: var(--text-dim);
  border-radius: 8px;
  font-size: 10.5px;
  padding: 0 6px;
  line-height: 15px;
}
.operation-banner {
  display: flex;
  align-items: center;
  gap: 6px;
  margin: 0 8px 6px;
  padding: 5px 8px;
  border-radius: 6px;
  background: var(--warn-bg);
  color: var(--yellow);
  font-size: 11.5px;
  flex-shrink: 0;
}
.operation-banner .codicon {
  font-size: 13px;
  flex-shrink: 0;
}
.operation-text {
  min-width: 0;
  font-weight: 500;
}
.banner-btn {
  height: 21px;
  padding: 0 8px;
  border: 1px solid var(--border-strong);
  border-radius: 4px;
  background: transparent;
  color: var(--text);
  font-size: 11px;
  cursor: pointer;
  flex-shrink: 0;
}
.banner-btn:hover:not(:disabled) {
  background: var(--bg-hover);
}
.banner-btn.primary {
  border-color: var(--focus);
}
.banner-btn:disabled {
  opacity: 0.55;
  cursor: default;
}
.git-error {
  display: flex;
  align-items: flex-start;
  gap: 8px;
  margin: 0 8px 6px;
  padding: 6px 8px;
  border-radius: 6px;
  background: var(--danger-soft);
  color: var(--red-text);
  font-size: 11.5px;
  word-break: break-all;
  flex-shrink: 0;
}
.git-error-text {
  flex: 1;
  min-width: 0;
  white-space: pre-wrap;
}
.git-error .link-btn {
  flex-shrink: 0;
  color: inherit;
}
.output-bar {
  margin: 0 8px 6px;
  font-size: 11.5px;
  flex-shrink: 0;
  max-height: 180px;
  overflow: auto;
}
.output-bar .link-btn + .link-btn {
  margin-left: 8px;
}
.git-output {
  margin: 6px 0 0;
  padding: 6px 8px;
  max-height: 140px;
  overflow: auto;
  border-radius: 6px;
  background: var(--bg-panel-2);
  border: 1px solid var(--border-subtle);
  color: var(--text-dim);
  font-family: var(--font-mono);
  font-size: 11px;
  line-height: 1.5;
  white-space: pre-wrap;
  word-break: break-all;
  user-select: text;
}
.link-btn {
  border: none;
  background: transparent;
  color: var(--accent-hover);
  font-size: 11.5px;
  cursor: pointer;
  padding: 0 2px;
  display: inline-flex;
  align-items: center;
  gap: 4px;
}
.link-btn:hover {
  text-decoration: underline;
}
.git-changes,
.git-history {
  flex: 1;
  min-height: 0;
  display: flex;
  flex-direction: column;
}
.git-scroll {
  flex: 1;
  min-height: 0;
  overflow: auto;
  padding-bottom: 10px;
}
.empty-hint {
  padding: 14px 10px;
  text-align: center;
  color: var(--text-muted);
  font-size: 12px;
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 6px;
}
.empty-hint .codicon {
  color: var(--green);
}
.group {
  border-bottom: 1px solid var(--border-subtle);
  padding-bottom: 4px;
  margin-bottom: 2px;
}
.group:last-child {
  border-bottom: none;
}
.group-head {
  display: flex;
  align-items: center;
  gap: 4px;
  height: 26px;
  padding: 0 8px 0 6px;
  cursor: pointer;
  user-select: none;
  color: var(--text-dim);
}
.group-head:hover {
  background: var(--bg-hover);
}
.group-head > .codicon {
  font-size: 12px;
  color: var(--text-muted);
  flex-shrink: 0;
}
.group-title {
  font-size: 12px;
  font-weight: 600;
  color: var(--text-dim);
  letter-spacing: 0.1px;
}
.count {
  background: var(--bg-panel-2);
  border-radius: 8px;
  padding: 0 6px;
  font-weight: 400;
  font-size: 10.5px;
  line-height: 15px;
  color: var(--text-muted);
  flex-shrink: 0;
}
.spacer {
  flex: 1;
}
.group-actions {
  display: inline-flex;
  align-items: center;
  gap: 1px;
  flex-shrink: 0;
  opacity: 0;
}
.group-head:hover .group-actions,
.group-head:focus-within .group-actions {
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
  flex-shrink: 0;
}
.icon-mini:hover {
  background: var(--bg-active);
  color: var(--text);
}
.icon-mini.danger:hover {
  background: var(--danger-soft);
  color: var(--red-text);
}
.stash-row {
  display: flex;
  align-items: center;
  gap: 6px;
  height: 26px;
  padding: 0 8px 0 20px;
  font-size: 12px;
  color: var(--text-dim);
  cursor: pointer;
  user-select: none;
}
.stash-row:hover {
  background: var(--bg-hover);
  color: var(--text);
}
.stash-icon {
  color: var(--purple);
  font-size: 12px;
  flex-shrink: 0;
}
.stash-message {
  flex: 1;
  min-width: 0;
}
.stash-date {
  flex-shrink: 0;
  font-size: 10.5px;
  color: var(--text-muted);
}
.stash-row .row-actions {
  display: inline-flex;
  align-items: center;
  gap: 1px;
  flex-shrink: 0;
  opacity: 0;
}
.stash-row:hover .row-actions,
.stash-row:focus-within .row-actions {
  opacity: 1;
}
.repo-bar {
  display: flex;
  align-items: center;
  height: 26px;
  padding: 0 6px;
  flex-shrink: 0;
  border-bottom: 1px solid var(--border-subtle);
  background: var(--bg-panel-2);
}
.repo-picker-btn {
  display: inline-flex;
  align-items: center;
  gap: 5px;
  width: 100%;
  height: 22px;
  min-width: 0;
  padding: 0 4px;
  border: none;
  border-radius: 4px;
  background: transparent;
  color: var(--text-dim);
  font-size: 11.5px;
  cursor: pointer;
}
.repo-picker-btn:hover {
  background: var(--bg-hover);
  color: var(--text);
}
.repo-picker-btn > .codicon:first-child {
  font-size: 12px;
  color: var(--cyan);
  flex-shrink: 0;
}
.repo-picker-btn > .codicon:last-child {
  font-size: 10px;
  color: var(--text-muted);
  flex-shrink: 0;
}
.repo-name {
  min-width: 0;
  color: var(--text);
  font-weight: 500;
}
.repo-rel {
  min-width: 0;
  color: var(--text-muted);
  font-size: 10.5px;
}
.repo-kind {
  flex-shrink: 0;
  padding: 0 4px;
  border: 1px solid var(--border-subtle);
  border-radius: 6px;
  font-size: 9.5px;
  line-height: 14px;
  color: var(--text-muted);
}
.repo-item {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  width: 100%;
  max-width: 280px;
  min-width: 0;
}
.repo-item .codicon {
  flex-shrink: 0;
  width: 14px;
  font-size: 12px;
}
.repo-item-rel {
  min-width: 0;
  color: var(--text-muted);
  font-size: 10.5px;
}
.history-toolbar {
  display: flex;
  align-items: center;
  gap: 6px;
  height: 26px;
  padding: 0 6px 0 10px;
  flex-shrink: 0;
  border-bottom: 1px solid var(--border-subtle);
}
.history-title {
  font-size: 11.5px;
  font-weight: 600;
  color: var(--text-dim);
}
.history-count {
  font-size: 10.5px;
  color: var(--text-muted);
}
.filter-btn {
  display: inline-flex;
  align-items: center;
  gap: 3px;
  max-width: 130px;
  height: 21px;
  padding: 0 5px;
  border: 1px solid var(--border-subtle);
  border-radius: 4px;
  background: transparent;
  color: var(--text-dim);
  font-size: 11px;
  cursor: pointer;
}
.filter-btn:hover {
  background: var(--bg-hover);
  color: var(--text);
}
.filter-btn .codicon {
  font-size: 11px;
  flex-shrink: 0;
}
.graph-ref-item {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  width: 100%;
  max-width: 260px;
  min-width: 0;
}
.graph-ref-item .codicon {
  width: 14px;
  flex-shrink: 0;
  font-size: 12px;
}
.graph-ref-current {
  margin-left: auto;
  flex-shrink: 0;
  font-size: 10px;
  color: var(--text-muted);
}
.history-search-row {
  display: flex;
  align-items: center;
  gap: 5px;
  height: 30px;
  padding: 0 8px 4px;
  flex-shrink: 0;
}
.history-search-row > .codicon-search {
  font-size: 12px;
  color: var(--text-muted);
  flex-shrink: 0;
}
.graph-search-input {
  flex: 1;
  min-width: 0;
  height: 24px;
  padding: 0 6px;
  border: 1px solid var(--border-strong);
  border-radius: 5px;
  background: var(--bg-input);
  color: var(--text);
  font-size: 11.5px;
  font-family: inherit;
  outline: none;
}
.graph-search-input:focus {
  border-color: var(--focus);
}
.danger-text {
  color: var(--red-text) !important;
}
.detail-head {
  padding: 8px 10px 2px;
}
.back-btn {
  font-size: 12px;
}
.commit-meta {
  margin: 4px 10px 8px;
  padding: 10px;
  background: var(--bg-panel-2);
  border: 1px solid var(--border);
  border-radius: 7px;
}
.commit-subject {
  font-size: 13px;
  color: var(--text);
  font-weight: 500;
  word-break: break-word;
}
.commit-info {
  display: flex;
  align-items: center;
  gap: 5px;
  margin-top: 6px;
  font-size: 11.5px;
  color: var(--text-muted);
}
.commit-info .codicon {
  font-size: 12px;
}
.commit-sha-row {
  display: flex;
  align-items: center;
  gap: 4px;
  margin-top: 2px;
}
.commit-sha {
  font-family: var(--font-mono);
  font-size: 11px;
  color: var(--text-muted);
  word-break: break-all;
}
.commit-parents {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 4px;
  margin-top: 5px;
  font-size: 11px;
  color: var(--text-muted);
}
.parent-link {
  border: none;
  background: transparent;
  color: var(--accent-hover);
  font-family: var(--font-mono);
  font-size: 11px;
  cursor: pointer;
  padding: 0 2px;
}
.parent-link:hover {
  text-decoration: underline;
}
.commit-body {
  margin: 8px 0 0;
  padding-top: 8px;
  border-top: 1px solid var(--border-subtle);
  font-family: inherit;
  font-size: 12px;
  line-height: 1.55;
  color: var(--text-dim);
  white-space: pre-wrap;
  word-break: break-word;
}
.commit-stats {
  display: flex;
  align-items: center;
  gap: 8px;
  margin-top: 8px;
  font-size: 11.5px;
  color: var(--text-muted);
}
.stat-add {
  color: var(--green);
}
.stat-del {
  color: var(--red-text);
}
.commit-actions-row {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 10px;
  margin-top: 8px;
  padding-top: 8px;
  border-top: 1px solid var(--border-subtle);
}
.commit-actions-row .link-btn {
  padding: 0;
}
.section-head {
  display: flex;
  align-items: center;
  gap: 6px;
  padding: 6px 10px 4px;
  font-size: 11.5px;
  color: var(--text-muted);
  font-weight: 600;
  letter-spacing: 0.2px;
}
.section-head .count {
  background: var(--bg-panel-2);
}
.commit-file-row {
  display: flex;
  align-items: center;
  gap: 6px;
  height: 26px;
  padding: 0 8px 0 12px;
  cursor: pointer;
  font-size: 12.5px;
  color: var(--text-dim);
}
.commit-file-row:hover {
  background: var(--bg-hover);
  color: var(--text);
}
.commit-file-row .stash-restore-btn {
  opacity: 0;
  flex-shrink: 0;
}
.commit-file-row:hover .stash-restore-btn {
  opacity: 1;
}
.status-letter {
  width: 14px;
  flex-shrink: 0;
  text-align: center;
  font-family: var(--font-mono);
  font-size: 11.5px;
  font-weight: 700;
}
.s-yellow {
  color: var(--yellow);
}
.s-green {
  color: var(--green);
}
.s-red {
  color: var(--red);
}
.s-cyan {
  color: var(--cyan);
}
.s-gray {
  color: var(--text-muted);
}
.file-name {
  flex: 1;
  min-width: 0;
  white-space: nowrap;
}
.file-base {
  color: var(--text);
}
.file-dir {
  color: var(--text-muted);
  font-size: 11.5px;
}
.orig {
  color: var(--text-muted);
  font-size: 11px;
}
.file-stats {
  flex-shrink: 0;
  font-family: var(--font-mono);
  font-size: 10.5px;
  color: var(--text-muted);
}
.file-stats.binary {
  font-style: italic;
}
.git-empty {
  flex: 1;
  display: flex;
  flex-direction: column;
  align-items: center;
  justify-content: center;
  gap: 8px;
  padding: 24px;
  text-align: center;
}
.empty-icon {
  font-size: 28px;
  color: var(--text-muted);
}
.git-empty-title {
  color: var(--text-dim);
  font-size: 13px;
}
.git-empty-tip {
  color: var(--text-muted);
  font-size: 12px;
  line-height: 1.6;
}
.git-empty-actions {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: center;
  gap: 8px 10px;
  margin-top: 4px;
}
.git-empty-actions .link-btn {
  white-space: nowrap;
  flex-shrink: 0;
}
.primary-btn {
  height: 28px;
  padding: 0 14px;
  white-space: nowrap;
  flex-shrink: 0;
  border: none;
  border-radius: 6px;
  background: var(--btn-primary);
  color: var(--on-accent);
  font-size: 12.5px;
  font-weight: 500;
  cursor: pointer;
}
.primary-btn:hover:not(:disabled) {
  background: var(--btn-primary-hover);
}
.primary-btn.secondary {
  background: transparent;
  border: 1px solid var(--border-strong);
  color: var(--text-dim);
}
.primary-btn.secondary:hover:not(:disabled) {
  background: var(--bg-hover);
  color: var(--text);
}
.primary-btn:disabled {
  opacity: 0.6;
  cursor: default;
}
.codicon-mod-spinning {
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
</style>
