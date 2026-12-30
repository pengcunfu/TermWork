using System.Text.Json;
using System.Text.Encodings.Web;
using SigxorWorkbench.Core.Workspaces.Models;

namespace SigxorWorkbench.Core.Workspaces.Services;

/// <summary>工作空间持久化（workspaces.json）。线程安全，所有修改立即原子落盘。</summary>
public sealed class WorkspaceService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    private static readonly string[] Palette =
    [
        "#4c8dff", "#3fb950", "#d29922", "#a371f7",
        "#f778ba", "#39c5cf", "#f85149", "#e3853a",
    ];

    private readonly string _storePath;
    private readonly string _iconDirectory;
    private readonly string _tempDirectory;
    private readonly object _gate = new();
    private List<Workspace> _items = [];

    public WorkspaceService(string? storePath = null)
    {
        _storePath = storePath ?? AppPaths.WorkspacesFile;
        string? dir = Path.GetDirectoryName(Path.GetFullPath(_storePath));
        string dataDirectory = string.IsNullOrEmpty(dir) ? "." : dir;
        _iconDirectory = Path.Combine(dataDirectory, "icons");
        _tempDirectory = Path.Combine(dataDirectory, "temp-workspaces");
        Load();
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_storePath))
                return;
            string json = File.ReadAllText(_storePath);
            List<Workspace>? loaded = JsonSerializer.Deserialize<List<Workspace>>(json, JsonOptions);
            if (loaded is null)
                return;
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            _items = loaded
                .Where(w => !string.IsNullOrWhiteSpace(w.Id) && (w.IsCategory || !string.IsNullOrWhiteSpace(w.Path)))
                .Where(w => seenIds.Add(w.Id))
                .ToList();
            foreach (Workspace item in _items)
            {
                if (item.IsCategory)
                    item.Path = "";
            }
            for (int i = 0; i < _items.Count; i++)
                _items[i].Order = i;
            NormalizeTreeAndOrderLocked();
        }
        catch
        {
            // 配置损坏时从空列表开始，不阻塞启动；旧文件保留不动
            _items = [];
        }
    }

    private void SaveLocked()
    {
        try
        {
            AtomicFile.WriteAllText(_storePath, JsonSerializer.Serialize(_items, JsonOptions));
        }
        catch
        {
            // 磁盘只读等极端情况下不影响当前会话使用
        }
    }

    public List<Workspace> List()
    {
        lock (_gate)
            return _items.OrderBy(w => w.Order).Select(Clone).ToList();
    }

    public Workspace? Get(string id)
    {
        lock (_gate)
        {
            Workspace? item = _items.FirstOrDefault(w => string.Equals(w.Id, id, StringComparison.Ordinal));
            return item is null ? null : Clone(item);
        }
    }

    /// <summary>登记目录；已登记过同一目录时直接返回已有项（父子归属不同则报错）。</summary>
    public Workspace Add(string path, string? name = null, string? parentId = null)
    {
        string full = NormalizePath(path);
        if (string.IsNullOrWhiteSpace(full) || !Directory.Exists(full))
            throw new InvalidOperationException("目录不存在：" + path);

        lock (_gate)
        {
            string? parent = NormalizeParentLocked(parentId);
            Workspace? existing = _items.FirstOrDefault(
                w => !w.IsCategory
                    && string.Equals(Path.GetFullPath(w.Path).TrimEnd('\\', '/'), full.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                if (!string.Equals(existing.ParentId, parent, StringComparison.Ordinal))
                    throw new InvalidOperationException("该目录已添加为工作空间「" + existing.Name + "」");
                return Clone(existing);
            }

            string dirName = new DirectoryInfo(full).Name;
            if (string.IsNullOrWhiteSpace(dirName))
                dirName = full;
            var workspace = new Workspace
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = string.IsNullOrWhiteSpace(name) ? dirName : name!.Trim(),
                Path = full,
                ParentId = parent,
                Color = Palette[_items.Count % Palette.Length],
                Order = _items.Count,
                LastOpenedAt = DateTimeOffset.Now.ToString("O"),
            };
            _items.Add(workspace);
            NormalizeTreeAndOrderLocked();
            SaveLocked();
            return Clone(workspace);
        }
    }

    /// <summary>新建分类：没有实际工作目录的分组节点，可挂在任意分类或工作空间下。</summary>
    public Workspace AddCategory(string name, string? parentId = null)
    {
        string trimmed = (name ?? "").Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            throw new InvalidOperationException("分类名称不能为空");

        lock (_gate)
        {
            string? parent = NormalizeParentLocked(parentId);
            var category = new Workspace
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = trimmed,
                Path = "",
                ParentId = parent,
                IsCategory = true,
                Color = Palette[_items.Count % Palette.Length],
                Icon = "📁",
                Order = _items.Count,
            };
            _items.Add(category);
            NormalizeTreeAndOrderLocked();
            SaveLocked();
            return Clone(category);
        }
    }

    /// <summary>在数据目录下新建一个临时工作区目录并登记为工作空间。</summary>
    public Workspace AddTemporary(string? parentId = null)
    {
        lock (_gate)
        {
            string? parent = NormalizeParentLocked(parentId);
            Directory.CreateDirectory(_tempDirectory);
            int index = 1;
            string name;
            string full;
            while (true)
            {
                name = index == 1 ? "临时工作区" : "临时工作区 " + index;
                full = NormalizePath(Path.Combine(_tempDirectory, "temp-" + index));
                bool nameTaken = _items.Any(w => string.Equals(w.Name, name, StringComparison.OrdinalIgnoreCase));
                if (!Directory.Exists(full) && !nameTaken)
                    break;
                index++;
            }
            Directory.CreateDirectory(full);

            var workspace = new Workspace
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = name,
                Path = full,
                ParentId = parent,
                Color = Palette[_items.Count % Palette.Length],
                Icon = "⏳",
                Order = _items.Count,
                LastOpenedAt = DateTimeOffset.Now.ToString("O"),
            };
            _items.Add(workspace);
            NormalizeTreeAndOrderLocked();
            SaveLocked();
            return Clone(workspace);
        }
    }

    /// <summary>按目录路径查找已登记的工作空间（忽略父子归属与大小写），找不到返回 null。</summary>
    public Workspace? FindByPath(string path)
    {
        string full = NormalizePath(path);
        if (string.IsNullOrWhiteSpace(full))
            return null;
        lock (_gate)
        {
            Workspace? existing = _items.FirstOrDefault(
                w => !w.IsCategory && string.Equals(NormalizePath(w.Path), full, StringComparison.OrdinalIgnoreCase));
            return existing is null ? null : Clone(existing);
        }
    }

    public Workspace Update(Workspace updated)
    {
        lock (_gate)
        {
            Workspace? item = _items.FirstOrDefault(w => w.Id == updated.Id)
                ?? throw new InvalidOperationException("工作空间不存在");
            string? oldIcon = item.Icon;
            if (!string.IsNullOrWhiteSpace(updated.Name))
                item.Name = updated.Name.Trim();
            if (!item.IsCategory && !string.IsNullOrWhiteSpace(updated.Path))
            {
                string full = NormalizePath(updated.Path);
                if (string.IsNullOrWhiteSpace(full) || !Directory.Exists(full))
                    throw new InvalidOperationException("目录不存在：" + updated.Path);
                Workspace? duplicate = _items.FirstOrDefault(w => !w.IsCategory && w.Id != item.Id && string.Equals(
                    Path.GetFullPath(w.Path).TrimEnd('\\', '/'),
                    full,
                    StringComparison.OrdinalIgnoreCase));
                if (duplicate is not null)
                    throw new InvalidOperationException("该目录已添加为工作空间「" + duplicate.Name + "」");
                item.Path = full;
            }
            item.Color = string.IsNullOrWhiteSpace(updated.Color) ? item.Color : updated.Color;
            item.Icon = WorkspaceIcon.Normalize(updated.Icon);
            item.ShellId = string.IsNullOrWhiteSpace(updated.ShellId) ? null : updated.ShellId;
            item.StartupCommand = string.IsNullOrWhiteSpace(updated.StartupCommand) ? null : updated.StartupCommand!.Trim();
            SaveLocked();
            if (!string.Equals(oldIcon, item.Icon, StringComparison.Ordinal))
                DeleteIconFileLocked(oldIcon);
            return Clone(item);
        }
    }

    /// <summary>把用户选择的图片复制到图标目录，返回可直接写入 Workspace.Icon 的引用。</summary>
    public string ImportIcon(string sourcePath)
    {
        string full = NormalizePath(sourcePath);
        if (string.IsNullOrWhiteSpace(full) || !File.Exists(full))
            throw new InvalidOperationException("图片文件不存在：" + sourcePath);
        string ext = Path.GetExtension(full).ToLowerInvariant();
        if (!WorkspaceIcon.AllowedImageExtensions.Contains(ext))
            throw new InvalidOperationException("图标仅支持 png、jpg、ico、svg 格式");
        var info = new FileInfo(full);
        if (info.Length <= 0)
            throw new InvalidOperationException("图标文件为空");
        if (info.Length > WorkspaceIcon.MaxImageBytes)
            throw new InvalidOperationException("图标文件不能超过 4 MB");

        Directory.CreateDirectory(_iconDirectory);
        string fileName = Guid.NewGuid().ToString("N") + ext;
        string target = Path.Combine(_iconDirectory, fileName);
        File.Copy(full, target, overwrite: false);
        return WorkspaceIcon.ImagePrefix + fileName;
    }

    /// <summary>删除图标目录中的图片文件（忽略非图片引用与已不存在的文件）。</summary>
    public void DeleteIconImage(string? icon)
    {
        lock (_gate)
            DeleteIconFileLocked(icon);
    }

    private void DeleteIconFileLocked(string? icon)
    {
        string? fileName = WorkspaceIcon.GetImageFileName(icon);
        if (fileName is null)
            return;
        try
        {
            string path = Path.Combine(_iconDirectory, fileName);
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // 文件被占用等情况下忽略，残留文件不影响功能
        }
    }

    public void Touch(string id)
    {
        lock (_gate)
        {
            Workspace? item = _items.FirstOrDefault(w => w.Id == id);
            if (item is null)
                return;
            item.LastOpenedAt = DateTimeOffset.Now.ToString("O");
            SaveLocked();
        }
    }

    /// <summary>移除工作空间及其所有子孙工作空间，返回被移除的列表。</summary>
    public List<Workspace> Remove(string id)
    {
        lock (_gate)
        {
            Workspace? root = _items.FirstOrDefault(w => w.Id == id);
            if (root is null)
                return [];
            var removeIds = new HashSet<string>(StringComparer.Ordinal) { root.Id };
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (Workspace item in _items)
                {
                    if (item.ParentId is not null && removeIds.Contains(item.ParentId) && removeIds.Add(item.Id))
                        changed = true;
                }
            }
            var removed = _items.Where(w => removeIds.Contains(w.Id)).ToList();
            _items.RemoveAll(w => removeIds.Contains(w.Id));
            NormalizeTreeAndOrderLocked();
            SaveLocked();
            foreach (Workspace item in removed)
            {
                DeleteIconFileLocked(item.Icon);
                DeleteTempDirectory(item.Path);
            }
            return removed.Select(Clone).ToList();
        }
    }

    /// <summary>把工作空间移动到指定父级下的指定兄弟之前（beforeId 为空则追加到末尾）。</summary>
    public List<Workspace> Move(string id, string? parentId, string? beforeId = null)
    {
        lock (_gate)
        {
            Workspace item = _items.FirstOrDefault(w => string.Equals(w.Id, id, StringComparison.Ordinal))
                ?? throw new InvalidOperationException("工作空间不存在");
            string? newParent = NormalizeParentLocked(parentId, item.Id);

            var children = new Dictionary<string, List<Workspace>>(StringComparer.Ordinal);
            foreach (Workspace w in _items.OrderBy(w => w.Order))
            {
                if (w.Id == item.Id)
                    continue;
                string key = w.ParentId ?? "";
                if (!children.TryGetValue(key, out List<Workspace>? list))
                    children[key] = list = [];
                list.Add(w);
            }
            item.ParentId = newParent;
            string parentKey = newParent ?? "";
            if (!children.TryGetValue(parentKey, out List<Workspace>? siblings))
                children[parentKey] = siblings = [];
            int insertAt = siblings.Count;
            if (!string.IsNullOrWhiteSpace(beforeId))
            {
                int index = siblings.FindIndex(w => string.Equals(w.Id, beforeId, StringComparison.Ordinal));
                if (index >= 0)
                    insertAt = index;
            }
            siblings.Insert(insertAt, item);
            RebuildOrderLocked(children);
            SaveLocked();
            return _items.Select(Clone).ToList();
        }
    }

    public List<Workspace> Reorder(IReadOnlyList<string> ids)
    {
        lock (_gate)
        {
            var map = _items.ToDictionary(w => w.Id, StringComparer.Ordinal);
            var ordered = new List<Workspace>();
            foreach (string id in ids)
            {
                if (map.Remove(id, out Workspace? item))
                    ordered.Add(item);
            }
            foreach (Workspace rest in _items)
            {
                if (map.ContainsKey(rest.Id))
                    ordered.Add(rest);
            }
            _items = ordered;
            for (int i = 0; i < _items.Count; i++)
                _items[i].Order = i;
            NormalizeTreeAndOrderLocked();
            SaveLocked();
            return _items.Select(Clone).ToList();
        }
    }

    /// <summary>校验父工作空间：空值表示顶级；不能是自身，也不能是自己的后代。</summary>
    private string? NormalizeParentLocked(string? parentId, string? selfId = null)
    {
        if (string.IsNullOrWhiteSpace(parentId))
            return null;
        string id = parentId.Trim();
        if (selfId is not null && string.Equals(id, selfId, StringComparison.Ordinal))
            throw new InvalidOperationException("不能将工作空间设为自己的子工作区");
        Workspace parent = _items.FirstOrDefault(w => string.Equals(w.Id, id, StringComparison.Ordinal))
            ?? throw new InvalidOperationException("父工作空间不存在");
        if (selfId is not null)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            Workspace? cur = parent;
            while (cur is not null && seen.Add(cur.Id))
            {
                if (string.Equals(cur.Id, selfId, StringComparison.Ordinal))
                    throw new InvalidOperationException("不能将工作空间移动到自己的子工作区下");
                cur = cur.ParentId is null ? null : _items.FirstOrDefault(w => w.Id == cur.ParentId);
            }
        }
        return parent.Id;
    }

    /// <summary>清理无效或成环的父子关系，并按树形先序重排 Order 与列表顺序。</summary>
    private void NormalizeTreeAndOrderLocked()
    {
        var byId = new Dictionary<string, Workspace>(StringComparer.Ordinal);
        foreach (Workspace item in _items)
            byId[item.Id] = item;

        foreach (Workspace item in _items)
        {
            if (string.IsNullOrWhiteSpace(item.ParentId))
            {
                item.ParentId = null;
                continue;
            }
            item.ParentId = item.ParentId!.Trim();
            if (item.ParentId == item.Id || !byId.ContainsKey(item.ParentId))
            {
                item.ParentId = null;
                continue;
            }
            var seen = new HashSet<string>(StringComparer.Ordinal) { item.Id };
            string? p = item.ParentId;
            while (p is not null && byId.TryGetValue(p, out Workspace? parent))
            {
                if (!seen.Add(p))
                {
                    item.ParentId = null;
                    break;
                }
                p = parent.ParentId;
            }
        }

        var children = new Dictionary<string, List<Workspace>>(StringComparer.Ordinal);
        foreach (Workspace item in _items.OrderBy(w => w.Order))
        {
            string key = item.ParentId ?? "";
            if (!children.TryGetValue(key, out List<Workspace>? list))
                children[key] = list = [];
            list.Add(item);
        }
        RebuildOrderLocked(children);
    }

    private void RebuildOrderLocked(Dictionary<string, List<Workspace>> children)
    {
        var flat = new List<Workspace>(_items.Count);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        void Visit(string key)
        {
            if (!children.TryGetValue(key, out List<Workspace>? list))
                return;
            foreach (Workspace item in list)
            {
                if (!visited.Add(item.Id))
                    continue;
                flat.Add(item);
                Visit(item.Id);
            }
        }
        Visit("");
        foreach (Workspace item in _items)
        {
            if (visited.Add(item.Id))
            {
                item.ParentId = null;
                flat.Add(item);
            }
        }
        _items = flat;
        for (int i = 0; i < _items.Count; i++)
            _items[i].Order = i;
    }

    private static string NormalizePath(string path)
    {
        string trimmed = (path ?? "").Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(trimmed))
            return "";
        try
        {
            string full = Path.GetFullPath(trimmed);
            // 盘符 / UNC 根目录（如 C:\）保留末尾分隔符，避免 TrimEnd 后变成 "C:" 指向当前目录。
            string? root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                return root;
            return full.TrimEnd('\\', '/');
        }
        catch
        {
            return "";
        }
    }

    private Workspace Clone(Workspace w) => new()
    {
        Id = w.Id,
        Name = w.Name,
        Path = w.Path,
        ParentId = w.ParentId,
        IsCategory = w.IsCategory,
        Color = w.Color,
        Icon = w.Icon,
        ShellId = w.ShellId,
        StartupCommand = w.StartupCommand,
        Order = w.Order,
        LastOpenedAt = w.LastOpenedAt,
        Temporary = IsTemporaryPath(w.Path),
    };

    /// <summary>判断路径是否位于数据目录下的临时工作区根目录内。</summary>
    private bool IsTemporaryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            string full = Path.GetFullPath(path).TrimEnd('\\', '/');
            string root = Path.GetFullPath(_tempDirectory).TrimEnd('\\', '/');
            return full.Equals(root, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>移除临时工作区时一并删除其在数据目录下的目录（其他目录保持不动）。</summary>
    private void DeleteTempDirectory(string? path)
    {
        if (!IsTemporaryPath(path))
            return;
        try
        {
            string full = Path.GetFullPath(path!).TrimEnd('\\', '/');
            if (full.Equals(Path.GetFullPath(_tempDirectory).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                return;
            if (Directory.Exists(full))
                Directory.Delete(full, recursive: true);
        }
        catch
        {
            // 文件被占用等情况下忽略，不影响移除工作空间
        }
    }
}
