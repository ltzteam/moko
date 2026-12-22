using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Moko.Application;
using Moko.Desktop;
using Moko.Desktop.ViewModels;
using Moko.Domain;
using Moko.Infrastructure;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class PublishTargetPrecheckTests
{
    [AvaloniaFact]
    public async Task Failed_preflight_shows_guidance_and_open_settings_closes_modal_and_navigates()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("创作");
        var draft = fixture.Creations.Create(session.Id, TestData.Content());
        var publish = new PublishService(fixture.Store, new InlineRunner());
        publish.SetPreflight(new FailingPreflight("浏览器扩展未连接，请先在设置中检查组件"));
        var interactions = new FakeInteractions();
        var workspace = new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()), publish, interactions);
        var main = new MainViewModel(
            workspace,
            new PublishHistoryViewModel(fixture.Store, publish, interactions),
            new SettingsViewModel(new KeychainSecretStore(), new NullTransport(), interactions),
            new DiagnosticsViewModel(new SerialRunner(), new NullExecutor(), interactions));

        await workspace.OpenDraftFromHistoryAsync(draft.Id);
        await workspace.OpenPublishCommand.ExecuteAsync(null);
        Assert.True(main.Creative.ManualPublishOpen);
        var node = main.Creative.PublishNode!;
        Assert.False(node.TargetConfirmed);
        Assert.False(node.CanConfirm);

        await node.CheckTargetCommand.ExecuteAsync(null);

        Assert.False(node.TargetConfirmed);
        Assert.False(node.CanConfirm);
        Assert.True(node.HasPreflightError);
        Assert.Contains("浏览器扩展未连接", node.TargetCheckError, StringComparison.Ordinal);

        node.OpenSettingsCommand.Execute(null);

        Assert.False(main.Creative.ManualPublishOpen);
        Assert.True(main.IsSettings);
        Assert.Equal(PublishConfirmationStatus.Cancelled, fixture.Store.GetPublishConfirmation(node.ConfirmationId)!.Status);
    }

    [AvaloniaFact]
    public async Task Stale_revision_cannot_be_checked_or_confirmed()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("创作");
        var draft = fixture.Creations.Create(session.Id, TestData.Content());
        var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        var publish = new PublishService(fixture.Store, new InlineRunner());
        publish.SetPreflight(new CountingPreflight());
        var node = new PublishNodeViewModel(publish, fixture.Store, draft, confirmation);

        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={fixture.DatabasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE publish_confirmations SET draft_revision = draft_revision + 1 WHERE id=$id;";
            command.Parameters.AddWithValue("$id", confirmation.Id.ToString());
            command.ExecuteNonQuery();
        }

        await node.CheckTargetCommand.ExecuteAsync(null);

        Assert.False(node.TargetConfirmed);
        Assert.False(node.CanConfirm);
        Assert.Contains("草稿已变化", node.TargetCheckError, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public void Already_bound_target_can_confirm_without_rechecking()
    {
        using var fixture = new TestStore();
        var image = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".jpg");
        File.WriteAllBytes(image, [1, 2, 3]);
        var asset = fixture.Store.RegisterAsset(image, "a.jpg", "image/jpeg", 3);
        var session = fixture.Store.CreateSession("创作");
        var draft = fixture.Creations.Create(session.Id, TestData.Content() with { AssetIds = [asset.Id] });
        var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        fixture.Store.BindPublishTarget(confirmation.Id, new PublishTarget("default-chrome:acc-9", "小红书号 abc", "acc-9"));
        var publish = new PublishService(fixture.Store, new InlineRunner());
        var bound = fixture.Store.GetPublishConfirmation(confirmation.Id)!;
        var node = new PublishNodeViewModel(publish, fixture.Store, draft, bound);

        Assert.True(node.TargetConfirmed);
        Assert.Equal("小红书号 abc", node.TargetName);
        Assert.True(node.CanConfirm);
    }

    private sealed class FailingPreflight(string message) : IPublishTargetPreflight
    {
        public Task<PublishTarget> CheckAsync(CreationDraft draft, CancellationToken cancellationToken) => throw new PublishConfirmationException(message);
    }

    private sealed class CountingPreflight : IPublishTargetPreflight
    {
        public Task<PublishTarget> CheckAsync(CreationDraft draft, CancellationToken cancellationToken)
            => Task.FromResult(new PublishTarget("default-chrome:a", "A", "a"));
    }

    private sealed class InlineRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken)
            => Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "已提交", [], []));
    }

    private sealed class NullTransport : IObservationTransport
    {
        public bool IsConnected => false;
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> VerifyTargetAsync(ObservationQuery query, string target, double x, double y, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class NullExecutor : IEffectExecutor
    {
        public Task<Observation> ObserveAsync(ObservationQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ExecuteAsync(BrowserAction action, Observation observation, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
