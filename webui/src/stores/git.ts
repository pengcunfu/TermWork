import { defineStore } from 'pinia'
import { rpc } from '@/bridge/rpc'
import { useFilesStore, type DiffTab, type DiffGitContext, type MultiDiffContext, type MultiDiffFileEntry } from '@/stores/files'
import { useLayoutStore } from '@/stores/layout'
import type {
  GitBlameLine,
  GitBranch,
  GitCommit,
  GitCommitDetail,
  GitCommitFile,
  GitCompareResult,
  GitConflictFile,
  GitDiffResult,
  GitFileChange,
  GitHunk,
  GitIdentity,
  GitOperationResult,
  GitRemote,
  GitRepositoryInfo,
  GitStash,
  GitStashDetail,
  GitStatus,
  GitTag,
} from '@/bridge/contracts'

export interface WorkspaceGitState {
  status: GitStatus | null
  loading: boolean
  error: string
  branches: GitBranch[]
  branchesLoaded: boolean
  tags: GitTag[]
  stashes: GitStash[]
  remotes: GitRemote[]
  log: GitCommit[]
  logLoading: boolean
  logLoaded: boolean
  graph: GitCommit[]
  graphLoading: boolean
  graphLoadingMore: boolean
  graphLoaded: boolean
  graphHasMore: boolean
  /** 图谱引用过滤：空数组表示全部引用，'__head__' 表示当前分支，其余为具体引用名（支持多选）。 */
  graphRefs: string[]
  graphSearch: string
  repositories: GitRepositoryInfo[]
  reposLoaded: boolean
  /** 多仓库工作空间里当前选中的仓库根目录；空表示自动选择。 */
  activeRepoRoot: string
  stashDetail: GitStashDetail | null
  stashDetailLoading: boolean
  /** 当前分支尚未推送到上游的提交 SHA 集合 */
  unpushed: string[]
  pushing: boolean
  pulling: boolean
  syncing: boolean
  amend: boolean
  /** 最近一次 Git 操作的原始输出，失败或带 hooks 输出时供展开查看 */
  lastOutput: string
  commitDetail: GitCommitDetail | null
  commitDetailLoading: boolean
  panelTab: 'changes' | 'history'
  commitMessage: string
}

const HISTORY_KEY = 'sigxorworkbench.git.commitHistory'
const HISTORY_LIMIT = 50

function loadCommitHistory(): string[] {
  try {
    const raw = localStorage.getItem(HISTORY_KEY)
    if (!raw) return []
    const parsed = JSON.parse(raw)
    if (!Array.isArray(parsed)) return []
    return parsed.filter((item): item is string => typeof item === 'string').slice(0, HISTORY_LIMIT)
  } catch {
    return []
  }
}

function saveCommitHistory(list: string[]) {
  try {
    localStorage.setItem(HISTORY_KEY, JSON.stringify(list))
  } catch {
    // 本地存储不可用时忽略，历史仅在当前会话内生效
  }
}

/** 轮询拿到的新状态与旧状态完全一致时跳过赋值，避免海量变更列表每次轮询都触发整树重渲染。 */
function sameGitStatus(a: GitStatus | null, b: GitStatus): boolean {
  if (!a) return false
  if (
    a.isRepo !== b.isRepo ||
    a.repoRoot !== b.repoRoot ||
    (a.error ?? '') !== (b.error ?? '') ||
    a.branch !== b.branch ||
    a.detached !== b.detached ||
    (a.oid ?? '') !== (b.oid ?? '') ||
    a.hasHead !== b.hasHead ||
    (a.upstream ?? '') !== (b.upstream ?? '') ||
    a.ahead !== b.ahead ||
    a.behind !== b.behind ||
    (a.operation ?? '') !== (b.operation ?? '') ||
    (a.operationDetail ?? '') !== (b.operationDetail ?? '') ||
    (a.mergeMessage ?? '') !== (b.mergeMessage ?? '')
  ) {
    return false
  }
  const af = a.files ?? []
  const bf = b.files ?? []
  if (af.length !== bf.length) return false
  for (let i = 0; i < af.length; i++) {
    const x = af[i]
    const y = bf[i]
    if (
      x.path !== y.path ||
      (x.origPath ?? '') !== (y.origPath ?? '') ||
      x.index !== y.index ||
      x.worktree !== y.worktree ||
      x.staged !== y.staged ||
      x.unstaged !== y.unstaged ||
      x.untracked !== y.untracked ||
      x.conflicted !== y.conflicted
    ) {
      return false
    }
  }
  const ai = a.ignoredPaths ?? []
  const bi = b.ignoredPaths ?? []
  if (ai.length !== bi.length) return false
  for (let i = 0; i < ai.length; i++) {
    if (ai[i] !== bi[i]) return false
  }
  return true
}

interface RefreshJob {
  running: Promise<void>
  dirty: boolean
  dirtySilent: boolean
  dirtyFull: boolean
}

// 每个工作空间同一时刻只跑一轮刷新；刷新期间的新请求合并成一次补跑，防止慢仓库下轮询请求层层堆积
const refreshJobs = new Map<string, RefreshJob>()

function emptyGit(): WorkspaceGitState {
  return {
    status: null,
    loading: false,
    error: '',
    branches: [],
    branchesLoaded: false,
    tags: [],
    stashes: [],
    remotes: [],
    log: [],
    logLoading: false,
    logLoaded: false,
    graph: [],
    graphLoading: false,
    graphLoadingMore: false,
    graphLoaded: false,
    graphHasMore: false,
    graphRefs: [],
    graphSearch: '',
    repositories: [],
    reposLoaded: false,
    activeRepoRoot: '',
    stashDetail: null,
    stashDetailLoading: false,
    unpushed: [],
    pushing: false,
    pulling: false,
    syncing: false,
    amend: false,
    lastOutput: '',
    commitDetail: null,
    commitDetailLoading: false,
    panelTab: 'changes',
    commitMessage: '',
  }
}

