export interface ShellInfo {
  id: string
  name: string
  executable: string
  arguments: string
  available: boolean
  unixLike: boolean
}

export interface Workspace {
  id: string
  name: string
  path: string
  parentId?: string | null
  /** 是否为分类：纯分组节点，没有实际工作目录 */
  isCategory?: boolean
  color?: string
  icon?: string
  shellId?: string
  startupCommand?: string
  order: number
  lastOpenedAt?: string
  /** 是否为存放在数据目录下的临时工作区 */
  temporary?: boolean
}

export interface WorkspaceIconCandidate {
  path: string
  name: string
}

export interface TerminalSessionInfo {
  sessionId: string
  workspaceId: string
  title: string
  shellId: string
  command?: string
  cols: number
  rows: number
  processId: number
  exited: boolean
  exitCode?: number
  busy: boolean
  createdAt: string
}

export interface ResourceProcessInfo {
  pid: number
  name: string
  /** CPU 占用百分比（100% 表示占满全部核心） */
  cpuPercent: number
  memoryBytes: number
  privateBytes: number
  threadCount: number
}

export interface ResourceProcessGroup {
  key: string
  label: string
  cpuPercent: number
  memoryBytes: number
  privateBytes: number
  processCount: number
  processes: ResourceProcessInfo[]
}

export interface TerminalResourceUsage {
  sessionId: string
  workspaceId: string
  title: string
  shellId: string
  processId: number
  busy: boolean
  cpuPercent: number
  memoryBytes: number
  privateBytes: number
  processCount: number
  processes: ResourceProcessInfo[]
}

export interface SystemResourceInfo {
  cpuPercent: number
  cpuCount: number
  totalMemoryBytes: number
  availableMemoryBytes: number
  usedMemoryBytes: number
  memoryUsedPercent: number
}

export interface ResourceSnapshot {
  timestamp: string
  cpuPercent: number
  memoryBytes: number
  privateBytes: number
  processCount: number
  system: SystemResourceInfo
  groups: ResourceProcessGroup[]
  terminals: TerminalResourceUsage[]
}

export interface ResourceTrimResult {
  ok: boolean
  trimmedProcesses: number
  freedBytes: number
}

export interface FileEntry {
  name: string
  path: string
  isDir: boolean
  size: number
  kind: string
  ext?: string
}

export interface DirectoryListing {
  entries: FileEntry[]
  truncated: boolean
}

export interface FileReadResult {
  path: string
  kind: string
  language: string
  size: number
  mtimeMs: number
  isBinary: boolean
  truncated: boolean
  content?: string
  encoding?: string
  eol?: string
}

export interface FileWriteResult {
  ok: boolean
  conflict: boolean
  mtimeMs: number
  message?: string
}

export interface GitFileChange {
  path: string
  origPath?: string
  index: string
  worktree: string
  staged: boolean
  unstaged: boolean
  untracked: boolean
  conflicted: boolean
}

export type GitOperationKind = '' | 'merge' | 'rebase' | 'cherry-pick' | 'revert' | 'bisect'

export interface GitStatus {
  isRepo: boolean
  repoRoot?: string
  error?: string
  branch: string
  detached: boolean
  oid?: string
  hasHead: boolean
  upstream?: string
  ahead: number
  behind: number
  files: GitFileChange[]
  /** 被 .gitignore 忽略的未跟踪路径（相对仓库根目录，目录不带末尾斜杠）。 */
  ignoredPaths?: string[]
  operation?: GitOperationKind
  operationDetail?: string
  mergeMessage?: string
}

export interface GitHunkLine {
  kind: 'context' | 'add' | 'del'
  oldLine?: number
  newLine?: number
  text: string
}

export interface GitHunk {
  header: string
  oldStart: number
  oldLines: number
  newStart: number
  newLines: number
  lines: GitHunkLine[]
}

