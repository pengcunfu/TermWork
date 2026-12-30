using System.Text;
using System.Text.Json;
using SigxorWorkbench.Core.Npm.Models;

namespace SigxorWorkbench.Core.Npm.Services;

/// <summary>
/// 识别工作空间根目录 package.json 中的 scripts，供前端展示并执行包管理器 run 命令。
/// 只做静态解析，不安装依赖，也不执行任何脚本。
/// </summary>
public sealed class NpmService
{
    private const string FileName = "package.json";
    private static readonly string[] KnownManagers = ["npm", "pnpm", "yarn", "bun"];

    public NpmInfo List(string workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(workspacePath))
            return new NpmInfo { Exists = false, File = null, Scripts = [] };

        string path = Path.Combine(workspacePath, FileName);
        if (!File.Exists(path))
            return new NpmInfo { Exists = false, File = null, Scripts = [] };

        return ParseFile(path, workspacePath);
    }

    /// <summary>解析指定 package.json，包管理器按所在目录的锁文件推断。</summary>
    public static NpmInfo ParseFile(string path, string? workspacePath = null)
    {
        string text;
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (IOException ex)
        {
            return Failed(ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return Failed(ex.Message);
        }

        string? directory = workspacePath ?? Path.GetDirectoryName(path);
        return ParseJson(text, directory);
    }

    /// <summary>解析 package.json 文本，按 JSON 中 scripts 的原始顺序返回脚本。</summary>
    public static NpmInfo ParseJson(string json, string? workspacePath = null)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return Failed("package.json 根节点不是 JSON 对象");

            var scripts = new List<NpmScriptInfo>();
            if (doc.RootElement.TryGetProperty("scripts", out JsonElement scriptsElement)
                && scriptsElement.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty prop in scriptsElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.String)
                        continue;
                    string command = prop.Value.GetString() ?? "";
                    if (command.Length == 0)
                        continue;
                    scripts.Add(new NpmScriptInfo { Name = prop.Name, Command = command });
                }
            }

            return new NpmInfo
            {
                Exists = true,
                File = FileName,
                PackageManager = DetectPackageManager(doc.RootElement, workspacePath),
                Scripts = scripts,
            };
        }
        catch (JsonException ex)
        {
            return Failed($"package.json 解析失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 推断执行脚本使用的包管理器：优先 packageManager 字段，其次根目录锁文件，默认 npm。
    /// </summary>
    public static string DetectPackageManager(JsonElement root, string? workspacePath)
    {
        if (root.TryGetProperty("packageManager", out JsonElement element)
            && element.ValueKind == JsonValueKind.String)
        {
            string raw = element.GetString() ?? "";
            string name = raw.Split('@', 2)[0].Trim().ToLowerInvariant();
            if (KnownManagers.Contains(name))
                return name;
        }

        if (!string.IsNullOrWhiteSpace(workspacePath) && Directory.Exists(workspacePath))
        {
            if (File.Exists(Path.Combine(workspacePath, "pnpm-lock.yaml")))
                return "pnpm";
            if (File.Exists(Path.Combine(workspacePath, "yarn.lock")))
                return "yarn";
            if (File.Exists(Path.Combine(workspacePath, "bun.lockb"))
                || File.Exists(Path.Combine(workspacePath, "bun.lock")))
                return "bun";
            if (File.Exists(Path.Combine(workspacePath, "package-lock.json"))
                || File.Exists(Path.Combine(workspacePath, "npm-shrinkwrap.json")))
                return "npm";
        }
        return "npm";
    }

    private static NpmInfo Failed(string error) => new()
    {
        Exists = true,
        File = FileName,
        Scripts = [],
        Error = error,
    };
}
