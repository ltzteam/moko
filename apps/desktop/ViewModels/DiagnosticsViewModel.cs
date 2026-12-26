using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Moko.Domain;
using Moko.Publishing;
using Moko.Publishing.Twitter;
using Moko.Publishing.Xiaohongshu;

namespace Moko.Desktop.ViewModels;

public sealed record DiagnosticFlow(string PlatformId, string Name, string Description)
{
    public bool IsMock => PlatformId != PlatformIds.LocalFixture;
    public bool ShowTitle => PlatformId != PlatformIds.Twitter;
}
public sealed record DiagnosticScenario(string Id, string Name, string Description);

public sealed partial class DiagnosticsViewModel : ViewModelBase
{
    private readonly SerialRunner _runner;
    private readonly IEffectExecutor _executor;
    private readonly IUserInteractions _interactions;
    private readonly Moko.Application.IPlatformSensingService? _sensing;
    private readonly Moko.Publishing.IBrowserPrimitiveTransport? _primitives;
    private readonly Moko.Application.DiagnosticEvidenceStore _evidenceStore;
    private readonly System.Threading.SemaphoreSlim? _browserGate;
    private readonly PlatformRegistry? _platforms;
    private readonly Action<string>? _revealInFolder;
    private CancellationTokenSource? _cancellation;
    private CancellationTokenSource? _senseCts;
    private readonly DiagnosticSessionState _cdpSession;

    private static readonly IReadOnlyList<DiagnosticScenario> XhsScenarios =
    [
        new("normal", "正常发布", "逐图上传、readback、话题候选、提交前复核和成功页"),
        new("guide", "首次上传引导", "首次上传后出现图片编辑引导"),
        new("plain-topics", "纯文本话题", "不出现话题候选，验证纯文本回退"),
        new("existing", "页面已有内容", "页面已有标题和正文，自动化必须停止而不是覆盖"),
        new("login", "需要登录", "进入人工登录状态"),
        new("captcha", "安全验证", "显示安全验证并停止自动化"),
        new("upload-mismatch", "上传数量异常", "上传后预览数量不符并停止"),
        new("account-change", "账号发生变化", "提交后账号改变，转为人工核对"),
        new("no-success", "缺少成功证据", "提交后页面不变化，不能误报成功"),
        new("error-dialog", "未知错误弹层", "提交后出现错误弹层，转为人工核对"),
        new("length-error", "内容长度错误", "标题或正文超长，禁止提交"),
    ];

    private static readonly IReadOnlyList<DiagnosticScenario> TwitterScenarios =
    [
        new("normal", "正常发布", "配图/正文填写、上传进度条等待、回读核验、点击发帖与成功提示"),
        new("text-only", "纯文字发布", "不带图片发布正文与话题，验证纯文字链路"),
        new("slow-load", "慢加载弹窗", "模拟 x.com 慢加载，撰写弹窗延迟约 4 秒才出现，期间背景页有内联撰写框诱饵"),
        new("existing", "页面已有内容", "编辑器已有其他文字，自动化停止而不覆盖"),
        new("login", "需要登录", "跳转到登录页并停止自动化"),
        new("captcha", "安全验证", "出现安全验证对话框并停止"),
        new("upload-mismatch", "图片数量异常", "上传后预览数量不符并停止"),
        new("account-change", "账号发生变化", "提交后登录账号变化（即使出现成功提示也转人工）"),
        new("no-success", "缺少成功证据", "点击后无成功提示，不能误报成功"),
        new("error-dialog", "异常弹层", "提交后出现非编辑器弹层，转为人工核对"),
        new("length-error", "内容超长错误", "页面出现超长错误提示时禁止提交"),
    ];

    public DiagnosticsViewModel(
        SerialRunner runner,
        IEffectExecutor executor,
        IUserInteractions interactions,
        Moko.Application.IPlatformSensingService? sensing = null,
        Moko.Publishing.IBrowserPrimitiveTransport? primitives = null,
        Moko.Application.DiagnosticEvidenceStore? evidenceStore = null,
        System.Threading.SemaphoreSlim? browserGate = null,
        PlatformRegistry? platforms = null,
        Action<string>? revealInFolder = null,
        DiagnosticSessionState? cdpSession = null)
    {
        _runner = runner;
        _executor = executor;
        _interactions = interactions;
        _sensing = sensing;
        _primitives = primitives;
        _evidenceStore = evidenceStore ?? new Moko.Application.DiagnosticEvidenceStore();
        _browserGate = browserGate;
        _platforms = platforms;
        _revealInFolder = revealInFolder;
        _cdpSession = cdpSession ?? new DiagnosticSessionState();
        _selectedFlow = Flows[0];
        _scenarios = XhsScenarios;
        _selectedScenario = XhsScenarios[0];
        _selectedExpectedPlatform = ExpectedPlatformOptions[0];
        _selectedSelectorFilter = SelectorFilterOptions[0];
        InitializeLabState();
    }