export interface GitDiffResult {
  original: string
  modified: string
  language: string
  isBinary: boolean
  truncated: boolean
  hunks?: GitHunk[]
  originalImage?: string
  modifiedImage?: string
}

export interface GitBranch {
  name: string
  current: boolean
  sha: string
  subject: string
  date?: string
  remote?: boolean
  upstream?: string
  track?: string
  ahead?: number
  behind?: number
  upstreamGone?: boolean
}

export interface GitRemote {
  name: string
  url: string
}

export interface GitTag {
  name: string
  sha: string
  subject: string
  date?: string
}

export interface GitStash {
  ref: string
  message: string
  date: string
}

export interface GitStashDetail {
  stash: GitStash
  files: GitCommitFile[]
}

export interface GitRepositoryInfo {
  root: string
  name: string
  relativePath: string
  kind: 'repository' | 'submodule' | 'worktree'
}

export interface GitCommit {
  sha: string
  author: string
  email: string
  date: string
  subject: string
  body?: string
  parents?: string[]
  refs?: string[]
}

export interface GitCommitFile {
  path: string
  status: string
  origPath?: string
  additions?: number | null
  deletions?: number | null
}

export interface GitCommitDetail {
  commit: GitCommit
  files: GitCommitFile[]
}

export interface GitConflictFile {
  path: string
  base: string
  ours: string
  theirs: string
  working: string
  hasBase: boolean
  hasOurs: boolean
  hasTheirs: boolean
  isBinary: boolean
}

export interface GitBlameLine {
  sha: string
  author: string
  date: string
  summary: string
}

export interface GitOperationResult {
  ok: boolean
  message: string
}

export interface GitIdentity {
  name: string
  email: string
}

export interface GitCompareResult {
  base: string
  target: string
  files: GitCommitFile[]
}

export interface ClaudeSessionInfo {
  sessionId: string
  title: string
  prompt?: string
  branch?: string
  /** 入口类型：claude-vscode / cli / claude-desktop-3p / sdk-cli 等。 */
  entrypoint?: string
  /** 最近更新时间（UTC，ISO 8601）。 */
  updatedAt: string
  sizeBytes: number
}

export interface CodexSessionInfo {
  sessionId: string
  title: string
  prompt?: string
  branch?: string
  /** 入口程序：codex-tui / codex_exec / Codex Desktop 等。 */
  originator?: string
  /** 会话来源：cli / exec / vscode 等。 */
  source?: string
  /** 最近更新时间（UTC，ISO 8601）。 */
  updatedAt: string
  sizeBytes: number
}

export interface MakefileTargetInfo {
  name: string
  description?: string
  isDefault: boolean
}

export interface MakefileInfo {
  exists: boolean
  file?: string
  targets: MakefileTargetInfo[]
}

export interface NpmScriptInfo {
  name: string
  command: string
}

export interface NpmInfo {
  exists: boolean
  file?: string
  packageManager: string
  scripts: NpmScriptInfo[]
  error?: string
}

export interface ClaudeSkillFileInfo {
  path: string
  size: number
  isMarkdown: boolean
}

export interface ClaudeSkillInfo {
  id: string
  name: string
  description: string
  source: 'user' | 'project'
  dirName: string
  directoryPath: string
  updatedAt: string
  files: ClaudeSkillFileInfo[]
}

export interface ClaudeSkillContent {
  path: string
  kind: string
  language: string
  encoding: string
  eol: string
  content: string
  isBinary: boolean
  isMarkdown: boolean
  truncated: boolean
  size: number
  mtimeMs: number
}

export interface ClaudeSkillSyncStatus {
  sourceDir: string
  backupDir: string
  sourceExists: boolean
  backupExists: boolean
  watching: boolean
  syncing: boolean
  syncedAt?: string
  fileCount: number
  lastError?: string
}

export interface ClaudeSkillSyncResult {
  ok: boolean
  copied: number
  deleted: number
  fileCount: number
  syncedAt?: string
  error?: string
}

