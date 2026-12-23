import { createApp } from 'vue'
import { createPinia } from 'pinia'
import ElementPlus from 'element-plus'
import zhCn from 'element-plus/es/locale/lang/zh-cn'
import 'element-plus/dist/index.css'
import 'element-plus/theme-chalk/dark/css-vars.css'
import '@vscode/codicons/dist/codicon.css'
import 'katex/dist/katex.min.css'
import './styles/tokens.css'
import './styles/theme.css'
import './styles/base.css'
import App from './App.vue'
import { rpc } from './bridge/rpc'
import { applyDocumentTheme, loadStoredTheme } from './utils/theme'

applyDocumentTheme(loadStoredTheme())

const app = createApp(App)
app.use(createPinia())
app.use(ElementPlus, { locale: zhCn })

app.config.errorHandler = (error, _instance, info) => {
  const normalized = error instanceof Error ? error : new Error(String(error))
  void rpc
    .invoke('log.error', {
      message: normalized.message,
      stack: normalized.stack,
      source: `vue:${info}`,
    })
    .catch(() => {})
}

window.addEventListener('error', (event) => {
  void rpc
    .invoke('log.error', {
      message: event.message,
      stack: event.error instanceof Error ? event.error.stack : undefined,
      source: 'window.error',
    })
    .catch(() => {})
})

window.addEventListener('unhandledrejection', (event) => {
  const error = event.reason instanceof Error ? event.reason : new Error(String(event.reason))
  void rpc
    .invoke('log.error', { message: error.message, stack: error.stack, source: 'unhandledrejection' })
    .catch(() => {})
})

app.mount('#app')
