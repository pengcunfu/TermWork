import { defineStore } from 'pinia'
import { ElMessage, ElMessageBox } from 'element-plus'
import { rpc } from '@/bridge/rpc'
import { base64ToBytes } from '@/utils/base64'
import type { TerminalSessionInfo } from '@/bridge/contracts'
import { isClaudeCommand } from '@/utils/claude'
import { isCodexCommand } from '@/utils/codex'
import { useWorkspacesStore } from './workspaces'
import { useLayoutStore } from './layout'
import { useTerminalHistoryStore, type TerminalHistoryEntry } from './terminalHistory'

export type ClaudeState = 'running' | 'attention' | 'done'

export interface PaneLeaf {
  type: 'leaf'
  id: string
  /** 命令历史归属标识：窗格创建时生成，重启应用/重启终端后沿用。 */
  historyId: string
  sessionId?: string
  shellId?: string
  command?: string
  title?: string
  /** Claude Code 真实会话 id：由 hooks 上报后记录，恢复/重启都用 --resume 接回。 */
  claudeSessionId?: string
  /** Codex 真实会话 id：由 hooks 上报后记录，恢复/重启都用 codex resume 接回。 */
  codexSessionId?: string
  /** 从 session.json 恢复的终端（用于旧会话没有 id 时退化为 --continue / resume --last）。 */
  restored?: boolean
  /** Claude Code 运行状态：由 hooks 上报，非 Claude 终端为空。 */
  claudeState?: ClaudeState
  claudeMessage?: string
  claudeUpdatedAt?: number
  /** Codex 运行状态：由 hooks 上报，非 Codex 终端为空。 */
  codexState?: ClaudeState
  codexMessage?: string
  codexUpdatedAt?: number
  status: 'pending' | 'running' | 'exited' | 'error'
  exitCode?: number
  error?: string
}

export interface PaneSplit {
  type: 'split'
  id: string
  dir: 'row' | 'col'
  ratio: number
  first: PaneNode
  second: PaneNode
}

export type PaneNode = PaneLeaf | PaneSplit

export interface TerminalTab {
  id: string
  title: string
  root: PaneNode
  /** 最后一次被查看的时间（毫秒时间戳），空闲回收据此判断。 */
  lastActiveAt: number
}

export interface WorkspaceTerminals {
  tabs: TerminalTab[]
  activeTabId: string
  /** 是否已初始化过终端：用户主动关闭所有窗格后仍保持 true，避免再次自动启动。 */
  started: boolean
}

export interface SerializedLeaf {
  type: 'leaf'
  historyId?: string
  shellId?: string
  command?: string
  title?: string
  claudeSessionId?: string
  codexSessionId?: string
}
export interface SerializedSplit {
  type: 'split'
  dir: 'row' | 'col'
  ratio: number
  first: SerializedNode
  second: SerializedNode
}
export type SerializedNode = SerializedLeaf | SerializedSplit

export interface SerializedTab {
  id: string
  title: string
  root: SerializedNode
}

export interface SerializedWorkspaceTerminals {
  tabs: SerializedTab[]
  activeTabId: string
}

// 输出分发：TerminalPane 挂载后注册 writer，未注册前的数据先缓存
const writers = new Map<string, (bytes: Uint8Array) => void>()
const pendingData = new Map<string, Uint8Array[]>()
let runningRefreshInFlight = false

export function registerTerminalWriter(sessionId: string, writer: (bytes: Uint8Array) => void): () => void {
  writers.set(sessionId, writer)
  const pending = pendingData.get(sessionId)
  if (pending) {
    pendingData.delete(sessionId)
    for (const chunk of pending) writer(chunk)
  }
  return () => {
    if (writers.get(sessionId) === writer) writers.delete(sessionId)
  }
}

// 窗格输入分发：外部拖入文件时宿主只知道鼠标坐标，页面定位到窗格后通过这里把文本交给对应终端
const paneInputHandlers = new Map<string, (text: string) => void>()

export function registerPaneInput(paneId: string, handler: (text: string) => void): () => void {
  paneInputHandlers.set(paneId, handler)
  return () => {
    if (paneInputHandlers.get(paneId) === handler) paneInputHandlers.delete(paneId)
  }
}

export function insertPaneText(paneId: string, text: string): boolean {
  const handler = paneInputHandlers.get(paneId)
  if (!handler || !text) return false
  handler(text)
  return true
}

function newId(): string {
  return Math.random().toString(36).slice(2, 10) + Date.now().toString(36).slice(-4)
}

function makeLeaf(opts?: {
  shellId?: string
  command?: string
  title?: string
  claudeSessionId?: string
  codexSessionId?: string
  restored?: boolean
  historyId?: string
}): PaneLeaf {
  return {
    type: 'leaf',
    id: newId(),
    historyId: opts?.historyId ?? newId(),
    shellId: opts?.shellId,
    command: opts?.command,
    title: opts?.title,
    claudeSessionId: opts?.claudeSessionId,
    codexSessionId: opts?.codexSessionId,
    restored: opts?.restored,
    status: 'pending',
  }
}

function walkLeaves(node: PaneNode, visit: (leaf: PaneLeaf) => void) {
  if (node.type === 'leaf') visit(node)
  else {
    walkLeaves(node.first, visit)
    walkLeaves(node.second, visit)
  }
}

function countLeaves(node: PaneNode): number {
  if (node.type === 'leaf') return 1
  return countLeaves(node.first) + countLeaves(node.second)
}

function findLeafIdBySession(node: PaneNode, sessionId: string): string | null {
  if (node.type === 'leaf') return node.sessionId === sessionId ? node.id : null
  return findLeafIdBySession(node.first, sessionId) ?? findLeafIdBySession(node.second, sessionId)
}