export interface StartupNotice {
  kind: 'updated' | 'rollback' | 'manualRollback'
  from?: string
  to?: string
}

export interface UpdateCheckResult {
  currentVersion: string
  hasUpdate: boolean
  version?: string
  downloadUrl?: string
  sha256?: string
  notes?: string
  canRollback: boolean
}

export interface AppInfo {
  name: string
  version: string
  dataDir: string
  shells: ShellInfo[]
  /** TermWork 生成的 Claude Code hooks 配置路径，启动 claude 时通过 --settings 注入。 */
  claudeHooksSettings?: string
  /** Codex hooks 是否已写入 ~/.codex/hooks.json，为 true 时启动 codex 追加信任绕过参数。 */
  codexHooksInstalled?: boolean
  /** 开发模式：Debug 构建（make run）或加载前端 dev server 时为 true，界面显示开发标识。 */
  devMode?: boolean
  /** 命令行 --open 传入、等待打开的目录（仅 app.ready 返回一次）。 */
  startupPath?: string
  /** 更新器传入的启动提示（已更新 / 已回滚），仅启动时返回一次。 */
  notice?: StartupNotice
}

export interface Api {
  'app.ready': { params?: undefined; result: AppInfo }
  'app.info': { params?: undefined; result: AppInfo }
  'window.minimize': { params?: undefined; result: { ok: boolean } }
  'window.toggleMaximize': { params?: undefined; result: { maximized: boolean } }
  'window.close': { params?: { force?: boolean }; result: { ok: boolean } }
  'window.drag': { params?: undefined; result: { ok: boolean } }
  'window.resize': { params: { edge: 'n' | 's' | 'e' | 'w' | 'nw' | 'ne' | 'sw' | 'se' }; result: { ok: boolean } }
  'window.notify': {
    params: { kind: 'attention' | 'done'; title: string; body?: string; sessionId?: string }
    result: { ok: boolean }
  }
  'system.openExternal': { params: { target: string }; result: { ok: boolean } }
  'system.clipboardHasImage': { params?: undefined; result: { hasImage: boolean } }

  'update.check': { params?: undefined; result: UpdateCheckResult }
  'update.download': { params: { version?: string }; result: { path: string; version: string } }
  'update.apply': { params?: undefined; result: { ok: boolean } }
  'update.rollback': { params?: undefined; result: { ok: boolean } }

  'workspace.list': { params?: undefined; result: { workspaces: Workspace[]; shells: ShellInfo[] } }
  'workspace.pathStatus': { params?: undefined; result: { paths: Record<string, boolean> } }
  'workspace.pickFolder': { params?: { title?: string }; result: { path?: string } }
  'workspace.add': { params: { path: string; name?: string; parentId?: string | null }; result: Workspace }
  'workspace.openPath': { params: { path: string }; result: Workspace }
  'workspace.addCategory': {
    params: { name: string; parentId?: string | null }
    result: Workspace
  }
  'workspace.addTemp': { params?: { parentId?: string | null }; result: Workspace }
  'workspace.update': {
    params: { id: string; name?: string; path?: string; color?: string; icon?: string; shellId?: string; startupCommand?: string }
    result: Workspace
  }
  'workspace.pickIcon': { params?: { workspaceId?: string }; result: { icon?: string } }
  'workspace.scanIcons': {
    params: { workspaceId: string }
    result: { icons: WorkspaceIconCandidate[]; truncated: boolean }
  }
  'workspace.importIcon': {
    params: { workspaceId: string; path: string }
    result: { icon?: string }
  }
  'workspace.discardIcon': { params: { icon: string }; result: { ok: boolean } }
  'workspace.remove': { params: { id: string }; result: { ok: boolean; removedIds: string[] } }
  'workspace.move': {
    params: { id: string; parentId: string | null; beforeId?: string | null }
    result: { workspaces: Workspace[] }
  }
  'workspace.reorder': { params: { ids: string[] }; result: { workspaces: Workspace[] } }
  'workspace.touch': { params: { id: string }; result: { ok: boolean } }

