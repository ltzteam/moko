using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Moko.Application;
using Moko.Desktop.ViewModels;
using Moko.Domain;
using Moko.Infrastructure;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class SessionSidebarTests
{
    [Fact]
    public void Constructor_migrates_existing_database_without_archived_column()
    {
        var directory = Path.Combine(Path.GetTempPath(), "moko-migration-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        var dbPath = Path.Combine(directory, "legacy.sqlite3");
        try
        {
            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
            {
                connection.Open();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "CREATE TABLE creative_sessions(id TEXT PRIMARY KEY,title TEXT NOT NULL,created_at TEXT NOT NULL,updated_at TEXT NOT NULL); INSERT INTO creative_sessions VALUES('00000000-0000-0000-0000-000000000001','旧会话','2026-01-01T00:00:00Z','2026-01-01T00:00:00Z');";
                cmd.ExecuteNonQuery();
            }

            var store = new SqliteMokoStore(dbPath);
            var session = Assert.Single(store.ListSessions());
            Assert.Equal("旧会话", session.Title);
            store.RenameSession(session.Id, "改名后的旧会话");
            store.SetSessionArchived(session.Id, true);
            Assert.Empty(store.ListSessions());
            Assert.Single(store.ListArchivedSessions());
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch { }
        }
    }

    [Fact]
    public void Rename_and_archive_persist_across_reopen_and_preserve_publish_snapshots()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("原标题");
        var draft = fixture.Creations.Create(session.Id, TestData.Content("快照标题", "快照正文"));
        fixture.Store.RenameSession(session.Id, "  我的自定义会话名  ");
        draft = fixture.Creations.UpdateManually(draft.Id, draft.Revision, TestData.Content("另一个草稿标题", "内容"));
        Assert.Equal("我的自定义会话名", fixture.Store.GetSession(session.Id)!.Title);

        var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        var task = fixture.Store.ConfirmPublish(confirmation.Id, draft.Revision, confirmation.Target.Fingerprint);
        fixture.Store.CompletePublish(new PublishCompletion(task.Id, PublishRunStatus.Submitted, "{}", "已提交", true,
            [new AuditEventRecord(0, DateTimeOffset.UtcNow, "observation", "{}")]));
        fixture.Store.SetSessionArchived(session.Id, true);

        var reopened = fixture.Reopen();
        Assert.Empty(reopened.ListSessions());
        var archived = Assert.Single(reopened.ListArchivedSessions());
        Assert.True(archived.IsArchived);
        Assert.Equal("我的自定义会话名", archived.Title);
        Assert.Single(reopened.ListPublishTasks(10));
        Assert.NotNull(reopened.GetPublishTaskDetail(task.Id));
        Assert.Equal("另一个草稿标题", reopened.GetPublishTaskDetail(task.Id)!.Overview.Confirmation.Snapshot.Title);

        reopened.RenameSession(session.Id, "   ");
        Assert.Equal("我的自定义会话名", reopened.GetSession(session.Id)!.Title);

        reopened.SetSessionArchived(session.Id, false);
        Assert.Single(reopened.ListSessions());
        Assert.Empty(reopened.ListArchivedSessions());
    }

    [AvaloniaFact]
    public async Task Sidebar_tracks_selection_renames_in_place_and_guards_archiving_current_session()
    {
        using var fixture = new TestStore();
        var sessionA = fixture.Store.CreateSession("会话 A");
        var sessionB = fixture.Store.CreateSession("会话 B");
        fixture.Store.AppendMessage(sessionB.Id, ChatRole.User, "第一条参考选题内容", "{}", MessageStatus.Complete);
        var workspace = CreateWorkspace(fixture, out var interactions);

        await workspace.SelectSessionCommand.ExecuteAsync(sessionA.Id);
        Assert.Single(workspace.Sessions, item => item.Id == sessionA.Id && item.IsSelected);
        Assert.Single(workspace.Sessions, item => item.Id == sessionB.Id && !item.IsSelected);

        var itemB = workspace.Sessions.Single(item => item.Id == sessionB.Id);
        Assert.False(string.IsNullOrWhiteSpace(itemB.Subtitle));
        itemB.StartRenameCommand.Execute(null);
        Assert.True(itemB.IsEditing);
        itemB.RenameText = "手动命名的选题 B";
        itemB.CommitRenameCommand.Execute(null);

        Assert.False(itemB.IsEditing);
        Assert.Same(itemB, workspace.Sessions.Single(item => item.Id == sessionB.Id));
        Assert.Equal("手动命名的选题 B", fixture.Store.GetSession(sessionB.Id)!.Title);

        await itemB.ArchiveCommand.ExecuteAsync(null);
        Assert.DoesNotContain(workspace.Sessions, item => item.Id == sessionB.Id);
        Assert.Contains(workspace.ArchivedSessions, item => item.Id == sessionB.Id);

        workspace.ToggleArchivedCommand.Execute(null);
        Assert.Same(workspace.ArchivedSessions, workspace.VisibleSessions);
        var archivedItem = workspace.ArchivedSessions.Single(item => item.Id == sessionB.Id);
        await archivedItem.RestoreCommand.ExecuteAsync(null);
        Assert.Contains(workspace.Sessions, item => item.Id == sessionB.Id);

        // Non-empty composer on current session A -> archive asks confirmation first.
        workspace.Composer = "尚未发送的内容";
        interactions.ConfirmationResult = false;
        await workspace.Sessions.Single(item => item.Id == sessionA.Id).ArchiveCommand.ExecuteAsync(null);
        Assert.NotEmpty(fixture.Store.ListSessions());
        Assert.NotNull(fixture.Store.ListSessions().FirstOrDefault(s => s.Id == sessionA.Id));

        interactions.ConfirmationResult = true;
        await workspace.Sessions.Single(item => item.Id == sessionA.Id).ArchiveCommand.ExecuteAsync(null);
        Assert.Null(workspace.CurrentSessionId);
        Assert.DoesNotContain(workspace.Sessions, item => item.Id == sessionA.Id);

        workspace.HistoryCollapsed = true;
        Assert.Equal(0, workspace.SidebarColumnWidth.Value);
        workspace.ToggleSidebarCommand.Execute(null);
        Assert.Equal(256, workspace.SidebarColumnWidth.Value);
    }

    [AvaloniaFact]
    public async Task Session_row_applies_selected_class_and_distinct_status_badge_classes()
    {
        using var fixture = new TestStore();
        var s1 = fixture.Store.CreateSession("已提交会话");
        fixture.Creations.Create(s1.Id, TestData.Content());
        var draft1 = fixture.Store.GetDraftBySession(s1.Id)!;
        fixture.Store.SetDraftStatus(draft1.Id, DraftStatus.Submitted);

        var s2 = fixture.Store.CreateSession("待核对会话");
        fixture.Creations.Create(s2.Id, TestData.Content());
        var draft2 = fixture.Store.GetDraftBySession(s2.Id)!;
        fixture.Store.SetDraftStatus(draft2.Id, DraftStatus.NeedsHuman);

        var workspace = CreateWorkspace(fixture, out _);
        await workspace.SelectSessionCommand.ExecuteAsync(s1.Id);
        var window = new Moko.Desktop.MainWindow
        {
            DataContext = new MainViewModel(workspace, new PublishHistoryViewModel(fixture.Store, new PublishService(fixture.Store, new NullRunner()), new FakeInteractions()),
                new SettingsViewModel(new KeychainSecretStore(), new NullTransport(), new FakeInteractions()),
                new DiagnosticsViewModel(new SerialRunner(), new NullExecutor(), new FakeInteractions())),
            Width = 1440,
            Height = 900,
        };
        window.Show();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        var rows = window.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("session-row")).ToArray();
        Assert.Contains(rows, r => r.Classes.Contains("active"));
        Assert.Contains(window.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("badge") && b.Classes.Contains("success") && ((TextBlock?)b.Child)?.Text == "已提交");
        Assert.Contains(window.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("badge") && b.Classes.Contains("warning") && ((TextBlock?)b.Child)?.Text == "待核对");
        window.Close();
    }

    private static CreativeWorkspaceViewModel CreateWorkspace(TestStore fixture, out FakeInteractions interactions)
    {
        interactions = new FakeInteractions();
        return new CreativeWorkspaceViewModel(fixture.Store, fixture.Creations, fixture.Assets,
            new CreativeAgent(fixture.Store, fixture.Creations, new FakeChatModel(), CreativeSkill.Load()),
            new PublishService(fixture.Store, new NullRunner()), interactions);
    }

    private sealed class NullRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken)
            => Task.FromResult(new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("done"), "", [], []));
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