/** 汇总一个节点（标签 / 工作空间）的 Claude 状态，优先级：需要确认 > 运行中 > 已完成。 */
function nodeState(stateOf: (leaf: PaneLeaf) => ClaudeState | undefined, node: PaneNode | undefined): ClaudeState | undefined {
  if (!node) return undefined
  let result: ClaudeState | undefined
  walkLeaves(node, (leaf) => {
    const state = stateOf(leaf)
    if (!state) return
    if (state === 'attention') result = 'attention'
    else if (state === 'running' && result !== 'attention') result = 'running'
    else if (!result) result = 'done'
  })
  return result
}

export function claudeStateOfNode(node: PaneNode | undefined): ClaudeState | undefined {
  return nodeState((leaf) => leaf.claudeState, node)
}

/** 汇总一个节点（标签 / 工作空间）的 Codex 状态，优先级同 Claude。 */
export function codexStateOfNode(node: PaneNode | undefined): ClaudeState | undefined {
  return nodeState((leaf) => leaf.codexState, node)
}

export type AgentKind = 'claude' | 'codex'

/** 单个窗格对应的 AI 助手类型：启动命令是 claude / codex，或 hooks 已上报过对应会话。 */
function leafAgentKind(leaf: PaneLeaf): AgentKind | undefined {
  if (isClaudeCommand(leaf.command)) return 'claude'
  if (isCodexCommand(leaf.command)) return 'codex'
  if (leaf.claudeSessionId || leaf.claudeState) return 'claude'
  if (leaf.codexSessionId || leaf.codexState) return 'codex'
  return undefined
}

function leafAgentRank(leaf: PaneLeaf): number {
  const state = leaf.codexState ?? leaf.claudeState
  if (state === 'attention') return 3
  if (state === 'running') return 2
  if (state === 'done') return 1
  return 0
}

/**
 * 汇总一个节点（标签 / 工作空间）正在运行的 AI 助手类型。
 * 分屏里同时存在 Claude 与 Codex 时取状态更活跃、更新时间更晚的那个。
 */
export function agentKindOfNode(node: PaneNode | undefined): AgentKind | undefined {
  if (!node) return undefined
  let result: AgentKind | undefined
  let bestRank = -1
  let bestTime = -1
  walkLeaves(node, (leaf) => {
    const kind = leafAgentKind(leaf)
    if (!kind) return
    const rank = leafAgentRank(leaf)
    const time = (kind === 'claude' ? leaf.claudeUpdatedAt : leaf.codexUpdatedAt) ?? 0
    if (rank > bestRank || (rank === bestRank && time >= bestTime)) {
      result = kind
      bestRank = rank
      bestTime = time
    }
  })
  return result
}

function serializeNode(node: PaneNode): SerializedNode {
  if (node.type === 'leaf') {
    return {
      type: 'leaf',
      historyId: node.historyId,
      shellId: node.shellId,
      command: node.command,
      title: node.title,
      claudeSessionId: node.claudeSessionId,
      codexSessionId: node.codexSessionId,
    }
  }
  return {
    type: 'split',
    dir: node.dir,
    ratio: node.ratio,
    first: serializeNode(node.first),
    second: serializeNode(node.second),
  }
}

function deserializeNode(node: SerializedNode): PaneNode {
  if (node.type === 'leaf') {
    // 应用重启后不恢复普通命令行：避免 make 目标、启动命令等被再次执行。
    // Claude / Codex 终端例外：保留命令以便用 --resume / resume 接回原会话，不会重复执行；
    // 用户手输 claude / codex 的普通终端只要记录过真实会话 id，也按对应终端恢复。
    const commandIsClaude = isClaudeCommand(node.command)
    const commandIsCodex = isCodexCommand(node.command)
    const isClaude = commandIsClaude || (!commandIsCodex && !!node.claudeSessionId)
    const isCodex = commandIsCodex || (!commandIsClaude && !isClaude && !!node.codexSessionId)
    const command = isClaude
      ? commandIsClaude
        ? node.command
        : 'claude'
      : isCodex
        ? commandIsCodex
          ? node.command
          : 'codex'
        : undefined
    return makeLeaf({
      shellId: node.shellId,
      command,
      title: node.title,
      claudeSessionId: isClaude ? node.claudeSessionId : undefined,
      codexSessionId: isCodex ? node.codexSessionId : undefined,
      restored: true,
      historyId: typeof node.historyId === 'string' && node.historyId ? node.historyId : undefined,
    })
  }
  return {
    type: 'split',
    id: newId(),
    dir: node.dir === 'col' ? 'col' : 'row',
    ratio: typeof node.ratio === 'number' ? Math.min(0.9, Math.max(0.1, node.ratio)) : 0.5,
    first: deserializeNode(node.first),
    second: deserializeNode(node.second),
  }
}

/**
 * 窗格是否由 AI 助手 hooks 接管状态：hooks 上报过状态或时间戳，说明当前运行着 Claude / Codex。
 * 助手进程在等待输入时也会一直存活（后端探测到的子进程数为 2），因此这类窗格不能再用
 * 后端 busy 判断是否在跑任务，否则回答结束后关闭终端仍会误报「正在运行」。
 */
function leafManagedByAgent(leaf: PaneLeaf): boolean {
  return (
    leaf.claudeState !== undefined ||
    leaf.claudeUpdatedAt !== undefined ||
    leaf.codexState !== undefined ||
    leaf.codexUpdatedAt !== undefined
  )
}

/**
 * 窗格是否正在运行任务：Claude / Codex 处于运行中 / 待确认状态；普通终端以
 * 后端探测到的子进程为准；已由 hooks 接管且处于空闲（已完成 / 已确认 / 等待输入）的助手窗格不算。
 * 仅停在 shell 提示符的空闲终端不算正在运行。
 */