  'terminal.create': {
    params: {
      workspaceId: string
      shellId?: string
      cols: number
      rows: number
      command?: string
      title?: string
      /** 终端窗格的历史标识：同一窗格重启后复用，保证命令历史独立且可延续 */
      historyId?: string
    }
    result: TerminalSessionInfo
  }
  'terminal.write': { params: { sessionId: string; data: string }; result: { ok: boolean } }
  'terminal.resize': { params: { sessionId: string; cols: number; rows: number }; result: { ok: boolean } }
  'terminal.close': { params: { sessionId: string }; result: { ok: boolean } }
  'terminal.buffer': {
    params: { sessionId: string }
    result: { data: string; exited: boolean; exitCode?: number }
  }
  'terminal.list': { params?: undefined; result: { sessions: TerminalSessionInfo[] } }
  'terminal.resolveDroppedPaths': { params: { count: number }; result: { paths: string[] } }

  'resources.snapshot': { params?: undefined; result: ResourceSnapshot }
  'resources.trimMemory': { params?: undefined; result: ResourceTrimResult }

  'files.list': {
    params: { workspaceId: string; path: string; showHidden?: boolean }
    result: DirectoryListing
  }
  'files.read': { params: { workspaceId: string; path: string }; result: FileReadResult }
  'files.write': {
    params: {
      workspaceId: string
      path: string
      content: string
      encoding: string
      eol: string
      expectedMtimeMs?: number
    }
    result: FileWriteResult
  }
  'files.markdown': { params: { markdown: string }; result: { html: string } }
  'files.createFile': { params: { workspaceId: string; path: string }; result: { path: string } }
  'files.createDir': { params: { workspaceId: string; path: string }; result: { path: string } }
  'files.rename': {
    params: { workspaceId: string; path: string; newName: string }
    result: { path: string }
  }
  'files.delete': { params: { workspaceId: string; path: string }; result: { ok: boolean } }
  'files.copy': {
    params: { workspaceId: string; sourcePath: string; destPath: string }
    result: { path: string }
  }
  'files.move': {
    params: { workspaceId: string; sourcePath: string; destPath: string }
    result: { path: string }
  }
  'files.openExternal': {
    params: { workspaceId: string; path: string; mode: 'default' | 'vscode' | 'reveal' }
    result: { ok: boolean }
  }

