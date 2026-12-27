using Moko.Publishing;

namespace Moko.Tests;

/// <summary>
/// IEffectExecutor 脚本化测试替身：记录所有 BrowserAction 与 ObservationQuery，
/// 由测试用 OnObserve / OnExecuteAsync 模拟页面跳转、弹层开关、点击与滚动后的 DOM 变化。
/// </summary>
internal sealed class FakeEffectExecutor : IEffectExecutor
{
    public List<BrowserAction> Actions { get; } = [];
    public List<ObservationQuery> Observations { get; } = [];
    public List<Observation> PassedObservations { get; } = [];
    public int AfterActionCalls { get; private set; }

    public Func<ObservationQuery, Observation> OnObserve { get; set; } = _ =>
        new Observation { Url = "https://www.xiaohongshu.com/explore", TabId = 1, Window = new BrowserWindowMetrics(0, 0, 1440, 900, 1440, 810, 2) };

    public Func<BrowserAction, Observation, Task>? OnExecuteAsync { get; set; }

    public List<ulong?> PreparedTabs { get; } = [];
    public Func<ulong?, Task>? OnPrepareAsync { get; set; }

    public async Task PrepareInteractiveTabAsync(ulong? tabId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PreparedTabs.Add(tabId);
        if (OnPrepareAsync is not null) await OnPrepareAsync(tabId);
    }

    public bool IsConnected => true;

    public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Observations.Add(query);
        var obs = OnObserve(query);
        return Task.FromResult(obs);
    }

    public async Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Actions.Add(action);
        PassedObservations.Add(observation);
        if (OnExecuteAsync is not null) await OnExecuteAsync(action, observation);
    }

    public Task AfterActionAsync(CancellationToken cancellationToken)
    {
        AfterActionCalls++;
        return Task.CompletedTask;
    }
}