function leafIsActive(leaf: PaneLeaf, busySessions: Record<string, boolean>): boolean {
  if (
    leaf.claudeState === 'running' ||
    leaf.claudeState === 'attention' ||
    leaf.codexState === 'running' ||
    leaf.codexState === 'attention'
  ) {
    return true
  }
  if (leafManagedByAgent(leaf)) return false
  return leaf.status === 'running' && !!leaf.sessionId && !!busySessions[leaf.sessionId]
}

function collectActivePanes(node: PaneNode, busySessions: Record<string, boolean>, out: string[]) {
  walkLeaves(node, (leaf) => {
    if (leafIsActive(leaf, busySessions)) out.push(leaf.title || leaf.command || '终端')
  })
}

/** 关闭前确认：有正在运行任务的终端时弹窗提示，用户取消则返回 false。 */
async function confirmCloseActive(names: string[]): Promise<boolean> {
  if (names.length === 0) return true
  const message =
    names.length === 1
      ? `终端「${names[0]}」正在运行，关闭后将终止其中的任务，确定要关闭吗？`
      : `以下 ${names.length} 个终端正在运行，关闭后将终止其中的任务，确定要关闭吗？\n${names.map((n) => `· ${n}`).join('\n')}`
  try {
    await ElMessageBox.confirm(message, '关闭运行中的终端', {
      confirmButtonText: '仍然关闭',
      cancelButtonText: '取消',
      type: 'warning',
      customStyle: { whiteSpace: 'pre-line' },
    })
    return true
  } catch {
    return false
  }
}

function disposeTabSessions(tab: TerminalTab) {
  walkLeaves(tab.root, (leaf) => {
    if (leaf.sessionId) {
      pendingData.delete(leaf.sessionId)
      void rpc.invoke('terminal.close', { sessionId: leaf.sessionId }).catch(() => {})
    }
  })
}

function cloneNode(node: PaneNode): PaneNode {
  if (node.type === 'leaf') {
    return makeLeaf({ shellId: node.shellId, command: node.command, title: node.title })
  }
  return {
    type: 'split',
    id: newId(),
    dir: node.dir,
    ratio: node.ratio,
    first: cloneNode(node.first),
    second: cloneNode(node.second),
  }
}

