import { defineStore } from 'pinia'
import { rpc } from '@/bridge/rpc'
import type { ShellInfo, Workspace } from '@/bridge/contracts'

/** 按树的先序生成新列表，应用一次移动（与后端 WorkspaceService.Move 保持一致）。 */
export function applyTreeMove(
  list: Workspace[],
  id: string,
  parentId: string | null,
  beforeId: string | null,
): Workspace[] {
  const byId = new Map(list.map((w) => [w.id, { ...w }]))
  const item = byId.get(id)
  if (!item) return list

  const children = new Map<string, Workspace[]>()
  const sorted = [...byId.values()].sort((a, b) => a.order - b.order)
  for (const w of sorted) {
    if (w.id === id) continue
    const key = w.parentId && byId.has(w.parentId) && w.parentId !== w.id ? w.parentId : ''
    const bucket = children.get(key)
    if (bucket) bucket.push(w)
    else children.set(key, [w])
  }

  item.parentId = parentId || null
  const parentKey = parentId || ''
  const siblings = children.get(parentKey) ?? []
  let insertAt = siblings.length
  if (beforeId) {
    const idx = siblings.findIndex((w) => w.id === beforeId)
    if (idx >= 0) insertAt = idx
  }
  siblings.splice(insertAt, 0, item)
  children.set(parentKey, siblings)

  const flat: Workspace[] = []
  const visited = new Set<string>()
  const visit = (key: string) => {
    const bucket = children.get(key)
    if (!bucket) return
    for (const w of bucket) {
      if (visited.has(w.id)) continue
      visited.add(w.id)
      flat.push(w)
      visit(w.id)
    }
  }
  visit('')
  for (const w of byId.values()) {
    if (visited.add(w.id)) flat.push(w)
  }
  return flat.map((w, index) => ({ ...w, order: index }))
}

let pathStatusRefreshPromise: Promise<void> | null = null

export const useWorkspacesStore = defineStore('workspaces', {
  state: () => ({
    workspaces: [] as Workspace[],
    activeId: '',
    shells: [] as ShellInfo[],
    loaded: false,
    addingFromFolder: false,
    /** 各工作空间目录当前是否存在：workspaceId -> exists。 */
    pathExists: {} as Record<string, boolean>,
  }),
  getters: {
    active(state): Workspace | undefined {
      return state.workspaces.find((w) => w.id === state.activeId && !w.isCategory)
    },
    availableShells(state): ShellInfo[] {
      return state.shells.filter((s) => s.available)
    },
  },
  actions: {
    async load() {
      const res = await rpc.invoke('workspace.list')
      this.workspaces = res.workspaces
      this.shells = res.shells
      this.loaded = true
      if (!this.workspaces.some((w) => w.id === this.activeId && !w.isCategory)) {
        this.activeId = this.workspaces.find((w) => !w.isCategory)?.id ?? ''
      }
      await this.refreshPathStatus()
    },
    async reload() {
      const res = await rpc.invoke('workspace.list')
      this.workspaces = res.workspaces
      this.shells = res.shells
      await this.refreshPathStatus()
    },
    /** 刷新各工作空间目录是否存在，用于侧栏红点提示与启动前的路径检查。 */
    refreshPathStatus() {
      if (pathStatusRefreshPromise) return pathStatusRefreshPromise
      const task = (async () => {
        try {
          const res = await rpc.invoke('workspace.pathStatus')
          const next: Record<string, boolean> = {}
          for (const [id, exists] of Object.entries(res.paths ?? {})) next[id] = !!exists
          this.pathExists = next
        } catch {
          // 短暂 RPC 失败时保留上次结果
        } finally {
          pathStatusRefreshPromise = null
        }
      })()
      pathStatusRefreshPromise = task
      return task
    },
    async addFromFolder(parentId?: string | null): Promise<Workspace | null> {
      // 对话框打开期间忽略重复点击，避免关掉一个又弹出下一个
      if (this.addingFromFolder) return null
      this.addingFromFolder = true
      try {
        // 原生文件夹对话框是阻塞交互，用户可能停留任意长时间，不能走默认 RPC 超时
        const picked = await rpc.invoke('workspace.pickFolder', undefined, { timeoutMs: 0 })
        if (!picked.path) return null
        const ws = await rpc.invoke('workspace.add', {
          path: picked.path,
          parentId: parentId ?? null,
        })
        await this.reload()
        this.pathExists[ws.id] = true
        return ws
      } finally {
        this.addingFromFolder = false
      }
    },
    async addCategory(name: string, parentId?: string | null): Promise<Workspace> {
      const ws = await rpc.invoke('workspace.addCategory', { name, parentId: parentId ?? null })
      await this.reload()
      return ws
    },
    async addTemp(parentId?: string | null): Promise<Workspace> {
      const ws = await rpc.invoke('workspace.addTemp', { parentId: parentId ?? null })
      await this.reload()
      this.pathExists[ws.id] = true
      return ws
    },
    async update(
      id: string,
      patch: { name?: string; path?: string; color?: string; icon?: string; shellId?: string; startupCommand?: string },
    ) {
      const updated = await rpc.invoke('workspace.update', { id, ...patch })
      const index = this.workspaces.findIndex((w) => w.id === id)
      if (index >= 0) this.workspaces[index] = updated
      if (patch.path) this.pathExists[id] = true
      return updated
    },
    async move(id: string, parentId: string | null, beforeId?: string | null) {
      const res = await rpc.invoke('workspace.move', { id, parentId, beforeId: beforeId ?? null })
      this.workspaces = res.workspaces
      return res.workspaces
    },
    async remove(id: string): Promise<string[]> {
      const res = await rpc.invoke('workspace.remove', { id })
      await this.reload()
      const removedIds = res.removedIds?.length ? res.removedIds : [id]
      for (const removedId of removedIds) delete this.pathExists[removedId]
      if (removedIds.includes(this.activeId)) {
        this.activeId = this.workspaces.find((w) => !w.isCategory)?.id ?? ''
      }
      return removedIds
    },
    /** 取得某工作空间下所有层级的子孙 Id。 */
    descendantIds(id: string): string[] {
      const result: string[] = []
      const stack = [id]
      const guard = new Set<string>([id])
      while (stack.length > 0) {
        const current = stack.pop()!
        for (const w of this.workspaces) {
          if ((w.parentId || '') !== current) continue
          if (!guard.add(w.id)) continue
          result.push(w.id)
          stack.push(w.id)
        }
      }
      return result
    },
    setActive(id: string) {
      if (this.activeId === id) return
      const ws = this.workspaces.find((w) => w.id === id)
      if (!ws || ws.isCategory) return
      this.activeId = id
      if (ws) ws.lastOpenedAt = new Date().toISOString()
      void rpc.invoke('workspace.touch', { id }).catch(() => {})
    },
    async reorder(ids: string[]) {
      const res = await rpc.invoke('workspace.reorder', { ids })
      this.workspaces = res.workspaces
    },
  },
})
