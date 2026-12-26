using Xunit;

namespace Moko.Tests;

public sealed class PlatformSensingDocsTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Makefile"))) return dir.FullName;
            dir = dir.Parent!;
        }
        throw new DirectoryNotFoundException("找不到仓库根目录");
    }

    private static string ReadDoc(string relative) => File.ReadAllText(Path.Combine(RepoRoot(), relative));

    [Fact]
    public void Docs_describe_dual_track_boundary_and_precise_model_tool_limits()
    {
        var readme = ReadDoc("README.md");
        var aiNotes = ReadDoc("docs/ai-and-release.md");
        var devPlan = ReadDoc("docs/development-plan.md");

        Assert.Contains("get_browser_context", readme);
        Assert.Contains("verify_platform_selectors", aiNotes);
        Assert.Contains("IPlatformSensingService", devPlan);
        Assert.Contains("正式创作发布路径", readme);
        Assert.DoesNotContain("不使用 CDP 或扩展 DOM 写入。", readme);
        Assert.DoesNotContain("macOS 执行输入；禁止 CDP", devPlan);
        Assert.Contains("正式发布路径固定只读扩展", devPlan);
        Assert.Contains("prepare_publish", aiNotes);
        Assert.Contains("untrusted_web_content", aiNotes);
    }

    [Fact]
    public void Runbook_contains_reload_rules_and_four_explicitly_manual_chrome_acceptance_items()
    {
        var runbook = ReadDoc("docs/phase-2-runbook.md");
        Assert.Contains("chrome://extensions", runbook);
        Assert.Contains("debugger", runbook);
        Assert.Contains("正在调试此浏览器", runbook);
        Assert.Contains("protected_commit_target", runbook);
        Assert.Contains("synthetic_live_capture_pending", runbook);
        Assert.Contains("手动验收", runbook);

        var manualMarkers = runbook.Split('\n').Count(line => line.Contains("【手动】", StringComparison.Ordinal));
        Assert.True(manualMarkers >= 4, $"运行手册应至少包含 4 条明确标注【手动】的真实 Chrome 验收项，实际 {manualMarkers}");
        Assert.Contains("断开全部调试器", runbook);
        Assert.Contains("<redacted>", runbook);
    }
}
