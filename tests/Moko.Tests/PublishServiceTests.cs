using Microsoft.Data.Sqlite;
using Moko.Application;
using Moko.Domain;
using Moko.Publishing;
using Xunit;

namespace Moko.Tests;

public sealed class PublishServiceTests
{
    [Fact]
    public async Task Platform_success_with_local_record_failure_cannot_be_retried_as_a_draft()
    {
        using var fixture = new TestStore();
        var session = fixture.Store.CreateSession("创作");
        var draft = fixture.Creations.Create(session.Id, TestData.Content());
        var confirmation = fixture.Store.PreparePublish(draft.Id, draft.Revision);
        using (var connection = new SqliteConnection($"Data Source={fixture.DatabasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER fail_submitted_record BEFORE UPDATE ON publish_tasks
                WHEN NEW.status='submitted'
                BEGIN SELECT RAISE(ABORT, 'simulated local record failure'); END;
                """;
            command.ExecuteNonQuery();
        }
        var publish = new PublishService(fixture.Store, new SuccessfulPublishRunner());

        await publish.ConfirmAsync(confirmation.Id);
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var status = fixture.Store.ListPublishTasks(1).Single().Status;
            if (status is PublishRunStatus.RecordFailed or PublishRunStatus.Failed) break;
            await Task.Delay(20);
        }

        var task = fixture.Store.ListPublishTasks(1).Single();
        Assert.Equal(PublishRunStatus.RecordFailed, task.Status);
        Assert.True(task.CommitAttempted);
        Assert.Contains("本地归档", task.Message, StringComparison.Ordinal);
        Assert.Equal(DraftStatus.NeedsHuman, fixture.Store.GetDraft(draft.Id)!.Status);
        Assert.Throws<DraftLockedException>(() => fixture.Store.PreparePublish(draft.Id, draft.Revision));
    }

    private sealed class SuccessfulPublishRunner : IPublishTaskRunner
    {
        public Task<PublishTaskResult> ExecuteAsync(PublishTask task, CancellationToken cancellationToken) => Task.FromResult(
            new PublishTaskResult(task.Id, task.PlatformId, PublishTaskStatus.Succeeded, AdapterState.Create("confirm"), "平台已确认", [], []));
    }
}
