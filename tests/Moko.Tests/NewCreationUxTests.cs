using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Moko.Application;
using Moko.Desktop;
using Moko.Desktop.ViewModels;
using Moko.Desktop.Views;
using Moko.Domain;
using Moko.Infrastructure;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class NewCreationUxTests
{
    private static CreativeWorkspaceViewModel CreateWorkspace(TestStore fixture) =>
        new(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()),
            new PublishService(fixture.Store, new NullRunner()), new FakeInteractions());

    [AvaloniaFact]
    public async Task Composer_has_single_new_creation_button_without_platform_checkboxes()
    {
        using var fixture = new TestStore();
        var workspace = CreateWorkspace(fixture);
        var win = new Window { Width = 1200, Height = 800 };
        var view = new ConversationView { DataContext = workspace };
        win.Content = view;
        win.Show();
        win.UpdateLayout();

        var composerBorder = view.FindControl<Avalonia.Controls.Border>("ComposerDropBorder")!;
        var buttons = composerBorder.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
        var newButtons = buttons.Where(b => (b.Content as string ?? "").Contains("新建") || ReferenceEquals(b.Command, workspace.CreateBlankCommand)).ToList();
        Assert.Single(newButtons);
        Assert.Equal("新建创作", newButtons[0].Content as string);

        var platformCheckboxes = composerBorder.GetVisualDescendants().OfType<CheckBox>()
            .Where(c => c.IsEffectivelyVisible && (c.Content as string is "小红书" or "Twitter")).ToList();
        Assert.Empty(platformCheckboxes);
        win.Close();
    }

    [AvaloniaFact]
    public async Task New_creation_defaults_to_xiaohongshu_for_fresh_session_and_primary_platform_for_existing_creation()
    {
        using var fixture = new TestStore();
        var workspace = CreateWorkspace(fixture);

        await workspace.CreateBlankCommand.ExecuteAsync(null);
        Assert.True(workspace.HasDraft);
        Assert.Equal(PlatformIds.Xiaohongshu, workspace.CurrentPlatformId);
        Assert.Single(workspace.VariantTabs);

        // 新会话中先放入一个主稿为 Twitter 的作品，再点新建创作 -> 沿用主稿平台
        using var fixture2 = new TestStore();
        var ws2 = CreateWorkspace(fixture2);
        var session = fixture2.Store.CreateSession("推文创作");
        fixture2.Creations.CreateBlank(session.Id, PlatformIds.Twitter);
        await ws2.SelectSessionCommand.ExecuteAsync(session.Id);
        await ws2.CreateBlankCommand.ExecuteAsync(null);
        Assert.True(ws2.HasDraft);
        Assert.Equal(PlatformIds.Twitter, ws2.CurrentPlatformId);
        Assert.Single(ws2.VariantTabs);
    }

    private sealed class NullRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken)
            => Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "", [], []));
    }
}
