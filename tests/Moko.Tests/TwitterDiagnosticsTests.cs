using Avalonia.Headless.XUnit;
using Moko.Domain;
using Moko.Desktop.ViewModels;
using Moko.Publishing;
using Moko.Publishing.Twitter;
using Xunit;

namespace Moko.Tests;

public sealed class TwitterDiagnosticsTests
{
    private static DiagnosticsViewModel CreateVm(out SimulatedDiagnosticsExecutor executor)
    {
        executor = new SimulatedDiagnosticsExecutor();
        return new DiagnosticsViewModel(new SerialRunner(new RunLimits(120, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1))), executor, new FakeInteractions());
    }

    [AvaloniaFact]
    public void Selecting_text_only_scenario_applies_valid_pure_text_defaults_and_restores_on_switch_back()
    {
        var vm = CreateVm(out _);
        vm.AssetPath = "/tmp/already-picked.png"; // 用户已选图，切 text-only 也应清空
        vm.SelectedFlow = vm.Flows.Single(f => f.PlatformId == PlatformIds.Twitter);

        var textOnly = vm.Scenarios.Single(s => s.Id == "text-only");
        vm.SelectedScenario = textOnly;

        Assert.Contains("纯文字", vm.Body, StringComparison.Ordinal);
        Assert.Empty(vm.AssetPath);
        Assert.False(string.IsNullOrWhiteSpace(vm.MockTopics));
        var adapter = new TwitterAdapter();
        var draft = new PublishDraft("d", "twitter", 1, 1, "", vm.Body, [], vm.MockTopics.Split(',', '，'), []);
        Assert.Empty(adapter.Validate(draft)); // 预设本身即可通过正式校验

        vm.SelectedScenario = vm.Scenarios.Single(s => s.Id == "normal");
        Assert.DoesNotContain("纯文字", vm.Body, StringComparison.Ordinal);
        Assert.Empty(vm.AssetPath);
    }

    [AvaloniaFact]
    public void Switching_scenarios_does_not_overwrite_user_edited_fields()
    {
        var vm = CreateVm(out _);
        vm.SelectedFlow = vm.Flows.Single(f => f.PlatformId == PlatformIds.Twitter);
        vm.SelectedScenario = vm.Scenarios.Single(s => s.Id == "text-only");

        vm.Body = "用户自己写的正文，不想被切场景覆盖";
        vm.AssetPath = "/tmp/user-picked.png";

        vm.SelectedScenario = vm.Scenarios.Single(s => s.Id == "captcha");

        Assert.Equal("用户自己写的正文，不想被切场景覆盖", vm.Body);
        Assert.Equal("/tmp/user-picked.png", vm.AssetPath);
    }

    [AvaloniaFact]
    public async Task Running_normal_twitter_mock_via_fake_executor_reports_completed()
    {
        var vm = CreateVm(out var executor);
        vm.SelectedFlow = vm.Flows.Single(f => f.PlatformId == PlatformIds.Twitter);
        vm.MockScenario = "normal";
        vm.Body = "离线诊断测试正文";
        vm.MockTopics = "测试";

        await vm.RunSelectedCommand.ExecuteAsync(null);

        Assert.False(vm.Busy);
        Assert.Equal("本地流程已完成", vm.ResultTitle);
        Assert.False(vm.ResultIsError);
        Assert.Contains("\"status\":\"succeeded\"", vm.Output, StringComparison.Ordinal);
        Assert.Contains(executor.Actions, a => a.Committing);
        Assert.Equal(1, executor.Actions.Count(a => a.Committing));
    }

    [AvaloniaFact]
    public async Task Running_account_change_via_fake_executor_reports_needs_check()
    {
        var vm = CreateVm(out var executor);
        executor.PostChangesAccount = true;
        vm.SelectedFlow = vm.Flows.Single(f => f.PlatformId == PlatformIds.Twitter);
        vm.MockScenario = "account-change";
        vm.Body = "账号变化测试正文";

        await vm.RunSelectedCommand.ExecuteAsync(null);

        Assert.Equal("流程需要检查", vm.ResultTitle);
        Assert.True(vm.ResultIsError);
        Assert.Contains("\"status\":\"needs_human\"", vm.Output, StringComparison.Ordinal);
        Assert.Contains("账号", vm.ResultMessage, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task Cancel_during_twitter_diagnostic_stops_and_reports_cancelled()
    {
        var vm = CreateVm(out var executor);
        executor.BlockBeforeCompletion = true;
        vm.SelectedFlow = vm.Flows.Single(f => f.PlatformId == PlatformIds.Twitter);
        vm.Body = "取消路径测试";

        var runTask = vm.RunSelectedCommand.ExecuteAsync(null);
        for (var i = 0; i < 200 && !executor.ReachedBlock; i++) await Task.Delay(10);
        Assert.True(executor.ReachedBlock, "诊断未到达阻塞点");

        vm.CancelCommand.Execute(null);
        await runTask;

        Assert.False(vm.Busy);
        Assert.Equal("流程需要检查", vm.ResultTitle);
        Assert.Contains("取消", vm.ResultMessage, StringComparison.Ordinal);
        Assert.NotEmpty(vm.Output);
        Assert.DoesNotContain(executor.Actions, a => a.Committing);
    }

    [Fact]
    public async Task Runner_reports_cancelled_when_token_cancelled_during_observation()
    {
        var cts = new CancellationTokenSource();
        var executor = new CancellingExecutor(cts, cancelInObserve: true);
        var result = await new SerialRunner().RunAsync(new TwitterAdapter(), executor,
            new PublishDraft("d", "twitter", 1, 1, "", "取消测试", [], [], new System.Text.Json.Nodes.JsonObject { ["editor_url"] = "https://x.com/compose/post" }), cts.Token);

        Assert.Equal(PublishTaskStatus.Cancelled, result.Status);
        Assert.Contains("取消", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Events, e => e.Kind == "action_started" && e.Detail["committing"]?.GetValue<bool>() == true);
    }

    [Fact]
    public async Task Runner_reports_cancelled_not_failed_when_cancelled_during_wait_action()
    {
        var cts = new CancellationTokenSource();
        // 初始观察返回未在编辑器 -> 适配器发 Navigate，在 Navigate 动作执行中取消
        var executor = new CancellingExecutor(cts, cancelInObserve: false);
        var result = await new SerialRunner().RunAsync(new TwitterAdapter(), executor,
            new PublishDraft("d", "twitter", 1, 1, "", "取消测试", [], [], new System.Text.Json.Nodes.JsonObject { ["editor_url"] = "https://x.com/compose/post" }), cts.Token);

        Assert.Equal(PublishTaskStatus.Cancelled, result.Status);
        Assert.Contains(result.Events, e => e.Kind == "cancelled");
    }

    private sealed class CancellingExecutor(CancellationTokenSource cts, bool cancelInObserve) : IEffectExecutor
    {
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            if (cancelInObserve)
            {
                cts.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            return Task.FromResult(new Observation { Url = "about:blank", Window = new BrowserWindowMetrics(0, 0, 1000, 760, 1000, 760, 2) });
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            if (!cancelInObserve)
            {
                cts.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            return Task.CompletedTask;
        }
    }

    private sealed class SimulatedDiagnosticsExecutor : IEffectExecutor
    {
        public List<BrowserAction> Actions { get; } = [];
        public bool PostChangesAccount { get; set; }
        public bool BlockBeforeCompletion { get; set; }
        public bool ReachedBlock { get; private set; }

        private string _body = "";
        private readonly List<string> _images = [];
        private string _account = "moko_local";
        private string _url = "http://localhost:8765/fixtures/twitter/?scenario=normal";
        private string? _toast;

        public Task BeforeTaskAsync(string? entryUrl, CancellationToken cancellationToken)
        {
            if (entryUrl is not null) _url = entryUrl;
            return Task.CompletedTask;
        }

        public async Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            if (BlockBeforeCompletion && _body.Length > 0)
            {
                ReachedBlock = true;
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            var elements = new List<ElementSnapshot>
            {
                new() { Key = "twitter.body", Role = "textbox", Value = _body, Bounds = new Rect(100, 100, 500, 150), Visible = true, Enabled = true, Focused = true, CaretAtEnd = true },
                new() { Key = "twitter.file", Role = "file", Visible = false, Enabled = true, Multiple = true, Bounds = new Rect(0, 0, 0, 0), Attributes = new Dictionary<string, string> { ["accept"] = "image/png", ["id"] = "file" } },
                new() { Key = "twitter.upload_surface", Role = "button", Text = "图片", Visible = true, Enabled = true, Bounds = new Rect(100, 300, 80, 32), Attributes = new Dictionary<string, string> { ["data-testid"] = "toolBarAttachmentButton" } },
                new() { Key = "twitter.post", Role = "button", Text = "Post", Visible = true, Enabled = true, Bounds = new Rect(500, 400, 90, 36) },
                new() { Key = "twitter.profile_link", Role = "link", Visible = true, Enabled = true, Bounds = new Rect(20, 420, 140, 40), Attributes = new Dictionary<string, string> { ["href"] = "/" + _account } },
            };
            for (var i = 0; i < _images.Count; i++)
            {
                elements.Add(new ElementSnapshot { Key = "twitter.preview", Bounds = new Rect(100 + i * 110, 260, 100, 60), Visible = true, Enabled = true });
            }
            if (_toast is not null)
            {
                elements.Add(new ElementSnapshot { Key = "twitter.toast", Text = _toast, Bounds = new Rect(300, 10, 260, 40), Visible = true, Enabled = true });
            }
            return new Observation
            {
                Url = _url,
                TabId = 5,
                Elements = elements,
                Window = new BrowserWindowMetrics(0, 0, 1000, 760, 1000, 760, 2),
            };
        }

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            Actions.Add(action);
            switch (action.Kind)
            {
                case ActionType.UploadFiles:
                    _images.AddRange(action.Paths!);
                    break;
                case ActionType.PasteText:
                    _body = action.Text ?? "";
                    break;
                case ActionType.InsertText:
                    _body += action.Text ?? "";
                    break;
                case ActionType.Click when action.Committing:
                    if (PostChangesAccount) _account = "other_account";
                    _toast = "Your post was sent. View";
                    break;
            }
            return Task.CompletedTask;
        }
    }
}