  'git.status': { params: { workspaceId: string; repoRoot?: string }; result: GitStatus }
  'git.repositories': { params: { workspaceId: string }; result: { repositories: GitRepositoryInfo[] } }
  'git.diff': {
    params: { repoRoot: string; path: string; origPath?: string; staged: boolean; untracked: boolean }
    result: GitDiffResult
  }
  'git.diffHead': { params: { repoRoot: string; path: string }; result: GitDiffResult }
  'git.stage': { params: { repoRoot: string; paths: string[] }; result: GitOperationResult }
  'git.unstage': { params: { repoRoot: string; paths: string[] }; result: GitOperationResult }
  'git.discard': { params: { repoRoot: string; paths: string[] }; result: GitOperationResult }
  'git.deleteUntracked': { params: { repoRoot: string; paths: string[] }; result: GitOperationResult }
  'git.commit': {
    params: {
      repoRoot: string
      message: string
      amend?: boolean
      stageAll?: boolean
      signoff?: boolean
      allowEmpty?: boolean
      noVerify?: boolean
      sign?: boolean
    }
    result: GitOperationResult
  }
  'git.commitTemplate': { params: { repoRoot: string }; result: { content: string } }
  'git.operationAbort': {
    params: { repoRoot: string; operation: string }
    result: GitOperationResult
  }
  'git.operationContinue': {
    params: { repoRoot: string; operation: string; message?: string }
    result: GitOperationResult
  }
  'git.undoLastCommit': { params: { repoRoot: string }; result: GitOperationResult }
  'git.init': { params: { workspaceId: string }; result: GitOperationResult }
  'git.clone': {
    params: { workspaceId: string; url: string; directoryName: string }
    result: GitOperationResult
  }
  'git.createWorktree': {
    params: { workspaceId: string; repoRoot: string; directoryName: string; branch: string }
    result: GitOperationResult
  }
  'git.removeWorktree': {
    params: { workspaceId: string; repoRoot: string }
    result: GitOperationResult
  }
  'git.ignore': { params: { repoRoot: string; paths: string[] }; result: GitOperationResult }
  'git.identity': { params: { repoRoot: string }; result: GitIdentity }
  'git.setIdentity': {
    params: { repoRoot: string; name: string; email: string; global?: boolean }
    result: GitOperationResult
  }
  'git.headMessage': { params: { repoRoot: string }; result: { message: string } }
  'git.stageHunk': { params: { repoRoot: string; path: string; hunkIndex: number }; result: GitOperationResult }
  'git.unstageHunk': { params: { repoRoot: string; path: string; hunkIndex: number }; result: GitOperationResult }
  'git.discardHunk': { params: { repoRoot: string; path: string; hunkIndex: number }; result: GitOperationResult }
  'git.stageLines': {
    params: { repoRoot: string; path: string; oldStart: number; oldEnd: number; newStart: number; newEnd: number }
    result: GitOperationResult
  }
  'git.unstageLines': {
    params: { repoRoot: string; path: string; oldStart: number; oldEnd: number; newStart: number; newEnd: number }
    result: GitOperationResult
  }
  'git.discardLines': {
    params: { repoRoot: string; path: string; oldStart: number; oldEnd: number; newStart: number; newEnd: number }
    result: GitOperationResult
  }
  'git.fetch': { params: { repoRoot: string; prune?: boolean; all?: boolean }; result: GitOperationResult }
  'git.push': {
    params: { repoRoot: string; forceWithLease?: boolean; followTags?: boolean }
    result: GitOperationResult
  }
  'git.pushTags': { params: { repoRoot: string }; result: GitOperationResult }
  'git.pull': { params: { repoRoot: string }; result: GitOperationResult }
  'git.pullRebase': { params: { repoRoot: string }; result: GitOperationResult }
  'git.sync': { params: { repoRoot: string }; result: GitOperationResult }
  'git.syncRebase': { params: { repoRoot: string }; result: GitOperationResult }
  'git.branches': { params: { repoRoot: string }; result: { branches: GitBranch[] } }
  'git.checkout': { params: { repoRoot: string; name: string }; result: GitOperationResult }
  'git.checkoutRef': { params: { repoRoot: string; name: string }; result: GitOperationResult }
  'git.checkoutRemote': { params: { repoRoot: string; remoteName: string; localName?: string }; result: GitOperationResult }
  'git.createBranch': { params: { repoRoot: string; name: string }; result: GitOperationResult }
  'git.createBranchFrom': {
    params: { repoRoot: string; name: string; startPoint: string }
    result: GitOperationResult
  }
  'git.deleteBranch': { params: { repoRoot: string; name: string; force?: boolean }; result: GitOperationResult }
  'git.renameBranch': { params: { repoRoot: string; oldName: string; newName: string }; result: GitOperationResult }
  'git.mergeBranch': { params: { repoRoot: string; name: string }; result: GitOperationResult }
  'git.rebase': { params: { repoRoot: string; name: string }; result: GitOperationResult }
  'git.remotes': { params: { repoRoot: string }; result: { remotes: GitRemote[] } }
  'git.addRemote': { params: { repoRoot: string; name: string; url: string }; result: GitOperationResult }
  'git.removeRemote': { params: { repoRoot: string; name: string }; result: GitOperationResult }
  'git.deleteRemoteBranch': { params: { repoRoot: string; name: string }; result: GitOperationResult }
  'git.deleteRemoteTag': {
    params: { repoRoot: string; remote: string; name: string }
    result: GitOperationResult
  }
  'git.tags': { params: { repoRoot: string }; result: { tags: GitTag[] } }
  'git.createTag': {
    params: { repoRoot: string; name: string; target?: string; message?: string }
    result: GitOperationResult
  }
  'git.deleteTag': { params: { repoRoot: string; name: string }; result: GitOperationResult }
  'git.stashes': { params: { repoRoot: string }; result: { stashes: GitStash[] } }
  'git.saveStash': {
    params: { repoRoot: string; message?: string; includeUntracked?: boolean; stagedOnly?: boolean }
    result: GitOperationResult
  }
  'git.applyStash': { params: { repoRoot: string; stashRef: string }; result: GitOperationResult }
  'git.popStash': { params: { repoRoot: string; stashRef: string }; result: GitOperationResult }
  'git.dropStash': { params: { repoRoot: string; stashRef: string }; result: GitOperationResult }
  'git.stashBranch': {
    params: { repoRoot: string; stashRef: string; branch: string }
    result: GitOperationResult
  }
  'git.submoduleUpdate': {
    params: { repoRoot: string; recursive?: boolean }
    result: GitOperationResult
  }
  'git.submoduleSync': {
    params: { repoRoot: string; recursive?: boolean }
    result: GitOperationResult
  }
  'git.submoduleAdd': {
    params: { workspaceId: string; repoRoot: string; url: string; directoryName: string }
    result: GitOperationResult
  }
  'git.worktreePrune': { params: { repoRoot: string }; result: GitOperationResult }
  'git.stashRestoreFile': {
    params: { repoRoot: string; stashRef: string; path: string }
    result: GitOperationResult
  }
  'git.compareMergeBase': {
    params: { repoRoot: string; ref: string; other?: string }
    result: GitCompareResult
  }
  'git.compare': {
    params: { repoRoot: string; base: string; target?: string }
    result: GitCompareResult
  }
  'git.compareFileDiff': {
    params: { repoRoot: string; base: string; target?: string; path: string; origPath?: string; status: string }
    result: GitDiffResult
  }
  'git.stashDetail': { params: { repoRoot: string; stashRef: string }; result: GitStashDetail }
  'git.stashFileDiff': {
    params: { repoRoot: string; stashRef: string; path: string; origPath?: string; status: string }
    result: GitDiffResult
  }
  'git.graph': {
    params: { repoRoot: string; limit?: number; skip?: number; refs?: string[]; search?: string }
    result: { commits: GitCommit[] }
  }
  'git.revert': { params: { repoRoot: string; sha: string }; result: GitOperationResult }
  'git.cherryPick': { params: { repoRoot: string; sha: string }; result: GitOperationResult }
  'git.reset': { params: { repoRoot: string; sha: string; mode: 'soft' | 'mixed' | 'hard' }; result: GitOperationResult }
  'git.resolveConflict': {
    params: { repoRoot: string; path: string; resolution: 'ours' | 'theirs' | 'both' }
    result: GitOperationResult
  }
  'git.blameLine': { params: { repoRoot: string; path: string; line: number }; result: GitBlameLine }
  'git.conflictFile': { params: { repoRoot: string; path: string }; result: GitConflictFile }
  'git.saveConflictResolution': {
    params: { repoRoot: string; path: string; content: string }
    result: GitOperationResult
  }
  'git.log': { params: { repoRoot: string; limit?: number }; result: { commits: GitCommit[]; unpushed: string[] } }
  'git.commitDetail': { params: { repoRoot: string; sha: string }; result: GitCommitDetail }
  'git.commitFileDiff': {
    params: { repoRoot: string; sha: string; path: string; origPath?: string; status: string }
    result: GitDiffResult
  }

