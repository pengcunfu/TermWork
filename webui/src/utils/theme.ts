export type ThemeMode = 'dark' | 'light'

const STORAGE_KEY = 'sigxorworkbench.theme'

export function loadStoredTheme(): ThemeMode {
  try {
    return localStorage.getItem(STORAGE_KEY) === 'light' ? 'light' : 'dark'
  } catch {
    return 'dark'
  }
}

export function storeTheme(theme: ThemeMode) {
  try {
    localStorage.setItem(STORAGE_KEY, theme)
  } catch {
    // 无痕/受限环境下忽略
  }
}

export function applyDocumentTheme(theme: ThemeMode) {
  const root = document.documentElement
  root.classList.toggle('dark', theme === 'dark')
  root.classList.toggle('light', theme === 'light')
  root.dataset.theme = theme
}

/** xterm 256 色标准调色板（16-231 色立方 + 232-255 灰阶） */
function ansi256Palette(): number[] {
  const list: number[] = []
  const levels = [0, 95, 135, 175, 215, 255]
  for (let r = 0; r < 6; r++) {
    for (let g = 0; g < 6; g++) {
      for (let b = 0; b < 6; b++) {
        list.push((levels[r] << 16) | (levels[g] << 8) | levels[b])
      }
    }
  }
  for (let i = 0; i < 24; i++) {
    const n = 8 + i * 10
    list.push((n << 16) | (n << 8) | n)
  }
  return list
}

/**
 * 浅色主题的 256 色扩展调色板：
 * 把灰阶（232-255）里偏白的灰色压暗，避免 TUI 应用（Claude Code 等）输出的
 * 次要文字、diff 上下文行等浅灰色在白底上看不清。色立方部分保持原样。
 */
function lightAnsi256Palette(): string[] {
  return lightAnsi256Colors().map(
    (v) => `#${v.toString(16).padStart(6, '0')}`,
  )
}

function lightAnsi256Colors(): number[] {
  const list = ansi256Palette()
  for (let i = 216; i < 240; i++) {
    const n = (list[i] >> 8) & 0xff
    const dark = n <= 128 ? n : Math.round(128 + (n - 128) * 0.4)
    list[i] = (dark << 16) | (dark << 8) | dark
  }
  return list
}

let lightExtendedAnsi: string[] | undefined

/** xterm 终端配色：VS Code Dark+ / Light+ 终端色板 */
export function xtermTheme(dark: boolean) {
  if (dark) {
    return {
      background: '#1e1e1e',
      foreground: '#cccccc',
      cursor: '#aeafad',
      cursorAccent: '#1e1e1e',
      selectionBackground: 'rgba(38, 79, 120, 0.8)',
      black: '#000000',
      red: '#cd3131',
      green: '#0dbc79',
      yellow: '#e5e510',
      blue: '#2472c8',
      magenta: '#bc3fbc',
      cyan: '#11a8cd',
      white: '#e5e5e5',
      brightBlack: '#666666',
      brightRed: '#f14c4c',
      brightGreen: '#23d18b',
      brightYellow: '#f5f543',
      brightBlue: '#3b8eea',
      brightMagenta: '#d670d6',
      brightCyan: '#29b8db',
      brightWhite: '#e5e5e5',
    }
  }
  if (!lightExtendedAnsi) lightExtendedAnsi = lightAnsi256Palette()
  return {
    background: '#ffffff',
    foreground: '#111418',
    cursor: '#111418',
    cursorAccent: '#ffffff',
    selectionBackground: 'rgba(0, 95, 184, 0.3)',
    black: '#111418',
    red: '#b3261e',
    green: '#146c2e',
    yellow: '#6b5000',
    blue: '#0046a0',
    magenta: '#8b1a9b',
    cyan: '#08606e',
    white: '#282e35',
    brightBlack: '#48525d',
    brightRed: '#b3261e',
    brightGreen: '#146c2e',
    brightYellow: '#7a5c00',
    brightBlue: '#0046a0',
    brightMagenta: '#8b1a9b',
    brightCyan: '#08606e',
    brightWhite: '#48525d',
    extendedAnsi: lightExtendedAnsi,
  }
}
