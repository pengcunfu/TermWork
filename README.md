# SigxorWorkbench（显示名「燧岚工作台」）

[![Release](https://img.shields.io/github/v/release/pengcunfu/sigxor-workbench?label=release&color=2f81f7)](https://github.com/pengcunfu/sigxor-workbench/releases/latest)
[![License](https://img.shields.io/github/license/pengcunfu/sigxor-workbench?color=2f81f7)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%20x64-0078d4)](https://github.com/pengcunfu/sigxor-workbench/releases/latest)
[![.NET](https://img.shields.io/badge/.NET-10-512bd4)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Vue](https://img.shields.io/badge/Vue-3-42b883)](https://vuejs.org/)

Windows 上的多终端 / 多工作空间管理工作台：把多个项目的 ConPTY 终端、文件浏览与预览编辑、Git 日常操作收进同一个轻量桌面窗口。特别适合同时开多个项目的 Claude Code——应用只管理终端，不干预 CLI 本身。

[下载最新版](https://github.com/pengcunfu/sigxor-workbench/releases/latest) · [问题反馈](https://github.com/pengcunfu/sigxor-workbench/issues) · [更新日志](CHANGELOG.md)

## 功能特性

### 多工作空间与子工作区

- **工作空间**：把任意项目文件夹登记为工作空间，左侧竖条一键切换；支持重命名、排序、移除（不删除磁盘文件）、修改路径
- **子工作区树**：可为父工作空间挂接独立工作目录，形成多级树形结构，父级可折叠展开；拖拽调整顺序或移动归属，子工作区拥有自己的终端、文件、Git、会话与技能配置
- **多种布局**：图标栏与列表布局自由切换，支持图片图标、拖拽排序、悬停信息卡片（路径、分支、变更数、Claude 状态等）

### 终端

- **真实终端**：Windows ConPTY 驱动，支持 PowerShell 7 / Windows PowerShell / cmd / Git Bash，多标签、左右/上下分屏、拖拽调整比例
- **独立命令历史**：每个终端窗格拥有自己的命令历史（PowerShell / Git Bash 落盘保存），上箭头取回本终端上一条命令，不与其他终端串用；重启应用后恢复原窗格仍可继续使用
- **不丢会话**：切换工作空间 / 标签时终端进程与输出保持运行；关闭终端或退出应用时整棵进程树可靠回收（Job Object）
- **终端增强**：标签与窗格右键操作、拖拽排序与批量关闭、终端链接识别与点击打开、拖拽文件到终端、粘贴剪贴板图片到 Claude Code
- **会话恢复**：重启应用后自动恢复上次的工作空间、终端标签、分屏布局与打开的文件

### Claude Code 集成

- **一键 Claude**：工具栏「Claude」按钮直接在工作空间根目录拉起 `claude`；每个工作空间可配置默认 shell 与启动命令
- **会话续接**：不自行指定会话 id，由 hooks 上报 Claude 生成的真实 session id，应用重启 / 异常退出后自动用 `--resume <id>` 接回原会话（包括用户手动输入 `claude` 启动的会话）；旧会话无 id 时退化为 `--continue`
- **状态提醒**：通过 Claude 用户设置中的 hooks 感知任意终端里的 Claude Code，窗格、标签与工作空间栏实时显示「运行中 / 需要确认 / 已完成」；窗口不在前台或终端不可见时，还会闪烁任务栏、播放提示音并弹出 Windows 系统通知，点击通知跳转到对应终端
- **会话管理**：侧栏「会话」页签读取 `~/.claude/projects` 中的会话记录，按当前工作空间列出 VS Code / 终端里产生的 Claude Code 会话，支持搜索、一键在 SigxorWorkbench 终端继续（`claude --resume`）、复制会话 ID 与删除
- **技能面板**：扫描用户级 `~/.claude/skills` 与项目级 `.claude/skills` 中的 Claude Code 技能，可直接编辑技能文件并支持 Markdown 与媒体预览，用户级技能目录实时镜像备份到工作台数据目录并支持恢复

### 文件与编辑

- **文件树**：懒加载目录树，自动忽略 `node_modules` / `.git` / `dist` 等重目录，磁盘变更实时刷新；支持拖拽到终端、右键新建 / 重命名 / 删除 / 复制路径等操作
- **预览与编辑**：Monaco 编辑器编辑代码/文本（编码与换行符保真、原子保存、外部修改冲突提示、自动换行）；Markdown 源码/渲染切换；图片、PDF、音频、视频预览；二进制文件信息
- **快捷操作**：用 VS Code / 默认程序打开、在资源管理器中显示、复制完整路径

### Git

- **状态与差异**：暂存 / 未暂存 / 未跟踪 / 冲突分组，分支名与领先落后，推送状态（上游分支、待推送 / 待拉取 / 已同步）与获取远端；Monaco 并排或内联差异视图（工作区、暂存区、提交历史通用）
- **日常操作**：暂存 / 取消暂存 / 放弃修改 / 删除未跟踪、局部暂存与按行暂存、提交（Ctrl+Enter）/ Amend / 提交并推送、拉取与同步
- **分支与历史**：分支切换 / 新建 / 重命名 / 删除、合并与变基、标签管理、最近提交与提交图谱、单提交差异
- **进阶操作**：储藏、Revert、Cherry-Pick、Reset（soft / mixed / hard）、三方冲突解决编辑器
- **编辑器联动**：代码编辑器显示增删改行装饰与行尾 Git blame，状态条显示分支、领先落后与变更数

### 其他

- **Makefile 面板**：静态解析工作空间根目录的 Makefile，提取目标与 help 说明，支持搜索并一键执行
- **npm 脚本面板**：静态解析工作空间根目录的 package.json，列出 scripts 及命令，支持搜索并双击执行；按 packageManager 字段与锁文件自动识别 npm / pnpm / yarn / bun
- **界面主题**：VS Code 风格深色（Dark+）与浅色（Light+）双主题，终端、Monaco 编辑器、差异视图、文件树、Git 面板配色同步切换
- **系统设置**：`Ctrl+,` 打开设置，包含外观、编辑器与关于分组；窗口位置、尺寸与最大化状态自动记忆

## 快捷键

| 快捷键 | 功能 |
|--------|------|
| `Ctrl+T` | 新建终端标签 |
| `Ctrl+W` | 关闭当前终端标签 |
| `Ctrl+Shift+5` | 左右分屏 |
| `Ctrl+Shift+'` | 上下分屏 |
| `Ctrl+B` | 折叠/展开侧栏 |
| `Ctrl+Shift+G` | 打开 Git 面板 |
| `Ctrl+,` | 打开系统设置 |
| `Ctrl+S` | 保存当前文件 |
| `Ctrl+Shift+C` / `Ctrl+V`（或 `Ctrl+Shift+V`） | 终端复制 / 粘贴（Claude Code 中可粘贴剪贴板图片） |

## 下载与安装

最新正式版发布在 [GitHub Releases](https://github.com/pengcunfu/sigxor-workbench/releases/latest)：

| 文件 | 说明 |
|------|------|
| `SigxorWorkbench-<ver>-win-x64-setup.exe` | NSIS 安装程序，按用户安装到 `%LOCALAPPDATA%\Programs\SigxorWorkbench`，无需管理员权限 |
| `SigxorWorkbench-<ver>-win-x64.zip` | 便携版，解压即用 |
| `*.sha256` | 对应文件的 SHA256 校验值 |

### 系统要求

- Windows 10 1809+ / Windows 11（x64）
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)
- WebView2 Runtime（Windows 11 通常已内置）
- Git（Git 面板需要，已在 PATH 中）

用户数据保存在 `文档\FNSoftware\SigxorWorkbench\`（可用环境变量 `SIGXORWORKBENCH_DATA_DIR` 覆盖）。首次启动会从改名前的 `文档\FNSoftware\SigxorTermWork\`（以及更早的 `文档\FNSoftware\TermWork\`）只读导入工作空间、会话、窗口状态、图标、技能备份与终端历史；导入后不再读取旧数据，旧目录保持不动。

安装程序在开始菜单 `SigxorWorkbench` 目录只创建「燧岚工作台.lnk」一个启动快捷方式，不创建卸载快捷方式（卸载走 Windows「设置 > 应用」），桌面快捷方式为可选组件且默认不勾选；安装与卸载会清理旧标识 `SigxorTermWork`、更早的 `TermWork` 与旧显示名「燧岚终端台」遗留的开始菜单目录与快捷方式、桌面快捷方式、旧安装目录、自启值、卸载项与右键菜单。

### 快速上手

1. 下载并运行安装程序（或解压便携版运行 `SigxorWorkbench.exe`）
2. 添加项目目录为工作空间
3. 在终端中启动 Shell 或点击「Claude」按钮
4. 在侧栏切换文件、Git、会话、技能、Makefile 与 npm 脚本面板

## 从源码构建

### 环境准备

- Windows 10 1809+ / Windows 11（x64）
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- Node.js 20+（CI 使用 Node.js 24）
- Git 与 GNU Make（Git for Windows 自带）
- 可选：NSIS 3.x（仅打包安装程序时需要，默认探测 `D:\App\Package\NSIS3.11`，也可通过 `-NsisDir` 或环境变量 `NSIS_DIR` 指定）

### 快速开始

启动后把项目文件夹登记为工作空间，在左侧切换工作空间即可打开终端；每个工作空间的终端、文件、Git 与会话相互独立。

## 常用命令

```bash
cd webui && npm run build        # 构建 Vue 单页（首次自动 npm install）
make build        # Release 构建整个解决方案
make run          # Debug 构建并启动
make test         # xunit 单元测试（含 ConPTY 集成测试）
make publish-zip      # 单文件发布 -> publish/win-x64/SigxorWorkbench.exe
make publish      # 便携 zip + NSIS 安装程序 -> publish/release/
make verify       # 校验 VERSION / csproj / CHANGELOG 一致
make release      # 校验后打 v<VER> 标签并推送，触发 GitHub Actions 发布
.\scripts\bump-version.ps1 # 仅递增版本号并同步 VERSION / csproj
```

前端开发时可在 `webui/` 运行 `npm run dev`，再以环境变量 `SIGXORWORKBENCH_WEBUI_URL=http://localhost:5173` 启动宿主直接加载 dev server；`SIGXORWORKBENCH_WEBUI_DEVTOOLS=1` 打开 DevTools。

## 项目结构

```
SigxorWorkbench/        WPF 宿主（无边框窗口、WebView2、JSON-RPC bridge、本地媒体文件服务）
SigxorWorkbench.Core/   服务层（ConPTY 终端、工作空间、文件服务与监听、Git CLI 封装、会话存储）
SigxorWorkbench.Tests/  xunit 单元测试（Git 解析器、路径安全、编码检测、ConPTY 集成）
webui/           Vue 3 + Vite + TS 单页（构建产物嵌入 exe）
scripts/         构建、发布与版本校验脚本
docs/            设计与开发参考文档
```

## 架构

`.NET 10 + WPF 薄宿主 + WebView2`：WPF 只负责窗口与托盘级事务，界面是嵌入 exe 的 Vue 3 + TypeScript + Pinia + Element Plus 单页应用（xterm.js 终端、Monaco 编辑器），进程内通过 WebMessage JSON-RPC 调用 `SigxorWorkbench.Core` 服务层，无本地 HTTP 服务。

## 参与贡献

欢迎通过 [Issues](https://github.com/pengcunfu/sigxor-workbench/issues) 反馈问题或提出建议，也欢迎提交 Pull Request：

1. Fork 本仓库并从 `main` 创建分支
2. 修改代码后运行 `make test`，涉及用户可见变更时同步更新 `CHANGELOG.md`
3. 提交 Pull Request 并说明改动内容与验证方式

更多开发约定见 [AGENTS.md](AGENTS.md)。

## 版本发布

- 版本号以根目录 `VERSION`、`SigxorWorkbench/SigxorWorkbench.csproj` 与 `CHANGELOG.md` 为准
- 推送 `v*.*.*` 标签后，由 [Release 工作流](.github/workflows/release.yml) 自动校验版本、构建前端、运行测试、打包并发布 GitHub Release
- 完整变更记录见 [CHANGELOG.md](CHANGELOG.md)

## 致谢

界面与终端能力基于以下开源项目构建：Vue 3、Element Plus、Pinia、xterm.js、Monaco Editor、Microsoft WebView2，以及 .NET 平台。

## 安全

发现安全漏洞请勿在公开 Issue 中披露，请通过 [GitHub Security Advisories](https://github.com/pengcunfu/sigxor-workbench/security/advisories/new) 私下报告，或邮件联系 <contact@fireneb.com>。

工作空间、会话与配置数据保存在本机数据目录，程序不收集、不上传使用数据。

## 许可证

本项目采用 [Apache License 2.0](LICENSE) 许可，随包附带 [NOTICE](NOTICE)。版权归属 pengcunfu，第三方依赖的许可证见各依赖项目。