  'claudeSessions.list': { params: { workspaceId: string }; result: { sessions: ClaudeSessionInfo[] } }
  'claudeSessions.delete': { params: { workspaceId: string; sessionId: string }; result: { ok: boolean } }

  'codexSessions.list': { params: { workspaceId: string }; result: { sessions: CodexSessionInfo[] } }
  'codexSessions.delete': { params: { workspaceId: string; sessionId: string }; result: { ok: boolean } }

  'makefile.list': { params: { workspaceId: string }; result: MakefileInfo }
  'npm.list': { params: { workspaceId: string }; result: NpmInfo }

  'claudeSkills.list': {
    params: { workspaceId?: string }
    result: { skills: ClaudeSkillInfo[] }
  }
  'claudeSkills.read': {
    params: { workspaceId?: string; source: 'user' | 'project'; dirName: string; path?: string }
    result: ClaudeSkillContent
  }
  'claudeSkills.write': {
    params: {
      workspaceId?: string
      source: 'user' | 'project'
      dirName: string
      path: string
      content: string
      encoding: string
      eol: string
      expectedMtimeMs?: number
    }
    result: FileWriteResult
  }
  'claudeSkills.syncStatus': { params?: undefined; result: ClaudeSkillSyncStatus }
  'claudeSkills.syncNow': { params?: undefined; result: ClaudeSkillSyncResult }
  'claudeSkills.restore': { params?: undefined; result: ClaudeSkillSyncResult }
  'claudeSkills.reveal': {
    params: { workspaceId?: string; source: 'user' | 'project'; dirName: string; path?: string; mode?: 'default' | 'vscode' | 'reveal' }
    result: { ok: boolean }
  }

