# Git 面板对齐 VS Code 分期任务

目标：把 SigxorWorkbench 的 Git 面板做到与 VS Code 源代码管理面板一致的核心功能与交互体验。所有 Git 命令走 `GitCli`，前后端契约同步修改 `webui/src/bridge/contracts.ts` 与 `SigxorWorkbench/WebShell/WebShellBridge.cs`。

## 第一期：核心日常体验

- [x] 1.1 差异 hunks 结构化
  - 新增 `GitDiffParser`：解析 unified diff 为文件头 + hunks（上下文/新增/删除行，带新旧行号）
  - `GitDiffResult` 增加 `hunks` 字段，`GetDiffAsync` 返回当前差异的 hunks
- [x] 1.2 hunk 级操作
  - 后端 `StageHunkAsync` / `UnstageHunkAsync` / `DiscardHunkAsync`：按 hunk 序号重新生成 diff 并拼出补丁，走 `git apply --cached` / `--cached --reverse` / `--reverse`
  - RPC 新增 `git.stageHunk` / `git.unstageHunk` / `git.discardHunk`
  - Monaco 差异视图在每处 hunk 上方显示「暂存 / 取消暂存 / 放弃」操作条，操作后自动刷新差异与状态
- [x] 1.3 更改列表增强
  - 文件行增加复选框：勾选即暂存，取消勾选即取消暂存
  - 右键菜单：暂存、取消暂存、放弃修改、复制路径
- [x] 1.4 提交体验增强
  - 提交信息历史：输入框内上下方向键取回历史提交信息，持久化到 localStorage
  - Amend 修补上次提交：勾选后自动带入上次提交信息，允许无暂存变更修改说明
  - 提交按钮拆分：提交、提交并推送、提交并同步
  - 提交失败时展示可展开的 Git 原始输出
- [x] 1.5 拉取与同步
  - 后端 `PullAsync` / `SyncAsync`（拉取后推送），RPC 新增 `git.pull` / `git.sync`
  - 状态条增加「拉取」「同步」操作
- [x] 1.6 测试
  - 补充 `GitDiffParserTests`：多 hunk、纯删除、无尾换行、行号、补丁拼接
  - 补充 `GitHunkIntegrationTests`：临时仓库验证 hunk 暂存/取消暂存/放弃、新文件取消暂存、Amend 与提交信息读取

第一期已知限制：未跟踪文件只支持整文件暂存；重命名文件的 hunk 操作暂不提供；行级暂存放在第二期。

## 第二期：行级暂存、分支与历史

- [x] 2.1 行级暂存 / 取消暂存 / 放弃
  - 后端 `GitDiffParser.BuildSelectionPatch` 按行号选区构造局部补丁，支持一一对应的替换行配对、部分选中时未选删除行转上下文、无尾换行标记保留
  - `GitService` 新增 `StageLinesAsync` / `UnstageLinesAsync` / `DiscardLinesAsync`，RPC 新增 `git.stageLines` / `git.unstageLines` / `git.discardLines`
  - 差异视图监听原文件与修改后文件的行选区，工具栏显示「暂存所选行 / 取消暂存所选行 / 放弃所选行」及当前选区行号
- [x] 2.2 提交图谱
  - 后端 `GetGraphAsync` 返回提交的父提交与装饰引用；新增 `GitGraph.vue` 绘制泳道线、提交圆点、HEAD/分支/远端/标签徽标
  - 提交详情展示完整提交正文、父提交、复制 SHA、回滚、Cherry-Pick、重置（Soft / Mixed / Hard）
- [x] 2.3 远端分支、标签与分支操作
  - `GetBranchesAsync` 同时返回本地与远端分支及上游跟踪状态；支持远端分支检出并建立跟踪分支
  - 新增分支删除（未合并时二次确认强制删除）、重命名、合并、变基；标签列表、创建、删除
- [x] 2.4 储藏（stash）
  - 后端储藏列表、保存（可选含未跟踪文件）、应用、弹出、丢弃；RPC 新增 `git.stashes` / `git.saveStash` / `git.applyStash` / `git.popStash` / `git.dropStash`
  - 标题栏新增储藏菜单，更改页展示储藏列表与逐项操作
- [x] 2.5 提交操作
  - 后端 `RevertCommitAsync` / `CherryPickAsync` / `ResetAsync`，提交标识做十六进制校验
  - 提交详情面板提供回滚、Cherry-Pick、重置入口，破坏性操作均有确认

第二期已知限制：未跟踪文件仍只支持整文件暂存；重命名文件不提供 hunk/行级操作；图谱泳道采用顺序分配算法，复杂交叉合并的连线为近似绘制；合并/变基/拣选冲突时返回 Git 原始错误，需在终端解决；标签为轻量标签。

## 第三期：深度联动

- [x] 3.1 冲突解决与三方合并编辑器
  - 后端 `GetConflictFileAsync` 读取冲突文件的 base / ours / theirs 三个阶段内容与当前工作区内容，`SaveConflictResolutionAsync` 保留原编码与换行风格写回并自动 `git add`
  - 新增 `ConflictMergeDialog.vue`：上栏只读展示「当前（ours）」与「传入（theirs）」，下栏为可编辑的「结果」；解析 `<<<<<<<` / `|||||||` / `=======` / `>>>>>>>` 冲突块，支持上一处 / 下一处导航、逐处接受当前 / 传入 / 两者，保存时若仍有冲突标记会二次确认
  - 保留快捷操作：更改列表对冲突文件显示「并 / 当 / 传 / 双」按钮，右键菜单提供打开合并编辑器与接受当前 / 传入 / 两者，顶部显示冲突提示条
- [x] 3.2 编辑器 gutter 装饰与行内 blame
  - `CodeEditor` 按当前文件差异在行背景与行号槽显示新增 / 修改 / 删除标记，未跟踪文件整文件标绿
  - 光标所在行通过 `git blame -L` 获取作者、相对时间、短 SHA 与提交摘要，以行内注释显示
- [x] 3.3 状态栏当前分支与 ahead/behind
  - `StatusBar` 显示当前分支（分离头指针时显示提示）、↑领先 / ↓落后计数与变更文件数
- [x] 3.4 文件树 Git 状态着色与徽标
  - 文件按 Git 状态着色并在行尾显示 M/A/D/R/U/! 徽标，包含变更的目录显示圆点标记
  - 文件树监听 `gitVersion` 自动刷新 Git 状态
