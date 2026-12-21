using System.Text.Json.Nodes;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class RunnerTests
{
    [Fact]
    public async Task Commit_failure_requires_human_and_never_retries_commit()
    {
        var executor = new FixtureExecutor { FailCommit = true };
        var result = await new SerialRunner().RunAsync(new LocalFixtureAdapter(), executor, Draft(), CancellationToken.None);
        Assert.Equal(PublishTaskStatus.NeedsHuman, result.Status);
        Assert.Single(executor.Actions, action => action.Committing);
    }

    [Fact]
    public async Task Cancellation_after_commit_also_requires_human()
    {
        using var cancellation = new CancellationTokenSource();
        var executor = new FixtureExecutor { CancelOnCommit = cancellation };
        var result = await new SerialRunner().RunAsync(new LocalFixtureAdapter(), executor, Draft(), cancellation.Token);
        Assert.Equal(PublishTaskStatus.NeedsHuman, result.Status);
        Assert.Single(executor.Actions, action => action.Committing);
    }

    [Fact]
    public async Task Success_requires_explicit_completed_observation()
    {
        var executor = new FixtureExecutor { ReportSuccessAfterCommit = true };
        var result = await new SerialRunner().RunAsync(new LocalFixtureAdapter(), executor, Draft(), CancellationToken.None);
        Assert.Equal(PublishTaskStatus.Succeeded, result.Status);
        Assert.Single(executor.Actions, action => action.Committing);
    }

    [Fact]
    public async Task Shared_runner_executes_only_one_os_task_at_a_time()
    {
        var executor = new ConcurrentProbeExecutor();
        var runner = new SerialRunner();
        var adapter = new ProbeAdapter();
        await Task.WhenAll(
            runner.RunAsync(adapter, executor, Draft(), CancellationToken.None),
            runner.RunAsync(adapter, executor, Draft(), CancellationToken.None));
        Assert.Equal(1, executor.MaximumActive);
    }

    private static PublishDraft Draft() => new("draft", "local-fixture", 1, 1, "标题", "正文", ["/tmp/image.png"], [], []);

    private sealed class FixtureExecutor : IEffectExecutor
    {
        public bool FailCommit { get; init; }
        public bool ReportSuccessAfterCommit { get; init; }
        public CancellationTokenSource? CancelOnCommit { get; init; }
        public List<BrowserAction> Actions { get; } = [];
        private bool _committed;

        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => Task.FromResult(new Observation
        {
            PageState = new Dictionary<string, JsonNode?> { ["published"] = ReportSuccessAfterCommit && _committed },
        });

        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken)
        {
            Actions.Add(action);
            if (action.Committing)
            {
                if (FailCommit) throw new ExecutorException("模拟提交后连接中断");
                _committed = true;
                CancelOnCommit?.Cancel();
            }
            return Task.CompletedTask;
        }
    }

    private sealed class ProbeAdapter : IPlatformAdapter
    {
        public PlatformDescriptor Descriptor { get; } = new("probe", "Probe", "1", 1, []);
        public IReadOnlyList<ValidationIssue> Validate(PublishDraft draft) => [];
        public AdapterState InitialState(PublishDraft draft) => AdapterState.Create("work");
        public AdapterDecision Next(AdapterState state, Observation observation) => state.Step == "work"
            ? AdapterDecision.Act(new AdapterState("done", state.Data), new BrowserAction { Kind = ActionType.Wait, DurationMs = 1 })
            : AdapterDecision.Succeeded(state, "完成");
    }

    private sealed class ConcurrentProbeExecutor : IEffectExecutor
    {
        private int _active;
        public int MaximumActive;
        public async Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken)
        {
            var current = Interlocked.Increment(ref _active);
            if (current > MaximumActive) MaximumActive = current;
            await Task.Delay(30, cancellationToken);
            Interlocked.Decrement(ref _active);
            return new Observation();
        }
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