  'session.load': { params?: undefined; result: { data?: string } }
  'session.save': { params: { data: string }; result: { ok: boolean } }
  'log.error': {
    params: { message: string; stack?: string; source?: string }
    result: { ok: boolean }
  }
}

export type Method = keyof Api
export type Params<M extends Method> = Api[M]['params']
export type Result<M extends Method> = Api[M]['result']

export interface EventMap {
  'terminal.data': { sessionId: string; data: string }
  'terminal.exit': { sessionId: string; exitCode: number }
  'claude.status': {
    sessionId: string
    state: 'running' | 'attention' | 'done' | 'clear' | 'session'
    message?: string
    notificationType?: string
    timestamp?: number
    /** Claude Code 真实会话 id（来自 hooks 载荷），用于持久化后续接。 */
    claudeSessionId?: string
  }
  'codex.status': {
    sessionId: string
    state: 'running' | 'attention' | 'done' | 'clear' | 'session'
    message?: string
    notificationType?: string
    timestamp?: number
    /** Codex 真实会话 id（来自 hooks 载荷），用于持久化后续接。 */
    codexSessionId?: string
  }
  /** 宿主接管外部文件拖放：拖拽经过窗口时上报视口坐标（CSS 像素），由页面定位所在终端窗格。 */
  'terminal.externalDragOver': { x: number; y: number }
  'terminal.externalDragLeave': Record<string, never>
  /** 外部文件已在窗口中释放：paths 为资源管理器给出的真实绝对路径。 */
  'terminal.filesDropped': { paths: string[]; x: number; y: number }
  'files.changed': { workspaceId: string; dirs: string[]; full: boolean; git: boolean }
  'claudeSkills.changed': { syncedAt?: string }
  'window.stateChanged': { state: string; maximized: boolean }
  'window.closeRequested': { runningCount: number }
  'window.notificationClicked': { sessionId?: string }
  /** 已运行的实例收到资源管理器右键菜单「在燧岚工作台打开」请求。 */
  'workspace.openRequested': { path: string }
  /** 更新包下载进度（0..100）。 */
  'update.progress': { percent: number; received: number; total: number }
}