export const useTerminalsStore = defineStore('terminals', {
  state: () => ({
    byWorkspace: {} as Record<string, WorkspaceTerminals>,
    mounted: [] as string[],
    focusedPane: {} as Record<string, string>,
    /** 正在执行命令/任务的终端会话：sessionId -> busy（由后端作业对象子进程探测）。 */
    busySessions: {} as Record<string, boolean>,
    /** 外部文件拖拽悬停的终端窗格 id（空字符串表示未悬停在终端上）。 */
    externalDragPaneId: '',
    eventsBound: false,
  }),
  getters: {
    workspaceClaudeState: (state) => (wsId: string): ClaudeState | undefined => {
      const ws = state.byWorkspace[wsId]
      if (!ws) return undefined
      let result: ClaudeState | undefined
      for (const tab of ws.tabs) {
        const tabState = claudeStateOfNode(tab.root)
        if (tabState === 'attention') return 'attention'
        if (tabState === 'running') result = 'running'
        else if (tabState === 'done' && !result) result = 'done'
      }
      return result
    },
    workspaceCodexState: (state) => (wsId: string): ClaudeState | undefined => {
      const ws = state.byWorkspace[wsId]
      if (!ws) return undefined
      let result: ClaudeState | undefined
      for (const tab of ws.tabs) {
        const tabState = codexStateOfNode(tab.root)
        if (tabState === 'attention') return 'attention'
        if (tabState === 'running') result = 'running'
        else if (tabState === 'done' && !result) result = 'done'
      }
      return result
    },
    /** 所有工作空间中有任务正在运行的终端窗格数量。 */
    runningCount: (state) => {
      let count = 0
      for (const ws of Object.values(state.byWorkspace)) {
        for (const tab of ws.tabs) {
          walkLeaves(tab.root, (leaf) => {
            if (leaf.status === 'running' && leaf.sessionId && state.busySessions[leaf.sessionId]) count++
          })
        }
      }
      return count
    },
  },
  actions: {
    /** 拉取后端终端会话状态，更新“有任务运行中”标记。 */
    async refreshRunningTasks() {
      if (runningRefreshInFlight) return
      runningRefreshInFlight = true
      try {
        const res = await rpc.invoke('terminal.list')
        const next: Record<string, boolean> = {}
        for (const session of res.sessions) {
          if (!session.exited && session.busy) next[session.sessionId] = true
        }
        this.busySessions = next
      } catch {
        // 短暂 RPC 失败时保留上次结果
      } finally {
        runningRefreshInFlight = false
      }
    },

    bindEvents() {
      if (this.eventsBound) return
      this.eventsBound = true
      rpc.on('terminal.data', ({ sessionId, data }) => {
        const bytes = base64ToBytes(data)
        const writer = writers.get(sessionId)
        if (writer) writer(bytes)
        else {
          const list = pendingData.get(sessionId) ?? []
          list.push(bytes)
          pendingData.set(sessionId, list)
        }
      })
      rpc.on('terminal.exit', ({ sessionId, exitCode }) => {
        this.markExited(sessionId, exitCode)
      })
      rpc.on('claude.status', ({ sessionId, state, message, notificationType, timestamp, claudeSessionId }) => {
        this.applyClaudeStatus(sessionId, state, message, notificationType, timestamp, claudeSessionId)
      })
      rpc.on('codex.status', ({ sessionId, state, message, notificationType, timestamp, codexSessionId }) => {
        this.applyCodexStatus(sessionId, state, message, notificationType, timestamp, codexSessionId)
      })
    },

    applyClaudeStatus(
      sessionId: string,
      state: 'running' | 'attention' | 'done' | 'clear' | 'session',
      message?: string,
      notificationType?: string,
      timestamp?: number,
      claudeSessionId?: string,
    ) {
      let targetWs = ''
      let targetTab: TerminalTab | undefined
      let targetLeaf: PaneLeaf | undefined
      for (const [wsId, ws] of Object.entries(this.byWorkspace)) {
        for (const tab of ws.tabs) {
          walkLeaves(tab.root, (leaf) => {
            if (leaf.sessionId === sessionId) {
              targetWs = wsId
              targetTab = tab
              targetLeaf = leaf
            }
          })
        }
      }
      if (!targetLeaf) return
      // 真实会话 id 由 Claude hooks 上报（SessionStart 等事件都会携带），优先于时间戳校验绑定
      if (claudeSessionId && targetLeaf.claudeSessionId !== claudeSessionId) {
        targetLeaf.claudeSessionId = claudeSessionId
        targetLeaf.codexSessionId = undefined
        targetLeaf.codexState = undefined
        targetLeaf.codexMessage = undefined
        targetLeaf.codexUpdatedAt = undefined
      }
      // SessionStart 仅用于绑定会话 id，不改变运行状态；记录时间戳表示该窗格已由 hooks 接管（等待输入）
      if (state === 'session') {
        if (timestamp && (!targetLeaf.claudeUpdatedAt || timestamp > targetLeaf.claudeUpdatedAt)) {
          targetLeaf.claudeUpdatedAt = timestamp
        }
        return
      }
      targetLeaf.codexState = undefined
      targetLeaf.codexMessage = undefined
      // 异步 hook 的落盘顺序可能与事件顺序不一致，按时间戳丢弃过期事件
      if (timestamp && targetLeaf.claudeUpdatedAt && timestamp < targetLeaf.claudeUpdatedAt) return
      if (timestamp) targetLeaf.claudeUpdatedAt = timestamp
      if (state === 'clear') {
        targetLeaf.claudeState = undefined
        targetLeaf.claudeMessage = undefined
        // 助手进程已退出，交还给后端子进程探测（此时终端里再跑长命令仍会提示）
        targetLeaf.claudeUpdatedAt = undefined
        return
      }
      const previous = targetLeaf.claudeState
      const displayMessage =
        state === 'attention' && notificationType === 'permission_request' && message
          ? `请求使用工具：${message}`
          : message
      targetLeaf.claudeState = state
      targetLeaf.claudeMessage = state === 'running' ? undefined : displayMessage || undefined
      if (state === 'running' || previous === state) return

      // 用户当前看不到该终端时才做外部提醒（任务栏闪烁 / 提示音 / 通知）
      const workspaces = useWorkspacesStore()
      const visible =
        targetWs === workspaces.activeId &&
        this.activeTab(targetWs)?.id === targetTab?.id &&
        document.hasFocus()
      if (visible) return

      const ws = workspaces.workspaces.find((w) => w.id === targetWs)
      const paneName = targetLeaf.title || targetLeaf.command || 'Claude'
      const title = state === 'attention' ? 'Claude Code 需要确认' : 'Claude Code 运行完成'
      const body = displayMessage
        ? `${paneName}：${displayMessage}`
        : `${ws?.name ? `${ws.name} · ` : ''}${paneName}`
      void rpc.invoke('window.notify', { kind: state, title, body, sessionId }).catch(() => {})
    },

    applyCodexStatus(
      sessionId: string,
      state: 'running' | 'attention' | 'done' | 'clear' | 'session',
      message?: string,
      notificationType?: string,
      timestamp?: number,
      codexSessionId?: string,
    ) {
      let targetWs = ''
      let targetTab: TerminalTab | undefined
      let targetLeaf: PaneLeaf | undefined
      for (const [wsId, ws] of Object.entries(this.byWorkspace)) {
        for (const tab of ws.tabs) {
          walkLeaves(tab.root, (leaf) => {
            if (leaf.sessionId === sessionId) {
              targetWs = wsId
              targetTab = tab
              targetLeaf = leaf
            }
          })
        }
      }
      if (!targetLeaf) return
      // 真实会话 id 由 Codex hooks 上报，优先于时间戳校验绑定
      if (codexSessionId && targetLeaf.codexSessionId !== codexSessionId) {
        targetLeaf.codexSessionId = codexSessionId
        targetLeaf.claudeSessionId = undefined
        targetLeaf.claudeState = undefined
        targetLeaf.claudeMessage = undefined
        targetLeaf.claudeUpdatedAt = undefined
      }
      if (state === 'session') {
        if (timestamp && (!targetLeaf.codexUpdatedAt || timestamp > targetLeaf.codexUpdatedAt)) {
          targetLeaf.codexUpdatedAt = timestamp
        }
        return
      }
      targetLeaf.claudeState = undefined
      targetLeaf.claudeMessage = undefined
      if (timestamp && targetLeaf.codexUpdatedAt && timestamp < targetLeaf.codexUpdatedAt) return
      if (timestamp) targetLeaf.codexUpdatedAt = timestamp
      if (state === 'clear') {
        targetLeaf.codexState = undefined
        targetLeaf.codexMessage = undefined
        // 助手进程已退出，交还给后端子进程探测
        targetLeaf.codexUpdatedAt = undefined
        return
      }
      const previous = targetLeaf.codexState
      const displayMessage =
        state === 'attention' && notificationType === 'permission_request' && message
          ? `请求使用工具：${message}`
          : message
      targetLeaf.codexState = state
      targetLeaf.codexMessage = state === 'running' ? undefined : displayMessage || undefined
      if (state === 'running' || previous === state) return

      const workspaces = useWorkspacesStore()
      const visible =
        targetWs === workspaces.activeId &&
        this.activeTab(targetWs)?.id === targetTab?.id &&
        document.hasFocus()
      if (visible) return

      const ws = workspaces.workspaces.find((w) => w.id === targetWs)
      const paneName = targetLeaf.title || targetLeaf.command || 'Codex'
      const title = state === 'attention' ? 'Codex 需要确认' : 'Codex 运行完成'
      const body = displayMessage
        ? `${paneName}：${displayMessage}`
        : `${ws?.name ? `${ws.name} · ` : ''}${paneName}`
      void rpc.invoke('window.notify', { kind: state, title, body, sessionId }).catch(() => {})
    },

    /** 按终端会话 id 定位所在的窗格，供系统通知点击后跳转。 */
    locateSession(sessionId: string): { wsId: string; tabId: string; paneId: string } | null {
      for (const [wsId, ws] of Object.entries(this.byWorkspace)) {
        for (const tab of ws.tabs) {
          const paneId = findLeafIdBySession(tab.root, sessionId)
          if (paneId) return { wsId, tabId: tab.id, paneId }
        }
      }
      return null
    },

    acknowledgePane(paneId: string) {
      for (const ws of Object.values(this.byWorkspace)) {
        for (const tab of ws.tabs) {
          walkLeaves(tab.root, (leaf) => {
            if (leaf.id === paneId && (leaf.claudeState === 'attention' || leaf.claudeState === 'done')) {
              leaf.claudeState = undefined
              leaf.claudeMessage = undefined
            }
            if (leaf.id === paneId && (leaf.codexState === 'attention' || leaf.codexState === 'done')) {
              leaf.codexState = undefined
              leaf.codexMessage = undefined
            }
          })
        }
      }
    },

    acknowledgeVisible(wsId: string) {
      const tab = this.activeTab(wsId)
      if (!tab) return
      walkLeaves(tab.root, (leaf) => {
        if (leaf.claudeState === 'attention' || leaf.claudeState === 'done') {
          leaf.claudeState = undefined
          leaf.claudeMessage = undefined
        }
        if (leaf.codexState === 'attention' || leaf.codexState === 'done') {
          leaf.codexState = undefined
          leaf.codexMessage = undefined
        }
      })
    },

    ensure(wsId: string): WorkspaceTerminals {
      if (!this.byWorkspace[wsId]) {
        this.byWorkspace[wsId] = { tabs: [], activeTabId: '', started: false }
      }
      return this.byWorkspace[wsId]
    },

    activeTab(wsId: string): TerminalTab | undefined {
      const state = this.byWorkspace[wsId]
      if (!state) return undefined
      return state.tabs.find((t) => t.id === state.activeTabId) ?? state.tabs[0]
    },

    firstLeafId(wsId: string): string {
      const tab = this.activeTab(wsId)
      if (!tab) return ''
      const find = (node: PaneNode): string => (node.type === 'leaf' ? node.id : find(node.first) || find(node.second))
      return find(tab.root)
    },

    setFocusedPane(wsId: string, paneId: string) {
      this.focusedPane[wsId] = paneId
    },

    createTab(wsId: string, opts?: { shellId?: string; command?: string; title?: string }): string {
      const state = this.ensure(wsId)
      state.started = true
      const leaf = makeLeaf(opts)
      const title = opts?.title || (opts?.command ? opts.command.split(/\s+/)[0] : '终端')
      const tab: TerminalTab = { id: newId(), title, root: leaf, lastActiveAt: Date.now() }
      state.tabs.push(tab)
      state.activeTabId = tab.id
      return tab.id
    },

    splitPane(wsId: string, paneId: string, dir: 'row' | 'col', opts?: { shellId?: string; command?: string; title?: string }): string {
      const state = this.byWorkspace[wsId]
      const tab = this.activeTab(wsId)
      if (!state || !tab) return ''
      let newLeafId = ''
      const replace = (node: PaneNode): PaneNode => {
        if (node.type === 'leaf') {
          if (node.id !== paneId) return node
          const leaf = makeLeaf(opts)
          newLeafId = leaf.id
          return { type: 'split', id: newId(), dir, ratio: 0.5, first: node, second: leaf }
        }
        node.first = replace(node.first)
        node.second = replace(node.second)
        return node
      }
      tab.root = replace(tab.root)
      return newLeafId
    },

    async closePane(wsId: string, paneId: string) {
      const state = this.byWorkspace[wsId]
      if (!state) return
      let targetTab: TerminalTab | undefined
      let targetLeaf: PaneLeaf | undefined
      for (const tab of state.tabs) {
        walkLeaves(tab.root, (leaf) => {
          if (leaf.id === paneId) {
            targetTab = tab
            targetLeaf = leaf
          }
        })
      }
      if (!targetTab || !targetLeaf) return
      const activeLeaf = targetLeaf
      await this.refreshRunningTasks()
      const names: string[] = []
      if (leafIsActive(activeLeaf, this.busySessions)) names.push(activeLeaf.title || activeLeaf.command || '终端')
      if (!(await confirmCloseActive(names))) return
      if (this.byWorkspace[wsId] !== state) return
      const tab = targetTab
      let exists = false
      walkLeaves(tab.root, (leaf) => {
        if (leaf.id === paneId) exists = true
      })
      if (!exists) return
      let closingSession = ''
      walkLeaves(tab.root, (leaf) => {
        if (leaf.id === paneId && leaf.sessionId) closingSession = leaf.sessionId
      })
      if (closingSession) {
        pendingData.delete(closingSession)
        void rpc.invoke('terminal.close', { sessionId: closingSession }).catch(() => {})
      }
      const remove = (node: PaneNode): PaneNode | null => {
        if (node.type === 'leaf') return node.id === paneId ? null : node
        const first = remove(node.first)
        const second = remove(node.second)
        if (first === null && second === null) return null
        if (first === null) return second
        if (second === null) return first
        node.first = first
        node.second = second
        return node
      }
      const newRoot = remove(tab.root)
      if (newRoot === null) this.applyCloseTabs(wsId, [tab.id])
      else tab.root = newRoot
    },

    async closeTab(wsId: string, tabId: string): Promise<boolean> {
      return this.closeTabs(wsId, [tabId])
    },

    /** 标签下是否有正在运行任务的窗格（供界面判断能否一键关闭空闲标签）。 */
    isTabActive(wsId: string, tabId: string): boolean {
      const state = this.byWorkspace[wsId]
      const tab = state?.tabs.find((t) => t.id === tabId)
      if (!tab) return false
      let active = false
      walkLeaves(tab.root, (leaf) => {
        if (leafIsActive(leaf, this.busySessions)) active = true
      })
      return active
    },

    /** 关闭没有任务在运行的标签（不弹确认，正在运行的标签保留），返回关闭的标签数量。 */
    async closeIdleTabs(wsId: string): Promise<number> {
      if (!this.byWorkspace[wsId]) return 0
      // 先刷新一次子进程状态，避免刚启动的命令被当成空闲误关
      await this.refreshRunningTasks()
      const state = this.byWorkspace[wsId]
      if (!state) return 0
      const ids = state.tabs
        .filter((tab) => {
          let active = false
          walkLeaves(tab.root, (leaf) => {
            if (leafIsActive(leaf, this.busySessions)) active = true
          })
          return !active
        })
        .map((t) => t.id)
      if (ids.length === 0) return 0
      this.applyCloseTabs(wsId, ids)
      return ids.length
    },

    async closeTabs(wsId: string, tabIds: string[]): Promise<boolean> {
      const state = this.byWorkspace[wsId]
      if (!state) return false
      const removing = new Set(tabIds)
      if (removing.size === 0) return false
      await this.refreshRunningTasks()
      const activeNames: string[] = []
      for (const tab of state.tabs) {
        if (removing.has(tab.id)) collectActivePanes(tab.root, this.busySessions, activeNames)
      }
      if (!(await confirmCloseActive(activeNames))) return false
      if (this.byWorkspace[wsId] !== state) return false
      this.applyCloseTabs(wsId, tabIds)
      return true
    },

    /** 实际移除标签并关闭会话（不做运行确认，确认由调用方完成）。 */
    applyCloseTabs(wsId: string, tabIds: string[]) {
      const state = this.byWorkspace[wsId]
      if (!state) return
      const removing = new Set(tabIds)
      if (removing.size === 0) return
      const activeIndex = state.tabs.findIndex((t) => t.id === state.activeTabId)
      const activeRemoved = removing.has(state.activeTabId)
      for (const tab of state.tabs) {
        if (removing.has(tab.id)) disposeTabSessions(tab)
      }
      state.tabs = state.tabs.filter((t) => !removing.has(t.id))
      if (activeRemoved || !state.tabs.some((t) => t.id === state.activeTabId)) {
        const next = state.tabs[Math.min(Math.max(activeIndex, 0), state.tabs.length - 1)]
        state.activeTabId = next?.id ?? ''
      }
    },

    async closeOtherTabs(wsId: string, tabId: string) {
      const state = this.byWorkspace[wsId]
      if (!state) return
      const closed = await this.closeTabs(
        wsId,
        state.tabs.filter((t) => t.id !== tabId).map((t) => t.id),
      )
      if (closed && state.tabs.some((t) => t.id === tabId)) state.activeTabId = tabId
    },

    async closeTabsToRight(wsId: string, tabId: string) {
      const state = this.byWorkspace[wsId]
      if (!state) return
      const index = state.tabs.findIndex((t) => t.id === tabId)
      if (index < 0) return
      const ids = state.tabs.slice(index + 1).map((t) => t.id)
      const closed = await this.closeTabs(wsId, ids)
      if (closed && state.tabs.some((t) => t.id === tabId)) state.activeTabId = tabId
    },

    async closeTabsToLeft(wsId: string, tabId: string) {
      const state = this.byWorkspace[wsId]
      if (!state) return
      const index = state.tabs.findIndex((t) => t.id === tabId)
      if (index < 0) return
      const ids = state.tabs.slice(0, index).map((t) => t.id)
      const closed = await this.closeTabs(wsId, ids)
      if (closed && state.tabs.some((t) => t.id === tabId)) state.activeTabId = tabId
    },

    async closeAllTabs(wsId: string) {
      const state = this.byWorkspace[wsId]
      if (!state) return
      const closed = await this.closeTabs(
        wsId,
        state.tabs.map((t) => t.id),
      )
      if (closed) state.activeTabId = ''
    },

    /** 复制标签：按同样的分屏结构与启动命令新建一个标签，放在原标签右侧。 */
    duplicateTab(wsId: string, tabId: string): string {
      const state = this.byWorkspace[wsId]
      if (!state) return ''
      const index = state.tabs.findIndex((t) => t.id === tabId)
      if (index < 0) return ''
      const source = state.tabs[index]
      const tab: TerminalTab = {
        id: newId(),
        title: source.title,
        root: cloneNode(source.root),
        lastActiveAt: Date.now(),
      }
      state.tabs.splice(index + 1, 0, tab)
      state.activeTabId = tab.id
      return tab.id
    },

    /** 把标签移动到指定下标（下标按移除后的数组计算）。 */
    moveTab(wsId: string, tabId: string, toIndex: number) {
      const state = this.byWorkspace[wsId]
      if (!state) return
      const from = state.tabs.findIndex((t) => t.id === tabId)
      if (from < 0) return
      const [tab] = state.tabs.splice(from, 1)
      const target = Math.max(0, Math.min(state.tabs.length, toIndex))
      state.tabs.splice(target, 0, tab)
    },

    setActiveTab(wsId: string, tabId: string) {
      const state = this.byWorkspace[wsId]
      if (state) {
        state.activeTabId = tabId
        const tab = state.tabs.find((t) => t.id === tabId)
        if (tab) tab.lastActiveAt = Date.now()
      }
    },

    /** 刷新标签的最后查看时间（标签可见 / 被点击时调用）。 */
    touchTab(wsId: string, tabId: string) {
      const tab = this.byWorkspace[wsId]?.tabs.find((t) => t.id === tabId)
      if (tab) tab.lastActiveAt = Date.now()
    },

    /** 刷新工作空间当前标签的最后查看时间（切换工作空间、停留查看时调用）。 */
    touchActiveTab(wsId: string) {
      const tab = this.activeTab(wsId)
      if (tab) tab.lastActiveAt = Date.now()
    },

    renameTab(wsId: string, tabId: string, title: string) {
      const state = this.byWorkspace[wsId]
      const tab = state?.tabs.find((t) => t.id === tabId)
      if (tab && title.trim()) tab.title = title.trim()
    },

    renamePane(wsId: string, paneId: string, title: string) {
      const state = this.byWorkspace[wsId]
      const trimmed = title.trim()
      if (!state || !trimmed) return
      for (const tab of state.tabs) {
        walkLeaves(tab.root, (leaf) => {
          if (leaf.id === paneId) leaf.title = trimmed
        })
      }
    },

    setRatio(wsId: string, splitId: string, ratio: number) {
      const state = this.byWorkspace[wsId]
      if (!state) return
      const clamped = Math.min(0.9, Math.max(0.1, ratio))
      const visit = (node: PaneNode) => {
        if (node.type === 'split') {
          if (node.id === splitId) node.ratio = clamped
          else {
            visit(node.first)
            visit(node.second)
          }
        }
      }
      for (const tab of state.tabs) visit(tab.root)
    },

    setSession(paneId: string, info: TerminalSessionInfo) {
      for (const ws of Object.values(this.byWorkspace)) {
        for (const tab of ws.tabs) {
          walkLeaves(tab.root, (leaf) => {
            if (leaf.id === paneId) {
              leaf.sessionId = info.sessionId
              leaf.shellId = info.shellId
              leaf.status = info.exited ? 'exited' : 'running'
              leaf.exitCode = info.exitCode
              leaf.error = undefined
              leaf.claudeState = undefined
              leaf.claudeMessage = undefined
              leaf.claudeUpdatedAt = undefined
              leaf.codexState = undefined
              leaf.codexMessage = undefined
              leaf.codexUpdatedAt = undefined
              if (!leaf.title) leaf.title = info.title
            }
          })
        }
      }
    },

    setPaneError(paneId: string, message: string) {
      for (const ws of Object.values(this.byWorkspace)) {
        for (const tab of ws.tabs) {
          walkLeaves(tab.root, (leaf) => {
            if (leaf.id === paneId) {
              leaf.status = 'error'
              leaf.error = message
            }
          })
        }
      }
    },

    restartPane(wsId: string, paneId: string) {
      const state = this.byWorkspace[wsId]
      if (!state) return
      for (const tab of state.tabs) {
        walkLeaves(tab.root, (leaf) => {
          if (leaf.id === paneId) {
            if (leaf.sessionId) {
              pendingData.delete(leaf.sessionId)
              void rpc.invoke('terminal.close', { sessionId: leaf.sessionId }).catch(() => {})
            }
            leaf.sessionId = undefined
            leaf.status = 'pending'
            leaf.exitCode = undefined
            leaf.error = undefined
            leaf.claudeState = undefined
            leaf.claudeMessage = undefined
            leaf.claudeUpdatedAt = undefined
            leaf.codexState = undefined
            leaf.codexMessage = undefined
            leaf.codexUpdatedAt = undefined
          }
        })
      }
    },

    markExited(sessionId: string, exitCode: number) {
      for (const ws of Object.values(this.byWorkspace)) {
        for (const tab of ws.tabs) {
          walkLeaves(tab.root, (leaf) => {
            if (leaf.sessionId === sessionId) {
              leaf.status = 'exited'
              leaf.exitCode = exitCode
              leaf.claudeState = undefined
              leaf.claudeMessage = undefined
              leaf.claudeUpdatedAt = undefined
              leaf.codexState = undefined
              leaf.codexMessage = undefined
              leaf.codexUpdatedAt = undefined
            }
          })
        }
      }
    },

    mountWorkspace(wsId: string) {
      if (!this.mounted.includes(wsId)) this.mounted.push(wsId)
    },

    /** 移除工作空间：关闭它的所有终端会话并从挂载列表移除。 */
    dropWorkspace(wsId: string) {
      const state = this.byWorkspace[wsId]
      if (state) {
        for (const tab of state.tabs) {
          walkLeaves(tab.root, (leaf) => {
            if (leaf.sessionId) {
              pendingData.delete(leaf.sessionId)
              void rpc.invoke('terminal.close', { sessionId: leaf.sessionId }).catch(() => {})
            }
          })
        }
      }
      delete this.byWorkspace[wsId]
      delete this.focusedPane[wsId]
      this.mounted = this.mounted.filter((id) => id !== wsId)
    },

    /** 当前可被立即回收的空闲标签数量（排除当前可见标签、有任务运行或仍在启动中的标签）。 */
    reclaimableTabCount(): number {
      const workspaces = useWorkspacesStore()
      let count = 0
      for (const [wsId, state] of Object.entries(this.byWorkspace)) {
        if (state.tabs.length === 0) continue
        const ws = workspaces.workspaces.find((w) => w.id === wsId)
        if (!ws || ws.isCategory) continue
        const visibleTabId = workspaces.activeId === wsId ? this.activeTab(wsId)?.id : undefined
        for (const tab of state.tabs) {
          if (tab.id === visibleTabId) continue
          let blocked = false
          walkLeaves(tab.root, (leaf) => {
            if (leaf.status === 'pending') blocked = true
            else if (leafIsActive(leaf, this.busySessions)) blocked = true
          })
          if (!blocked) count += 1
        }
      }
      return count
    },

    /** 在资源监控面板中手动回收空闲终端（不看自动回收开关与超时时间）。 */
    async reclaimIdleTabsNow(): Promise<number> {
      return this.reclaimTabsInternal(null)
    },

    /**
     * 回收空闲终端：超过设定时间未被查看、且没有任何窗格在运行任务的标签会被关闭会话
     * 并移入「历史终端」，以释放 ConPTY 进程与 xterm 实例占用的内存。
     * 当前可见的标签、有任务运行的标签、仍在启动中的标签不会被回收。
     */
    async reclaimIdleTabs(): Promise<number> {
      const layout = useLayoutStore()
      if (!layout.autoReclaimTerminals) return 0
      return this.reclaimTabsInternal(layout.terminalReclaimMinutes * 60_000)
    },

    async reclaimTabsInternal(timeoutMs: number | null): Promise<number> {
      await this.refreshRunningTasks()
      const workspaces = useWorkspacesStore()
      const history = useTerminalHistoryStore()
      const now = Date.now()
      let reclaimed = 0
      for (const [wsId, state] of Object.entries(this.byWorkspace)) {
        if (state.tabs.length === 0) continue
        const ws = workspaces.workspaces.find((w) => w.id === wsId)
        if (!ws || ws.isCategory) continue
        const visibleTabId = workspaces.activeId === wsId ? this.activeTab(wsId)?.id : undefined
        const toReclaim: TerminalTab[] = []
        for (const tab of state.tabs) {
          if (tab.id === visibleTabId) continue
          if (timeoutMs !== null && now - (tab.lastActiveAt || 0) < timeoutMs) continue
          let blocked = false
          walkLeaves(tab.root, (leaf) => {
            if (leaf.status === 'pending') blocked = true
            else if (leafIsActive(leaf, this.busySessions)) blocked = true
          })
          if (!blocked) toReclaim.push(tab)
        }
        if (toReclaim.length === 0) continue
        const removing = new Set(toReclaim.map((tab) => tab.id))
        for (const tab of toReclaim) {
          const entry: TerminalHistoryEntry = {
            id: newId(),
            workspaceId: wsId,
            workspaceName: ws.name,
            title: tab.title || '终端',
            root: serializeNode(tab.root),
            paneCount: countLeaves(tab.root),
            agentKind: agentKindOfNode(tab.root),
            lastActiveAt: tab.lastActiveAt || now,
            reclaimedAt: now,
          }
          walkLeaves(tab.root, (leaf) => {
            if (!leaf.sessionId) return
            pendingData.delete(leaf.sessionId)
            void rpc.invoke('terminal.close', { sessionId: leaf.sessionId }).catch(() => {})
          })
          history.add(entry)
        }
        const activeIndex = state.tabs.findIndex((t) => t.id === state.activeTabId)
        const activeRemoved = removing.has(state.activeTabId)
        state.tabs = state.tabs.filter((t) => !removing.has(t.id))
        if (activeRemoved || !state.tabs.some((t) => t.id === state.activeTabId)) {
          const next = state.tabs[Math.min(Math.max(activeIndex, 0), state.tabs.length - 1)]
          state.activeTabId = next?.id ?? ''
        }
        // 整个工作空间的终端都被回收后，再次切换回来时按默认配置重新打开一个终端
        if (state.tabs.length === 0) state.started = false
        reclaimed += removing.size
      }
      if (reclaimed > 0) {
        ElMessage.info(`已回收 ${reclaimed} 个空闲终端，可在侧栏「历史终端」中恢复`)
      }
      return reclaimed
    },

    /** 从历史终端恢复一个标签：按原分屏结构与启动命令重建，Claude / Codex 自动接回原会话。 */
    restoreHistoryEntry(entry: TerminalHistoryEntry): string {
      const state = this.ensure(entry.workspaceId)
      state.started = true
      const root = deserializeNode(entry.root)
      const tab: TerminalTab = {
        id: newId(),
        title: entry.title || '终端',
        root,
        lastActiveAt: Date.now(),
      }
      state.tabs.push(tab)
      state.activeTabId = tab.id
      this.setFocusedPane(entry.workspaceId, this.firstLeafId(entry.workspaceId))
      return tab.id
    },

    serializeWorkspace(wsId: string): SerializedWorkspaceTerminals | undefined {
      const state = this.byWorkspace[wsId]
      if (!state || !state.started) return undefined
      // 已初始化但标签为空也要保存：表示用户已关闭该工作空间的窗格，下次启动不再自动打开
      return {
        tabs: state.tabs.map((t) => ({ id: t.id, title: t.title, root: serializeNode(t.root) })),
        activeTabId: state.activeTabId,
      }
    },

    restoreWorkspace(wsId: string, data: SerializedWorkspaceTerminals | undefined) {
      if (!data || !Array.isArray(data.tabs)) return
      const tabs: TerminalTab[] = []
      const now = Date.now()
      for (const tab of data.tabs) {
        try {
          tabs.push({
            id: tab.id || newId(),
            title: tab.title || '终端',
            root: deserializeNode(tab.root),
            lastActiveAt: now,
          })
        } catch {
          // 损坏的标签忽略
        }
      }
      this.byWorkspace[wsId] = {
        tabs,
        activeTabId: tabs.some((t) => t.id === data.activeTabId) ? data.activeTabId : (tabs[0]?.id ?? ''),
        started: true,
      }
    },
  },
})
