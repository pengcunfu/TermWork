import hljs from 'highlight.js/lib/common'
import powershell from 'highlight.js/lib/languages/powershell'
import dockerfile from 'highlight.js/lib/languages/dockerfile'
import nginx from 'highlight.js/lib/languages/nginx'
import latex from 'highlight.js/lib/languages/latex'
import cmake from 'highlight.js/lib/languages/cmake'

// common 未包含但桌面项目常用的语言
hljs.registerLanguage('powershell', powershell)
hljs.registerLanguage('dockerfile', dockerfile)
hljs.registerLanguage('nginx', nginx)
hljs.registerLanguage('latex', latex)
hljs.registerLanguage('cmake', cmake)

/** 常见语言别名 / 缺失语言到 highlight.js 语言的映射 */
const LANGUAGE_ALIASES: Record<string, string> = {
  vue: 'xml',
  html: 'xml',
  htm: 'xml',
  svg: 'xml',
  jsx: 'javascript',
  mjs: 'javascript',
  cjs: 'javascript',
  tsx: 'typescript',
  mts: 'typescript',
  cts: 'typescript',
  jsonc: 'json',
  json5: 'json',
  cs: 'csharp',
  'c++': 'cpp',
  cc: 'cpp',
  hpp: 'cpp',
  h: 'c',
  golang: 'go',
  rs: 'rust',
  py: 'python',
  sh: 'bash',
  zsh: 'bash',
  console: 'bash',
  powershell: 'powershell',
  ps1: 'powershell',
  pwsh: 'powershell',
  yml: 'yaml',
  md: 'markdown',
  docker: 'dockerfile',
  dockerfile: 'dockerfile',
  tex: 'latex',
  makefile: 'makefile',
  mk: 'makefile',
  text: 'plaintext',
  txt: 'plaintext',
  plain: 'plaintext',
}

function resolveLanguage(label: string): string | null {
  const raw = label.trim().toLowerCase()
  if (!raw) return null
  const mapped = LANGUAGE_ALIASES[raw] ?? raw
  return hljs.getLanguage(mapped) ? mapped : null
}

/**
 * 对 Markdown 预览容器内的围栏代码块做语法高亮。
 * 由后端 Markdig 渲染出的结构是 <pre><code class="language-xxx">；
 * 未标注或无法识别的语言交给 highlightAuto 自动猜测。
 */
export function highlightMarkdownCode(root: HTMLElement) {
  const blocks = root.querySelectorAll<HTMLElement>('pre > code')
  for (const code of blocks) {
    if (code.classList.contains('hljs')) continue
    const text = code.textContent ?? ''
    if (!text) continue

    const label = Array.from(code.classList)
      .find((c) => c.startsWith('language-'))
      ?.slice('language-'.length)
    const language = label ? resolveLanguage(label) : null

    try {
      const result = language
        ? hljs.highlight(text, { language, ignoreIllegals: true })
        : hljs.highlightAuto(text)
      code.innerHTML = result.value
      code.classList.add('hljs')
      if (result.language) code.dataset.hljsLang = result.language
    } catch {
      // 单块高亮失败时保留原始文本，不影响整个预览
    }
  }
}
