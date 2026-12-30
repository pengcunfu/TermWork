import { defineStore } from 'pinia'
import { ElMessage, ElMessageBox } from 'element-plus'
import { rpc } from '@/bridge/rpc'
import type { UpdateCheckResult } from '@/bridge/contracts'
import { useAppStore } from '@/stores/app'

const AUTO_CHECK_KEY = 'sigxorworkbench.update.autoCheck'

function loadAutoCheck(): boolean {
  try {
    const raw = localStorage.getItem(AUTO_CHECK_KEY)
    return raw === null ? true : raw === '1'
  } catch {
    return true
  }
}

function storeAutoCheck(value: boolean) {
  try {
    localStorage.setItem(AUTO_CHECK_KEY, value ? '1' : '0')
  } catch {
    // 无痕/受限环境下忽略
  }
}

function messageOf(error: unknown): string {
  return error instanceof Error ? error.message : String(error)
}

export const useUpdateStore = defineStore('update', {
  state: () => ({
    checking: false,
    checkedOnce: false,
    hasUpdate: false,
    info: null as UpdateCheckResult | null,
    error: '',
    downloading: false,
    applying: false,
    progress: 0,
    canRollback: false,
    autoCheck: loadAutoCheck(),
    eventsBound: false,
  }),
  actions: {
    bindEvents() {
      if (this.eventsBound) return
      this.eventsBound = true
      rpc.on('update.progress', (payload) => {
        if (!this.downloading) return
        this.progress = Math.max(0, Math.min(100, payload.percent))
      })
    },

    async check(silent = false): Promise<boolean> {
      if (this.checking) return false
      this.checking = true
      if (!silent) this.error = ''
      try {
        const res = await rpc.invoke('update.check', undefined, { timeoutMs: 30000 })
        this.info = res
        this.hasUpdate = res.hasUpdate
        this.canRollback = res.canRollback
        this.checkedOnce = true
        this.error = ''
        return true
      } catch (error) {
        if (!silent) this.error = messageOf(error)
        return false
      } finally {
        this.checking = false
      }
    },

    async downloadAndApply() {
      const info = this.info
      if (!info?.hasUpdate || !info.version || this.downloading) return
      try {
        await ElMessageBox.confirm(
          `将下载并安装 v${info.version}，应用会自动重启，运行中的终端会被关闭。确定继续吗？`,
          '安装更新',
          { confirmButtonText: '下载并安装', cancelButtonText: '取消', type: 'info' },
        )
      } catch {
        return
      }

      this.downloading = true
      this.applying = false
      this.progress = 0
      this.error = ''
      try {
        await rpc.invoke('update.download', { version: info.version }, { timeoutMs: 0 })
        this.applying = true
        await rpc.invoke('update.apply')
      } catch (error) {
        const message = messageOf(error)
        this.error = message
        this.downloading = false
        this.applying = false
        ElMessage.error(message)
      }
    },

    async rollback() {
      try {
        await ElMessageBox.confirm(
          '将恢复上一版本的备份并重启应用，运行中的终端会被关闭。确定继续吗？',
          '回滚版本',
          { confirmButtonText: '回滚并重启', cancelButtonText: '取消', type: 'warning' },
        )
      } catch {
        return
      }
      try {
        await rpc.invoke('update.rollback')
      } catch (error) {
        const message = messageOf(error)
        this.error = message
        ElMessage.error(message)
      }
    },

    toggleAutoCheck() {
      this.autoCheck = !this.autoCheck
      storeAutoCheck(this.autoCheck)
    },

    /** 启动后静默检查更新：仅在设置开启且非开发模式下执行，发现新版本时提示。 */
    async autoCheckOnStartup() {
      if (!this.autoCheck) return
      if (useAppStore().info?.devMode) return
      const ok = await this.check(true)
      if (ok && this.hasUpdate && this.info?.version) {
        ElMessage({
          type: 'success',
          message: `发现新版本 v${this.info.version}，可在「设置 → 更新」中下载安装`,
          duration: 8000,
          showClose: true,
        })
      }
    },
  },
})
