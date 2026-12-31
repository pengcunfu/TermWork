import type { Terminal } from '@xterm/xterm'

/**
 * 修正 xterm.js 在 Windows 输入法下的两个问题：
 * 1. 组合期间 xterm 每次渲染都会把 IME 锚点（隐藏 textarea）和组合串
 *    重新移动到当前光标处；当 TUI（如 Claude Code）正在流式刷新、光标不断
 *    重绘时，输入法候选窗会跟着乱跳。这里在 compositionstart 时记录光标
 *    所在的单元格作为固定锚点，组合期间不再跟随光标移动。
 * 2. xterm 默认把组合串单行显示在光标处，超出右缘时不会换行。这里在组合
 *    期间按终端右边界手动折行，并把隐藏 textarea 按同样的折行布局摆放，
 *    让输入法候选窗贴近组合串末尾。
 */

interface XtermBufferState {
  x: number
  y: number
}

interface XtermCompositionHelper {
  readonly isComposing: boolean
  updateCompositionElements(dontRecurse?: boolean): void
  _compositionView?: HTMLElement
  _bufferService?: {
    buffer: XtermBufferState
    cols: number
    rows: number
  }
  _renderService?: {
    dimensions: {
      css: {
        cell: { width: number; height: number }
      }
    }
  }
}

interface XtermWithComposition {
  _compositionHelper?: XtermCompositionHelper
  _core?: { _compositionHelper?: XtermCompositionHelper }
}

interface Anchor {
  col: number
  row: number
}

let measureContext: CanvasRenderingContext2D | null | undefined

function getMeasureContext(): CanvasRenderingContext2D | null {
  if (measureContext !== undefined) return measureContext
  try {
    measureContext = document.createElement('canvas').getContext('2d')
  } catch {
    measureContext = null
  }
  return measureContext
}

function wrapCompositionText(
  text: string,
  cols: number,
  startCol: number,
  cellWidth: number,
  fontSize: number,
  fontFamily: string,
): string[] {
  const lines: string[] = ['']
  const fullWidth = cols * cellWidth
  let available = Math.max(cellWidth, (cols - startCol) * cellWidth)
  let used = 0

  const ctx = getMeasureContext()
  if (ctx) ctx.font = `${fontSize}px ${fontFamily}`
  const measure = (ch: string): number => {
    if (ctx) return ctx.measureText(ch).width
    return ch.charCodeAt(0) > 0x2e7f ? cellWidth * 2 : cellWidth
  }

  for (const ch of text) {
    if (ch === '\n') {
      lines.push('')
      used = 0
      available = fullWidth
      continue
    }
    const width = measure(ch)
    const current = lines[lines.length - 1]
    if (current.length > 0 && used + width > available + 0.05) {
      // 当前行已满：从终端首列另起一行
      lines.push(ch)
      used = width
      available = fullWidth
    } else if (current.length === 0 && width > available + 0.05 && available < fullWidth - 0.05) {
      // 起始列靠近右缘、首行放不下一个宽字符：首行留空，换到下一行
      lines.push(ch)
      used = width
      available = fullWidth
    } else {
      lines[lines.length - 1] = current + ch
      used += width
    }
  }
  return lines
}

