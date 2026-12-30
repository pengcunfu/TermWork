# AGENTS.md

给在本仓库工作的 AI 编码助手（Claude Code / Cursor 等）的说明。写代码前先读本页。

## 项目

**SigxorWorkbench**（显示名「燧岚工作台」）：Windows 多终端 / 多工作空间管理工具。.NET 10 + WPF 薄宿主 + Vue 3 单页界面，主窗口由一个 WebView2 承载 SPA；进程内 WebMessage JSON-RPC 调用服务层，无本地 HTTP。解决方案是 `SigxorWorkbench.slnx`。

- `SigxorWorkbench/`：WPF 薄宿主（无边框窗口、WebView2 初始化、bridge、files.local 媒体服务）。程序集 / 进程 / 产物名是 `SigxorWorkbench`
- `SigxorWorkbench.Core/`：服务层，可单测。模块按目录组织：`Workspaces`（工作空间）、`Terminal`（ConPTY：`Native/ConPtyNative` + `Services/ConPtySession` + `TerminalManager` + `ShellCatalog`）、`Files`（文件树 / 读写 / 监听 / 类型检测 / 编码 / Markdown）、`Git`（`GitCli` + 解析器 + `GitService`）、`Session`（前端 JSON 会话存取）、`Services/CoreServices`（静态服务定位器）
- `SigxorWorkbench.Tests/`：xunit，只引用 Core；解析器、路径安全、编码、ConPTY（cmd 回显）都有测试
- `webui/`：Vue 3 + Vite + TS + Pinia + Element Plus；终端 xterm.js、编辑器 Monaco（`src/utils/monaco.ts` 统一初始化 worker 与主题）
- `scripts/`：`publish` / `package-release` / `upgrade` / `bump-version` / `installer.nsi` / `verify-version` / `generate-icon.py`

## 硬性约定

1. 前后端契约改动必须两处同步：`webui/src/bridge/contracts.ts` 与 `SigxorWorkbench/WebShell/WebShellBridge.cs` 的 `DispatchAsync` switch。
2. Makefile 保持纯 ASCII（`LC_ALL=C grep -c '[^ -~	]' Makefile` 必须为 0）。
3. 版本与变更记录分开维护：`make bump-version` 只改根 `VERSION` 和 `SigxorWorkbench/SigxorWorkbench.csproj` 的 `<Version>`，**不会动 `CHANGELOG.md`**。`CHANGELOG.md` 顶部条目由 AI 在提交前补写，写明本次用户可见的「新增 / 修复 / 变更」，禁止只写「常规升级发布」之类占位。`make verify` 校验三处一致，提交前必须通过。
4. 中文提交信息，不附加任何 AI 署名。
5. 终端安全相关改动（ConPTY 启动参数、进程树回收、路径越界校验）必须跑 `make test`；`STARTF_USESTDHANDLES` + 空句柄是子进程挂接伪控制台的必要条件，不要删。
6. Git 命令一律走 `GitCli`（串行、超时、`-z`、`core.quotepath=false`），不要在别处直接 `Process.Start("git")`。
7. 前端对后端的所有调用走 `@/bridge/rpc`，不要直接 `window.chrome.webview`。
8. 不要结束用户正在运行的 SigxorWorkbench 进程：SigxorWorkbench 支持多实例，用户可能正开着生产实例。Makefile 目标不会结束任何 SigxorWorkbench 进程。需要启动或验证时，用独立的 `SIGXORWORKBENCH_DATA_DIR` 另起一个实例，测完只关闭自己启动的那个；若构建因运行中的实例占用输出文件而失败，提示用户自行关闭，不要杀进程。
9. 品牌与数据目录：产品 / 程序集 / 进程 / 产物名为 `SigxorWorkbench`，命名空间根 `SigxorWorkbench`；面向用户的显示名为「燧岚工作台」；开始菜单目录为无空格的 `SigxorWorkbench`，只创建「燧岚工作台.lnk」一个启动快捷方式，不创建卸载快捷方式与英文搜索别名，桌面快捷方式为可选组件且默认不勾选。用户数据在 `文档\FNSoftware\SigxorWorkbench\`，首次启动只读导入改名前的 `文档\FNSoftware\SigxorTermWork\` 与更早的 `文档\FNSoftware\TermWork\`（不改动、不删除旧目录）；安装与卸载清理旧标识 `SigxorTermWork`、更早 `TermWork`、旧英文别名与旧显示名「燧岚终端台」遗留的入口、旧安装目录、自启值、卸载项与右键菜单（`BRAND-05`、`BRAND-08`）。
10. 发版走 GitHub Releases：推送 `v*.*.*` 标签触发 `.github/workflows/release.yml`（校验 `VERSION` / csproj / `CHANGELOG.md`、构建 webui、跑测试、打包并 `gh release create`）。先提交版本与变更记录，再 `make release`；工作流不会自动改版本文件。

## 常用命令

```bash
make run         # 日常开发：启动 Vite dev server + Debug 启动（不构建 webui，前端热更新）
make run-prod    # 构建 webui 后 Debug 启动（使用嵌入资源）
make test        # 单元测试（Release）
make publish     # 单文件发布（框架依赖）
make package     # 便携 zip + NSIS 安装程序 -> publish/release/
make verify      # 版本一致性校验
make release     # verify 后打 v<VER> 标签并推送，触发 GitHub Actions 发布
```

调试环境变量：`SIGXORWORKBENCH_DATA_DIR`（数据目录）、`SIGXORWORKBENCH_WEBUI_URL`（Vite dev server）、`SIGXORWORKBENCH_WEBUI_DEVTOOLS=1`（DevTools）。