    public IReadOnlyList<DiagnosticFlow> Flows { get; } =
    [
        new(PlatformIds.Xiaohongshu, "小红书高保真 Mock", "使用正式小红书发布状态机，在本地模拟上传、话题、提交与异常页面。"),
        new(PlatformIds.Twitter, "Twitter 本地 Mock", "使用正式 Twitter 发布状态机，在本地模拟图片、正文、发帖与异常页面。"),
        new(PlatformIds.LocalFixture, "基础本地 fixture", "验证基础页面填写、图片上传与提交，不模拟真实社区。"),
    ];

    [ObservableProperty] private DiagnosticFlow _selectedFlow;
    [ObservableProperty] private IReadOnlyList<DiagnosticScenario> _scenarios;
    [ObservableProperty] private DiagnosticScenario _selectedScenario;
    [ObservableProperty] private string _title = "本地测试标题";
    [ObservableProperty] private string _body = "这是一篇只发布到本地测试页的正文。";
    [ObservableProperty] private string _assetPath = "";
    [ObservableProperty] private string _mockScenario = "normal";
    [ObservableProperty] private string _mockTopics = "本地测试";
    [ObservableProperty] private string _output = "原始运行输出会显示在这里。先启动 make fixture，再运行本地流程。";
    [ObservableProperty] private string _resultTitle = "准备就绪";
    [ObservableProperty] private string _resultMessage = "所有流程只访问本机 fixture，不连接真实社区。";
    [ObservableProperty] private bool _hasResult;
    [ObservableProperty] private bool _resultIsError;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _showAdvanced;

    partial void OnSelectedFlowChanged(DiagnosticFlow value)
    {
        Scenarios = value.PlatformId == PlatformIds.Twitter ? TwitterScenarios : XhsScenarios;
        SelectedScenario = Scenarios[0];
        MockScenario = SelectedScenario.Id;
    }

    partial void OnSelectedScenarioChanged(DiagnosticScenario value)
    {
        MockScenario = value.Id;
        var nextPreset = ScenarioPreset(value.Id);
        // 仅当字段仍等于上一次预设值时跟随更新；用户手动改过的字段保持原样，不被切场景悄悄覆盖。
        if (Body == _scenarioPreset.Body) Body = nextPreset.Body;
        // text-only 场景始终清空图片路径保证纯文字语义；其余场景仅在未手改时跟随预设。
        if (value.Id == "text-only" || AssetPath == _scenarioPreset.AssetPath) AssetPath = nextPreset.AssetPath;
        if (MockTopics == _scenarioPreset.Topics) MockTopics = nextPreset.Topics;
        _scenarioPreset = nextPreset;
    }

    private (string Body, string AssetPath, string Topics) _scenarioPreset = ("这是一篇只发布到本地测试页的正文。", "", "本地测试");

    private static (string Body, string AssetPath, string Topics) ScenarioPreset(string scenarioId) =>
        scenarioId == "text-only"
            ? ("这是一条纯文字的本地测试动态，验证不选择图片时的完整提交流程。", "", "纯文字测试")
            : ("这是一篇只发布到本地测试页的正文。", "", "本地测试");

    [RelayCommand]
    private async Task PickAssetAsync()
    {
        var paths = await _interactions.PickImagesAsync();
        if (paths.Count > 0) AssetPath = string.Join(Environment.NewLine, paths);
    }

    [RelayCommand]
    private async Task ObserveAsync()
    {
        try
        {
            var observation = await _executor.ObserveAsync(new ObservationQuery(), CancellationToken.None);
            Output = JsonSerializer.Serialize(observation, MokoJson.Options);
            SetResult("页面观察已读取", "已在高级区域显示原始观察数据。", false, true);
        }
        catch (Exception error) { Fail(error); }
    }

