import { h } from 'vue'
import { ElMessage } from 'element-plus'

async function copyErrorText(text: string) {
  try {
    await navigator.clipboard.writeText(text)
    ElMessage.success('已复制错误信息')
  } catch {
    ElMessage.error('复制失败')
  }
}

/**
 * 显示可复制的 Git 错误提示。
 * 全局 body 禁用了文本选择，Element Plus 默认 toast 也无法选中，因此用带「复制」按钮的持久消息。
 */
export function showGitError(message: string | undefined, fallback = 'Git 操作失败') {
  const text = (message ?? '').trim() || fallback
  ElMessage({
    type: 'error',
    duration: 0,
    showClose: true,
    customClass: 'git-error-message',
    message: h('div', { class: 'git-error-message-body' }, [
      h('div', { class: 'git-error-message-text selectable' }, text),
      h(
        'button',
        {
          class: 'git-error-message-copy',
          type: 'button',
          onClick: (event: MouseEvent) => {
            event.stopPropagation()
            void copyErrorText(text)
          },
        },
        '复制',
      ),
    ]),
  })
}
