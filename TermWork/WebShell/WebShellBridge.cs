using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Threading;
using TermWork.Core;
using TermWork.Core.Files.Models;
using TermWork.Core.Files.Services;
using TermWork.Core.Git.Models;
using TermWork.Core.Services;
using TermWork.Core.Terminal.Models;
using TermWork.Core.Terminal.Services;
using TermWork.Core.Updates;
using TermWork.Core.Workspaces.Models;
using TermWork.Core.Workspaces.Services;
using Microsoft.Web.WebView2.Core;

namespace TermWork.Host.WebShell;

/// <summary>
/// Vue SPA 与宿主之间的进程内 JSON-RPC（WebMessage 传输）。
/// 请求 { id, method, params } → 响应 { id, result } / { id, error }；事件 { event, payload }。
/// 只接受 termwork.local（或开发模式 dev server）来源的消息。
/// </summary>
internal sealed class WebShellBridge : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly CoreWebView2 _core;
    private readonly WebShellWindow _window;
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly int _uiThreadId;
    private readonly SynchronizationContext? _uiContext;
    private readonly ClaudeEventWatcher _claudeEvents;
    private readonly CodexEventWatcher _codexEvents;
    private readonly UpdateService _updates = new();
    private UpdateInfo? _availableUpdate;
    private string? _stagedUpdatePath;
    private bool _disposed;
    private bool _folderPickerOpen;
    private bool _iconPickerOpen;

    public WebShellBridge(CoreWebView2 core, WebShellWindow window)
    {
        _core = core;
        _window = window;
        _uiThreadId = Environment.CurrentManagedThreadId;
        _uiContext = SynchronizationContext.Current;

        CoreServices.Terminals.DataReceived += OnTerminalData;
        CoreServices.Terminals.SessionExited += OnTerminalExited;
        CoreServices.Watchers.Changed += OnFilesChanged;
        CoreServices.ClaudeSkills.Changed += OnClaudeSkillsChanged;
        _claudeEvents = new ClaudeEventWatcher();
        _claudeEvents.StatusChanged += OnClaudeStatus;
        _codexEvents = new CodexEventWatcher();
        _codexEvents.StatusChanged += OnCodexStatus;
        foreach (Workspace workspace in CoreServices.Workspaces.List())
        {
            if (!workspace.IsCategory)
                CoreServices.Watchers.Watch(workspace.Id, workspace.Path);
        }
    }

    public Task Ready => _ready.Task;

    public bool IsReady => _ready.Task.IsCompletedSuccessfully;

    public void Attach()
    {
        _core.WebMessageReceived += OnWebMessageReceived;
    }

    public void PostEvent(string name, object? payload)
    {
        if (_disposed)
            return;
        if (Environment.CurrentManagedThreadId == _uiThreadId)
        {
            PostEventCore(name, payload);
        }
        else if (_uiContext is not null)
        {
            _uiContext.Post(_ => PostEventCore(name, payload), null);
        }
        else
        {
            _window.Dispatcher.BeginInvoke(new Action(() => PostEventCore(name, payload)), DispatcherPriority.Normal);
        }
    }

    private void PostEventCore(string name, object? payload)
    {
        if (_disposed)
            return;
        try
        {
            string json = JsonSerializer.Serialize(new { @event = name, payload }, JsonOptions);
            _core.PostWebMessageAsJson(json);
        }
        catch
        {
            // 页面销毁/进程退出时忽略
        }
    }

    private void OnTerminalData(string sessionId, byte[] data)
    {
        PostEvent("terminal.data", new { sessionId, data = Convert.ToBase64String(data) });
    }

    private void OnTerminalExited(string sessionId, int exitCode)
    {
        PostEvent("terminal.exit", new { sessionId, exitCode });
    }

    private void OnClaudeStatus(ClaudeStatusEvent status)
    {
        PostEvent("claude.status", new
        {
            sessionId = status.SessionId,
            state = status.State,
            message = status.Message,
            notificationType = status.NotificationType,
            timestamp = status.Timestamp,
            claudeSessionId = status.ClaudeSessionId,
        });
    }

    private void OnCodexStatus(CodexStatusEvent status)
    {
        PostEvent("codex.status", new
        {
            sessionId = status.SessionId,
            state = status.State,
            message = status.Message,
            notificationType = status.NotificationType,
            timestamp = status.Timestamp,
            codexSessionId = status.CodexSessionId,
        });
    }

    private void OnFilesChanged(FileWatcherService.ChangeEvent change)
    {
        PostEvent("files.changed", new
        {
            workspaceId = change.WorkspaceId,
            dirs = change.Dirs,
            full = change.Full,
            git = change.Git,
        });
    }

    private void OnClaudeSkillsChanged(string? syncedAt)
    {
        PostEvent("claudeSkills.changed", new { syncedAt });
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        long id = 0;
        try
        {
            if (!_window.IsTrustedOrigin(e.Source))
            {
                Log($"拒绝来源不明的 WebMessage：{e.Source}");
                return;
            }

            using JsonDocument document = JsonDocument.Parse(e.WebMessageAsJson);
            JsonElement root = document.RootElement;
            if (root.ValueKind == JsonValueKind.String)
            {
                using JsonDocument inner = JsonDocument.Parse(root.GetString() ?? "{}");
                root = inner.RootElement.Clone();
            }
            if (root.ValueKind != JsonValueKind.Object)
                return;
            if (!root.TryGetProperty("id", out JsonElement idElement) || !idElement.TryGetInt64(out id))
                return;
            if (!root.TryGetProperty("method", out JsonElement methodElement) || methodElement.ValueKind != JsonValueKind.String)
                return;

            string method = methodElement.GetString() ?? "";
            JsonElement? parameters = root.TryGetProperty("params", out JsonElement parametersElement)
                ? parametersElement.Clone()
                : null;
            string[] droppedPaths = ReadAdditionalFilePaths(e);

            object? result = await DispatchAsync(method, parameters, droppedPaths).ConfigureAwait(true);
            PostResult(id, result);
        }
        catch (Exception ex)
        {
            Log($"RPC 失败: {ex.Message}");
            if (id != 0)
                PostError(id, "E_HOST", ex.Message);
        }
    }

    private void PostResult(long id, object? result)
    {
        if (_disposed)
            return;
        try
        {
            string json = JsonSerializer.Serialize(new { id, result }, JsonOptions);
            _core.PostWebMessageAsJson(json);
        }
        catch
        {
            // ignore
        }
    }

    private void PostError(long id, string code, string message)
    {
        if (_disposed)
            return;
        try
        {
            string json = JsonSerializer.Serialize(new { id, error = new { code, message } }, JsonOptions);
            _core.PostWebMessageAsJson(json);
        }
        catch
        {
            // ignore
        }
    }

    private async Task<object?> DispatchAsync(string method, JsonElement? parameters, string[]? droppedPaths = null)
    {
        switch (method)
        {
            case "app.ready":
            case "app.info":
            {
                StartupNotice? notice = _window.StartupNotice;
                var info = new
                {
                    name = "燧岚工作台",
                    version = VersionInfo.Current,
                    dataDir = AppPaths.UserDataDirectory,
                    shells = ShellCatalog.GetShells(),
                    claudeHooksSettings = ClaudeHookSetup.UserHooksInstalled ? null : ClaudeHookSetup.SettingsPath,
                    codexHooksInstalled = CodexHookSetup.UserHooksInstalled,
                    devMode = WebShellWindow.IsDevMode,
                    startupPath = method == "app.ready" ? _window.ConsumePendingOpenPath() : null,
                    notice = notice is null ? null : new { kind = notice.Kind, from = notice.From, to = notice.To },
                };
                if (method == "app.ready")
                {
                    // 更新器看门狗：新版本前端就绪后写 .update_ok 就绪标记
                    if (string.Equals(notice?.Kind, "updated", StringComparison.Ordinal))
                        Updater.MarkReady();
                    _ready.TrySetResult(true);
                }
                return info;
            }

            case "update.check":
            {
                UpdateInfo? update = await _updates.CheckForUpdatesAsync();
                _availableUpdate = update;
                if (update is null)
                    _stagedUpdatePath = null;
                return new
                {
                    currentVersion = _updates.CurrentVersion,
                    hasUpdate = update is not null,
                    version = update?.Version,
                    downloadUrl = update?.DownloadUrl,
                    sha256 = update?.Sha256,
                    notes = update?.Notes,
                    canRollback = Updater.HasBackup(),
                };
            }

            case "update.download":
            {
                UpdateInfo update = _availableUpdate
                    ?? throw new InvalidOperationException("请先检查更新");
                string? expected = GetString(parameters, "version");
                if (!string.IsNullOrWhiteSpace(expected)
                    && !string.Equals(expected, update.Version, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("更新信息已变化，请重新检查更新");
                }

                var progress = new Progress<UpdateProgress>(p =>
                    PostEvent("update.progress", new { percent = p.Percent, received = p.Received, total = p.Total }));
                string path = await _updates.DownloadAsync(update, progress);
                _stagedUpdatePath = path;
                return new { path, version = update.Version };
            }

            case "update.apply":
            {
                if (_availableUpdate is null
                    || string.IsNullOrEmpty(_stagedUpdatePath)
                    || !File.Exists(_stagedUpdatePath))
                {
                    throw new InvalidOperationException("尚未下载更新包，请先下载更新");
                }

                UpdateService.StartApply(_stagedUpdatePath, _availableUpdate.Version, _updates.CurrentVersion);
                _ = _window.Dispatcher.BeginInvoke(new Action(() => _window.CloseWindow(force: true)));
                return new { ok = true };
            }

            case "update.rollback":
            {
                if (!Updater.HasBackup())
                    throw new InvalidOperationException("没有可回滚的上一版本备份");
                UpdateService.StartRollback();
                _ = _window.Dispatcher.BeginInvoke(new Action(() => _window.CloseWindow(force: true)));
                return new { ok = true };
            }

            case "window.minimize":
                _window.MinimizeWindow();
                return new { ok = true };

            case "window.toggleMaximize":
                return new { maximized = _window.ToggleMaximize() };

            case "window.close":
            {
                bool force = GetBool(parameters, "force");
                _ = _window.Dispatcher.BeginInvoke(new Action(() => _window.CloseWindow(force)));
                return new { ok = true };
            }

            case "window.drag":
                _ = _window.Dispatcher.BeginInvoke(new Action(() => _window.BeginWindowDrag()));
                return new { ok = true };

            case "window.resize":
            {
                string edge = GetString(parameters, "edge") ?? "";
                _ = _window.Dispatcher.BeginInvoke(new Action(() => _window.BeginWindowResize(edge)));
                return new { ok = true };
            }

            case "window.notify":
            {
                string kind = GetString(parameters, "kind") ?? "done";
                string title = GetString(parameters, "title") ?? "";
                string body = GetString(parameters, "body") ?? "";
                string? sessionId = GetString(parameters, "sessionId");
                _window.NotifyWindow(kind, title, body, sessionId);
                return new { ok = true };
            }

            case "workspace.list":
                return new
                {
                    workspaces = CoreServices.Workspaces.List(),
                    shells = ShellCatalog.GetShells(),
                };

            case "workspace.pathStatus":
            {
                var paths = new Dictionary<string, bool>(StringComparer.Ordinal);
                foreach (Workspace workspace in CoreServices.Workspaces.List())
                {
                    if (!workspace.IsCategory)
                        paths[workspace.Id] = Directory.Exists(workspace.Path);
                }
                return new { paths };
            }

            case "workspace.pickFolder":
            {
                // 模态对话框会泵送消息循环，重复请求不能再叠一个对话框
                if (_folderPickerOpen)
                    return new { path = (string?)null };
                _folderPickerOpen = true;
                try
                {
                    var dialog = new Microsoft.Win32.OpenFolderDialog
                    {
                        Title = GetString(parameters, "title") ?? "选择项目文件夹",
                        Multiselect = false,
                    };
                    bool? ok = dialog.ShowDialog(_window);
                    return new { path = ok == true ? dialog.FolderName : null };
                }
                finally
                {
                    _folderPickerOpen = false;
                }
            }

            case "workspace.add":
            {
                string path = GetString(parameters, "path") ?? "";
                string? name = GetString(parameters, "name");
                string? parentId = GetString(parameters, "parentId");
                Workspace workspace = CoreServices.Workspaces.Add(path, name, parentId);
                CoreServices.Watchers.Watch(workspace.Id, workspace.Path);
                return workspace;
            }

            case "workspace.openPath":
            {
                string rawPath = GetString(parameters, "path") ?? "";
                string normalized = StartupArguments.NormalizeDirectory(rawPath)
                    ?? throw new InvalidOperationException("目录不存在：" + rawPath);
                Workspace workspace = CoreServices.Workspaces.FindByPath(normalized)
                    ?? CoreServices.Workspaces.Add(normalized);
                CoreServices.Watchers.Watch(workspace.Id, workspace.Path);
                return workspace;
            }

            case "workspace.addCategory":
            {
                string name = GetString(parameters, "name") ?? "";
                string? parentId = GetString(parameters, "parentId");
                return CoreServices.Workspaces.AddCategory(name, parentId);
            }

            case "workspace.addTemp":
            {
                Workspace workspace = CoreServices.Workspaces.AddTemporary(GetString(parameters, "parentId"));
                CoreServices.Watchers.Watch(workspace.Id, workspace.Path);
                return workspace;
            }

            case "workspace.move":
            {
                List<Workspace> workspaces = CoreServices.Workspaces.Move(
                    GetString(parameters, "id") ?? "",
                    GetString(parameters, "parentId"),
                    GetString(parameters, "beforeId"));
                return new { workspaces };
            }

            case "workspace.update":
            {
                string id = GetString(parameters, "id") ?? "";
                Workspace workspace = CoreServices.Workspaces.Get(id)
                    ?? throw new InvalidOperationException("工作空间不存在");
                if (Has(parameters, "name"))
                    workspace.Name = GetString(parameters, "name") ?? workspace.Name;
                bool pathChanged = !workspace.IsCategory && Has(parameters, "path");
                if (pathChanged)
                    workspace.Path = GetString(parameters, "path") ?? workspace.Path;
                if (Has(parameters, "color"))
                    workspace.Color = GetString(parameters, "color");
                if (Has(parameters, "icon"))
                    workspace.Icon = GetString(parameters, "icon");
                if (Has(parameters, "shellId"))
                    workspace.ShellId = GetString(parameters, "shellId");
                if (Has(parameters, "startupCommand"))
                    workspace.StartupCommand = GetString(parameters, "startupCommand");
                Workspace updated = CoreServices.Workspaces.Update(workspace);
                // 路径变更后重挂文件监听，新终端也会取新路径作为工作目录
                if (pathChanged)
                    CoreServices.Watchers.Watch(id, updated.Path);
                return updated;
            }

            case "workspace.scanIcons":
            {
                (string root, _) = RequireWorkspace(parameters);
                return WorkspaceIconScanner.Scan(root);
            }

            case "workspace.importIcon":
            {
                (string root, _) = RequireWorkspace(parameters);
                string relativePath = GetString(parameters, "path") ?? "";
                string full = WorkspaceFileService.ResolvePath(root, relativePath);
                string icon = CoreServices.Workspaces.ImportIcon(full);
                return new { icon = (string?)icon };
            }

            case "workspace.pickIcon":
            {
                if (_iconPickerOpen)
                    return new { icon = (string?)null };
                _iconPickerOpen = true;
                try
                {
                    var dialog = new Microsoft.Win32.OpenFileDialog
                    {
                        Title = "选择工作空间图标",
                        Multiselect = false,
                        Filter = "图片文件 (*.png;*.jpg;*.jpeg;*.ico;*.svg)|*.png;*.jpg;*.jpeg;*.ico;*.svg",
                    };
                    string workspaceId = GetString(parameters, "workspaceId") ?? "";
                    Workspace? workspace = string.IsNullOrEmpty(workspaceId)
                        ? null
                        : CoreServices.Workspaces.Get(workspaceId);
                    if (workspace is not null && Directory.Exists(workspace.Path))
                        dialog.InitialDirectory = workspace.Path;
                    if (dialog.ShowDialog(_window) != true)
                        return new { icon = (string?)null };
                    string icon = CoreServices.Workspaces.ImportIcon(dialog.FileName);
                    return new { icon = (string?)icon };
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(ex.Message, ex);
                }
                finally
                {
                    _iconPickerOpen = false;
                }
            }

            case "workspace.discardIcon":
                CoreServices.Workspaces.DeleteIconImage(GetString(parameters, "icon"));
                return new { ok = true };

            case "workspace.remove":
            {
                string id = GetString(parameters, "id") ?? "";
                List<Workspace> removed = CoreServices.Workspaces.Remove(id);
                foreach (Workspace workspace in removed)
                {
                    CoreServices.Watchers.Unwatch(workspace.Id);
                    CoreServices.Terminals.CloseByWorkspace(workspace.Id);
                }
                return new { ok = true, removedIds = removed.Select(w => w.Id).ToList() };
            }

            case "workspace.reorder":
                return new { workspaces = CoreServices.Workspaces.Reorder(GetStringList(parameters, "ids")) };

            case "workspace.touch":
                CoreServices.Workspaces.Touch(GetString(parameters, "id") ?? "");
                return new { ok = true };

            // ---------------- terminal ----------------

            case "terminal.create":
            {
                string workspaceId = GetString(parameters, "workspaceId") ?? "";
                Workspace workspace = CoreServices.Workspaces.Get(workspaceId)
                    ?? throw new InvalidOperationException("工作空间不存在");
                if (workspace.IsCategory)
                    throw new InvalidOperationException("分类没有工作目录，不能打开终端");
                string? shellId = GetString(parameters, "shellId") ?? workspace.ShellId;
                short cols = (short)Math.Clamp(GetInt(parameters, "cols", 80), 2, 500);
                short rows = (short)Math.Clamp(GetInt(parameters, "rows", 24), 1, 300);
                string? command = GetString(parameters, "command");
                string? title = GetString(parameters, "title");
                string? historyId = GetString(parameters, "historyId");
                return CoreServices.Terminals.Create(workspace.Id, workspace.Path, shellId, cols, rows, command, title, historyId);
            }

            case "terminal.write":
            {
                string sessionId = GetString(parameters, "sessionId") ?? "";
                string data = GetString(parameters, "data") ?? "";
                if (data.Length == 0)
                    return new { ok = true };
                byte[] bytes = Convert.FromBase64String(data);
                await Task.Run(() => CoreServices.Terminals.Write(sessionId, bytes)).ConfigureAwait(true);
                return new { ok = true };
            }

            case "terminal.resize":
            {
                string sessionId = GetString(parameters, "sessionId") ?? "";
                short cols = (short)Math.Clamp(GetInt(parameters, "cols", 80), 2, 500);
                short rows = (short)Math.Clamp(GetInt(parameters, "rows", 24), 1, 300);
                await Task.Run(() => CoreServices.Terminals.Resize(sessionId, cols, rows)).ConfigureAwait(true);
                return new { ok = true };
            }

            case "terminal.close":
                return new { ok = CoreServices.Terminals.Close(GetString(parameters, "sessionId") ?? "") };

            case "terminal.buffer":
            {
                string sessionId = GetString(parameters, "sessionId") ?? "";
                TerminalSessionInfo? info = CoreServices.Terminals.GetInfo(sessionId);
                byte[] buffer = CoreServices.Terminals.GetBuffer(sessionId);
                return new
                {
                    data = Convert.ToBase64String(buffer),
                    exited = info?.Exited ?? true,
                    exitCode = info?.ExitCode,
                };
            }

            case "terminal.list":
                return new { sessions = CoreServices.Terminals.List() };

            case "resources.snapshot":
                return await Task.Run(() => CoreServices.Resources.Snapshot()).ConfigureAwait(true);

            case "resources.trimMemory":
                return await Task.Run(() => CoreServices.Resources.TrimMemory()).ConfigureAwait(true);

            case "terminal.resolveDroppedPaths":
            {
                int count = Math.Clamp(GetInt(parameters, "count", 0), 0, 1000);
                return new { paths = (droppedPaths ?? Array.Empty<string>()).Take(count).ToArray() };
            }

            case "system.openExternal":
                ExternalLauncher.Open(GetString(parameters, "target") ?? "");
                return new { ok = true };

            case "system.clipboardHasImage":
                return new { hasImage = ClipboardContainsImage() };

            // ---------------- files ----------------

            case "files.list":
            {
                (string root, _) = RequireWorkspace(parameters);
                string path = GetString(parameters, "path") ?? "";
                bool showHidden = GetBool(parameters, "showHidden", true);
                return CoreServices.Files.List(root, path, showHidden);
            }

            case "files.read":
            {
                (string root, _) = RequireWorkspace(parameters);
                string path = GetString(parameters, "path") ?? "";
                return CoreServices.Files.Read(root, path);
            }

            case "files.write":
            {
                (string root, _) = RequireWorkspace(parameters);
                string path = GetString(parameters, "path") ?? "";
                string content = GetString(parameters, "content") ?? "";
                string encoding = GetString(parameters, "encoding") ?? "utf-8";
                string eol = GetString(parameters, "eol") ?? "lf";
                double? expected = GetDouble(parameters, "expectedMtimeMs");
                return CoreServices.Files.Write(root, path, content, encoding, eol, expected);
            }

            case "files.markdown":
                return new { html = WorkspaceFileService.MarkdownToHtml(GetString(parameters, "markdown") ?? "") };

            case "files.createFile":
            {
                (string root, _) = RequireWorkspace(parameters);
                string path = GetString(parameters, "path") ?? "";
                return new { path = CoreServices.Files.CreateFile(root, path) };
            }

            case "files.createDir":
            {
                (string root, _) = RequireWorkspace(parameters);
                string path = GetString(parameters, "path") ?? "";
                return new { path = CoreServices.Files.CreateDirectory(root, path) };
            }

            case "files.rename":
            {
                (string root, _) = RequireWorkspace(parameters);
                string path = GetString(parameters, "path") ?? "";
                string newName = GetString(parameters, "newName") ?? "";
                return new { path = CoreServices.Files.Rename(root, path, newName) };
            }

            case "files.delete":
            {
                (string root, _) = RequireWorkspace(parameters);
                string path = GetString(parameters, "path") ?? "";
                CoreServices.Files.Delete(root, path);
                return new { ok = true };
            }

            case "files.copy":
            {
                (string root, _) = RequireWorkspace(parameters);
                string sourcePath = GetString(parameters, "sourcePath") ?? "";
                string destPath = GetString(parameters, "destPath") ?? "";
                return new { path = CoreServices.Files.Copy(root, sourcePath, destPath) };
            }

            case "files.move":
            {
                (string root, _) = RequireWorkspace(parameters);
                string sourcePath = GetString(parameters, "sourcePath") ?? "";
                string destPath = GetString(parameters, "destPath") ?? "";
                return new { path = CoreServices.Files.Move(root, sourcePath, destPath) };
            }

            case "files.openExternal":
            {
                (string root, _) = RequireWorkspace(parameters);
                string path = GetString(parameters, "path") ?? "";
                string mode = GetString(parameters, "mode") ?? "default";
                string full = WorkspaceFileService.ResolvePath(root, path);
                if (mode == "reveal")
                    WorkspaceFileService.RevealInExplorer(full);
                else if (mode == "vscode")
                    WorkspaceFileService.OpenWithVsCode(full);
                else
                    WorkspaceFileService.OpenExternal(full);
                return new { ok = true };
            }

            // ---------------- git ----------------

            case "git.status":
            {
                string root;
                if (Has(parameters, "repoRoot") && !string.IsNullOrWhiteSpace(GetString(parameters, "repoRoot")))
                    root = RequireRepoRoot(parameters);
                else
                    (root, _) = RequireWorkspace(parameters);
                return await CoreServices.Git.GetStatusAsync(root).ConfigureAwait(true);
            }

            case "git.repositories":
            {
                (string root, _) = RequireWorkspace(parameters);
                return new
                {
                    repositories = await CoreServices.Git.GetRepositoriesAsync(root).ConfigureAwait(true),
                };
            }

            case "git.diff":
            {
                string repoRoot = RequireRepoRoot(parameters);
                string path = GetString(parameters, "path") ?? "";
                string? origPath = GetString(parameters, "origPath");
                bool staged = GetBool(parameters, "staged");
                bool untracked = GetBool(parameters, "untracked");
                return await CoreServices.Git.GetDiffAsync(repoRoot, path, origPath, staged, untracked).ConfigureAwait(true);
            }

            case "git.diffHead":
            {
                string repoRoot = RequireRepoRoot(parameters);
                string path = GetString(parameters, "path") ?? "";
                return await CoreServices.Git.GetHeadDiffAsync(repoRoot, path).ConfigureAwait(true);
            }

            case "git.stage":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.StageAsync(repoRoot, GetStringList(parameters, "paths")).ConfigureAwait(true);
            }

            case "git.unstage":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.UnstageAsync(repoRoot, GetStringList(parameters, "paths")).ConfigureAwait(true);
            }

            case "git.discard":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.DiscardAsync(repoRoot, GetStringList(parameters, "paths")).ConfigureAwait(true);
            }

            case "git.deleteUntracked":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return CoreServices.Git.DeleteUntracked(repoRoot, GetStringList(parameters, "paths"));
            }

            case "git.commit":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.CommitAsync(
                    repoRoot,
                    GetString(parameters, "message") ?? "",
                    GetBool(parameters, "amend"),
                    GetBool(parameters, "stageAll"),
                    GetBool(parameters, "signoff"),
                    GetBool(parameters, "allowEmpty"),
                    GetBool(parameters, "noVerify"),
                    GetBool(parameters, "sign")).ConfigureAwait(true);
            }

            case "git.commitTemplate":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return new
                {
                    content = await CoreServices.Git.GetCommitTemplateAsync(repoRoot).ConfigureAwait(true),
                };
            }

            case "git.operationAbort":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.AbortOperationAsync(
                    repoRoot, GetString(parameters, "operation") ?? "").ConfigureAwait(true);
            }

            case "git.operationContinue":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.ContinueOperationAsync(
                    repoRoot,
                    GetString(parameters, "operation") ?? "",
                    GetString(parameters, "message")).ConfigureAwait(true);
            }

            case "git.undoLastCommit":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.UndoLastCommitAsync(repoRoot).ConfigureAwait(true);
            }

            case "git.init":
            {
                (string root, _) = RequireWorkspace(parameters);
                return await CoreServices.Git.InitAsync(root).ConfigureAwait(true);
            }

            case "git.clone":
            {
                (string root, _) = RequireWorkspace(parameters);
                return await CoreServices.Git.CloneAsync(
                    root,
                    GetString(parameters, "url") ?? "",
                    GetString(parameters, "directoryName") ?? "").ConfigureAwait(true);
            }

            case "git.createWorktree":
            {
                (string workspaceRoot, _) = RequireWorkspace(parameters);
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.CreateWorktreeAsync(
                    repoRoot,
                    workspaceRoot,
                    GetString(parameters, "directoryName") ?? "",
                    GetString(parameters, "branch") ?? "").ConfigureAwait(true);
            }

            case "git.removeWorktree":
            {
                (string workspaceRoot, _) = RequireWorkspace(parameters);
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.RemoveWorktreeAsync(
                    repoRoot, workspaceRoot).ConfigureAwait(true);
            }

            case "git.ignore":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.IgnorePathsAsync(repoRoot, GetStringList(parameters, "paths")).ConfigureAwait(true);
            }

            case "git.identity":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.GetIdentityAsync(repoRoot).ConfigureAwait(true);
            }

            case "git.setIdentity":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.SetIdentityAsync(
                    repoRoot,
                    GetString(parameters, "name") ?? "",
                    GetString(parameters, "email") ?? "",
                    GetBool(parameters, "global")).ConfigureAwait(true);
            }

            case "git.headMessage":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return new { message = await CoreServices.Git.GetHeadMessageAsync(repoRoot).ConfigureAwait(true) };
            }

            case "git.stageHunk":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.StageHunkAsync(
                    repoRoot,
                    GetString(parameters, "path") ?? "",
                    GetInt(parameters, "hunkIndex", -1)).ConfigureAwait(true);
            }

            case "git.unstageHunk":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.UnstageHunkAsync(
                    repoRoot,
                    GetString(parameters, "path") ?? "",
                    GetInt(parameters, "hunkIndex", -1)).ConfigureAwait(true);
            }

            case "git.discardHunk":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.DiscardHunkAsync(
                    repoRoot,
                    GetString(parameters, "path") ?? "",
                    GetInt(parameters, "hunkIndex", -1)).ConfigureAwait(true);
            }

            case "git.stageLines":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.StageLinesAsync(
                    repoRoot,
                    GetString(parameters, "path") ?? "",
                    GetInt(parameters, "oldStart", 0),
                    GetInt(parameters, "oldEnd", 0),
                    GetInt(parameters, "newStart", 0),
                    GetInt(parameters, "newEnd", 0)).ConfigureAwait(true);
            }

            case "git.unstageLines":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.UnstageLinesAsync(
                    repoRoot,
                    GetString(parameters, "path") ?? "",
                    GetInt(parameters, "oldStart", 0),
                    GetInt(parameters, "oldEnd", 0),
                    GetInt(parameters, "newStart", 0),
                    GetInt(parameters, "newEnd", 0)).ConfigureAwait(true);
            }

            case "git.discardLines":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.DiscardLinesAsync(
                    repoRoot,
                    GetString(parameters, "path") ?? "",
                    GetInt(parameters, "oldStart", 0),
                    GetInt(parameters, "oldEnd", 0),
                    GetInt(parameters, "newStart", 0),
                    GetInt(parameters, "newEnd", 0)).ConfigureAwait(true);
            }

            case "git.fetch":
            {
                string repoRoot = RequireRepoRoot(parameters);
                bool prune = !Has(parameters, "prune") || GetBool(parameters, "prune");
                return await CoreServices.Git.FetchAsync(
                    repoRoot, prune, GetBool(parameters, "all")).ConfigureAwait(true);
            }

            case "git.push":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.PushAsync(
                    repoRoot,
                    GetBool(parameters, "forceWithLease"),
                    GetBool(parameters, "followTags")).ConfigureAwait(true);
            }

            case "git.pushTags":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.PushTagsAsync(repoRoot).ConfigureAwait(true);
            }

            case "git.pull":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.PullAsync(repoRoot).ConfigureAwait(true);
            }

            case "git.pullRebase":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.PullAsync(repoRoot, rebase: true).ConfigureAwait(true);
            }

            case "git.sync":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.SyncAsync(repoRoot).ConfigureAwait(true);
            }

            case "git.syncRebase":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.SyncAsync(repoRoot, rebase: true).ConfigureAwait(true);
            }

            case "git.branches":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return new { branches = await CoreServices.Git.GetBranchesAsync(repoRoot).ConfigureAwait(true) };
            }

            case "git.checkout":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.CheckoutAsync(repoRoot, GetString(parameters, "name") ?? "").ConfigureAwait(true);
            }

            case "git.createBranch":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.CreateBranchAsync(repoRoot, GetString(parameters, "name") ?? "").ConfigureAwait(true);
            }

            case "git.createBranchFrom":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.CreateBranchFromAsync(
                    repoRoot,
                    GetString(parameters, "name") ?? "",
                    GetString(parameters, "startPoint") ?? "").ConfigureAwait(true);
            }

            case "git.checkoutRef":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.CheckoutRefAsync(repoRoot, GetString(parameters, "name") ?? "").ConfigureAwait(true);
            }

            case "git.remotes":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return new { remotes = await CoreServices.Git.GetRemotesAsync(repoRoot).ConfigureAwait(true) };
            }

            case "git.addRemote":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.AddRemoteAsync(
                    repoRoot,
                    GetString(parameters, "name") ?? "",
                    GetString(parameters, "url") ?? "").ConfigureAwait(true);
            }

            case "git.removeRemote":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.RemoveRemoteAsync(repoRoot, GetString(parameters, "name") ?? "").ConfigureAwait(true);
            }

            case "git.deleteRemoteBranch":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.DeleteRemoteBranchAsync(repoRoot, GetString(parameters, "name") ?? "").ConfigureAwait(true);
            }

            case "git.deleteRemoteTag":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.DeleteRemoteTagAsync(
                    repoRoot,
                    GetString(parameters, "remote") ?? "",
                    GetString(parameters, "name") ?? "").ConfigureAwait(true);
            }

            case "git.checkoutRemote":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.CheckoutRemoteAsync(
                    repoRoot,
                    GetString(parameters, "remoteName") ?? "",
                    GetString(parameters, "localName") ?? "").ConfigureAwait(true);
            }

            case "git.deleteBranch":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.DeleteBranchAsync(
                    repoRoot,
                    GetString(parameters, "name") ?? "",
                    GetBool(parameters, "force")).ConfigureAwait(true);
            }

            case "git.renameBranch":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.RenameBranchAsync(
                    repoRoot,
                    GetString(parameters, "oldName") ?? "",
                    GetString(parameters, "newName") ?? "").ConfigureAwait(true);
            }

            case "git.mergeBranch":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.MergeBranchAsync(repoRoot, GetString(parameters, "name") ?? "").ConfigureAwait(true);
            }

            case "git.rebase":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.RebaseAsync(repoRoot, GetString(parameters, "name") ?? "").ConfigureAwait(true);
            }

            case "git.tags":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return new { tags = await CoreServices.Git.GetTagsAsync(repoRoot).ConfigureAwait(true) };
            }

            case "git.createTag":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.CreateTagAsync(
                    repoRoot,
                    GetString(parameters, "name") ?? "",
                    GetString(parameters, "target"),
                    GetString(parameters, "message")).ConfigureAwait(true);
            }

            case "git.deleteTag":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.DeleteTagAsync(repoRoot, GetString(parameters, "name") ?? "").ConfigureAwait(true);
            }

            case "git.stashes":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return new { stashes = await CoreServices.Git.GetStashesAsync(repoRoot).ConfigureAwait(true) };
            }

            case "git.saveStash":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.SaveStashAsync(
                    repoRoot,
                    GetString(parameters, "message"),
                    GetBool(parameters, "includeUntracked"),
                    GetBool(parameters, "stagedOnly")).ConfigureAwait(true);
            }

            case "git.applyStash":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.ApplyStashAsync(repoRoot, GetString(parameters, "stashRef") ?? "").ConfigureAwait(true);
            }

            case "git.popStash":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.PopStashAsync(repoRoot, GetString(parameters, "stashRef") ?? "").ConfigureAwait(true);
            }

            case "git.dropStash":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.DropStashAsync(repoRoot, GetString(parameters, "stashRef") ?? "").ConfigureAwait(true);
            }

            case "git.stashBranch":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.CreateBranchFromStashAsync(
                    repoRoot,
                    GetString(parameters, "stashRef") ?? "",
                    GetString(parameters, "branch") ?? "").ConfigureAwait(true);
            }

            case "git.submoduleUpdate":
            {
                string repoRoot = RequireRepoRoot(parameters);
                bool recursive = !Has(parameters, "recursive") || GetBool(parameters, "recursive");
                return await CoreServices.Git.UpdateSubmodulesAsync(repoRoot, recursive).ConfigureAwait(true);
            }

            case "git.submoduleSync":
            {
                string repoRoot = RequireRepoRoot(parameters);
                bool recursive = !Has(parameters, "recursive") || GetBool(parameters, "recursive");
                return await CoreServices.Git.SyncSubmodulesAsync(repoRoot, recursive).ConfigureAwait(true);
            }

            case "git.submoduleAdd":
            {
                (string workspaceRoot, _) = RequireWorkspace(parameters);
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.AddSubmoduleAsync(
                    repoRoot,
                    workspaceRoot,
                    GetString(parameters, "url") ?? "",
                    GetString(parameters, "directoryName") ?? "").ConfigureAwait(true);
            }

            case "git.worktreePrune":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.PruneWorktreesAsync(repoRoot).ConfigureAwait(true);
            }

            case "git.stashRestoreFile":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.RestoreStashFileAsync(
                    repoRoot,
                    GetString(parameters, "stashRef") ?? "",
                    GetString(parameters, "path") ?? "").ConfigureAwait(true);
            }

            case "git.compareMergeBase":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.CompareWithMergeBaseAsync(
                    repoRoot,
                    GetString(parameters, "ref") ?? "",
                    GetString(parameters, "other")).ConfigureAwait(true);
            }

            case "git.compare":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.CompareAsync(
                    repoRoot,
                    GetString(parameters, "base") ?? "",
                    GetString(parameters, "target")).ConfigureAwait(true);
            }

            case "git.compareFileDiff":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.GetCompareFileDiffAsync(
                    repoRoot,
                    GetString(parameters, "base") ?? "",
                    GetString(parameters, "target"),
                    GetString(parameters, "path") ?? "",
                    GetString(parameters, "origPath"),
                    GetString(parameters, "status") ?? "").ConfigureAwait(true);
            }

            case "git.stashDetail":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.GetStashDetailAsync(
                    repoRoot,
                    GetString(parameters, "stashRef") ?? "").ConfigureAwait(true);
            }

            case "git.stashFileDiff":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.GetStashFileDiffAsync(
                    repoRoot,
                    GetString(parameters, "stashRef") ?? "",
                    GetString(parameters, "path") ?? "",
                    GetString(parameters, "origPath"),
                    GetString(parameters, "status") ?? "").ConfigureAwait(true);
            }

            case "git.graph":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return new
                {
                    commits = await CoreServices.Git.GetGraphAsync(
                        repoRoot,
                        GetInt(parameters, "limit", 200),
                        GetInt(parameters, "skip", 0),
                        GetStringList(parameters, "refs"),
                        GetString(parameters, "search")).ConfigureAwait(true),
                };
            }

            case "git.revert":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.RevertCommitAsync(repoRoot, GetString(parameters, "sha") ?? "").ConfigureAwait(true);
            }

            case "git.cherryPick":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.CherryPickAsync(repoRoot, GetString(parameters, "sha") ?? "").ConfigureAwait(true);
            }

            case "git.reset":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.ResetAsync(
                    repoRoot,
                    GetString(parameters, "sha") ?? "",
                    GetString(parameters, "mode") ?? "").ConfigureAwait(true);
            }

            case "git.resolveConflict":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.ResolveConflictAsync(
                    repoRoot,
                    GetString(parameters, "path") ?? "",
                    GetString(parameters, "resolution") ?? "").ConfigureAwait(true);
            }

            case "git.blameLine":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.GetBlameLineAsync(
                    repoRoot,
                    GetString(parameters, "path") ?? "",
                    GetInt(parameters, "line", 1)).ConfigureAwait(true);
            }

            case "git.conflictFile":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.GetConflictFileAsync(
                    repoRoot,
                    GetString(parameters, "path") ?? "").ConfigureAwait(true);
            }

            case "git.saveConflictResolution":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.SaveConflictResolutionAsync(
                    repoRoot,
                    GetString(parameters, "path") ?? "",
                    GetString(parameters, "content") ?? "").ConfigureAwait(true);
            }

            case "git.log":
            {
                string repoRoot = RequireRepoRoot(parameters);
                List<GitCommit> commits = await CoreServices.Git.GetLogAsync(repoRoot, GetInt(parameters, "limit", 100)).ConfigureAwait(true);
                List<string> unpushed = await CoreServices.Git.GetUnpushedShasAsync(repoRoot).ConfigureAwait(true);
                return new { commits, unpushed };
            }

            case "git.commitDetail":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.GetCommitDetailAsync(repoRoot, GetString(parameters, "sha") ?? "").ConfigureAwait(true);
            }

            case "git.commitFileDiff":
            {
                string repoRoot = RequireRepoRoot(parameters);
                return await CoreServices.Git.GetCommitFileDiffAsync(
                    repoRoot,
                    GetString(parameters, "sha") ?? "",
                    GetString(parameters, "path") ?? "",
                    GetString(parameters, "origPath"),
                    GetString(parameters, "status") ?? "").ConfigureAwait(true);
            }

            // ---------------- session ----------------

            case "claudeSessions.list":
            {
                (string root, _) = RequireWorkspace(parameters);
                return new { sessions = CoreServices.ClaudeSessions.List(root) };
            }

            case "claudeSessions.delete":
            {
                (string root, _) = RequireWorkspace(parameters);
                string sessionId = GetString(parameters, "sessionId") ?? "";
                return new { ok = CoreServices.ClaudeSessions.Delete(root, sessionId) };
            }

            case "codexSessions.list":
            {
                (string root, _) = RequireWorkspace(parameters);
                return new { sessions = CoreServices.CodexSessions.List(root) };
            }

            case "codexSessions.delete":
            {
                (string root, _) = RequireWorkspace(parameters);
                string sessionId = GetString(parameters, "sessionId") ?? "";
                return new { ok = CoreServices.CodexSessions.Delete(root, sessionId) };
            }

            case "makefile.list":
            {
                (string root, _) = RequireWorkspace(parameters);
                return CoreServices.Makefiles.List(root);
            }

            case "npm.list":
            {
                (string root, _) = RequireWorkspace(parameters);
                return CoreServices.Npm.List(root);
            }

            // ---------------- claude skills ----------------

            case "claudeSkills.list":
            {
                string? workspacePath = OptionalWorkspacePath(parameters);
                return new { skills = CoreServices.ClaudeSkills.List(workspacePath) };
            }

            case "claudeSkills.read":
            {
                string? workspacePath = OptionalWorkspacePath(parameters);
                string source = GetString(parameters, "source") ?? "user";
                string dirName = GetString(parameters, "dirName") ?? "";
                string? path = GetString(parameters, "path");
                return CoreServices.ClaudeSkills.Read(workspacePath, source, dirName, path);
            }

            case "claudeSkills.write":
            {
                string? workspacePath = OptionalWorkspacePath(parameters);
                string source = GetString(parameters, "source") ?? "user";
                string dirName = GetString(parameters, "dirName") ?? "";
                string path = GetString(parameters, "path") ?? "";
                string content = GetString(parameters, "content") ?? "";
                string encoding = GetString(parameters, "encoding") ?? "utf-8";
                string eol = GetString(parameters, "eol") ?? "lf";
                double? expected = GetDouble(parameters, "expectedMtimeMs");
                return CoreServices.ClaudeSkills.Write(
                    workspacePath, source, dirName, path, content, encoding, eol, expected);
            }

            case "claudeSkills.syncStatus":
                return CoreServices.ClaudeSkills.GetSyncStatus();

            case "claudeSkills.syncNow":
                return CoreServices.ClaudeSkills.SyncNow();

            case "claudeSkills.restore":
                return CoreServices.ClaudeSkills.RestoreFromBackup();

            case "claudeSkills.reveal":
            {
                string? workspacePath = OptionalWorkspacePath(parameters);
                string source = GetString(parameters, "source") ?? "user";
                string dirName = GetString(parameters, "dirName") ?? "";
                string? path = GetString(parameters, "path");
                string skillDirectory = CoreServices.ClaudeSkills.ResolveSkillDirectory(workspacePath, source, dirName);
                string target = string.IsNullOrWhiteSpace(path)
                    ? skillDirectory
                    : WorkspaceFileService.ResolvePath(skillDirectory, path);
                string mode = GetString(parameters, "mode") ?? "reveal";
                if (mode == "vscode")
                    WorkspaceFileService.OpenWithVsCode(target);
                else if (mode == "default")
                    WorkspaceFileService.OpenExternal(target);
                else
                    WorkspaceFileService.RevealInExplorer(target);
                return new { ok = true };
            }

            case "session.load":
                return new { data = CoreServices.Session.LoadRaw() };

            case "session.save":
                return new { ok = CoreServices.Session.SaveRaw(GetString(parameters, "data") ?? "{}") };

            case "log.error":
            {
                string message = GetString(parameters, "message") ?? "";
                string? stack = GetString(parameters, "stack");
                string? source = GetString(parameters, "source");
                Log($"[{source}] {message}\n{stack}");
                return new { ok = true };
            }

            default:
                throw new InvalidOperationException($"未知方法：{method}");
        }
    }

    private static (string Root, Workspace Workspace) RequireWorkspace(JsonElement? parameters)
    {
        string workspaceId = GetString(parameters, "workspaceId") ?? "";
        Workspace workspace = CoreServices.Workspaces.Get(workspaceId)
            ?? throw new InvalidOperationException("工作空间不存在");
        if (workspace.IsCategory)
            throw new InvalidOperationException("分类没有工作目录");
        return (workspace.Path, workspace);
    }

    /// <summary>可选的工作空间路径：未传 workspaceId 或工作空间不存在时返回 null。</summary>
    private static string? OptionalWorkspacePath(JsonElement? parameters)
    {
        string? workspaceId = GetString(parameters, "workspaceId");
        if (string.IsNullOrWhiteSpace(workspaceId))
            return null;
        Workspace? workspace = CoreServices.Workspaces.Get(workspaceId);
        return workspace is null || workspace.IsCategory ? null : workspace.Path;
    }

    private static string RequireRepoRoot(JsonElement? parameters)
    {
        string repoRoot = GetString(parameters, "repoRoot") ?? "";
        if (string.IsNullOrWhiteSpace(repoRoot))
            throw new InvalidOperationException("缺少仓库路径");
        string full;
        try
        {
            full = Path.GetFullPath(repoRoot).TrimEnd('\\', '/');
        }
        catch
        {
            throw new InvalidOperationException("仓库路径不合法");
        }
        // 只允许操作已登记工作空间自身或包含工作空间的上级目录（工作空间可能是仓库子目录）
        bool allowed = CoreServices.Workspaces.List().Any(ws =>
        {
            if (ws.IsCategory || string.IsNullOrWhiteSpace(ws.Path))
                return false;
            string wsPath = Path.GetFullPath(ws.Path).TrimEnd('\\', '/');
            return string.Equals(wsPath, full, StringComparison.OrdinalIgnoreCase)
                || wsPath.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(wsPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        });
        if (!allowed || !Directory.Exists(full))
            throw new InvalidOperationException("仓库路径不在任何工作空间内");
        return full;
    }

    private static bool ClipboardContainsImage()
    {
        try
        {
            return Clipboard.ContainsImage();
        }
        catch
        {
            // 剪贴板被其他进程占用时按无图片处理
            return false;
        }
    }

    private static string[] ReadAdditionalFilePaths(CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            if (e.AdditionalObjects is not { Count: > 0 } objects)
                return Array.Empty<string>();
            var paths = new List<string>(objects.Count);
            foreach (object? item in objects)
            {
                if (item is CoreWebView2File file && !string.IsNullOrWhiteSpace(file.Path))
                    paths.Add(file.Path);
            }
            return paths.ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static string? GetString(JsonElement? parameters, string name)
    {
        if (parameters is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out JsonElement value))
        {
            if (value.ValueKind == JsonValueKind.String)
                return value.GetString();
            if (value.ValueKind == JsonValueKind.Number)
                return value.GetRawText();
        }
        return null;
    }

    private static int GetInt(JsonElement? parameters, string name, int fallback = 0)
    {
        if (parameters is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out JsonElement value))
        {
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number))
                return number;
            if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out int parsed))
                return parsed;
        }
        return fallback;
    }

    private static double? GetDouble(JsonElement? parameters, string name)
    {
        if (parameters is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out JsonElement value))
        {
            if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number))
                return number;
        }
        return null;
    }

    private static bool GetBool(JsonElement? parameters, string name, bool fallback = false)
    {
        if (parameters is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out JsonElement value))
        {
            if (value.ValueKind == JsonValueKind.True)
                return true;
            if (value.ValueKind == JsonValueKind.False)
                return false;
        }
        return fallback;
    }

    private static List<string> GetStringList(JsonElement? parameters, string name)
    {
        var list = new List<string>();
        if (parameters is { ValueKind: JsonValueKind.Object } obj
            && obj.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } text)
                    list.Add(text);
            }
        }
        return list;
    }

    private static bool Has(JsonElement? parameters, string name) =>
        parameters is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out _);

    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDirectory);
            File.AppendAllText(
                Path.Combine(AppPaths.LogDirectory, "bridge.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}\n");
        }
        catch
        {
            // ignore
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { _core.WebMessageReceived -= OnWebMessageReceived; } catch { }
        CoreServices.Terminals.DataReceived -= OnTerminalData;
        CoreServices.Terminals.SessionExited -= OnTerminalExited;
        CoreServices.Watchers.Changed -= OnFilesChanged;
        CoreServices.ClaudeSkills.Changed -= OnClaudeSkillsChanged;
        _claudeEvents.StatusChanged -= OnClaudeStatus;
        _claudeEvents.Dispose();
        _codexEvents.StatusChanged -= OnCodexStatus;
        _codexEvents.Dispose();
    }
}
