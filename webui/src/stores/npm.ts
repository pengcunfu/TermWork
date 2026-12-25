import { defineStore } from 'pinia'
import { rpc } from '@/bridge/rpc'
import type { NpmScriptInfo } from '@/bridge/contracts'

export interface WorkspaceNpmState {
  exists: boolean
  file: string
  packageManager: string
  scripts: NpmScriptInfo[]
  loading: boolean
  loaded: boolean
  error: string
}

function emptyState(): WorkspaceNpmState {
  return {
    exists: false,
    file: '',
    packageManager: 'npm',
    scripts: [],
    loading: false,
    loaded: false,
    error: '',
  }
}

export const useNpmStore = defineStore('npm', {
  state: () => ({
    byWorkspace: {} as Record<string, WorkspaceNpmState>,
  }),
  actions: {
    ensure(wsId: string): WorkspaceNpmState {
      if (!this.byWorkspace[wsId]) this.byWorkspace[wsId] = emptyState()
      return this.byWorkspace[wsId]
    },

    async refresh(wsId: string, silent = false) {
      const state = this.ensure(wsId)
      if (!silent) state.loading = true
      try {
        const res = await rpc.invoke('npm.list', { workspaceId: wsId })
        state.exists = res.exists
        state.file = res.file ?? ''
        state.packageManager = res.packageManager || 'npm'
        state.scripts = res.scripts
        state.error = res.error ?? ''
        state.loaded = true
      } catch (error) {
        state.error = error instanceof Error ? error.message : String(error)
      } finally {
        state.loading = false
      }
    },
  },
})
