/**
 * 把拖入的文件路径格式化为可直接键入终端的文本：
 * 含空白或 shell 特殊字符的路径用双引号包裹，多个路径以空格分隔并以空格结尾。
 */
export function formatDroppedPath(path: string): string {
  let text = path.replace(/\/+$/, '')
  if (/[\s"'&|<>^()$`;]/.test(text)) text = `"${text}"`
  return text
}

export function formatDroppedPaths(paths: string[]): string {
  const valid = paths.filter((path) => typeof path === 'string' && path.length > 0)
  if (valid.length === 0) return ''
  return valid.map(formatDroppedPath).join(' ') + ' '
}