export const useGitStore = defineStore('git', {
  state: () => ({
    byWorkspace: {} as Record<string, WorkspaceGitState>,
    commitHistory: loadCommitHistory(),
  }),
  actions: {
    ensure(wsId: string): WorkspaceGitState {
      if (!this.byWorkspace[wsId]) this.byWorkspace[wsId] = emptyGit()
      return this.byWorkspace[wsId]
    },

    recordCommitMessage(message: string) {
      const text = message.trim()
      if (!text) return
      this.commitHistory = [text, ...this.commitHistory.filter((item) => item !== text)].slice(0, HISTORY_LIMIT)
      saveCommitHistory(this.commitHistory)
    },

    /**
     * 刷新仓库状态。silent=true 时只做后台静默刷新；full=true（或非静默）时同时刷新分支、标签、储藏与远端。
     * 后台轮询使用 silent=true 且不刷新引用，避免每几秒拉起大量 git 进程。
     * 同一工作空间的并发调用会被合并：静默轮询直接复用进行中的刷新，显式刷新或 full 刷新会在当前轮结束后补跑一次。
     */
    async refresh(wsId: string, silent = false, full = false) {
      const existing = refreshJobs.get(wsId)
      if (existing) {
        if (!silent || full) {
          existing.dirty = true
          existing.dirtySilent = existing.dirtySilent && silent
          existing.dirtyFull = existing.dirtyFull || full
        }
        return existing.running
      }

      const state = this.ensure(wsId)
      const job: RefreshJob = { running: Promise.resolve(), dirty: false, dirtySilent: true, dirtyFull: false }
      refreshJobs.set(wsId, job)
      job.running = (async () => {
        let nextSilent = silent
        let nextFull = full
        let loading = false
        try {
          for (;;) {
            if (!nextSilent && !loading) {
              state.loading = true
              loading = true
            }
            await this.doRefresh(wsId, nextSilent, nextFull)
            if (!job.dirty) break
            nextSilent = job.dirtySilent
            nextFull = job.dirtyFull
            job.dirty = false
            job.dirtySilent = true
            job.dirtyFull = false
          }
        } finally {
          if (loading) state.loading = false
          if (refreshJobs.get(wsId) === job) refreshJobs.delete(wsId)
        }
      })()
      return job.running
    },

    async doRefresh(wsId: string, silent: boolean, full: boolean) {
      const state = this.ensure(wsId)
      try {
        if (full || !state.reposLoaded) {
          await this.loadRepositories(wsId)
        }
        const params: { workspaceId: string; repoRoot?: string } = { workspaceId: wsId }
        if (state.activeRepoRoot) params.repoRoot = state.activeRepoRoot
        let status = await rpc.invoke('git.status', params)
        // 工作空间本身不是仓库但包含子仓库时，自动切到发现的第一个仓库
        if (!status.isRepo && state.repositories.length > 0) {
          state.activeRepoRoot = state.repositories[0].root
          status = await rpc.invoke('git.status', { workspaceId: wsId, repoRoot: state.activeRepoRoot })
        }
        if (!sameGitStatus(state.status, status)) state.status = status
        state.error = status.isRepo ? status.error ?? '' : ''
        if (status.isRepo) {
          if (full || !silent || !state.branchesLoaded) {
            await Promise.all([
              this.loadBranches(wsId, true),
              this.loadTags(wsId, true),
              this.loadStashes(wsId, true),
              this.loadRemotes(wsId, true),
            ])
          }
        } else {
          state.branches = []
          state.branchesLoaded = false
          state.tags = []
          state.stashes = []
          state.remotes = []
          state.log = []
          state.unpushed = []
          state.logLoaded = false
          state.graph = []
          state.graphLoaded = false
          state.graphHasMore = false
          state.stashDetail = null
        }
      } catch (error) {
        state.error = error instanceof Error ? error.message : String(error)
      }
    },

    async loadRepositories(wsId: string) {
      const state = this.ensure(wsId)
      try {
        const res = await rpc.invoke('git.repositories', { workspaceId: wsId })
        state.repositories = res.repositories
        state.reposLoaded = true
        if (
          state.activeRepoRoot &&
          !res.repositories.some(
            (repo) => repo.root.toLowerCase() === state.activeRepoRoot.toLowerCase(),
          )
        ) {
          state.activeRepoRoot = ''
        }
      } catch {
        state.repositories = []
        state.reposLoaded = true
      }
    },

    async switchRepository(wsId: string, root: string) {
      const state = this.ensure(wsId)
      if (state.activeRepoRoot.toLowerCase() === root.toLowerCase()) return
      state.activeRepoRoot = root
      state.branches = []
      state.branchesLoaded = false
      state.tags = []
      state.stashes = []
      state.remotes = []
      state.log = []
      state.logLoaded = false
      state.graph = []
      state.graphLoaded = false
      state.graphHasMore = false
      state.unpushed = []
      state.commitDetail = null
      state.stashDetail = null
      state.graphRefs = []
      state.graphSearch = ''
      await this.refresh(wsId, false, true)
      if (state.panelTab === 'history' && state.status?.isRepo) {
        await this.afterHistoryChange(wsId)
      }
    },

    async loadRemotes(wsId: string, silent = false) {
      const state = this.ensure(wsId)
      if (!state.status?.isRepo) return
      try {
        const res = await rpc.invoke('git.remotes', { repoRoot: this.repoRoot(wsId) })
        state.remotes = res.remotes
      } catch {
        if (!silent) state.remotes = []
      }
    },

    repoRoot(wsId: string): string {
      const root = this.byWorkspace[wsId]?.status?.repoRoot
      if (!root) throw new Error('当前工作空间不是 Git 仓库')
      return root
    },

    async loadBranches(wsId: string, silent = false) {
      const state = this.ensure(wsId)
      if (!state.status?.isRepo) return
      if (!silent) state.loading = true
      try {
        const res = await rpc.invoke('git.branches', { repoRoot: this.repoRoot(wsId) })
        state.branches = res.branches
        state.branchesLoaded = true
      } catch {
        // 忽略分支加载失败
      } finally {
        if (!silent) state.loading = false
      }
    },

    async loadTags(wsId: string, silent = false) {
      const state = this.ensure(wsId)
      if (!state.status?.isRepo) return
      try {
        const res = await rpc.invoke('git.tags', { repoRoot: this.repoRoot(wsId) })
        state.tags = res.tags
      } catch {
        if (!silent) state.tags = []
      }
    },

    async loadStashes(wsId: string, silent = false) {
      const state = this.ensure(wsId)
      if (!state.status?.isRepo) return
      try {
        const res = await rpc.invoke('git.stashes', { repoRoot: this.repoRoot(wsId) })
        state.stashes = res.stashes
      } catch {
        if (!silent) state.stashes = []
      }
    },

    async checkoutBranch(wsId: string, branch: GitBranch): Promise<GitOperationResult> {
      if (branch.remote) {
        const localName = branch.name.includes('/') ? branch.name.slice(branch.name.indexOf('/') + 1) : branch.name
        const state = this.ensure(wsId)
        const localExists = state.branches.some((b) => !b.remote && b.name === localName)
        if (localExists) return this.checkout(wsId, localName)
        const result = await rpc.invoke('git.checkoutRemote', {
          repoRoot: this.repoRoot(wsId),
          remoteName: branch.name,
          localName,
        })
        await this.refresh(wsId, true, true)
        if (result.ok) await this.afterHistoryChange(wsId)
        return result
      }
      return this.checkout(wsId, branch.name)
    },

    async checkoutRef(wsId: string, name: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.checkoutRef', { repoRoot: this.repoRoot(wsId), name })
      await this.refresh(wsId, true, true)
      if (result.ok) await this.afterHistoryChange(wsId)
      return result
    },

    async deleteBranch(wsId: string, name: string, force = false): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.deleteBranch', { repoRoot: this.repoRoot(wsId), name, force })
      await this.refresh(wsId, true, true)
      return result
    },

    async deleteRemoteBranch(wsId: string, name: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.deleteRemoteBranch', { repoRoot: this.repoRoot(wsId), name })
      await this.refresh(wsId, true, true)
      return result
    },

    async renameBranch(wsId: string, oldName: string, newName: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.renameBranch', { repoRoot: this.repoRoot(wsId), oldName, newName })
      await this.refresh(wsId, true, true)
      return result
    },

    async mergeBranch(wsId: string, name: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.mergeBranch', { repoRoot: this.repoRoot(wsId), name })
      await this.refresh(wsId, true, true)
      if (result.ok) await this.afterHistoryChange(wsId)
      return result
    },

    async rebaseBranch(wsId: string, name: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.rebase', { repoRoot: this.repoRoot(wsId), name })
      await this.refresh(wsId, true, true)
      if (result.ok) await this.afterHistoryChange(wsId)
      return result
    },

    async abortOperation(wsId: string, operation: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.operationAbort', { repoRoot: this.repoRoot(wsId), operation })
      await this.refresh(wsId, true, true)
      if (result.ok) await this.afterHistoryChange(wsId)
      return result
    },

    async continueOperation(wsId: string, operation: string, message?: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.operationContinue', {
        repoRoot: this.repoRoot(wsId),
        operation,
        message,
      })
      await this.refresh(wsId, true, true)
      if (result.ok) {
        const state = this.ensure(wsId)
        state.commitMessage = ''
        await this.afterHistoryChange(wsId)
      }
      return result
    },

    async createTag(wsId: string, name: string, target?: string, message?: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.createTag', { repoRoot: this.repoRoot(wsId), name, target, message })
      await this.loadTags(wsId)
      if (result.ok && this.ensure(wsId).graphLoaded) void this.loadGraph(wsId)
      return result
    },

    async deleteTag(wsId: string, name: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.deleteTag', { repoRoot: this.repoRoot(wsId), name })
      await this.loadTags(wsId)
      return result
    },

    async saveStash(
      wsId: string,
      message: string,
      includeUntracked: boolean,
      stagedOnly = false,
    ): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.saveStash', {
        repoRoot: this.repoRoot(wsId),
        message,
        includeUntracked,
        stagedOnly,
      })
      await this.refresh(wsId, true, true)
      return result
    },

    async applyStash(wsId: string, stashRef: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.applyStash', { repoRoot: this.repoRoot(wsId), stashRef })
      if (result.ok) this.ensure(wsId).stashDetail = null
      await this.refresh(wsId, true)
      return result
    },

    async popStash(wsId: string, stashRef: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.popStash', { repoRoot: this.repoRoot(wsId), stashRef })
      if (result.ok) this.ensure(wsId).stashDetail = null
      await this.refresh(wsId, true, true)
      return result
    },

    async dropStash(wsId: string, stashRef: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.dropStash', { repoRoot: this.repoRoot(wsId), stashRef })
      if (result.ok) this.ensure(wsId).stashDetail = null
      await this.refresh(wsId, true, true)
      return result
    },

    async loadStashDetail(wsId: string, stashRef: string): Promise<void> {
      const state = this.ensure(wsId)
      state.stashDetail = null
      state.stashDetailLoading = true
      try {
        state.stashDetail = await rpc.invoke('git.stashDetail', {
          repoRoot: this.repoRoot(wsId),
          stashRef,
        })
      } finally {
        state.stashDetailLoading = false
      }
    },

    closeStashDetail(wsId: string) {
      const state = this.byWorkspace[wsId]
      if (state) state.stashDetail = null
    },

    async dropAllStashes(wsId: string): Promise<GitOperationResult> {
      const state = this.ensure(wsId)
      // 从最旧的储藏开始删除，避免删除 stash@{0} 后索引前移导致引用错位
      const refs = [...state.stashes].reverse().map((stash) => stash.ref)
      let last: GitOperationResult = { ok: true, message: '' }
      for (const ref of refs) {
        const result = await rpc.invoke('git.dropStash', { repoRoot: this.repoRoot(wsId), stashRef: ref })
        if (!result.ok) {
          last = result
          break
        }
      }
      await this.refresh(wsId, true, true)
      return last
    },

    async afterHistoryChange(wsId: string) {
      const state = this.ensure(wsId)
      await this.loadLog(wsId)
      if (state.graphLoaded) await this.loadGraph(wsId, false)
    },

    async loadGraph(wsId: string, append = false) {
      const state = this.ensure(wsId)
      if (!state.status?.isRepo) return
      const PAGE = 150
      if (append) {
        if (state.graphLoading || state.graphLoadingMore || !state.graphHasMore) return
        state.graphLoadingMore = true
      } else {
        state.graphLoading = true
      }
      try {
        const previouslyLoaded = append ? state.graph.length : 0
        const limit = append ? PAGE : Math.max(PAGE, state.graph.length)
        const params: {
          repoRoot: string
          limit: number
          skip: number
          refs?: string[]
          search?: string
        } = {
          repoRoot: this.repoRoot(wsId),
          limit,
          skip: previouslyLoaded,
        }
        if (state.graphRefs.length > 0) {
          params.refs = state.graphRefs.map((ref) => (ref === '__head__' ? 'HEAD' : ref))
        }
        const search = state.graphSearch.trim()
        if (search) params.search = search
        const res = await rpc.invoke('git.graph', params)
        if (append) {
          const seen = new Set(state.graph.map((commit) => commit.sha))
          state.graph = [...state.graph, ...res.commits.filter((commit) => !seen.has(commit.sha))]
        } else {
          state.graph = res.commits
        }
        state.graphLoaded = true
        state.graphHasMore = res.commits.length >= limit
      } catch {
        if (!append) {
          state.graph = []
          state.graphHasMore = false
        }
      } finally {
        state.graphLoading = false
        state.graphLoadingMore = false
      }
    },

    async stage(wsId: string, paths: string[]): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.stage', { repoRoot: this.repoRoot(wsId), paths })
      await this.refresh(wsId, true)
      return result
    },

    async unstage(wsId: string, paths: string[]): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.unstage', { repoRoot: this.repoRoot(wsId), paths })
      await this.refresh(wsId, true)
      return result
    },

    async discard(wsId: string, paths: string[]): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.discard', { repoRoot: this.repoRoot(wsId), paths })
      await this.refresh(wsId, true)
      return result
    },

    async deleteUntracked(wsId: string, paths: string[]): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.deleteUntracked', { repoRoot: this.repoRoot(wsId), paths })
      await this.refresh(wsId, true)
      return result
    },

    async commit(
      wsId: string,
      message: string,
      options: {
        amend?: boolean
        stageAll?: boolean
        signoff?: boolean
        allowEmpty?: boolean
        noVerify?: boolean
        sign?: boolean
      } = {},
    ): Promise<GitOperationResult> {
      const state = this.ensure(wsId)
      const result = await rpc.invoke('git.commit', {
        repoRoot: this.repoRoot(wsId),
        message,
        amend: options.amend ?? false,
        stageAll: options.stageAll ?? false,
        signoff: options.signoff ?? false,
        allowEmpty: options.allowEmpty ?? false,
        noVerify: options.noVerify ?? false,
        sign: options.sign ?? false,
      })
      state.lastOutput = result.message ?? ''
      if (result.ok) {
        this.recordCommitMessage(message)
        state.commitMessage = ''
        state.amend = false
        await this.refresh(wsId, true, true)
        await this.afterHistoryChange(wsId)
      }
      return result
    },

    async commitAndPush(
      wsId: string,
      message: string,
      options: { amend?: boolean; stageAll?: boolean; signoff?: boolean } = {},
    ): Promise<GitOperationResult> {
      const result = await this.commit(wsId, message, options)
      if (!result.ok) return result
      return this.push(wsId)
    },

    async commitAndSync(
      wsId: string,
      message: string,
      options: { amend?: boolean; stageAll?: boolean; signoff?: boolean } = {},
    ): Promise<GitOperationResult> {
      const result = await this.commit(wsId, message, options)
      if (!result.ok) return result
      return this.sync(wsId)
    },

    async undoLastCommit(wsId: string): Promise<GitOperationResult> {
      const state = this.ensure(wsId)
      let previousMessage = ''
      try {
        previousMessage = await this.headMessage(wsId)
      } catch {
        // 读取失败不影响撤销
      }
      const result = await rpc.invoke('git.undoLastCommit', { repoRoot: this.repoRoot(wsId) })
      state.lastOutput = result.message ?? ''
      if (result.ok) {
        state.commitMessage = previousMessage
        await this.refresh(wsId, true, true)
        await this.afterHistoryChange(wsId)
      }
      return result
    },

    async ignoreFiles(wsId: string, paths: string[]): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.ignore', { repoRoot: this.repoRoot(wsId), paths })
      await this.refresh(wsId, true)
      return result
    },

    async getIdentity(wsId: string): Promise<GitIdentity> {
      return rpc.invoke('git.identity', { repoRoot: this.repoRoot(wsId) })
    },

    async setIdentity(wsId: string, name: string, email: string, global = false): Promise<GitOperationResult> {
      return rpc.invoke('git.setIdentity', { repoRoot: this.repoRoot(wsId), name, email, global })
    },

    async getCommitTemplate(wsId: string): Promise<string> {
      try {
        const res = await rpc.invoke('git.commitTemplate', { repoRoot: this.repoRoot(wsId) })
        return res.content ?? ''
      } catch {
        return ''
      }
    },

    async compareWithMergeBase(wsId: string, ref: string, other = 'HEAD'): Promise<GitCompareResult> {
      return rpc.invoke('git.compareMergeBase', {
        repoRoot: this.repoRoot(wsId),
        ref,
        other,
      })
    },

    async restoreStashFile(wsId: string, stashRef: string, path: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.stashRestoreFile', {
        repoRoot: this.repoRoot(wsId),
        stashRef,
        path,
      })
      await this.refresh(wsId, true)
      return result
    },

    async addSubmodule(wsId: string, url: string, directoryName: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.submoduleAdd', {
        workspaceId: wsId,
        repoRoot: this.repoRoot(wsId),
        url,
        directoryName,
      })
      if (result.ok) {
        await this.refresh(wsId, true, true)
        await this.loadRepositories(wsId)
      }
      return result
    },

    async syncSubmodules(wsId: string): Promise<GitOperationResult> {
      return rpc.invoke('git.submoduleSync', { repoRoot: this.repoRoot(wsId), recursive: true })
    },

    async pruneWorktrees(wsId: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.worktreePrune', { repoRoot: this.repoRoot(wsId) })
      if (result.ok) await this.loadRepositories(wsId)
      return result
    },

    async initRepo(wsId: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.init', { workspaceId: wsId })
      if (result.ok) await this.refresh(wsId, false, true)
      return result
    },

    async cloneRepository(wsId: string, url: string, directoryName: string): Promise<GitOperationResult> {
      const state = this.ensure(wsId)
      const result = await rpc.invoke('git.clone', { workspaceId: wsId, url, directoryName })
      if (result.ok) {
        state.reposLoaded = false
        await this.loadRepositories(wsId)
        const target = state.repositories.find(
          (repo) =>
            repo.relativePath.toLowerCase() === directoryName.toLowerCase() ||
            repo.relativePath.toLowerCase().endsWith('/' + directoryName.toLowerCase()),
        )
        state.activeRepoRoot = target?.root ?? ''
        await this.refresh(wsId, false, true)
      }
      return result
    },

    async createWorktree(wsId: string, directoryName: string, branch: string): Promise<GitOperationResult> {
      const state = this.ensure(wsId)
      const before = new Set(state.repositories.map((repo) => repo.root.toLowerCase()))
      const result = await rpc.invoke('git.createWorktree', {
        workspaceId: wsId,
        repoRoot: this.repoRoot(wsId),
        directoryName,
        branch,
      })
      if (result.ok) {
        await this.loadRepositories(wsId)
        const created = state.repositories.find(
          (repo) => !before.has(repo.root.toLowerCase()) && repo.kind === 'worktree',
        )
        if (created) await this.switchRepository(wsId, created.root)
        else await this.refresh(wsId, false, true)
      }
      return result
    },

    async removeWorktree(wsId: string): Promise<GitOperationResult> {
      const state = this.ensure(wsId)
      const repoRoot = this.repoRoot(wsId)
      const result = await rpc.invoke('git.removeWorktree', { workspaceId: wsId, repoRoot })
      if (result.ok) {
        state.activeRepoRoot = ''
        state.status = null
        state.commitDetail = null
        state.stashDetail = null
        await this.loadRepositories(wsId)
        await this.refresh(wsId, false, true)
        const refreshed = this.byWorkspace[wsId]?.status
        if (state.panelTab === 'history' && refreshed?.isRepo) {
          await this.afterHistoryChange(wsId)
        }
      }
      return result
    },

    async addRemote(wsId: string, name: string, url: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.addRemote', { repoRoot: this.repoRoot(wsId), name, url })
      await this.loadRemotes(wsId)
      return result
    },

    async removeRemote(wsId: string, name: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.removeRemote', { repoRoot: this.repoRoot(wsId), name })
      await this.loadRemotes(wsId)
      return result
    },

    async deleteRemoteTag(wsId: string, remote: string, name: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.deleteRemoteTag', { repoRoot: this.repoRoot(wsId), remote, name })
      await this.loadTags(wsId)
      return result
    },

    async headMessage(wsId: string): Promise<string> {
      const res = await rpc.invoke('git.headMessage', { repoRoot: this.repoRoot(wsId) })
      return res.message ?? ''
    },

    async checkout(wsId: string, name: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.checkout', { repoRoot: this.repoRoot(wsId), name })
      await this.refresh(wsId, true, true)
      if (result.ok) await this.afterHistoryChange(wsId)
      return result
    },

    async createBranch(wsId: string, name: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.createBranch', { repoRoot: this.repoRoot(wsId), name })
      await this.refresh(wsId, true, true)
      if (result.ok) await this.afterHistoryChange(wsId)
      return result
    },

    async createBranchFrom(wsId: string, name: string, startPoint: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.createBranchFrom', {
        repoRoot: this.repoRoot(wsId),
        name,
        startPoint,
      })
      await this.refresh(wsId, true, true)
      if (result.ok) await this.afterHistoryChange(wsId)
      return result
    },

    async revertCommit(wsId: string, sha: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.revert', { repoRoot: this.repoRoot(wsId), sha })
      await this.refresh(wsId, true)
      if (result.ok) {
        this.closeCommitDetail(wsId)
        await this.afterHistoryChange(wsId)
      }
      return result
    },

    async cherryPickCommit(wsId: string, sha: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.cherryPick', { repoRoot: this.repoRoot(wsId), sha })
      await this.refresh(wsId, true)
      if (result.ok) await this.afterHistoryChange(wsId)
      return result
    },

    async resetCommit(wsId: string, sha: string, mode: 'soft' | 'mixed' | 'hard'): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.reset', { repoRoot: this.repoRoot(wsId), sha, mode })
      await this.refresh(wsId, true)
      if (result.ok) {
        this.closeCommitDetail(wsId)
        await this.afterHistoryChange(wsId)
      }
      return result
    },

    async resolveConflict(
      wsId: string,
      path: string,
      resolution: 'ours' | 'theirs' | 'both',
    ): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.resolveConflict', {
        repoRoot: this.repoRoot(wsId),
        path,
        resolution,
      })
      await this.refresh(wsId, true)
      return result
    },

    async loadConflictFile(wsId: string, path: string): Promise<GitConflictFile> {
      return rpc.invoke('git.conflictFile', { repoRoot: this.repoRoot(wsId), path })
    },

    async saveConflictResolution(wsId: string, path: string, content: string): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.saveConflictResolution', {
        repoRoot: this.repoRoot(wsId),
        path,
        content,
      })
      await this.refresh(wsId, true)
      return result
    },

    async blameLine(wsId: string, path: string, line: number): Promise<GitBlameLine> {
      const state = this.byWorkspace[wsId]
      const repoRoot = state?.status?.repoRoot
      if (!repoRoot || line < 1) return { sha: '', author: '', date: '', summary: '' }
      try {
        return await rpc.invoke('git.blameLine', { repoRoot, path, line })
      } catch {
        return { sha: '', author: '', date: '', summary: '' }
      }
    },

    worktreeDiffContext(diff: DiffTab): DiffGitContext | null {
      if (diff.gitContext?.kind === 'worktree') return diff.gitContext
      const multi = diff.multi
      if (multi?.kind === 'worktree') {
        const entry = multi.files.find((file) => file.path === diff.multiActivePath) ?? multi.files[0]
        if (!entry) return null
        return {
          kind: 'worktree',
          path: entry.path,
          origPath: entry.origPath,
          staged: multi.staged,
          untracked: !!entry.untracked && !multi.staged,
        }
      }
      return null
    },

    async applyLinesAction(
      wsId: string,
      diff: DiffTab,
      action: 'stage' | 'unstage' | 'discard',
      selection: { oldStart: number; oldEnd: number; newStart: number; newEnd: number },
    ): Promise<GitOperationResult> {
      const context = this.worktreeDiffContext(diff)
      if (!context) {
        return { ok: false, message: '当前差异不支持局部操作' }
      }
      const repoRoot = this.repoRoot(wsId)
      const method =
        action === 'stage' ? 'git.stageLines' : action === 'unstage' ? 'git.unstageLines' : 'git.discardLines'
      const result = await rpc.invoke(method, {
        repoRoot,
        path: context.path,
        oldStart: selection.oldStart,
        oldEnd: selection.oldEnd,
        newStart: selection.newStart,
        newEnd: selection.newEnd,
      })
      await this.refresh(wsId, true)
      if (result.ok) {
        try {
          await this.reloadDiffTab(wsId, diff)
        } catch (error) {
          diff.error = error instanceof Error ? error.message : String(error)
        }
      }
      return result
    },

    async fetch(wsId: string, options: { prune?: boolean; all?: boolean } = {}): Promise<GitOperationResult> {
      const state = this.ensure(wsId)
      const result = await rpc.invoke('git.fetch', {
        repoRoot: this.repoRoot(wsId),
        prune: options.prune ?? true,
        all: options.all ?? false,
      })
      state.lastOutput = result.message ?? ''
      if (result.ok) {
        await this.refresh(wsId, true, true)
        await this.afterHistoryChange(wsId)
      }
      return result
    },

    async pull(wsId: string, rebase = false): Promise<GitOperationResult> {
      const state = this.ensure(wsId)
      state.pulling = true
      try {
        const result = await rpc.invoke(rebase ? 'git.pullRebase' : 'git.pull', {
          repoRoot: this.repoRoot(wsId),
        })
        state.lastOutput = result.message ?? ''
        if (result.ok) {
          await this.refresh(wsId, true, true)
          await this.afterHistoryChange(wsId)
        }
        return result
      } finally {
        state.pulling = false
      }
    },

    async push(
      wsId: string,
      options: { forceWithLease?: boolean; followTags?: boolean } = {},
    ): Promise<GitOperationResult> {
      const state = this.ensure(wsId)
      state.pushing = true
      try {
        const result = await rpc.invoke('git.push', {
          repoRoot: this.repoRoot(wsId),
          forceWithLease: options.forceWithLease ?? false,
          followTags: options.followTags ?? false,
        })
        state.lastOutput = result.message ?? ''
        if (result.ok) {
          await this.refresh(wsId, true, true)
          await this.afterHistoryChange(wsId)
        }
        return result
      } finally {
        state.pushing = false
      }
    },

    async pushTags(wsId: string): Promise<GitOperationResult> {
      const state = this.ensure(wsId)
      const result = await rpc.invoke('git.pushTags', { repoRoot: this.repoRoot(wsId) })
      state.lastOutput = result.message ?? ''
      return result
    },

    async sync(wsId: string, rebase = false): Promise<GitOperationResult> {
      const state = this.ensure(wsId)
      state.syncing = true
      try {
        const result = await rpc.invoke(rebase ? 'git.syncRebase' : 'git.sync', {
          repoRoot: this.repoRoot(wsId),
        })
        state.lastOutput = result.message ?? ''
        if (result.ok) {
          await this.refresh(wsId, true, true)
          await this.afterHistoryChange(wsId)
        }
        return result
      } finally {
        state.syncing = false
      }
    },

    async loadLog(wsId: string) {
      const state = this.ensure(wsId)
      if (!state.status?.isRepo) return
      state.logLoading = true
      try {
        const res = await rpc.invoke('git.log', { repoRoot: this.repoRoot(wsId), limit: 100 })
        state.log = res.commits
        state.unpushed = res.unpushed ?? []
        state.logLoaded = true
      } catch {
        state.log = []
      } finally {
        state.logLoading = false
      }
    },

    async loadCommitDetail(wsId: string, sha: string) {
      const state = this.ensure(wsId)
      state.commitDetailLoading = true
      state.commitDetail = null
      try {
        state.commitDetail = await rpc.invoke('git.commitDetail', { repoRoot: this.repoRoot(wsId), sha })
      } catch (error) {
        state.error = error instanceof Error ? error.message : String(error)
      } finally {
        state.commitDetailLoading = false
      }
    },

    closeCommitDetail(wsId: string) {
      const state = this.byWorkspace[wsId]
      if (state) state.commitDetail = null
    },

    async openWorktreeDiff(wsId: string, file: GitFileChange, staged: boolean) {
      const title = `${staged ? '暂存区' : file.untracked ? '未跟踪' : '工作区'} · ${file.path}`
      const key = `worktree:${staged ? 'staged' : 'worktree'}:${file.path}`
      const context: DiffGitContext = {
        kind: 'worktree',
        path: file.path,
        origPath: file.origPath,
        staged,
        untracked: file.untracked && !staged,
      }
      await this.loadDiffTab(wsId, key, title, file.path, context, () =>
        rpc.invoke('git.diff', {
          repoRoot: this.repoRoot(wsId),
          path: file.path,
          origPath: file.origPath,
          staged,
          untracked: file.untracked && !staged,
        }),
      )
    },

    async openHeadDiff(wsId: string, path: string, title?: string) {
      const key = `head:${path}`
      const context: DiffGitContext = { kind: 'head', path }
      await this.loadDiffTab(wsId, key, `更改 · ${title ?? path}`, path, context, () =>
        rpc.invoke('git.diffHead', { repoRoot: this.repoRoot(wsId), path }),
      )
    },

    async openStashFileDiff(wsId: string, stashRef: string, file: GitCommitFile) {
      const title = `${stashRef} · ${file.path}`
      const key = `stash:${stashRef}:${file.path}`
      const context: DiffGitContext = {
        kind: 'stash',
        path: file.path,
        origPath: file.origPath,
        stashRef,
        status: file.status,
      }
      await this.loadDiffTab(wsId, key, title, file.path, context, () =>
        rpc.invoke('git.stashFileDiff', {
          repoRoot: this.repoRoot(wsId),
          stashRef,
          path: file.path,
          origPath: file.origPath,
          status: file.status,
        }),
      )
    },

    async revealCommit(wsId: string, sha: string) {
      if (!sha) return
      const state = this.ensure(wsId)
      const layout = useLayoutStore()
      layout.sidebarCollapsed = false
      layout.sidebarTab = 'git'
      state.panelTab = 'history'
      state.stashDetail = null
      if (!state.status) await this.refresh(wsId, true)
      await this.loadCommitDetail(wsId, sha)
    },

    async openCommitFileDiff(wsId: string, sha: string, file: GitCommitFile) {
      const title = `${sha.slice(0, 7)} · ${file.path}`
      const key = `commit:${sha}:${file.path}`
      const context: DiffGitContext = {
        kind: 'commit',
        path: file.path,
        origPath: file.origPath,
        sha,
        status: file.status,
      }
      await this.loadDiffTab(wsId, key, title, file.path, context, () =>
        rpc.invoke('git.commitFileDiff', {
          repoRoot: this.repoRoot(wsId),
          sha,
          path: file.path,
          origPath: file.origPath,
          status: file.status,
        }),
      )
    },

    async loadActiveMultiFile(wsId: string, diff: DiffTab) {
      const multi = diff.multi
      if (!multi) return
      const entry = multi.files.find((file) => file.path === diff.multiActivePath) ?? multi.files[0]
      if (!entry) {
        diff.original = ''
        diff.modified = ''
        diff.hunks = []
        diff.originalImage = undefined
        diff.modifiedImage = undefined
        return
      }
      diff.multiActivePath = entry.path
      diff.path = entry.path
      const repoRoot = this.repoRoot(wsId)
      let res: GitDiffResult
      if (multi.kind === 'commit') {
        res = await rpc.invoke('git.commitFileDiff', {
          repoRoot,
          sha: multi.sha,
          path: entry.path,
          origPath: entry.origPath,
          status: entry.status,
        })
      } else if (multi.kind === 'stash') {
        res = await rpc.invoke('git.stashFileDiff', {
          repoRoot,
          stashRef: multi.stashRef,
          path: entry.path,
          origPath: entry.origPath,
          status: entry.status,
        })
      } else if (multi.kind === 'compare') {
        res = await rpc.invoke('git.compareFileDiff', {
          repoRoot,
          base: multi.base,
          target: multi.target || undefined,
          path: entry.path,
          origPath: entry.origPath,
          status: entry.status,
        })
      } else {
        res = await rpc.invoke('git.diff', {
          repoRoot,
          path: entry.path,
          origPath: entry.origPath,
          staged: multi.staged,
          untracked: !!entry.untracked && !multi.staged,
        })
      }
      await this.applyDiffResult(diff, res)
    },

    async openMultiDiff(wsId: string, key: string, title: string, multi: MultiDiffContext) {
      const files = useFilesStore()
      const layout = useLayoutStore()
      layout.editorVisible = true
      const first = multi.files[0]
      if (!first) return
      const tab = files.openDiffTab(wsId, key, title, first.path)
      tab.gitContext = undefined
      tab.multi = multi
      tab.multiActivePath = first.path
      tab.loading = true
      tab.error = ''
      try {
        await this.loadActiveMultiFile(wsId, tab)
      } catch (error) {
        tab.error = error instanceof Error ? error.message : String(error)
      } finally {
        tab.loading = false
      }
    },

    async openCommitMultiDiff(wsId: string, sha: string, title: string, files: GitCommitFile[]) {
      const entries: MultiDiffFileEntry[] = files.map((file) => ({
        path: file.path,
        origPath: file.origPath,
        status: file.status,
        additions: file.additions,
        deletions: file.deletions,
      }))
      await this.openMultiDiff(wsId, `multi:commit:${sha}`, title, { kind: 'commit', sha, files: entries })
    },

    async openStashMultiDiff(wsId: string, detail: GitStashDetail) {
      const entries: MultiDiffFileEntry[] = detail.files.map((file) => ({
        path: file.path,
        origPath: file.origPath,
        status: file.status,
        additions: file.additions,
        deletions: file.deletions,
      }))
      await this.openMultiDiff(wsId, `multi:stash:${detail.stash.ref}`, `储藏 · ${detail.stash.message || detail.stash.ref}`, {
        kind: 'stash',
        stashRef: detail.stash.ref,
        files: entries,
      })
    },

    async openWorktreeMultiDiff(wsId: string, files: GitFileChange[], staged: boolean, title: string) {
      const entries: MultiDiffFileEntry[] = files
        .filter((file) => !file.conflicted)
        .map((file) => ({
          path: file.path,
          origPath: file.origPath,
          status: file.untracked ? 'U' : staged ? file.index : file.worktree,
          untracked: file.untracked && !staged,
        }))
      if (entries.length === 0) return
      await this.openMultiDiff(wsId, `multi:worktree:${staged ? 'staged' : 'worktree'}`, title, {
        kind: 'worktree',
        staged,
        files: entries,
      })
    },

    async openCompareMultiDiff(wsId: string, base: string, target: string, files: GitCommitFile[], title: string) {
      const entries: MultiDiffFileEntry[] = files.map((file) => ({
        path: file.path,
        origPath: file.origPath,
        status: file.status,
        additions: file.additions,
        deletions: file.deletions,
      }))
      await this.openMultiDiff(
        wsId,
        `multi:compare:${base}:${target || 'worktree'}`,
        title,
        { kind: 'compare', base, target, files: entries },
      )
    },

    async selectMultiFile(wsId: string, diff: DiffTab, path: string) {
      if (!diff.multi) return
      if (diff.multiActivePath === path) return
      diff.multiActivePath = path
      diff.loading = true
      diff.error = ''
      try {
        await this.loadActiveMultiFile(wsId, diff)
      } catch (error) {
        diff.error = error instanceof Error ? error.message : String(error)
      } finally {
        diff.loading = false
      }
    },

    async compareCommits(wsId: string, base: string, target: string): Promise<GitCompareResult> {
      return rpc.invoke('git.compare', {
        repoRoot: this.repoRoot(wsId),
        base,
        target: target || undefined,
      })
    },

    async stashBranch(wsId: string, stashRef: string, branch: string): Promise<GitOperationResult> {
      const state = this.ensure(wsId)
      const result = await rpc.invoke('git.stashBranch', {
        repoRoot: this.repoRoot(wsId),
        stashRef,
        branch,
      })
      if (result.ok) {
        state.stashDetail = null
        await this.refresh(wsId, true, true)
        await this.afterHistoryChange(wsId)
      }
      return result
    },

    async updateSubmodules(wsId: string, recursive = true): Promise<GitOperationResult> {
      const result = await rpc.invoke('git.submoduleUpdate', {
        repoRoot: this.repoRoot(wsId),
        recursive,
      })
      if (result.ok) {
        await this.refresh(wsId, true, true)
        await this.loadRepositories(wsId)
      }
      return result
    },

    async loadDiffTab(
      wsId: string,
      key: string,
      title: string,
      path: string,
      context: DiffGitContext,
      load: () => Promise<{
        original: string
        modified: string
        language: string
        isBinary: boolean
        truncated: boolean
        hunks?: GitHunk[]
        originalImage?: string
        modifiedImage?: string
      }>,
    ) {
      const files = useFilesStore()
      const layout = useLayoutStore()
      layout.editorVisible = true
      const tab = files.openDiffTab(wsId, key, title, path, context)
      tab.loading = true
      tab.error = ''
      try {
        await this.applyDiffResult(tab, await load())
      } catch (error) {
        tab.error = error instanceof Error ? error.message : String(error)
      } finally {
        tab.loading = false
      }
    },

    async applyDiffResult(
      tab: DiffTab,
      res: {
        original: string
        modified: string
        language: string
        isBinary: boolean
        truncated: boolean
        hunks?: GitHunk[]
        originalImage?: string
        modifiedImage?: string
      },
    ) {
      tab.original = res.original
      tab.modified = res.modified
      tab.language = res.language
      tab.isBinary = res.isBinary
      tab.truncated = res.truncated
      tab.hunks = res.hunks ?? []
      tab.originalImage = res.originalImage
      tab.modifiedImage = res.modifiedImage
    },

    async reloadDiffTab(wsId: string, diff: DiffTab) {
      if (diff.multi) {
        await this.loadActiveMultiFile(wsId, diff)
        return
      }
      const context = diff.gitContext
      if (!context) return
      const repoRoot = this.repoRoot(wsId)
      const res =
        context.kind === 'worktree'
          ? await rpc.invoke('git.diff', {
              repoRoot,
              path: context.path,
              origPath: context.origPath,
              staged: context.staged ?? false,
              untracked: context.untracked ?? false,
            })
          : context.kind === 'head'
            ? await rpc.invoke('git.diffHead', { repoRoot, path: context.path })
            : context.kind === 'stash'
              ? await rpc.invoke('git.stashFileDiff', {
                  repoRoot,
                  stashRef: context.stashRef ?? '',
                  path: context.path,
                  origPath: context.origPath,
                  status: context.status ?? '',
                })
              : await rpc.invoke('git.commitFileDiff', {
                  repoRoot,
                  sha: context.sha ?? '',
                  path: context.path,
                  origPath: context.origPath,
                  status: context.status ?? '',
                })
      await this.applyDiffResult(diff, res)
    },

    async applyHunkAction(
      wsId: string,
      diff: DiffTab,
      action: 'stage' | 'unstage' | 'discard',
      hunkIndex: number,
    ): Promise<GitOperationResult> {
      const context = this.worktreeDiffContext(diff)
      if (!context) {
        return { ok: false, message: '当前差异不支持局部操作' }
      }
      const repoRoot = this.repoRoot(wsId)
      const method =
        action === 'stage' ? 'git.stageHunk' : action === 'unstage' ? 'git.unstageHunk' : 'git.discardHunk'
      const result = await rpc.invoke(method, { repoRoot, path: context.path, hunkIndex })
      await this.refresh(wsId, true)
      if (result.ok) {
        try {
          await this.reloadDiffTab(wsId, diff)
        } catch (error) {
          diff.error = error instanceof Error ? error.message : String(error)
        }
      }
      return result
    },
  },
})
