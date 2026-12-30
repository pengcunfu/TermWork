using SigxorWorkbench.Core.Makefiles.Models;
using SigxorWorkbench.Core.Makefiles.Services;

namespace SigxorWorkbench.Tests;

public class MakefileServiceTests
{
    [Fact]
    public void ParseLines_ExtractsTargetsAndDescriptions()
    {
        string[] lines =
        [
            "# header comment",
            ".DEFAULT_GOAL := build",
            ".PHONY: build test lint",
            "APP_ID := demo",
            "help:",
            "\t@echo \"  make build     Build the app\"",
            "\t@echo \"  make test      Run tests\"",
            "\t@echo \"  make upgrade UPGRADE_ARGS=-DryRun    show dry run\"",
            "build: ## Compile sources",
            "\t@echo building",
            "test:",
            "\t@echo testing",
            "lint: ## Lint sources",
            "\t@echo linting",
            "# Run a dry run",
            "# with extra flags",
            "dry-run: build",
            "\t@echo dry",
            "clean:",
            "\t@rm -rf out",
        ];

        List<MakefileTargetInfo> targets = MakefileService.ParseLines(lines);

        Assert.Equal(["help", "build", "test", "lint", "dry-run", "clean"], targets.Select(t => t.Name).ToArray());
        Assert.Single(targets, t => t.IsDefault);
        Assert.True(targets.Single(t => t.Name == "build").IsDefault);
        Assert.Equal("Build the app", targets.Single(t => t.Name == "build").Description);
        Assert.Equal("Run tests", targets.Single(t => t.Name == "test").Description);
        Assert.Equal("Lint sources", targets.Single(t => t.Name == "lint").Description);
        Assert.Equal("Run a dry run with extra flags", targets.Single(t => t.Name == "dry-run").Description);
        Assert.Null(targets.Single(t => t.Name == "help").Description);
        Assert.Null(targets.Single(t => t.Name == "clean").Description);
    }

    [Fact]
    public void ParseLines_UsesFirstTargetAsDefaultWhenNoDefaultGoal()
    {
        string[] lines =
        [
            "first:",
            "\t@echo first",
            "second:",
            "\t@echo second",
        ];

        List<MakefileTargetInfo> targets = MakefileService.ParseLines(lines);

        Assert.Equal(["first", "second"], targets.Select(t => t.Name).ToArray());
        Assert.True(targets[0].IsDefault);
        Assert.False(targets[1].IsDefault);
    }

    [Fact]
    public void ParseLines_HandlesMultipleTargetsAndSkipsPatternRules()
    {
        string[] lines =
        [
            "all clean: ## Shared description",
            "\t@echo ok",
            "%.o: %.c",
            "\t$(CC) -c $< -o $@",
        ];

        List<MakefileTargetInfo> targets = MakefileService.ParseLines(lines);

        Assert.Equal(["all", "clean"], targets.Select(t => t.Name).ToArray());
        Assert.Equal("Shared description", targets[0].Description);
        Assert.Equal("Shared description", targets[1].Description);
    }

    [Fact]
    public void List_ReadsMakefileInWorkspaceRoot()
    {
        using var tmp = new TempDir();
        File.WriteAllText(
            Path.Combine(tmp.Path, "Makefile"),
            "build: ## 构建项目\n\tdotnet build\nverify:\n\t@echo ok\n",
            new System.Text.UTF8Encoding(false));

        var service = new MakefileService();
        MakefileInfo info = service.List(tmp.Path);

        Assert.True(info.Exists);
        Assert.Equal("Makefile", info.File);
        Assert.Equal(["build", "verify"], info.Targets.Select(t => t.Name).ToArray());
        Assert.Equal("构建项目", info.Targets[0].Description);
        Assert.True(info.Targets[0].IsDefault);
    }

    [Fact]
    public void List_FallsBackToGnuMakefileAndReportsMissing()
    {
        using var tmp = new TempDir();
        var service = new MakefileService();

        MakefileInfo missing = service.List(tmp.Path);
        Assert.False(missing.Exists);
        Assert.Empty(missing.Targets);

        File.WriteAllText(Path.Combine(tmp.Path, "GNUmakefile"), "run:\n\t@echo run\n");
        MakefileInfo info = service.List(tmp.Path);
        Assert.True(info.Exists);
        Assert.Equal("GNUmakefile", info.File);
        Assert.Equal(["run"], info.Targets.Select(t => t.Name).ToArray());
    }
}
