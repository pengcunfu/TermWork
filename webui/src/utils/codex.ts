/** Codex CLI 终端会话：真实会话 id 由 Codex 生成并通过 hooks 上报，重启后按 id 恢复。 */

export interface PreparedCodexCommand {
  command: string
  mode: 'new' | 'resume' | 'continue'
}

const CODEX_EXE = /^codex(\.exe|\.cmd|\.bat|\.ps1)?$/i

const EXPLICIT_SESSION_ARGS = /(?:^|\s)(?:resume|--last)(?:\s|=|$)/

const HOOK_TRUST_FLAG = '--dangerously-bypass-hook-trust'

/** 启动命令的第一个 token 是否是 codex（兼容完整路径与 .cmd/.exe/.ps1）。 */
export function isCodexCommand(command: string | undefined): boolean {
  if (!command) return false
  const first = command.trim().split(/\s+/)[0]?.replace(/^["']|["']$/g, '') ?? ''
  const base = first.split(/[\\/]/).pop() ?? ''
  return CODEX_EXE.test(base)
}

/** 命令里已经显式带了会话参数（用户自己接管恢复逻辑），不再改写。 */
export function hasExplicitCodexSessionArgs(command: string): boolean {
  return EXPLICIT_SESSION_ARGS.test(command)
}

/**
 * 把 `codex` 启动命令改写成带会话参数与 hooks 信任绕过参数的版本：
 * - 已有 sessionId：`codex resume <id>`
 * - 从旧会话恢复且无 id：`codex resume --last`（接该目录最近一次会话）
 * - 新终端：直接启动 `codex`，真实 id 由 hooks 上报后记录
 * - hooks 已安装且命令里还没有信任绕过参数时追加 `--dangerously-bypass-hook-trust`，
 *   让 Codex 执行 TermWork 写入 ~/.codex/hooks.json 的状态上报 hooks
 * 非 Codex 命令返回 null；已显式带会话参数时只补信任绕过参数，不改写会话参数。
 */
export function prepareCodexCommand(
  command: string,
  sessionId: string | undefined,
  restored: boolean,
  hooksInstalled: boolean,
): PreparedCodexCommand | null {
  if (!isCodexCommand(command)) return null
  const base = command.trimEnd()
  const bypass =
    hooksInstalled && !base.includes(HOOK_TRUST_FLAG) ? ` ${HOOK_TRUST_FLAG}` : ''
  if (hasExplicitCodexSessionArgs(base)) {
    return bypass ? { command: `${base}${bypass}`, mode: 'continue' } : null
  }
  if (sessionId) {
    return { command: `${base} resume ${sessionId}${bypass}`, mode: 'resume' }
  }
  if (restored) {
    return { command: `${base} resume --last${bypass}`, mode: 'continue' }
  }
  return { command: `${base}${bypass}`, mode: 'new' }
}
