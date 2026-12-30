/** Claude Code 终端会话：真实会话 id 由 Claude 生成并通过 hooks 上报，重启后按 id 恢复。 */

export interface PreparedClaudeCommand {
  command: string
  mode: 'new' | 'resume' | 'continue'
}

const CLAUDE_EXE = /^claude(\.exe|\.cmd|\.bat)?$/i

const EXPLICIT_SESSION_ARGS = /(?:^|\s)(?:--resume|-r|--continue|-c|--session-id)(?:\s|=|$)/

const EXPLICIT_SETTINGS_ARG = /(?:^|\s)--settings(?:\s|=|$)/

/** 启动命令的第一个 token 是否是 claude（兼容完整路径与 .cmd/.exe）。 */
export function isClaudeCommand(command: string | undefined): boolean {
  if (!command) return false
  const first = command.trim().split(/\s+/)[0]?.replace(/^["']|["']$/g, '') ?? ''
  const base = first.split(/[\\/]/).pop() ?? ''
  return CLAUDE_EXE.test(base)
}

/** 命令里已经显式带了会话参数（用户自己接管恢复逻辑），不再改写。 */
export function hasExplicitSessionArgs(command: string): boolean {
  return EXPLICIT_SESSION_ARGS.test(command)
}

/**
 * 把 `claude` 启动命令改写成带会话参数与 SigxorWorkbench hooks 配置的版本：
 * - 已有 sessionId：`claude --resume <id>`
 * - 从旧会话恢复且无 id：`claude --continue`（接该目录最近一次会话）
 * - 新终端：直接启动 `claude`，不自行指定会话 id，真实 id 由 hooks 上报后记录
 * - 同时按需追加 `--settings "<hooks settings>"`（全局 hooks 已安装时不追加），
 *   让 Claude Code 通过 hooks 上报运行状态与真实会话 id
 * 非 Claude 命令返回 null；已显式带会话参数时只补 hooks 配置，不改写会话参数。
 */
export function prepareClaudeCommand(
  command: string,
  sessionId: string | undefined,
  restored: boolean,
  hooksSettingsPath?: string,
): PreparedClaudeCommand | null {
  if (!isClaudeCommand(command)) return null
  const base = command.trimEnd()
  const hooksArg =
    hooksSettingsPath && !EXPLICIT_SETTINGS_ARG.test(base) ? ` --settings "${hooksSettingsPath}"` : ''
  if (hasExplicitSessionArgs(base)) {
    return hooksArg ? { command: `${base}${hooksArg}`, mode: 'continue' } : null
  }
  if (sessionId) {
    return { command: `${base} --resume ${sessionId}${hooksArg}`, mode: 'resume' }
  }
  if (restored) {
    return { command: `${base} --continue${hooksArg}`, mode: 'continue' }
  }
  return { command: `${base}${hooksArg}`, mode: 'new' }
}