    [RelayCommand]
    private Task RunSelectedAsync() => SelectedFlow.PlatformId switch
    {
        PlatformIds.Xiaohongshu => RunXiaohongshuMockAsync(),
        PlatformIds.Twitter => RunTwitterMockAsync(),
        _ => RunFixtureAsync(),
    };

    [RelayCommand]
    private async Task RunFixtureAsync()
    {
        if (Busy) return;
        BeginRun("正在运行基础本地流程…");
        try
        {
            var draft = new PublishDraft(Guid.NewGuid().ToString(), "local-fixture", 1, 1, Title, Body, AssetPaths(), [], []);
            var result = await _runner.RunAsync(new LocalFixtureAdapter(), _executor, draft, _cancellation!.Token);
            Complete(result);
        }
        catch (Exception error) { Fail(error); }
        finally { EndRun(); }
    }

    [RelayCommand]
    private async Task OpenMockAsync()
    {
        try
        {
            await _executor.BeforeTaskAsync(MockUrl(), CancellationToken.None);
            SetResult("已打开本地 Mock", "可以检查页面，或返回 Moko 运行所选场景。", false, true);
        }
        catch (Exception error) { Fail(error); }
    }

    [RelayCommand]
    private async Task RunXiaohongshuMockAsync()
    {
        if (Busy) return;
        var scenarioName = Scenarios.FirstOrDefault(item => item.Id == MockScenario)?.Name ?? MockScenario;
        BeginRun($"正在运行“{scenarioName}”场景…");
        try
        {
            var config = new JsonObject { ["editor_url"] = MockUrl() };
            var topics = MockTopics.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries);
            var draft = new PublishDraft(Guid.NewGuid().ToString(), "xiaohongshu", 1, 1, Title, Body, AssetPaths(), topics, config);
            var result = await _runner.RunAsync(new XiaohongshuAdapter(), _executor, draft, _cancellation!.Token);
            Complete(result);
        }
        catch (Exception error) { Fail(error); }
        finally { EndRun(); }
    }

    [RelayCommand]
    private async Task RunTwitterMockAsync()
    {
        if (Busy) return;
        var scenarioName = Scenarios.FirstOrDefault(item => item.Id == MockScenario)?.Name ?? MockScenario;
        BeginRun($"正在运行 Twitter Mock「{scenarioName}」场景…");
        try
        {
            var config = new JsonObject { ["editor_url"] = MockUrl() };
            var topics = MockTopics.Split([',', '，'], StringSplitOptions.RemoveEmptyEntries);
            var draft = new PublishDraft(Guid.NewGuid().ToString(), "twitter", 1, 1, "", Body, AssetPaths(), topics, config);
            var result = await _runner.RunAsync(new TwitterAdapter(), _executor, draft, _cancellation!.Token);
            Complete(result);
        }
        catch (Exception error) { Fail(error); }
        finally { EndRun(); }
    }

    [RelayCommand]
    private void Cancel()
    {
        _cancellation?.Cancel();
        _senseCts?.Cancel();
    }

    private void BeginRun(string message)
    {
        Busy = true;
        HasResult = false;
        ResultIsError = false;
        ResultTitle = "诊断运行中";
        ResultMessage = message;
        Output = "";
        _cancellation = new CancellationTokenSource();
    }

    private void Complete(PublishTaskResult result)
    {
        Output = MokoJson.Serialize(result);
        var succeeded = result.Status == PublishTaskStatus.Succeeded;
        SetResult(succeeded ? "本地流程已完成" : "流程需要检查", result.Message ?? result.Status.ToString(), !succeeded, true);
    }

    private void Fail(Exception error) => SetResult("诊断未完成", error.Message, true, true);

    private void SetResult(string title, string message, bool isError, bool hasResult)
    {
        ResultTitle = title;
        ResultMessage = message;
        ResultIsError = isError;
        HasResult = hasResult;
        if (string.IsNullOrWhiteSpace(Output)) Output = message;
    }

    private void EndRun()
    {
        Busy = false;
        _cancellation?.Dispose();
        _cancellation = null;
    }

    private string[] AssetPaths() => AssetPath.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private string MockUrl()
    {
        var folder = SelectedFlow.PlatformId == PlatformIds.Twitter ? "twitter" : "xiaohongshu-creator";
        return $"http://localhost:8765/fixtures/{folder}/?scenario={Uri.EscapeDataString(MockScenario)}";
    }
}
