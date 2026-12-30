using SigxorWorkbench.Core.Npm.Models;
using SigxorWorkbench.Core.Npm.Services;

namespace SigxorWorkbench.Tests;

public class NpmServiceTests
{
    [Fact]
    public void ParseJson_ExtractsScriptsInOrder()
    {
        const string json = """
        {
          "name": "demo",
          "scripts": {
            "dev": "vite",
            "build": "vue-tsc --noEmit && vite build",
            "test": "vitest run"
          }
        }
        """;

        NpmInfo info = NpmService.ParseJson(json);

        Assert.True(info.Exists);
        Assert.Equal("package.json", info.File);
        Assert.Equal("npm", info.PackageManager);
        Assert.Null(info.Error);
        Assert.Equal(["dev", "build", "test"], info.Scripts.Select(s => s.Name).ToArray());
        Assert.Equal("vite", info.Scripts[0].Command);
        Assert.Equal("vue-tsc --noEmit && vite build", info.Scripts[1].Command);
    }

    [Fact]
    public void ParseJson_HandlesMissingAndInvalidScripts()
    {
        NpmInfo missing = NpmService.ParseJson("""{"name":"demo"}""");
        Assert.True(missing.Exists);
        Assert.Empty(missing.Scripts);

        NpmInfo weird = NpmService.ParseJson("""{"scripts":{"ok":"echo ok","num":1,"empty":"","obj":{}}}""");
        Assert.Equal(["ok"], weird.Scripts.Select(s => s.Name).ToArray());
    }

    [Fact]
    public void ParseJson_ReportsMalformedJson()
    {
        NpmInfo info = NpmService.ParseJson("{ not json");

        Assert.True(info.Exists);
        Assert.Empty(info.Scripts);
        Assert.NotNull(info.Error);
    }

    [Fact]
    public void ParseJson_DetectsPackageManagerFromField()
    {
        NpmInfo pnpm = NpmService.ParseJson("""{"packageManager":"pnpm@10.0.0","scripts":{"dev":"vite"}}""");
        Assert.Equal("pnpm", pnpm.PackageManager);

        NpmInfo yarn = NpmService.ParseJson("""{"packageManager":"yarn@4.1.0"}""");
        Assert.Equal("yarn", yarn.PackageManager);

        NpmInfo unknown = NpmService.ParseJson("""{"packageManager":"deno@2.0.0"}""");
        Assert.Equal("npm", unknown.PackageManager);
    }

    [Fact]
    public void ParseJson_DetectsPackageManagerFromLockFile()
    {
        using var tmp = new TempDir();
        File.WriteAllText(Path.Combine(tmp.Path, "pnpm-lock.yaml"), "lockfileVersion: '9.0'");
        Assert.Equal("pnpm", NpmService.ParseJson("""{"scripts":{}}""", tmp.Path).PackageManager);

        using var yarnTmp = new TempDir();
        File.WriteAllText(Path.Combine(yarnTmp.Path, "yarn.lock"), "");
        Assert.Equal("yarn", NpmService.ParseJson("""{"scripts":{}}""", yarnTmp.Path).PackageManager);

        using var bunTmp = new TempDir();
        File.WriteAllText(Path.Combine(bunTmp.Path, "bun.lock"), "");
        Assert.Equal("bun", NpmService.ParseJson("""{"scripts":{}}""", bunTmp.Path).PackageManager);

        using var npmTmp = new TempDir();
        File.WriteAllText(Path.Combine(npmTmp.Path, "package-lock.json"), "{}");
        Assert.Equal("npm", NpmService.ParseJson("""{"scripts":{}}""", npmTmp.Path).PackageManager);
    }

    [Fact]
    public void List_ReadsPackageJsonInWorkspaceRoot()
    {
        using var tmp = new TempDir();
        File.WriteAllText(
            Path.Combine(tmp.Path, "package.json"),
            """{"name":"demo","scripts":{"dev":"vite","build":"vite build"}}""",
            new System.Text.UTF8Encoding(false));

        var service = new NpmService();
        NpmInfo info = service.List(tmp.Path);

        Assert.True(info.Exists);
        Assert.Equal("package.json", info.File);
        Assert.Equal(["dev", "build"], info.Scripts.Select(s => s.Name).ToArray());
        Assert.Equal("vite build", info.Scripts[1].Command);
    }

    [Fact]
    public void List_ReportsMissingPackageJson()
    {
        using var tmp = new TempDir();
        var service = new NpmService();

        NpmInfo info = service.List(tmp.Path);

        Assert.False(info.Exists);
        Assert.Empty(info.Scripts);
        Assert.Equal("npm", info.PackageManager);
    }
}
