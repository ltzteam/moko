namespace Moko.Publishing;

public interface IPlatformAdapter
{
    PlatformDescriptor Descriptor { get; }
    IReadOnlyList<ValidationIssue> Validate(PublishDraft draft);
    AdapterState InitialState(PublishDraft draft);
    string? EntryUrl(AdapterState state) => null;
    ObservationQuery ObservationQuery(AdapterState state) => new();
    AdapterDecision Next(AdapterState state, Observation observation);
}

public sealed class ExecutorException(string message, bool requiresHuman = false) : Exception(message)
{
    public bool RequiresHuman { get; } = requiresHuman;
}

public interface IEffectExecutor
{
    Task BeforeTaskAsync(string? entryUrl, CancellationToken cancellationToken) => Task.CompletedTask;
    Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken);
    Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken);
    Task AfterActionAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed record RunLimits(
    int MaxSteps,
    TimeSpan ObservationTimeout,
    TimeSpan DefaultActionTimeout)
{
    public static RunLimits Default { get; } = new(100, TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(30));
}