export function setupImeComposition(t: Terminal): void {
  const term = t as unknown as XtermWithComposition
  const helper = term._core?._compositionHelper ?? term._compositionHelper
  if (!helper) return
  const textarea = t.textarea
  const view = helper._compositionView
  if (!textarea || !view) return

  let composing = false
  let anchor: Anchor | null = null
  let renderedText = ''
  let renderedKey = ''

  const captureAnchor = (): Anchor | null => {
    const bufferService = helper._bufferService
    if (!bufferService) return null
    const { buffer, cols, rows } = bufferService
    if (cols < 1 || rows < 1) return null
    return {
      col: Math.max(0, Math.min(cols - 1, buffer.x)),
      row: Math.max(0, Math.min(rows - 1, buffer.y)),
    }
  }

  const resetStyles = () => {
    view.style.left = ''
    view.style.top = ''
    view.style.width = ''
    view.style.height = ''
    view.style.lineHeight = ''
    view.style.fontFamily = ''
    view.style.fontSize = ''
    view.style.background = ''
    view.style.color = ''
    view.style.whiteSpace = ''
    view.style.overflow = ''
    view.style.transform = ''
    view.style.fontKerning = ''
    view.style.fontVariantLigatures = ''
    view.replaceChildren()

    textarea.style.left = ''
    textarea.style.top = ''
    textarea.style.width = ''
    textarea.style.height = ''
    textarea.style.lineHeight = ''
    textarea.style.whiteSpace = ''
    textarea.style.wordBreak = ''
    textarea.style.overflowWrap = ''
    textarea.style.textIndent = ''
    textarea.style.fontFamily = ''
    textarea.style.fontSize = ''
    textarea.style.fontKerning = ''
    textarea.style.fontVariantLigatures = ''
  }

  const reset = () => {
    composing = false
    anchor = null
    renderedText = ''
    renderedKey = ''
    resetStyles()
  }

  const render = (force: boolean) => {
    if (!composing) return
    if (!helper.isComposing) {
      reset()
      return
    }
    const bufferService = helper._bufferService
    const cell = helper._renderService?.dimensions.css.cell
    if (!bufferService || !cell || cell.width <= 0 || cell.height <= 0) return
    if (!anchor) {
      anchor = captureAnchor()
      if (!anchor) return
    }
    const { cols, rows } = bufferService
    if (cols < 1 || rows < 1) return

    const cellWidth = cell.width
    const cellHeight = cell.height
    const fontFamily = t.options.fontFamily ?? 'monospace'
    const fontSize = t.options.fontSize ?? 13
    const theme = t.options.theme ?? {}
    const background = theme.background ?? '#000000'
    const foreground = theme.foreground ?? '#ffffff'
    const text = view.textContent ?? ''
    const layoutKey = [cols, rows, cellWidth, cellHeight, anchor.col, anchor.row, fontFamily, fontSize, background, foreground].join('|')

    // 没有变化时不做任何 DOM 写入，避免 Claude Code 流式输出触发重绘时
    // 反复移动组合串和 textarea，导致输入法候选窗跳动。
    if (!force && view.childElementCount > 0 && text === renderedText && layoutKey === renderedKey) {
      return
    }

    const lines = wrapCompositionText(text, cols, anchor.col, cellWidth, fontSize, fontFamily)
    const totalHeight = lines.length * cellHeight
    const startRow = Math.max(0, Math.min(anchor.row, rows - lines.length))
    const firstLineLeft = anchor.col * cellWidth

    view.style.left = '0px'
    view.style.top = `${startRow * cellHeight}px`
    view.style.width = `${cols * cellWidth}px`
    view.style.height = `${totalHeight}px`
    view.style.lineHeight = `${cellHeight}px`
    view.style.fontFamily = fontFamily
    view.style.fontSize = `${fontSize}px`
    view.style.background = 'transparent'
    view.style.color = foreground
    view.style.whiteSpace = 'pre'
    view.style.overflow = 'visible'
    view.style.transform = ''
    view.style.fontKerning = 'none'
    view.style.fontVariantLigatures = 'none'

    const fragment = document.createDocumentFragment()
    lines.forEach((line, index) => {
      const lineEl = document.createElement('div')
      lineEl.textContent = line
      lineEl.style.position = 'absolute'
      lineEl.style.left = `${index === 0 ? firstLineLeft : 0}px`
      lineEl.style.top = `${index * cellHeight}px`
      lineEl.style.height = `${cellHeight}px`
      lineEl.style.lineHeight = `${cellHeight}px`
      lineEl.style.whiteSpace = 'pre'
      lineEl.style.background = background
      lineEl.style.color = foreground
      lineEl.style.fontKerning = 'none'
      lineEl.style.fontVariantLigatures = 'none'
      fragment.appendChild(lineEl)
    })
    view.replaceChildren(fragment)

    // textarea 与组合串使用同样的折行布局，输入法候选窗会跟随 textarea 光标
    textarea.style.left = '0px'
    textarea.style.top = `${startRow * cellHeight}px`
    textarea.style.width = `${cols * cellWidth}px`
    textarea.style.height = `${totalHeight}px`
    textarea.style.lineHeight = `${cellHeight}px`
    textarea.style.whiteSpace = 'pre-wrap'
    textarea.style.wordBreak = 'break-all'
    textarea.style.overflowWrap = 'anywhere'
    textarea.style.textIndent = `${firstLineLeft}px`
    textarea.style.fontFamily = fontFamily
    textarea.style.fontSize = `${fontSize}px`
    textarea.style.fontKerning = 'none'
    textarea.style.fontVariantLigatures = 'none'

    renderedText = text
    renderedKey = layoutKey
  }

  // 用自定义实现替换 xterm 的组合串定位：xterm 每次渲染都会调用该方法
  helper.updateCompositionElements = () => {
    if (!helper.isComposing) {
      if (composing) reset()
      return
    }
    composing = true
    render(false)
  }

  textarea.addEventListener('compositionstart', () => {
    composing = true
    anchor = captureAnchor()
    renderedText = ''
    renderedKey = ''
    render(true)
  })

  textarea.addEventListener('compositionupdate', () => {
    // xterm 的监听器先执行（已设置 textContent 并调用上面的自定义定位）
    if (!composing) {
      composing = true
      anchor = captureAnchor()
    }
    render(false)
  })

  textarea.addEventListener('compositionend', reset)
  textarea.addEventListener('blur', reset)

  // xterm 在组合中按下 Enter 等按键时会提前结束组合（不触发 compositionend）
  textarea.addEventListener('keydown', () => {
    if (!composing) return
    window.setTimeout(() => {
      if (composing && !helper.isComposing) reset()
    }, 0)
  })
}
